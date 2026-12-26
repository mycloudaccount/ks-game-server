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
    bool SignedOff = false)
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
    public static string ComputeDigest(IEnumerable<Entry> entries) =>
        Hashing.Sha256(JsonSerializer.SerializeToUtf8Bytes(entries.OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal)));
}

public interface IClock { TimeSpan Elapsed { get; } }

public static class Hashing
{
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));
}
