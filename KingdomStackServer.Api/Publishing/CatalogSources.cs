using System.Security.Cryptography;
using System.Text;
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
/// The durable record of one idempotent write: the request fingerprint it answered and its result, committed in the same
/// transaction as the write itself. A compacted (expired) receipt has no fingerprint.
/// </summary>
internal sealed record WriteReceipt(string? Fingerprint, string? Result);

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

    /// <summary>
    /// The caller's Idempotency-Key for the current request, if any. Supplied by the composition (for example from the
    /// request headers). Scoped to the authenticated owner, so one owner can never replay another's receipt.
    /// </summary>
    internal Func<string?>? RequestKey { get; init; }

    /// <summary>Budget for each private body staging or read, inside the request's overall deadline.</summary>
    internal TimeSpan BodyDeadline { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The caller's expected game revision for the current request: If-Match (the revision it loaded) or If-None-Match: *
    /// (create only). Supplied by the composition from the request headers.
    /// </summary>
    internal Func<(string? IfMatch, bool CreateOnly)>? RequestRevision { get; init; }

    /// <summary>
    /// When true, a write to an existing game must state the revision it was built from, so a draft loaded before a
    /// competing save can never overwrite it. Off by default to keep legacy clients working unchanged.
    /// </summary>
    internal bool RequireRevision { get; init; }

    /// <summary>Receives the committed or read game revision, so the composition can return it as the ETag header.</summary>
    internal Action<string>? ReportRevision { get; init; }

    /// <summary>A bundle revision the caller pins a sidecar read to (for example ?rev=), so files of two revisions are never mixed.</summary>
    internal Func<string?>? RequestPin { get; init; }
    /// <summary>The fields the calling Studio declares it knows (X-Ks-Studio-Fields). Unset: none (the protective default).</summary>
    internal Func<string?>? RequestStudioFields { get; init; }

    /// <summary>
    /// Refuses a save that would remove a field the stored world uses and the client doesn't declare (StudioFields).
    /// <paramref name="replaced"/> is the source row the write replaces, read in the same snapshot the commit is
    /// conditioned on, so the check and the write see the same revision.
    /// </summary>
    private async Task GuardStudioFieldsAsync(PublicationIndex state, string replacedSourceKey, byte[] next, CancellationToken ct)
    {
        var header = RequestStudioFields?.Invoke();
        if (StudioFields.DeclaresAll(header)) return;
        if (state.Get<SourceRef>(replacedSourceKey) is not { Blob: { } blob }) return;
        var prior = await GetBody(blob.Digest, ct) ?? throw new InvalidDataException("The stored world's body is missing.");
        if (StudioFields.Refusal(prior, next, header) is { } why) throw new CatalogRefused(StudioFields.Outcome, why);
    }

    private (string? IfMatch, bool CreateOnly) ExpectedRevision()
    {
        var (ifMatch, createOnly) = RequestRevision?.Invoke() ?? (null, false);
        return (string.IsNullOrWhiteSpace(ifMatch) ? null : ifMatch.Trim().Trim('"'), createOnly);
    }

    private static void CheckExpected(string? liveRevision, string? ifMatch, bool createOnly, bool required)
    {
        if (createOnly && liveRevision != null) throw new CatalogRefused(CatalogOutcomes.Stale, "The object already exists.");
        if (ifMatch != null && ifMatch != liveRevision) throw new CatalogRefused(CatalogOutcomes.Stale, "The object changed since this revision was loaded.");
        if (required && liveRevision != null && ifMatch == null && !createOnly)
            throw new CatalogRefused(CatalogOutcomes.RevisionRequired, "State the revision this write was built from (If-Match).");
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

    internal static string ReceiptKey(string owner, string key) => "receipt/" + PublicationIndex.Id(owner, "idempotency", key);

    /// <summary>The legacy path rule plus refusal of anything that could address another object.</summary>
    internal static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0 || normalized.Contains("//", StringComparison.Ordinal)
            || normalized.Split('/').Any(segment => segment is "." or ".." || segment.Trim().Length == 0))
            throw new SourceRejected("The path is empty or ambiguous.");
        return normalized;
    }

    internal static string Fingerprint(params object?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    private string? CurrentKey()
    {
        var key = RequestKey?.Invoke();
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (key.Length > 200) throw new SourceRejected("The Idempotency-Key is longer than 200 characters.");
        return key;
    }

    // ---- idempotent replay ----

    /// <summary>
    /// When the request carries an Idempotency-Key that already has a receipt: the stored result if the fingerprint
    /// matches, a refusal if it was used for a different request, or a refusal if the receipt expired. Null otherwise.
    /// </summary>
    internal async Task<string?> ReplayAsync(string owner, string fingerprint, CancellationToken ct)
    {
        if (CurrentKey() is not { } key) return null;
        var state = await catalog.SnapshotAsync(ct, ReceiptKey(owner, key));
        return Replayed(state.Get<WriteReceipt>(ReceiptKey(owner, key)), fingerprint);
    }

    private static string? Replayed(WriteReceipt? receipt, string fingerprint) => receipt switch
    {
        null => null,
        { Fingerprint: null } => throw new CatalogRefused(CatalogOutcomes.KeyExpired, "This Idempotency-Key's receipt has expired."),
        { Fingerprint: var used } when used != fingerprint => throw new CatalogRefused(CatalogOutcomes.KeyReused, "This Idempotency-Key was already used for a different request."),
        _ => receipt.Result,
    };

    /// <summary>Adds the receipt for this request's key (if any) to the plan, create-only.</summary>
    private void AddReceipt(PublicationIndex state, CatalogWrite plan, string owner, string fingerprint, string result)
    {
        if (CurrentKey() is not { } key) return;
        state.Put(plan, ReceiptKey(owner, key), new WriteReceipt(fingerprint, result));
    }

    /// <summary>Snapshot of the given rows plus this request's receipt row, if it has a key.</summary>
    private Task<PublicationIndex> Snapshot(string owner, CancellationToken ct, params string[] keys) =>
        CurrentKey() is { } key ? catalog.SnapshotAsync(ct, [.. keys, ReceiptKey(owner, key)]) : catalog.SnapshotAsync(ct, keys);

    private string? StoredReplay(PublicationIndex state, string owner, string fingerprint) =>
        CurrentKey() is { } key ? Replayed(state.Get<WriteReceipt>(ReceiptKey(owner, key)), fingerprint) : null;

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
        var (ifMatch, _) = ExpectedRevision();
        // Strict: a delete names the revision it was built from and carries a durable key, so neither a resend
        // nor an old delete under a new key can remove a record that was re-created after it was loaded.
        if (RequireRevision && CurrentKey() is null)
            throw new CatalogRefused(CatalogOutcomes.RevisionRequired, "Send an Idempotency-Key and the revision this delete was built from (If-Match).");
        var fingerprint = Fingerprint("delete-game", path, ifMatch);
        var source = SourceKey(owner, path);
        var listing = ListingKey(owner, path);
        var state = await Snapshot(owner, ct, source, listing);
        if (StoredReplay(state, owner, fingerprint) is { } replayed) return replayed == "true";
        if (state.Get<GameListing>(listing) is not { Deleted: false } prior)
        {
            // A definite no-op is recorded too, so replaying this key after the id is re-created cannot delete the new object.
            await RecordNoOp(state, owner, fingerprint, ct);
            return false;
        }
        CheckExpected(prior.Revision, ifMatch, false, RequireRevision);
        var plan = Plan(state);
        var revision = NewRevision();
        state.Put(plan, source, new SourceRef(revision, null));
        state.Put(plan, listing, prior with { Revision = revision, Modified = time.GetUtcNow(), Deleted = true });
        AddReceipt(state, plan, owner, fingerprint, "true");
        catalog.Admit(state, plan);
        await Commit(state, plan, $"delete/{owner}/{path}/{revision}", ct);
        return true;
    }

    /// <summary>
    /// Moves (or, with <paramref name="keepSource"/>, copies) a save in one transaction. The request must carry an
    /// Idempotency-Key and the source revision it was built from (If-Match); the destination must not exist. The
    /// fingerprint covers both paths, the exact payload, its metadata, the source revision and keepSource, so a resend
    /// with the same key returns the original result (and ETag) and a different request under that key is refused. A
    /// missing source is a definite no-op receipt answering source-missing every time. Publication rows are untouched,
    /// so a world published from the source keeps serving under its existing link.
    /// </summary>
    internal async Task<GameListing> MoveAsync(string owner, string from, GameWrite write, bool keepSource, CancellationToken ct)
    {
        var source = NormalizePath(from);
        var path = NormalizePath(write.Path);
        if (!IsSavePath(source) || !IsSavePath(path)) throw new SourceRejected("A move goes from one save to another.");
        if (source == path) throw new SourceRejected("A move needs two different game ids.");
        if (write.Data.Length > MaxBody) throw new CatalogLimit($"The object is {write.Data.Length} bytes. The limit is {MaxBody}.");
        if (CurrentKey() is null)
            throw new CatalogRefused(CatalogOutcomes.RevisionRequired, "Send an Idempotency-Key and the source revision (If-Match) with a move.");
        var (sourceRevision, _) = ExpectedRevision();
        if (sourceRevision is null)
            throw new CatalogRefused(CatalogOutcomes.RevisionRequired, "Send the source revision this move was built from (If-Match).");
        var digest = Convert.ToHexString(SHA256.HashData(write.Data));
        var fingerprint = Fingerprint("move-game", source, path, keepSource, digest, write.ContentType, write.GameId, write.Name, write.Format,
            write.Schema, write.SchemaVersion, sourceRevision);
        var state = await Snapshot(owner, ct, SourceKey(owner, source), ListingKey(owner, source), SourceKey(owner, path), ListingKey(owner, path));
        if (StoredReplay(state, owner, fingerprint) is { } replayed)
        {
            if (replayed == "false") throw new CatalogRefused(CatalogOutcomes.SourceMissing, "The game to move was not found.");
            var original = JsonSerializer.Deserialize<GameListing>(replayed) ?? throw new InvalidDataException("Unreadable receipt.");
            ReportRevision?.Invoke(original.Revision);
            return original;
        }
        if (state.Get<GameListing>(ListingKey(owner, source)) is not { Deleted: false } old)
        {
            await RecordNoOp(state, owner, fingerprint, ct);
            throw new CatalogRefused(CatalogOutcomes.SourceMissing, "The game to move was not found.");
        }
        if (old.Revision != sourceRevision) throw new CatalogRefused(CatalogOutcomes.Stale, "The game changed since this revision was loaded.");
        if (state.Get<GameListing>(ListingKey(owner, path)) is { Deleted: false })
            throw new CatalogRefused(CatalogOutcomes.Stale, "A game with the destination id already exists.");
        // A move removes the source: it may not drop a field the source uses. A copy leaves the source whole.
        if (!keepSource) await GuardStudioFieldsAsync(state, SourceKey(owner, source), write.Data, ct);
        var now = time.GetUtcNow();
        var revision = NewRevision();
        var entry = new GameListing(path, "save", write.GameId, write.Name, write.Format, write.Schema, write.SchemaVersion,
            write.ContentType, write.Data.Length, revision, now, now);
        var plan = Plan(state);
        state.Put(plan, SourceKey(owner, path), new SourceRef(revision, new BlobRef(digest, write.Data.Length)));
        state.Put(plan, ListingKey(owner, path), entry);
        if (!keepSource)
        {
            state.Put(plan, SourceKey(owner, source), new SourceRef(revision, null));
            state.Put(plan, ListingKey(owner, source), old with { Revision = revision, Modified = now, Deleted = true });
        }
        else
        {
            // A copy leaves the source alone, but still commits only if the source is exactly the revision that was read.
            state.Check(plan, SourceKey(owner, source));
            state.Check(plan, ListingKey(owner, source));
        }
        AddReceipt(state, plan, owner, fingerprint, JsonSerializer.Serialize(entry));
        catalog.Admit(state, plan);
        await PutBody(digest, write.Data, ct);
        await Commit(state, plan, $"move/{owner}/{source}/{path}/{revision}", ct);
        ReportRevision?.Invoke(revision);
        return entry;
    }

    /// <summary>Creates an imported legacy object with its legacy timestamps. Create-only: an existing path is refused as stale.</summary>
    internal Task<GameListing> ImportGameAsync(string owner, GameWrite write, ImportTimes times, CancellationToken ct) =>
        CommitAsync(owner, write, null, ct, times);

    private async Task<GameListing> CommitAsync(string owner, GameWrite write, string? removed, CancellationToken ct, ImportTimes? import = null)
    {
        var path = NormalizePath(write.Path);
        if (removed == path) throw new SourceRejected("A move needs two different paths.");
        if (write.Data.Length > MaxBody) throw new CatalogLimit($"The object is {write.Data.Length} bytes. The limit is {MaxBody}.");
        var digest = Convert.ToHexString(SHA256.HashData(write.Data));
        var (ifMatch, createOnly) = import is null ? ExpectedRevision() : (null, true);
        var fingerprint = Fingerprint("write-game", path, removed, digest, write.ContentType, write.GameId, write.Name, write.Format, write.Schema, write.SchemaVersion, ifMatch, createOnly);
        var source = SourceKey(owner, path);
        var listing = ListingKey(owner, path);
        var keys = new List<string> { source, listing };
        if (removed != null) keys.AddRange([SourceKey(owner, removed), ListingKey(owner, removed)]);
        var state = await Snapshot(owner, ct, keys.ToArray());
        if (StoredReplay(state, owner, fingerprint) is { } replayed)
        {
            var original = JsonSerializer.Deserialize<GameListing>(replayed) ?? throw new InvalidDataException("Unreadable receipt.");
            ReportRevision?.Invoke(original.Revision);
            return original;
        }

        var prior = state.Get<GameListing>(listing);
        CheckExpected(prior is { Deleted: false } ? prior.Revision : null, ifMatch, createOnly, RequireRevision);
        if (import is null && IsSavePath(path))
        {
            // The content being replaced: the moved-from save for a rename, otherwise the save at this path.
            if (removed is not null) { if (IsSavePath(removed)) await GuardStudioFieldsAsync(state, SourceKey(owner, removed), write.Data, ct); }
            else if (prior is { Deleted: false }) await GuardStudioFieldsAsync(state, source, write.Data, ct);
        }
        var now = time.GetUtcNow();
        var revision = NewRevision();
        var entry = new GameListing(path, IsSavePath(path) ? "save" : "upload", write.GameId, write.Name, write.Format, write.Schema,
            write.SchemaVersion, write.ContentType, write.Data.Length, revision,
            import?.Created ?? (prior is { Deleted: false } ? prior.Created : now), import?.Modified ?? now);

        var plan = Plan(state);
        state.Put(plan, source, new SourceRef(revision, new BlobRef(digest, write.Data.Length)));
        state.Put(plan, listing, entry);
        if (removed != null)
        {
            if (state.Get<GameListing>(ListingKey(owner, removed)) is not { Deleted: false } old)
                throw new KeyNotFoundException("The object to move does not exist.");
            state.Put(plan, SourceKey(owner, removed), new SourceRef(revision, null));
            state.Put(plan, ListingKey(owner, removed), old with { Revision = revision, Modified = now, Deleted = true });
        }
        AddReceipt(state, plan, owner, fingerprint, JsonSerializer.Serialize(entry));
        // Limits are checked with every extra row before any body is staged.
        catalog.Admit(state, plan);
        await PutBody(digest, write.Data, ct);
        await Commit(state, plan, $"write/{owner}/{path}/{revision}", ct);
        ReportRevision?.Invoke(revision);
        return entry;
    }

    /// <summary>Commits only the receipt for a request that definitely changed nothing (when it carries a key).</summary>
    private async Task RecordNoOp(PublicationIndex state, string owner, string fingerprint, CancellationToken ct)
    {
        if (CurrentKey() is null) return;
        var plan = Plan(state);
        AddReceipt(state, plan, owner, fingerprint, "false");
        catalog.Admit(state, plan);
        await Commit(state, plan, $"no-op/{owner}/{fingerprint[..16]}", ct);
    }

    /// <summary>A write plan against the pinned route, or a fenced refusal when the route is not writable.</summary>
    private static CatalogWrite Plan(PublicationIndex state)
    {
        try { return state.Write(); }
        catch (PublicationConflict) { throw new CatalogRefused(CatalogOutcomes.Fenced, "Writes are fenced by the current route."); }
    }

    private async Task Commit(PublicationIndex state, CatalogWrite write, string operation, CancellationToken ct)
    {
        var result = await catalog.CommitAsync(state, write, ct, operation);
        if (result.Committed) return;
        throw result.Reason switch
        {
            "route" => new CatalogRefused(CatalogOutcomes.Fenced, "Writes are fenced by the current route."),
            "conflict" => new CatalogRefused(CatalogOutcomes.Stale, "The stored object changed since it was read."),
            // contention, aborted and lost-race all mean this attempt definitely did not commit.
            _ => new CatalogRefused(CatalogOutcomes.Retry, "The write was not committed. Retry the same request."),
        };
    }

    private static string NewRevision() => Guid.NewGuid().ToString("N");

    // ---- bounded body I/O ----

    private async Task PutBody(string digest, byte[] data, CancellationToken ct)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scope.CancelAfter(BodyDeadline);
        try { await bodies.PutAsync(digest, data, scope.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("Staging a body exceeded its deadline; nothing was committed.");
        }
    }

    private async Task<byte[]?> GetBody(string digest, CancellationToken ct)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scope.CancelAfter(BodyDeadline);
        try { return await bodies.GetAsync(digest, MaxBody, scope.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("Reading a body exceeded its deadline.");
        }
    }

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
        var data = await GetBody(blob.Digest, ct) ?? throw new InvalidDataException("A committed body is missing.");
        if (data.Length != blob.Length) throw new InvalidDataException("A committed body has the wrong length.");
        ReportRevision?.Invoke(entry.Revision);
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

    /// <summary>Reads at most <see cref="MaxBody"/> bytes from an upload stream, refusing anything larger before buffering it.</summary>
    internal static async Task<byte[]> ReadBoundedAsync(Stream content, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBody) throw new CatalogLimit($"The object is larger than {MaxBody} bytes.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
