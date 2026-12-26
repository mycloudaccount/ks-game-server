using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

/// <summary>One file of a bundle, staged privately by digest.</summary>
internal sealed record BundleFile(string Digest, long Length, string ContentType);

/// <summary>
/// A stack stamp or saved character as the catalog lists it: the stored document plus its named sidecar files
/// (preview.png, thumbnail.png, sprites.png, sprites.json). Deleted rows are tombstones with no files.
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
    string? DocumentRevision = null)
{
    /// <summary>
    /// The revision clients see as the document's ETag. Sidecar-only changes (sprites) keep it, as the legacy store keeps
    /// definition.json's ETag when only sprites.png or sprites.json change. The bundle Revision still changes on every write.
    /// </summary>
    internal string ClientRevision => DocumentRevision ?? Revision;
}

/// <summary>
/// One bundle change. A null Document keeps the stored document. A null PlacementInput leaves the registry's source row
/// untouched (so publication tickets stay valid); otherwise it becomes the new source body the registry reads.
/// </summary>
internal sealed record BundleWrite(
    byte[]? Document,
    IReadOnlyDictionary<string, (byte[] Bytes, string ContentType)> Put,
    IReadOnlyCollection<string> Remove,
    byte[]? PlacementInput);

public sealed partial class CatalogSources
{
    internal static string BundlePartition(string owner, string kind) => "listing/" + PublicationIndex.Id(owner, "listing", kind);

    internal static string BundleKey(string owner, string kind, string id) => BundlePartition(owner, kind) + "/" + id;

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

    /// <summary>One live sidecar file of a bundle.</summary>
    internal async Task<(BundleListing Entry, BundleFile File, byte[] Bytes)?> ReadBundleFileAsync(string owner, string kind, string id, string name, CancellationToken ct)
    {
        var state = await catalog.SnapshotAsync(ct, BundleKey(owner, kind, id));
        if (state.Get<BundleListing>(BundleKey(owner, kind, id)) is not { Deleted: false } entry
            || !entry.Files.TryGetValue(name, out var file)) return null;
        return (entry, file, await Body(file, ct));
    }

    /// <summary>Live bundles of one kind for an owner, in id order, each with its document bytes.</summary>
    internal async Task<IReadOnlyList<(BundleListing Entry, byte[] Document)>> ListBundlesAsync(string owner, string kind, CancellationToken ct)
    {
        var rows = await catalog.ListPartitionAsync(BundlePartition(owner, kind), ct);
        var result = new List<(BundleListing, byte[])>();
        foreach (var (_, body) in rows)
        {
            var entry = JsonSerializer.Deserialize<BundleListing>(body) ?? throw new InvalidDataException("Unreadable bundle row.");
            if (entry is { Deleted: false, Document: { } document }) result.Add((entry, await Body(document, ct)));
        }
        return result;
    }

    /// <summary>
    /// Commits a bundle change as one transaction over the listing row and (when the placement input changes) the
    /// registry's source row. <paramref name="expectedRevision"/> is the revision the caller built the change from, or
    /// null when the bundle must not exist. Every new file is staged before the transaction, so the document and its
    /// sidecars always change together or not at all. <paramref name="fingerprint"/> identifies the request for an
    /// Idempotency-Key receipt committed in the same transaction.
    /// </summary>
    internal async Task<BundleListing> CommitBundleAsync(string owner, string kind, string id, string? expectedRevision, BundleWrite write, string fingerprint, CancellationToken ct)
    {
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
        var entry = new BundleListing(kind, id, revision, document, files, live?.Created ?? now, now,
            DocumentRevision: write.Document != null ? revision : live!.ClientRevision);

        var plan = Plan(state);
        state.Put(plan, listingKey, entry);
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

    /// <summary>Tombstones a bundle and its registry source in one transaction. False when nothing live exists.</summary>
    internal async Task<bool> DeleteBundleAsync(string owner, string kind, string id, CancellationToken ct)
    {
        var fingerprint = Fingerprint("delete-bundle", kind, id);
        var listingKey = BundleKey(owner, kind, id);
        var sourceKey = BundleSource(owner, kind, id);
        var state = await BundleSnapshot(owner, kind, id, ct, withReceipt: true);
        if (StoredReplay(state, owner, fingerprint) is { } replayed) return replayed == "true";
        if (state.Get<BundleListing>(listingKey) is not { Deleted: false } prior) return false;
        var revision = NewRevision();
        var plan = Plan(state);
        state.Put(plan, listingKey, prior with { Revision = revision, Document = null, Files = new Dictionary<string, BundleFile>(), Modified = time.GetUtcNow(), Deleted = true });
        if (sourceKey != null) state.Put(plan, sourceKey, new SourceRef(revision, null));
        AddReceipt(state, plan, owner, fingerprint, "true");
        catalog.Admit(state, plan);
        await Commit(state, plan, $"bundle-delete/{owner}/{kind}/{id}/{revision}", ct);
        return true;
    }

    private async Task<byte[]> Body(BundleFile file, CancellationToken ct)
    {
        var bytes = await GetBody(file.Digest, ct) ?? throw new InvalidDataException("A committed bundle file is missing.");
        if (bytes.Length != file.Length) throw new InvalidDataException("A committed bundle file has the wrong length.");
        return bytes;
    }
}
