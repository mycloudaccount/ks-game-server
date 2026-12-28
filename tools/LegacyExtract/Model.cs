using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LegacyExtract;

/// <summary>A stop condition. The run ends and nothing is truncated or guessed.</summary>
public sealed class ExtractRefusal(string code, string message) : Exception($"{code}: {message}")
{
    public string Code { get; } = code;
}

public sealed record Caps(int Heads = 32, int Objects = 2048, int MetadataRows = 8192, long Bytes = 128L * 1024 * 1024, int TimeSeconds = 600);

/// <summary>The signed-off dev manifest. Nothing runs without every field and SignedOff = true.</summary>
public sealed record DevManifest(
    string Account,
    string Region,
    string Bucket,
    string? ChunksBucket,
    IReadOnlyList<string> PrefixAllowlist,
    string SourceGeneration,
    Caps Caps,
    IReadOnlyList<string>? AllowedScopes = null,
    bool SignedOff = false,
    bool FullNamespaceReconciliation = false)
{
    public string Digest() => Hashing.Sha256(JsonSerializer.SerializeToUtf8Bytes(this));
}

public sealed record Identity(string Account, string Region, string Bucket);
public sealed record ObjectInfo(string Key, long Size, string ETag, string? VersionId);
public sealed record Page(IReadOnlyList<ObjectInfo> Items, string? Next);
public sealed record ObjectData(ObjectInfo Info, byte[] Bytes, string? ContentType, IReadOnlyDictionary<string, string> Metadata);

/// <summary>Read-only view of one bucket. Real S3 transport is intentionally not part of this change.</summary>
public interface IExtractSource
{
    Identity Identity { get; }
    Task<Page> ListAsync(string prefix, string? token, int pageSize, CancellationToken ct);
    Task<ObjectData?> ReadAsync(string key, CancellationToken ct);
}

public enum Kind { Save, Upload, StampPart, CharacterPart, WorldLink, WorldHead, WorldVersion, Chunk, Unknown }

public sealed record Entry(
    string Source,
    string Key,
    long Size,
    string ETag,
    string? VersionId,
    string Digest,
    string? ContentType,
    SortedDictionary<string, string> Metadata,
    Kind Kind,
    string? Scope,
    string? Id,
    string? Part);

public sealed record Finding(string Severity, string Code, string Key, string Message)
{
    public bool IsError => Severity == "error";
}

public sealed record Manifest(
    string Generation,
    string DevDigest,
    IReadOnlyList<Entry> Entries,
    IReadOnlyList<Finding> Findings,
    string Digest)
{
    public bool Blocked => Findings.Any(f => f.IsError);
    /// <summary>Digest over generation, dev manifest, sorted entries and sorted findings, so none can change unnoticed.</summary>
    public static string ComputeDigest(string generation, string devDigest, IEnumerable<Entry> entries, IEnumerable<Finding> findings) =>
        Hashing.Sha256(JsonSerializer.SerializeToUtf8Bytes(new
        {
            generation,
            devDigest,
            entries = entries.OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).ToList(),
            findings = SortFindings(findings),
        }));

    public static List<Finding> SortFindings(IEnumerable<Finding> findings) =>
        findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Key, StringComparer.Ordinal).ThenBy(f => f.Message, StringComparer.Ordinal).ToList();

    public string Recompute() => ComputeDigest(Generation, DevDigest, Entries, Findings);
}

public interface IClock { TimeSpan Elapsed { get; } }

/// <summary>One end-to-end time budget shared by listing, second pass, verification and staging.</summary>
public sealed class Budget(IClock clock, int capSeconds, double usedSeconds = 0)
{
    private readonly TimeSpan _start = clock.Elapsed;
    public double Used => usedSeconds + (clock.Elapsed - _start).TotalSeconds;
    public void Check()
    {
        if (Used > capSeconds) throw new ExtractRefusal("caps.time", "The time cap was exceeded.");
    }

    /// <summary>
    /// Runs one source call. A call that never returns is cancelled when the budget runs out, and a call that
    /// returns after the budget is spent is refused, so the last read cannot finish past the cap.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        Check();
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scope.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.001, capSeconds - Used)));
        T result;
        try { result = await call(scope.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ExtractRefusal("caps.time", "A source call did not finish inside the time cap.");
        }
        Check();
        return result;
    }
}

public static class EntryChecks
{
    /// <summary>Why a re-read differs from the frozen entry, or null. Covers size, ETag/version, bytes, type and metadata.</summary>
    public static string? Mismatch(this Entry entry, ObjectData data)
    {
        if (data.Info.Key != entry.Key) return "key";
        if (data.Info.ETag != entry.ETag || data.Info.VersionId != entry.VersionId) return "ETag or version";
        if (data.Bytes.LongLength != entry.Size) return "size";
        if (Hashing.Sha256(data.Bytes) != entry.Digest) return "bytes";
        if (data.ContentType != entry.ContentType) return "content type";
        if (data.Metadata.Count != entry.Metadata.Count || data.Metadata.Any(p => !entry.Metadata.TryGetValue(p.Key, out var v) || v != p.Value)) return "metadata";
        return null;
    }
}

public static class Hashing
{
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));
}
