using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

internal sealed record HeadRow(string Revision, string Owner, string Game, PublishedWorld? Active);
internal sealed record Receipt(string Request, PublishedWorld? Result, string? ClosedGame = null, IReadOnlyList<string>? Warnings = null);
internal sealed record SourceRef(string Revision, BlobRef? Blob, bool PrivateOnly = false);
internal sealed record RowChange(string Key, string? Expected, string? Replacement);

internal sealed class CatalogLimit(string reason) : Exception(reason);

// The exact same plan drives SDK construction and local execution. All persisted
// attributes are UTF-8 strings (pk, body). Null replacement means a condition check.
internal sealed class CatalogWrite
{
    internal const string Epoch = "writer-epoch";
    internal const string Schema = "placement-v1/0/writable";
    private readonly Dictionary<string, RowChange> changes = new(StringComparer.Ordinal);
    internal IReadOnlyCollection<RowChange> Actions => changes.Values;
    internal CatalogWrite(string epoch)
    {
        if (!epoch.EndsWith("/writable", StringComparison.Ordinal)) throw new PublicationConflict();
        Add(Epoch, epoch);
    }

    internal void Add(string key, string? expected, string? replacement = null)
    {
        var change = new RowChange(key, expected, replacement);
        if (changes.TryGetValue(key, out var previous))
        {
            if (previous == change && replacement == null) return;
            throw new InvalidOperationException("Duplicate transaction target.");
        }
        changes.Add(key, change);
    }

    internal long Preflight()
    {
        if (changes.Count > 100)
            throw new CatalogLimit($"Planned publication needs {changes.Count} distinct actions. One atomic transaction allows 100.");
        long total = 0;
        foreach (var (key, before, after) in Actions)
        {
            var prefix = 6L + Encoding.UTF8.GetByteCount(key);
            long Size(string? body) => body == null ? 0 : prefix + Encoding.UTF8.GetByteCount(body);
            if (prefix > 2054 || Math.Max(Size(before), Size(after)) > 400 * 1024)
                throw new CatalogLimit("A metadata item exceeds DynamoDB key or 400 KiB item limits.");
            // Charge both old and new images, including condition values, conservatively.
            total += Math.Max(prefix, Size(before) + Size(after));
        }
        if (total > 4 * 1024 * 1024)
            throw new CatalogLimit($"Transaction metadata requires {total} bytes, above 4 MiB. No partial publication.");
        return total;
    }
}

// Request-scoped. Pin each exact serialized body (including absence) until CAS.
internal sealed class PublicationIndex(Func<string, string?> fetch)
{
    private readonly Dictionary<string, string?> rows = new(StringComparer.Ordinal);
    private Func<string, CancellationToken, Task<string?>>? fetchAsync;

    // Asynchronous catalogs pin rows with PreloadAsync. A synchronous read of a row that was never
    // loaded fails instead of blocking a request thread on I/O.
    internal PublicationIndex(Func<string, CancellationToken, Task<string?>> fetchAsync)
        : this(key => throw new InvalidOperationException($"Row '{key}' was not preloaded."))
    {
        this.fetchAsync = fetchAsync;
    }

    /// <summary>TimeProvider timestamp of the request's first read. The request deadline counts from here.</summary>
    internal long Started { get; set; }

    internal void Pin(string key, string? body) => rows[key] = body;

    internal async Task PreloadAsync(IEnumerable<string> keys, CancellationToken ct)
    {
        if (fetchAsync == null) return;
        foreach (var key in keys)
            if (!rows.ContainsKey(key)) rows[key] = await fetchAsync(key, ct);
    }

    internal string? Body(string key)
    {
        if (!rows.TryGetValue(key, out var body)) rows[key] = body = fetch(key);
        return body;
    }

    internal string Epoch => Body(CatalogWrite.Epoch) ?? throw new PublicationConflict();
    internal CatalogWrite Write() => new(Epoch);

    internal static string Id(string owner, string kind, string id) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { owner, kind, id })));

    internal PublicationIndex With<T>(string key, T value)
    {
        var next = new PublicationIndex(fetch) { fetchAsync = fetchAsync, Started = Started };
        foreach (var row in rows) next.rows.Add(row.Key, row.Value);
        next.rows[key] = JsonSerializer.Serialize(value);
        return next;
    }

    internal T? Get<T>(string key) where T : class =>
        Body(key) is { } body ? JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException() : null;

    internal void Check(CatalogWrite write, string key) => write.Add(key, Body(key));
    internal void Put<T>(CatalogWrite write, string key, T value) =>
        write.Add(key, Body(key), JsonSerializer.Serialize(value));
}

internal static class RevisionSources
{
    internal static string Key(string owner, string kind, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        // "upload" is a raw user-games object that is not a save; it is catalog-tracked but never a placement input.
        if (kind is not ("save" or "stamp" or "character" or "upload")) throw new ArgumentException(nameof(kind));
        return "source/" + PublicationIndex.Id(owner, kind, id);
    }

    // Null data writes a fresh tombstone. Creation over a tombstone still needs its revision.
    internal static SourceRef Write(IPlacementObjects store, string owner, string kind, string id,
        string? expected, byte[]? data)
    {
        var state = store.Read();
        var key = Key(owner, kind, id);
        if (state.Get<SourceRef>(key)?.Revision != expected) throw new PublicationConflict();
        var next = new SourceRef(Guid.NewGuid().ToString("N"), data == null ? null : store.Stage(data));
        var write = state.Write();
        state.Put(write, key, next);
        write.Preflight();
        if (!store.Commit(write)) throw new PublicationConflict();
        return next;
    }
}
