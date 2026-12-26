using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

/// <summary>One object under a user's games root, as the catalog lists it. Deleted rows are tombstones.</summary>
internal sealed record GameListing(
    string Path,
    string Kind,
    string? GameId,
    string? Name,
    string? Format,
    string? Schema,
    int? SchemaVersion,
    string ContentType,
    long Length,
    string Revision,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    bool Deleted = false);

/// <summary>A write to place: the path and bytes plus the listing metadata the legacy store kept as object metadata.</summary>
internal sealed record GameWrite(
    string Path,
    byte[] Data,
    string ContentType,
    string? GameId = null,
    string? Name = null,
    string? Format = null,
    string? Schema = null,
    int? SchemaVersion = null);

/// <summary>
/// #155 catalog-backed replacement for the legacy user-games writers and readers. Every write is one catalog transaction
/// over the source row, the owner's listing row and (for moves) the second path, checked against the exact rows read in
/// the same snapshot (source compare-and-swap). Bodies are staged create-only by digest before the transaction and are
/// visible only through a committed source row. Disabled: ordinary start-up never constructs or registers this type;
/// only an explicit test-host composition does.
/// </summary>
public sealed partial class CatalogSources
{
    internal const int MaxBody = 8 * 1024 * 1024;
    private readonly AsyncCatalog catalog;
    private readonly IPrivateBodies bodies;
    private readonly TimeProvider time;

    internal CatalogSources(AsyncCatalog catalog, IPrivateBodies bodies, TimeProvider? time = null)
    {
        this.catalog = catalog;
        this.bodies = bodies;
        this.time = time ?? TimeProvider.System;
    }

    // ---- keys ----

    /// <summary>A top-level "{id}.json" is a save; anything else under the games root is an upload.</summary>
    internal static bool IsSavePath(string path) =>
        !path.Contains('/') && path.EndsWith(".json", StringComparison.Ordinal) && path.Length > 5;

    internal static string SourceKey(string owner, string path) => IsSavePath(path)
        ? RevisionSources.Key(owner, "save", path[..^5])
        : RevisionSources.Key(owner, "upload", path);

    internal static string ListingPartition(string owner) => "listing/" + PublicationIndex.Id(owner, "listing", "games");

    internal static string ListingKey(string owner, string path) => ListingPartition(owner) + "/" + path;

