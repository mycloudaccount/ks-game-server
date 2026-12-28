using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

/// <summary>One file of a bundle, staged privately by digest.</summary>
internal sealed record BundleFile(string Digest, long Length, string ContentType);

/// <summary>
/// A stack stamp, saved character or particle effect as the catalog lists it: the stored document plus its named sidecar
/// files (preview.png, thumbnail.png, sprites.png, sprites.json). Deleted rows are tombstones with no files.
/// </summary>
internal sealed record BundleListing(
    string Kind,
    string Id,
    string Revision,
    BundleFile? Document,
    IReadOnlyDictionary<string, BundleFile> Files,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    bool Deleted = false,
    string? DocumentRevision = null,
    string? Name = null,
    string? Summary = null)
{
    /// <summary>
    /// The revision clients see as the document's ETag. Sidecar-only changes (sprites) keep it, as the legacy store keeps
    /// definition.json's ETag when only sprites.png or sprites.json change. The bundle Revision still changes on every write.
    /// </summary>
    internal string ClientRevision => DocumentRevision ?? Revision;
}

/// <summary>Which bundle holds a name within an owner and kind. A null Id is a released name.</summary>
internal sealed record NameRow(string? Id);

/// <summary>
/// One bundle change. A null Document keeps the stored document. A null PlacementInput leaves the registry's source row
/// untouched (so publication tickets stay valid); otherwise it becomes the new source body the registry reads. Name is
/// claimed atomically for kinds with unique names; Summary is what list pages show, so listing never reads documents.
/// </summary>
internal sealed record BundleWrite(
    byte[]? Document,
    IReadOnlyDictionary<string, (byte[] Bytes, string ContentType)> Put,
    IReadOnlyCollection<string> Remove,
    byte[]? PlacementInput,
    string? Name = null,
    string? Summary = null);

public sealed partial class CatalogSources
{
    internal static string BundlePartition(string owner, string kind) => "listing/" + PublicationIndex.Id(owner, "listing", kind);

    internal static string BundleKey(string owner, string kind, string id) => BundlePartition(owner, kind) + "/" + id;

    /// <summary>Stamps and characters have names unique per owner, compared case-insensitively, as the legacy controllers enforce.</summary>
    private static bool HasUniqueNames(string kind) => kind is "stamp" or "character";

    /// <summary>
    /// The name row key. Trimmed and upper-cased invariantly, which is the equality the legacy controllers use
    /// (OrdinalIgnoreCase against the trimmed request name), so legacy and catalog agree on which names collide.
    /// </summary>
    internal static string NameKey(string owner, string kind, string name) =>
        "name/" + PublicationIndex.Id(owner, "name:" + kind, NameFold(name));

    internal static string NameFold(string name) => name.Trim().ToUpperInvariant();

    /// <summary>The id holding a name, or null. One point read.</summary>
    internal async Task<string?> NameHolderAsync(string owner, string kind, string name, CancellationToken ct)
    {
        var key = NameKey(owner, kind, name);
        return (await catalog.SnapshotAsync(ct, key)).Get<NameRow>(key)?.Id;
    }

    /// <summary>The registry source row of a bundle kind that has one (stamps, characters), for import verification.</summary>
    internal async Task<SourceRef?> BundleSourceAsync(string owner, string kind, string id, CancellationToken ct)
    {
        if (BundleSource(owner, kind, id) is not { } key) return null;
        return (await catalog.SnapshotAsync(ct, key)).Get<SourceRef>(key);
    }

    /// <summary>The registry's source row for kinds it reads as placement inputs; null for other bundles (particle effects).</summary>
    private static string? BundleSource(string owner, string kind, string id) =>
        kind is "stamp" or "character" ? RevisionSources.Key(owner, kind, id) : null;

    private Task<PublicationIndex> BundleSnapshot(string owner, string kind, string id, CancellationToken ct, bool withReceipt = false)
    {
        var keys = new List<string> { BundleKey(owner, kind, id) };
        if (BundleSource(owner, kind, id) is { } source) keys.Add(source);
        return withReceipt ? Snapshot(owner, ct, keys.ToArray()) : catalog.SnapshotAsync(ct, keys.ToArray());
    }

