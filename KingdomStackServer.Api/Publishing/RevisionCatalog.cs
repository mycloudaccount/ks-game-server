using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

internal sealed record HeadRow(string Revision, string Owner, string Game, PublishedWorld? Active);
internal sealed record Receipt(string Request, PublishedWorld Result);
internal sealed record SourceRef(string Revision, BlobRef? Blob);
internal sealed record RowChange(string Key, string? Expected, string? Replacement);

internal sealed class CatalogLimit(string reason) : Exception(reason);

// The exact same plan drives SDK construction and local execution. All persisted
// attributes are UTF-8 strings (pk, body). Null replacement means a condition check.
internal sealed class CatalogWrite
{
    internal const string Epoch = "writer-epoch";
    internal const string Schema = "placement-v1";
    private readonly Dictionary<string, RowChange> changes = new(StringComparer.Ordinal);
    internal IReadOnlyCollection<RowChange> Actions => changes.Values;
    internal CatalogWrite() => Add(Epoch, Schema);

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

// A snapshot is convenient in the harness. An adapter may project just the rows
// required by a request. Only explicitly named rows participate in a transaction.
internal sealed class PublicationIndex(IReadOnlyDictionary<string, string> rows)
{
    internal static string Id(string owner, string kind, string id) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { owner, kind, id })));

    internal PublicationIndex With<T>(string key, T value) =>
        new(new Dictionary<string, string>(rows) { [key] = JsonSerializer.Serialize(value) });

    internal T? Get<T>(string key) where T : class =>
        rows.TryGetValue(key, out var body) ? JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException() : null;

    internal Dictionary<string, T> Select<T>(string prefix) where T : class =>
        rows.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(k => k[prefix.Length..], k => Get<T>(k)!);

    internal Dictionary<string, PublishedWorld> Heads => Select<HeadRow>("head/").Where(p => p.Value.Active != null)
        .ToDictionary(p => p.Key, p => p.Value.Active!);
    internal Dictionary<string, WorldLink> Games => Select<WorldLink>("game/");
    internal Dictionary<string, CommittedVersion> Versions => Select<CommittedVersion>("version/");

    internal void Check(CatalogWrite write, string key) => write.Add(key, rows.GetValueOrDefault(key));
    internal void Put<T>(CatalogWrite write, string key, T value) =>
        write.Add(key, rows.GetValueOrDefault(key), JsonSerializer.Serialize(value));
}

internal static class RevisionSources
{
    internal static string Key(string owner, string kind, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (kind is not ("save" or "stamp" or "character")) throw new ArgumentException(nameof(kind));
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
        var write = new CatalogWrite();
        state.Put(write, key, next);
        write.Preflight();
        if (!store.Commit(write)) throw new PublicationConflict();
        return next;
    }
}