    /// <summary>The legacy path rule plus refusal of anything that could address another object.</summary>
    internal static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0 || normalized.Contains("//", StringComparison.Ordinal)
            || normalized.Split('/').Any(segment => segment is "." or ".." || segment.Trim().Length == 0))
            throw new SourceRejected("The path is empty or ambiguous.");
        return normalized;
    }

    // ---- writes ----

    internal Task<GameListing> WriteAsync(string owner, GameWrite write, CancellationToken ct) =>
        CommitAsync(owner, write, removed: null, ct);

    /// <summary>Writes <paramref name="write"/> and tombstones <paramref name="from"/> in one transaction (a rename or move).</summary>
    internal Task<GameListing> ReplaceAsync(string owner, string from, GameWrite write, CancellationToken ct) =>
        CommitAsync(owner, write, NormalizePath(from), ct);

    /// <summary>Tombstones a path. False when nothing live exists there.</summary>
    internal async Task<bool> DeleteAsync(string owner, string path, CancellationToken ct)
    {
        path = NormalizePath(path);
        var source = SourceKey(owner, path);
        var listing = ListingKey(owner, path);
        var state = await catalog.SnapshotAsync(ct, source, listing);
        if (state.Get<GameListing>(listing) is not { Deleted: false } prior) return false;
        var write = state.Write();
        var revision = NewRevision();
        state.Put(write, source, new SourceRef(revision, null));
        state.Put(write, listing, prior with { Revision = revision, Modified = time.GetUtcNow(), Deleted = true });
        catalog.Admit(state, write);
        await Commit(state, write, $"delete/{owner}/{path}/{revision}", ct);
        return true;
    }

    private async Task<GameListing> CommitAsync(string owner, GameWrite write, string? removed, CancellationToken ct)
    {
        var path = NormalizePath(write.Path);
        if (removed == path) throw new SourceRejected("A move needs two different paths.");
        if (write.Data.Length > MaxBody) throw new CatalogLimit($"The object is {write.Data.Length} bytes. The limit is {MaxBody}.");
        var source = SourceKey(owner, path);
        var listing = ListingKey(owner, path);
        var keys = new List<string> { source, listing };
        if (removed != null) keys.AddRange([SourceKey(owner, removed), ListingKey(owner, removed)]);
        var state = await catalog.SnapshotAsync(ct, keys.ToArray());

        var prior = state.Get<GameListing>(listing);
        var now = time.GetUtcNow();
        var revision = NewRevision();
        var digest = Convert.ToHexString(SHA256.HashData(write.Data));
        var entry = new GameListing(path, IsSavePath(path) ? "save" : "upload", write.GameId, write.Name, write.Format, write.Schema,
            write.SchemaVersion, write.ContentType, write.Data.Length, revision,
            prior is { Deleted: false } ? prior.Created : now, now);

        var plan = state.Write();
        state.Put(plan, source, new SourceRef(revision, new BlobRef(digest, write.Data.Length)));
        state.Put(plan, listing, entry);
        if (removed != null)
        {
            if (state.Get<GameListing>(ListingKey(owner, removed)) is not { Deleted: false } old)
                throw new KeyNotFoundException("The object to move does not exist.");
            state.Put(plan, SourceKey(owner, removed), new SourceRef(revision, null));
            state.Put(plan, ListingKey(owner, removed), old with { Revision = revision, Modified = now, Deleted = true });
        }
        // Limits are checked with every extra row before any body is staged.
        catalog.Admit(state, plan);
        await bodies.PutAsync(digest, write.Data, ct);
        await Commit(state, plan, $"write/{owner}/{path}/{revision}", ct);
        return entry;
    }

    private async Task Commit(PublicationIndex state, CatalogWrite write, string operation, CancellationToken ct)
    {
        var result = await catalog.CommitAsync(state, write, ct, operation);
        // A lost condition, a moved route or exhausted contention all mean the caller's view was stale.
        if (!result.Committed) throw new PublicationConflict();
    }

    private static string NewRevision() => Guid.NewGuid().ToString("N");

    // ---- reads ----

    /// <summary>The live object at a path, read from one snapshot of its listing and source rows.</summary>
    internal async Task<(GameListing Entry, byte[] Data)?> ReadAsync(string owner, string path, CancellationToken ct)
    {
        path = NormalizePath(path);
        var source = SourceKey(owner, path);
        var listing = ListingKey(owner, path);
        var state = await catalog.SnapshotAsync(ct, source, listing);
        if (state.Get<GameListing>(listing) is not { Deleted: false } entry) return null;
        if (state.Get<SourceRef>(source) is not { Blob: { } blob } current || current.Revision != entry.Revision)
            throw new InvalidDataException("The listing and source rows disagree.");
        var data = await bodies.GetAsync(blob.Digest, MaxBody, ct) ?? throw new InvalidDataException("A committed body is missing.");
        if (data.Length != blob.Length) throw new InvalidDataException("A committed body has the wrong length.");
        return (entry, data);
    }

    /// <summary>Live listing rows for an owner, optionally under a path prefix, in path order.</summary>
    internal async Task<IReadOnlyList<GameListing>> ListAsync(string owner, string? prefix, CancellationToken ct)
    {
        var rows = await catalog.ListPartitionAsync(ListingPartition(owner), ct);
        var normalized = string.IsNullOrWhiteSpace(prefix) ? null : prefix.Replace('\\', '/').Trim('/');
        return rows
            .Select(row => JsonSerializer.Deserialize<GameListing>(row.Body) ?? throw new InvalidDataException("Unreadable listing row."))
            .Where(entry => !entry.Deleted && (normalized == null || entry.Path.StartsWith(normalized, StringComparison.Ordinal)))
            .ToList();
    }
}