    /// <summary>The live bundle and its document bytes, from one snapshot of the listing and source rows.</summary>
    internal async Task<(BundleListing Entry, byte[] Document)?> ReadBundleAsync(string owner, string kind, string id, CancellationToken ct)
    {
        var state = await BundleSnapshot(owner, kind, id, ct);
        if (state.Get<BundleListing>(BundleKey(owner, kind, id)) is not { Deleted: false, Document: { } document } entry) return null;
        return (entry, await Body(document, ct));
    }

    /// <summary>
    /// The bundle a previous request with the same Idempotency-Key and fingerprint committed, with its document bytes, so a
    /// retry after a lost response returns the original result instead of failing the If-Match check.
    /// </summary>
    internal async Task<(BundleListing Entry, byte[] Document)?> ReplayBundleAsync(string owner, string fingerprint, CancellationToken ct)
    {
        if (await ReplayAsync(owner, fingerprint, ct) is not { } stored) return null;
        var entry = JsonSerializer.Deserialize<BundleListing>(stored) ?? throw new InvalidDataException("Unreadable receipt.");
        return (entry, entry.Document is { } document ? await Body(document, ct) : []);
    }

    /// <summary>
    /// One live sidecar file of a bundle. When the caller pins a bundle revision (RequestPin) and the bundle has moved on,
    /// the read is refused as stale instead of returning a file of a different revision.
    /// </summary>
    internal async Task<(BundleListing Entry, BundleFile File, byte[] Bytes)?> ReadBundleFileAsync(string owner, string kind, string id, string name, CancellationToken ct)
    {
        var state = await catalog.SnapshotAsync(ct, BundleKey(owner, kind, id));
        if (state.Get<BundleListing>(BundleKey(owner, kind, id)) is not { Deleted: false } entry) return null;
        if (RequestPin?.Invoke() is { Length: > 0 } pin && PinnedRevision(pin) != entry.Revision)
            throw new CatalogRefused(CatalogOutcomes.Stale, "The bundle changed since the pinned revision. Reload it and its files together.");
        if (!entry.Files.TryGetValue(name, out var file)) return null;
        return (entry, file, await Body(file, ct));
    }

    /// <summary>
    /// Live bundles of one kind for an owner, in id order. Rows written with a summary are returned without reading their
    /// documents; only older rows without one fall back to a document read. Bounded by the partition page limit.
    /// </summary>
    /// <summary>Most rows without a summary one list request may read a document for; past it the request fails explicitly.</summary>
    internal const int MaxSummaryFallbacks = 8;

    /// <summary>Most partition pages one list request reads. A filter that matches little returns a short page and a continuation.</summary>
    internal const int MaxListPages = 20;

    /// <summary>
    /// One page of live bundles of a kind, in id order, starting just after <paramref name="after"/> (a seek). Items are
    /// projected from their summaries; a row without one (written before summaries existed and not yet reconciled) costs
    /// a document read, at most <see cref="MaxSummaryFallbacks"/> per request. At most <see cref="MaxListPages"/> pages
    /// are read: when the filter has not filled the page by then, the short page is returned with a continuation at the
    /// last id read. Next is the id to continue after, or null at the end.
    /// </summary>
    internal async Task<(IReadOnlyList<T> Items, string? Next)> ListBundlesPageAsync<T>(
        string owner, string kind, string? after, int pageSize, Func<BundleListing, byte[]?, T> project, Func<T, bool> match, CancellationToken ct)
    {
        var partition = BundlePartition(owner, kind);
        var items = new List<(string Id, T Item)>();
        var fallbacks = 0;
        var cursor = after;
        var pages = 0;
        while (true)
        {
            var wanted = pageSize + 1 - items.Count;
            var (rows, more, read) = await catalog.PagePartitionAsync(partition, cursor, MaxListPages - pages, sofar => sofar.Count >= wanted, ct);
            pages += read;
            if (rows.Count == 0 && more) throw new InvalidDataException("The catalog returned empty pages with a continuation.");
            string? last = null;
            foreach (var (sort, body) in rows)
            {
                last = sort;
                var entry = JsonSerializer.Deserialize<BundleListing>(body) ?? throw new InvalidDataException("Unreadable bundle row.");
                if (entry is not { Deleted: false, Document: { } document }) continue;
                byte[]? bytes = null;
                if (entry.Summary == null)
                {
                    if (++fallbacks > MaxSummaryFallbacks)
                        throw new CatalogLimit($"More than {MaxSummaryFallbacks} listed rows have no summary. Reconcile summaries before listing.");
                    bytes = await Body(document, ct);
                }
                var item = project(entry, bytes);
                if (!match(item)) continue;
                items.Add((entry.Id, item));
                if (items.Count > pageSize)
                    return (items.Take(pageSize).Select(i => i.Item).ToList(), items[pageSize - 1].Id);
            }
            if (!more) return (items.Select(i => i.Item).ToList(), null);
            if (pages >= MaxListPages) return (items.Select(i => i.Item).ToList(), last);
            cursor = last;
        }
    }

    /// <summary>Whether another live bundle of this kind already holds the name. One point read; no listing.</summary>
    internal async Task<bool> NameTakenAsync(string owner, string kind, string name, string? excludeId, CancellationToken ct)
    {
        var key = NameKey(owner, kind, name);
        var state = await catalog.SnapshotAsync(ct, key);
        return state.Get<NameRow>(key)?.Id is { } holder && !string.Equals(holder, excludeId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Commits a bundle change as one transaction over the listing row, the registry's source row (when the placement input
    /// changes) and the name rows (when the name changes). <paramref name="expectedRevision"/> is the revision the caller
    /// built the change from, or null when the bundle must not exist. Every new file is staged before the transaction, so
    /// the document and its sidecars always change together or not at all. <paramref name="fingerprint"/> identifies the
    /// request for an Idempotency-Key receipt committed in the same transaction.
    /// </summary>
    internal async Task<BundleListing> CommitBundleAsync(string owner, string kind, string id, string? expectedRevision, BundleWrite write, string fingerprint, CancellationToken ct, ImportTimes? import = null)
    {
        if (import != null && expectedRevision != null) throw new InvalidOperationException("An import only creates.");
        var listingKey = BundleKey(owner, kind, id);
        var sourceKey = BundleSource(owner, kind, id);
        var state = await BundleSnapshot(owner, kind, id, ct, withReceipt: true);
        if (StoredReplay(state, owner, fingerprint) is { } replayed)
            return JsonSerializer.Deserialize<BundleListing>(replayed) ?? throw new InvalidDataException("Unreadable receipt.");
        var prior = state.Get<BundleListing>(listingKey);
        var live = prior is { Deleted: false } ? prior : null;
        if (live?.Revision != expectedRevision) throw new CatalogRefused(CatalogOutcomes.Stale, "The bundle changed since it was read.");
        if (live == null && write.Document == null) throw new KeyNotFoundException("The bundle does not exist.");

        var staged = new List<(string Digest, byte[] Bytes)>();
        BundleFile Stage(byte[] bytes, string type)
        {
            if (bytes.Length > MaxBody) throw new CatalogLimit($"A bundle file is {bytes.Length} bytes. The limit is {MaxBody}.");
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            staged.Add((digest, bytes));
            return new BundleFile(digest, bytes.Length, type);
        }

        var files = new Dictionary<string, BundleFile>(live?.Files ?? new Dictionary<string, BundleFile>(), StringComparer.Ordinal);
        foreach (var name in write.Remove) files.Remove(name);
        foreach (var (name, (bytes, type)) in write.Put) files[name] = Stage(bytes, type);
        var document = write.Document is { } doc ? Stage(doc, "application/json") : live!.Document;
        var now = time.GetUtcNow();
        var revision = NewRevision();
        var newName = write.Name ?? live?.Name;
        var entry = new BundleListing(kind, id, revision, document, files, import?.Created ?? live?.Created ?? now, import?.Modified ?? now,
            DocumentRevision: write.Document != null ? revision : live!.ClientRevision, Name: newName, Summary: write.Summary ?? live?.Summary);

        var plan = Plan(state);
        state.Put(plan, listingKey, entry);
        await ClaimName(state, plan, owner, kind, id, live?.Name, newName, ct);
        if (write.PlacementInput is { } placement)
        {
            if (sourceKey == null) throw new InvalidOperationException($"Bundles of kind '{kind}' have no placement input.");
            var file = Stage(placement, "application/json");
            state.Put(plan, sourceKey, new SourceRef(revision, new BlobRef(file.Digest, placement.Length)));
        }
        AddReceipt(state, plan, owner, fingerprint, JsonSerializer.Serialize(entry));
        catalog.Admit(state, plan);
        foreach (var (digest, bytes) in staged.DistinctBy(s => s.Digest)) await PutBody(digest, bytes, ct);
        await Commit(state, plan, $"bundle/{owner}/{kind}/{id}/{revision}", ct);
        return entry;
    }

    /// <summary>
    /// Moves a unique name from <paramref name="oldName"/> to <paramref name="newName"/> inside the same transaction. The
    /// new name row must be free (or already this bundle's); otherwise the write is refused, so two concurrent requests can
    /// never both take one name.
    /// </summary>
    private async Task ClaimName(PublicationIndex state, CatalogWrite plan, string owner, string kind, string id, string? oldName, string? newName, CancellationToken ct)
    {
        if (!HasUniqueNames(kind)) return;
        var oldKey = oldName is { } o ? NameKey(owner, kind, o) : null;
        var newKey = newName is { } n ? NameKey(owner, kind, n) : null;
        if (oldKey == newKey) return;
        await state.PreloadAsync(new[] { oldKey, newKey }.OfType<string>(), ct);
        if (newKey != null)
        {
            if (state.Get<NameRow>(newKey)?.Id is { } holder && holder != id)
                throw new CatalogRefused(CatalogOutcomes.Stale, "Another item already has this name.");
            state.Put(plan, newKey, new NameRow(id));
        }
        if (oldKey != null) state.Put(plan, oldKey, new NameRow(null));
    }

    /// <summary>Tombstones a bundle, its registry source and its name in one transaction. False when nothing live exists.</summary>
    internal async Task<bool> DeleteBundleAsync(string owner, string kind, string id, CancellationToken ct)
    {
        var fingerprint = Fingerprint("delete-bundle", kind, id);
        var listingKey = BundleKey(owner, kind, id);
        var sourceKey = BundleSource(owner, kind, id);
        var state = await BundleSnapshot(owner, kind, id, ct, withReceipt: true);
        if (StoredReplay(state, owner, fingerprint) is { } replayed) return replayed == "true";
        if (state.Get<BundleListing>(listingKey) is not { Deleted: false } prior)
        {
            await RecordNoOp(state, owner, fingerprint, ct);
            return false;
        }
        var revision = NewRevision();
        var plan = Plan(state);
        state.Put(plan, listingKey, prior with { Revision = revision, Document = null, Files = new Dictionary<string, BundleFile>(), Modified = time.GetUtcNow(), Deleted = true, Name = null, Summary = null });
        if (sourceKey != null) state.Put(plan, sourceKey, new SourceRef(revision, null));
        await ClaimName(state, plan, owner, kind, id, prior.Name, null, ct);
        AddReceipt(state, plan, owner, fingerprint, "true");
        catalog.Admit(state, plan);
        await Commit(state, plan, $"bundle-delete/{owner}/{kind}/{id}/{revision}", ct);
        return true;
    }

    /// <summary>
    /// The bundle revision named by a pin. Accepts the ETag exactly as asset responses publish it (optionally weak,
    /// quoted, with the "v2-" prefix from AssetResponseHeaders) or the bare revision.
    /// </summary>
    private static string PinnedRevision(string pin)
    {
        var value = pin.Trim();
        if (value.StartsWith("W/", StringComparison.Ordinal)) value = value[2..];
        value = value.Trim('"');
        return value.StartsWith("v2-", StringComparison.Ordinal) ? value[3..] : value;
    }

    /// <summary>A committed private body by digest and length, for import verification.</summary>
    internal Task<byte[]> ReadBodyAsync(string digest, long length, string contentType, CancellationToken ct) =>
        Body(new BundleFile(digest, length, contentType), ct);

    private async Task<byte[]> Body(BundleFile file, CancellationToken ct)
    {
        var bytes = await GetBody(file.Digest, ct) ?? throw new InvalidDataException("A committed bundle file is missing.");
        if (bytes.Length != file.Length) throw new InvalidDataException("A committed bundle file has the wrong length.");
        return bytes;
    }
}
