using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 12: each account's private creator image library, behind IBlobStore. One index per owner holds every
// record, the owner's replayable upload requests and the save reservations; it changes only by a conditional write
// (ETag compare-and-swap), so quota, idempotency, the variant limit and the delete/save fence can't race. Bytes are
// written before the record that names them, so a failure never leaves a record without its bytes; an unreferenced
// blob left by a crash is invisible (a sweep is future work). Contract: Hazel's binding decision on #153
// (8110160367) with Patches' CreatorImageDto.

internal sealed record RenditionDto(int W, int H, long Bytes, string Type);
internal sealed record FocusDto(double X, double Y);
internal sealed record FramingDto(string Fit, FocusDto? Focus);
internal sealed record VariantDto(int W, int H, long Bytes, string Type, FramingDto Framing, string BytesHash);
internal sealed record CreatorImageDto(string Id, string Name, string Status, IReadOnlyList<string>? Problems, string ContentHash,
    RenditionDto Master, RenditionDto? Thumbnail, IReadOnlyDictionary<string, VariantDto> Variants, DateTimeOffset CreatedAt, string Revision);
internal sealed record QuotaDto(int Count, int MaxCount, long Bytes, long MaxBytes);
internal sealed record LibraryListDto(IReadOnlyList<CreatorImageDto> Images, QuotaDto Quota);
/// <summary>A prepared framing, with the picture's revision after it (preparing one changes the revision).</summary>
internal sealed record PreparedVariantDto(string Key, string Status, VariantDto? Variant, string Revision);
internal sealed record DeletedDto(IReadOnlyList<string> KeptSnapshots);

/// <summary>A refusal: the contract's code, the HTTP status and a message a creator can read.</summary>
internal sealed record LibraryError(string Code, int Status, string Message, IReadOnlyList<string>? Problems = null, IReadOnlyList<string>? Uses = null);

internal sealed class LibraryIndex
{
    public List<ImageRecord> Images { get; set; } = [];
    public List<RequestRecord> Requests { get; set; } = [];
    public List<Reservation> Reservations { get; set; } = [];
    /// <summary>Production-shaped uploads (batch 13): asked for, waiting for their bytes, being processed, or finished.</summary>
    public List<PendingUpload> Uploads { get; set; } = [];
}

/// <summary>An upload the server agreed to take: its declared name, type, length and SHA-256, and what became of it.</summary>
internal sealed class PendingUpload
{
    public string UploadId { get; set; } = "";
    public string ImageId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string Key { get; set; } = "";
    public string Digest { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>pending (waiting for its bytes), processing, ready or rejected.</summary>
    public string Status { get; set; } = "pending";
    public DateTimeOffset? ProcessingUntil { get; set; }
    /// <summary>The processing attempt that holds the upload; only it may finish it. Never sent to a client.</summary>
    public string? Attempt { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Active(DateTimeOffset now) => Status is "pending" or "processing";
}

/// <summary>
/// A framing asked for and not rendered yet (batch 13's asynchronous variants). A render attempt takes it under a
/// lease (LeaseUntil, Attempt); a lost job, event or attempt is queued again by the sweep once the lease (or, never
/// taken, the request) is older than the render lease, and after MaxRenderAttempts it fails once with render-failed.
/// </summary>
internal sealed record PendingVariant(string Fit, double? FocusX, double? FocusY, DateTimeOffset RequestedAt,
    DateTimeOffset? LeaseUntil = null, int Attempts = 0, string? Attempt = null);
internal sealed record FailedVariant(string Code, int Status, string Message);

internal sealed class ImageRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public RenditionDto Master { get; set; } = null!;
    public RenditionDto Thumbnail { get; set; } = null!;
    public string ThumbnailHash { get; set; } = "";
    public Dictionary<string, VariantDto> Variants { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset CreatedAt { get; set; }
    public string Revision { get; set; } = "";
    public Dictionary<string, PendingVariant> PendingVariants { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, FailedVariant> FailedVariants { get; set; } = new(StringComparer.Ordinal);
    public string? Deleting { get; set; }
    public DateTimeOffset? DeletingUntil { get; set; }
    public long StoredBytes => Master.Bytes + Thumbnail.Bytes + Variants.Values.Sum(v => v.Bytes);
}

internal sealed record RequestRecord(string Key, string Digest, string ImageId, DateTimeOffset At);
internal sealed record Reservation(string Token, List<string> Ids, DateTimeOffset Until);

internal sealed class CreatorLibraryOptions
{
    public int MaxImages { get; init; } = CreatorLimits.MaxImagesPerOwner;
    public long MaxBytes { get; init; } = CreatorLimits.MaxBytesPerOwner;
    public int MaxVariants { get; init; } = CreatorLimits.MaxVariantsPerImage;
    /// <summary>A save holds its pictures for at most this long; a crashed save's hold expires.</summary>
    public TimeSpan ReservationLease { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A delete that stopped half way (a crash) releases its mark after this long.</summary>
    public TimeSpan DeleteLease { get; init; } = TimeSpan.FromSeconds(60);
    public int MaxRequests { get; init; } = 256;
    public TimeSpan RequestsKept { get; init; } = TimeSpan.FromHours(24);
    /// <summary>Inline: the local synchronous upload (the regression proof). Async: production-shaped (batch 13).</summary>
    public CreatorTransport Transport { get; init; } = CreatorTransport.Inline;
    /// <summary>Refuse publish resolution that wasn't preloaded (never wait on storage inside the registry).</summary>
    public bool RequirePreload { get; init; }
    /// <summary>How long an asked-for upload may take to arrive and be processed.</summary>
    public TimeSpan UploadTtl { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>How long one processing attempt holds an upload before a retried event may take it over.</summary>
    public TimeSpan ProcessingLease { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>How long a signed link to private bytes lives.</summary>
    public TimeSpan LinkTtl { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>How long finished uploads stay readable by their status route.</summary>
    public TimeSpan FinishedKept { get; init; } = TimeSpan.FromHours(24);
    /// <summary>At most this many uploads of one owner may be under way at once (asked for, not finished).</summary>
    public int MaxActiveUploads { get; init; } = 5;
    /// <summary>At most this many declared bytes of one owner may be under way at once.</summary>
    public long MaxPendingBytes { get; init; } = 40L * 1024 * 1024;
    /// <summary>The worker's backlog (queued storage events and render jobs) past which new uploads and framings wait.</summary>
    public int MaxBacklog { get; init; } = 64;
    /// <summary>How often the background worker sweeps every library (expiry, lost events and leases, orphans).</summary>
    public TimeSpan SweepEvery { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long one render attempt holds a pending framing (the worker's timeout); also how long a framing may
    /// wait for its job before the sweep queues it again.</summary>
    public TimeSpan RenderLease { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Render attempts before a framing fails with render-failed (answered once; asking again starts over).</summary>
    public int MaxRenderAttempts { get; init; } = 3;
    /// <summary>At most this many lost framings one sweep of one library queues again (bounds a sweep's work).</summary>
    public int MaxSweepRenders { get; init; } = 8;
    /// <summary>
    /// The only accounts (scope keys) that may use the library's routes; everyone else gets 404, as if it were off.
    /// Null: everyone signed in. The AWS composition requires either this list or an explicit OpenToAll.
    /// </summary>
    public IReadOnlySet<string>? AllowedOwners { get; init; }
}

internal enum CreatorTransport { Inline, Async }

/// <summary>A saved world of the owner: its id, its display name and its stored document.</summary>
internal sealed record SavedWorld(string GameId, string Name, JsonElement Save);

internal sealed partial class CreatorLibrary(
    IBlobStore store,
    Func<string, CancellationToken, Task<IReadOnlyList<SavedWorld>>> savedWorlds,
    Func<string, IEnumerable<string>, string, IReadOnlyList<string>> versionsHolding,
    CreatorLibraryOptions? options = null) : ICreatorPictures, ICreatorReferenceFence
{
    internal const int MaxVariantBytes = 2 * 1024 * 1024;
    /// <summary>The largest stored master a render reads (a lossless WebP at most 4096 on its long side).</summary>
    internal const long MaxMasterBytes = 64L * 1024 * 1024;
    private const int Attempts = 16;
    private readonly CreatorLibraryOptions limits = options ?? new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly System.Text.RegularExpressions.Regex IdPattern = new("^img-[a-z0-9]{8,32}\\z");
    private static readonly System.Text.RegularExpressions.Regex KeyPattern = new("^[\\x21-\\x7e]{1,200}\\z");
    private static readonly System.Text.RegularExpressions.Regex Control = new("[\\u0000-\\u001f\\u007f]");
    internal static readonly string[] AcceptedTypes = ["image/png", "image/jpeg", "image/webp"];

    internal CreatorLibraryOptions Limits => limits;

    // Every path is under the owner's folder, named by a hash of the owner (never the owner itself). The asynchronous
    // worker only knows the folder (from the object key), so everything below also works from the folder alone.
    internal static string OwnerHash(string owner) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(owner)))[..32];
    private static string Folder(string owner) => FolderOf(OwnerHash(owner));
    private static string FolderOf(string ownerHash) => "image-library/" + ownerHash;
    private static string MasterPath(string owner, string id) => $"{Folder(owner)}/{id}/master.webp";
    private static string ThumbnailPath(string owner, string id) => $"{Folder(owner)}/{id}/thumbnail.webp";
    private static string VariantPath(string owner, string id, string bytesHash) => $"{Folder(owner)}/{id}/variants/{bytesHash}.webp";

    private static LibraryError NotFound => new("not-found", 404, "This picture isn't in your image library.");
    private static LibraryError Stale => new("stale", 412, "This picture changed since you opened it. Reload and try again.");
    private static LibraryError PreconditionRequired => new("precondition-required", 428, "Send the picture's revision in If-Match.");
    private static LibraryError Busy => new("busy", 503, "Your image library is busy. Try again in a moment.");

    internal static string NewId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        Span<byte> random = stackalloc byte[20];
        RandomNumberGenerator.Fill(random);
        var chars = new char[20];
        for (var i = 0; i < 20; i++) chars[i] = alphabet[random[i] & 31];
        return "img-" + new string(chars);
    }

    private static string NewRevision() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private Task<(LibraryIndex Index, string? ETag)> LoadAsync(string owner, CancellationToken ct) => LoadFolderAsync(Folder(owner), ct);

    private async Task<(LibraryIndex Index, string? ETag)> LoadFolderAsync(string folder, CancellationToken ct)
    {
        var blob = await store.DownloadAsync(folder + "/index.json", ct);
        if (blob is null) return (new LibraryIndex(), null);
        return (JsonSerializer.Deserialize<LibraryIndex>(blob.Content.ToArray(), Json) ?? throw new InvalidDataException("unreadable image library index"), blob.Properties.ETag);
    }

    /// <summary>
    /// Applies a change to a freshly read index and commits it only if nobody else committed in between; otherwise it
    /// reads again and re-applies. `change` returns whether to write and the result.
    /// </summary>
    private Task<(T Result, bool Committed)> MutateAsync<T>(string owner, Func<LibraryIndex, DateTimeOffset, (bool Write, T Result)> change, CancellationToken ct) =>
        MutateFolderAsync(Folder(owner), change, ct);

    private async Task<(T Result, bool Committed)> MutateFolderAsync<T>(string folder, Func<LibraryIndex, DateTimeOffset, (bool Write, T Result)> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var (index, etag) = await LoadFolderAsync(folder, ct);
            var now = DateTimeOffset.UtcNow;
            index.Reservations.RemoveAll(r => r.Until <= now);
            // A delete that stopped half way (a crash, a restart) releases its mark once its lease has run out.
            foreach (var stale in index.Images.Where(i => i.Deleting is not null && i.DeletingUntil <= now)) (stale.Deleting, stale.DeletingUntil) = (null, null);
            var (write, result) = change(index, now);
            if (!write) return (result, false);
            var options = etag is null
                ? new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists)
                : new BlobWriteOptions("application/json", null, BlobWriteCondition.IfMatch, etag);
            try
            {
                await store.UploadAsync(folder + "/index.json", new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(index, Json)), options, ct);
                return (result, true);
            }
            catch (BlobConditionFailedException) { await Task.Delay(Random.Shared.Next(1, 4 + attempt * 2), ct); }
        }
        throw new LibraryBusy();
    }

    internal sealed class LibraryBusy : Exception;

    private static bool Deleting(ImageRecord r, DateTimeOffset now) => r.Deleting is not null && r.DeletingUntil > now;

    internal static CreatorImageDto Dto(ImageRecord r) => new(r.Id, r.Name, "ready", null, r.ContentHash, r.Master, r.Thumbnail,
        new SortedDictionary<string, VariantDto>(r.Variants, StringComparer.Ordinal), r.CreatedAt, r.Revision);

        private QuotaDto Quota(LibraryIndex index) => new(index.Images.Count, limits.MaxImages, index.Images.Sum(i => i.StoredBytes), limits.MaxBytes);

    /// <summary>Pictures stored plus uploads still under way: an asked-for upload holds its place in the quota.</summary>
    private static int Held(LibraryIndex index, DateTimeOffset now) => index.Images.Count + index.Uploads.Count(u => u.Active(now));

    private static string Mb(long bytes) => $"{Math.Round(bytes / (1024.0 * 1024) * 10, MidpointRounding.AwayFromZero) / 10} MB";

    /// <summary>A display name: 1 to 60 characters on one line.</summary>
    internal static string? NameProblem(string? name) =>
        name is null || name.Trim().Length < 1 || name.Length > CreatorLimits.MaxNameLength || Control.IsMatch(name)
            ? $"An image name must be 1 to {CreatorLimits.MaxNameLength} characters on one line." : null;

    // The restricted API can GetObject but cannot ListBucket. S3 reports AccessDenied for a
    // missing index as well as a forbidden one. Only the two list routes may initialize it.
    // A conditional create cannot replace an existing index. Always read back the winner:
    // a persistent denial must fail, never masquerade as an empty library.
    private async Task<LibraryIndex> ReadListIndexAsync(string owner, CancellationToken ct)
    {
        try { return (await LoadAsync(owner, ct)).Index; }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.Forbidden &&
            e.ErrorCode == "AccessDenied" && store is S3BlobStore && limits.AllowedOwners?.Contains(owner) == true)
        {
            using var empty = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new LibraryIndex(), Json));
            try
            {
                await store.UploadAsync(Folder(owner) + "/index.json", empty,
                    new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), ct);
            }
            catch (BlobConditionFailedException) { /* Another request may have initialized it. */ }
            return (await LoadAsync(owner, ct)).Index;
        }
    }

    internal async Task<LibraryListDto> ListAsync(string owner, CancellationToken ct)
    {
        var index = await ReadListIndexAsync(owner, ct);
        return new LibraryListDto([.. index.Images.OrderBy(i => i.CreatedAt).ThenBy(i => i.Id, StringComparer.Ordinal).Select(Dto)], Quota(index));
    }

    internal async Task<(CreatorImageDto? Image, LibraryError? Error)> GetAsync(string owner, string id, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        var (index, _) = await LoadAsync(owner, ct);
        return index.Images.FirstOrDefault(i => i.Id == id) is { } r ? (Dto(r), null) : (null, NotFound);
    }

    /// <summary>
    /// Stores an upload: checked, normalized and hashed on the server; replayed for the same owner, key and request;
    /// refused for the same key with a different request; committed together with the quota check.
    /// </summary>
    internal async Task<(CreatorImageDto? Image, bool Replayed, LibraryError? Error)> UploadAsync(string owner, byte[] body, string? contentType, string? name, string? key, CancellationToken ct)
    {
        if (Pipeline is null) return (null, false, new("unavailable", 503, "Uploads go through the production transport here."));
        if (string.IsNullOrEmpty(key)) return (null, false, new("precondition-required", 428, "Send an Idempotency-Key with each upload."));
        if (!KeyPattern.IsMatch(key)) return (null, false, new("invalid", 422, "The Idempotency-Key isn't valid."));
        var type = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null || !AcceptedTypes.Contains(type)) return (null, false, new("unsupported", 415, "Send the picture as PNG, JPEG or WebP (image/png, image/jpeg or image/webp)."));
        if (NameProblem(name) is { } bad) return (null, false, new("invalid", 422, bad));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{type}\n{name}\n{PublishedAssets.Sha256Hex(body)}")));
        var (current, _) = await LoadAsync(owner, ct);
        if (Replay(current, key, digest) is { } early) return early;
        if (Held(current, DateTimeOffset.UtcNow) >= limits.MaxImages)
            return (null, false, new("quota", 409, $"You already have {current.Images.Count} images, the most allowed. Delete one first."));
        var (normalized, problem) = await Task.Run(() => Pipeline!.Normalize(body), ct);
        if (normalized is null) return (null, false, Map(problem!));
        var (kind, _) = CreatorChecks.Sniff(body);
        if ("image/" + kind != type) return (null, false, new("unsupported", 415, $"The file is a {kind.ToUpperInvariant()} picture, but it was sent as {type}."));
        ct.ThrowIfCancellationRequested();
        var id = NewId();
        var record = new ImageRecord
        {
            Id = id, Name = name!, ContentHash = normalized.ContentHash, CreatedAt = DateTimeOffset.UtcNow, Revision = NewRevision(),
            Master = new RenditionDto(normalized.Width, normalized.Height, normalized.Master.Length, "image/webp"),
            Thumbnail = new RenditionDto(CreatorLimits.ThumbW, CreatorLimits.ThumbH, normalized.Thumbnail.Length, "image/webp"),
            ThumbnailHash = PublishedAssets.Sha256Hex(normalized.Thumbnail),
        };
        if (record.StoredBytes + current.Images.Sum(i => i.StoredBytes) > limits.MaxBytes)
            return (null, false, QuotaBytes(current, record.StoredBytes));
        // Bytes first, then the record: a record never names bytes that aren't there.
        await store.UploadAsync(MasterPath(owner, id), new MemoryStream(normalized.Master), new BlobWriteOptions("image/webp", null, BlobWriteCondition.IfNotExists), ct);
        await store.UploadAsync(ThumbnailPath(owner, id), new MemoryStream(normalized.Thumbnail), new BlobWriteOptions("image/webp", null, BlobWriteCondition.IfNotExists), ct);
        (CreatorImageDto? Image, bool Replayed, LibraryError? Error) outcome;
        try
        {
            (outcome, _) = await MutateAsync<(CreatorImageDto?, bool, LibraryError?)>(owner, (index, now) =>
            {
                if (Replay(index, key, digest) is { } replay) return (false, replay);
                if (Held(index, now) + 1 > limits.MaxImages)
                    return (false, (null, false, new LibraryError("quota", 409, $"You already have {index.Images.Count} images, the most allowed. Delete one first.")));
                if (index.Images.Sum(i => i.StoredBytes) + record.StoredBytes > limits.MaxBytes) return (false, (null, false, QuotaBytes(index, record.StoredBytes)));
                index.Images.Add(record);
                index.Requests.RemoveAll(r => r.At < now - limits.RequestsKept);
                index.Requests.Add(new RequestRecord(key, digest, id, now));
                if (index.Requests.Count > limits.MaxRequests) index.Requests.RemoveRange(0, index.Requests.Count - limits.MaxRequests);
                return (true, (Dto(record), false, null));
            }, ct);
        }
        catch (LibraryBusy) { outcome = (null, false, Busy); }
        if (outcome.Image?.Id != id) await DeleteBlobsAsync(owner, id, [], CancellationToken.None);
        return outcome;
    }

    private LibraryError QuotaBytes(LibraryIndex index, long incoming) =>
        new("quota", 409, $"This would take you past {Mb(limits.MaxBytes)} (you use {Mb(index.Images.Sum(i => i.StoredBytes))}). Delete an image first.");

    private static (CreatorImageDto?, bool, LibraryError?)? Replay(LibraryIndex index, string key, string digest)
    {
        if (index.Requests.FirstOrDefault(r => r.Key == key) is not { } earlier) return null;
        if (earlier.Digest != digest) return (null, false, new LibraryError("idempotency-conflict", 409, "This Idempotency-Key was already used for a different upload."));
        return index.Images.FirstOrDefault(i => i.Id == earlier.ImageId) is { } r ? (Dto(r), true, null) : (null, false, new LibraryError("not-found", 404, "The picture this upload made has since been deleted."));
    }

    private static LibraryError Map(UploadProblem p) => new(p.Code, p.Status, p.Message, [p.Message]);

    internal async Task<(CreatorImageDto? Image, LibraryError? Error)> RenameAsync(string owner, string id, string? name, string? ifMatch, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        if (string.IsNullOrEmpty(ifMatch)) return (null, PreconditionRequired);
        if (NameProblem(name) is { } bad) return (null, new("invalid", 422, bad));
        try
        {
            var (result, _) = await MutateAsync<(CreatorImageDto?, LibraryError?)>(owner, (index, _) =>
            {
                if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (false, (null, NotFound));
                if (Unquote(ifMatch) != r.Revision) return (false, (null, Stale));
                r.Name = name!;
                r.Revision = NewRevision();
                return (true, (Dto(r), null));
            }, ct);
            return result;
        }
        catch (LibraryBusy) { return (null, Busy); }
    }

    private static string Unquote(string value) => value.Trim().Trim('"');

    /// <summary>The private bytes of one picture: its master, thumbnail or a prepared variant, verified against the record.</summary>
    internal async Task<(byte[]? Bytes, LibraryError? Error)> ReadAsync(string owner, string id, string kind, string? key, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        var (index, _) = await LoadAsync(owner, ct);
        if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (null, NotFound);
        var (path, hash) = kind switch
        {
            "master" => (MasterPath(owner, id), r.ContentHash),
            "thumbnail" => (ThumbnailPath(owner, id), r.ThumbnailHash),
            _ => key is not null && r.Variants.TryGetValue(key, out var v) ? (VariantPath(owner, id, v.BytesHash), v.BytesHash) : ("", ""),
        };
        if (path.Length == 0) return (null, NotFound);
        var blob = await store.DownloadAsync(path, ct);
        var bytes = blob?.Content.ToArray();
        if (bytes is null || PublishedAssets.Sha256Hex(bytes) != hash) return (null, new("integrity", 503, "This picture's stored copy is damaged."));
        return (bytes, null);
    }

    /// <summary>
    /// The 1600x900 variant for one framing: rendered from the verified master, at most 2 MiB, within the variant limit
    /// and the quota, recorded once per key. A second request for the same framing returns the first.
    /// </summary>
    internal async Task<(PreparedVariantDto? Variant, LibraryError? Error)> PrepareVariantAsync(string owner, string id, string? fit, double? focusX, double? focusY, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        if (PublishedAssetsSources.Framing(fit, focusX, focusY, out _, out _) is not { } framing)
            return (null, new("bad-framing", 422, "The framing isn't valid: cover with a focus between 0 and 1, or contain."));
        var (index, _) = await LoadAsync(owner, ct);
        if (index.Images.FirstOrDefault(i => i.Id == id) is not { } record) return (null, NotFound);
        var key = $"v1:{record.ContentHash}{framing}";
        if (record.Variants.TryGetValue(key, out var existing)) return (new PreparedVariantDto(key, "ready", existing, record.Revision), null);
        if (record.Variants.Count >= limits.MaxVariants)
            return (null, new("variant-limit", 409, $"This picture already has {record.Variants.Count} framings, the most allowed. Reuse one of them."));
        if (Pipeline is null) return (null, new("unavailable", 503, "Framings are prepared by the worker here."));
        var (master, readError) = await ReadAsync(owner, id, "master", null, ct);
        if (master is null) return (null, readError);
        var (rendered, problem) = await Task.Run(() => Pipeline!.Variant(master, record.ContentHash, fit, focusX, focusY), ct);
        if (rendered is null) return (null, Map(problem!));
        if (rendered.Bytes.Length > MaxVariantBytes)
            return (null, new("variant-too-large", 422, $"This framing makes a {Mb(rendered.Bytes.Length)} picture; the most a story screen can use is {Mb(MaxVariantBytes)}."));
        var variant = new VariantDto(PublishedAssetsSources.OutW, PublishedAssetsSources.OutH, rendered.Bytes.Length, "image/webp",
            new FramingDto(rendered.Fit, rendered.FocusX is { } x ? new FocusDto(x, rendered.FocusY!.Value) : null), rendered.BytesHash);
        try
        {
            await store.UploadAsync(VariantPath(owner, id, rendered.BytesHash), new MemoryStream(rendered.Bytes), new BlobWriteOptions("image/webp", null, BlobWriteCondition.IfNotExists), ct);
        }
        catch (BlobConditionFailedException) { /* the same bytes are already there (a concurrent request for this framing) */ }
        try
        {
            var (result, _) = await MutateAsync<(PreparedVariantDto?, LibraryError?)>(owner, (fresh, now) =>
            {
                if (fresh.Images.FirstOrDefault(i => i.Id == id) is not { } r || r.ContentHash != record.ContentHash) return (false, (null, NotFound));
                if (r.Variants.TryGetValue(key, out var raced)) return (false, (new PreparedVariantDto(key, "ready", raced, r.Revision), null));
                if (r.Variants.Count + r.PendingVariants.Count >= limits.MaxVariants)
                    return (false, (null, new LibraryError("variant-limit", 409, $"This picture already has {r.Variants.Count} framings, the most allowed. Reuse one of them.")));
                if (fresh.Images.Sum(i => i.StoredBytes) + variant.Bytes > limits.MaxBytes) return (false, (null, QuotaBytes(fresh, variant.Bytes)));
                r.Variants[key] = variant;
                r.Revision = NewRevision();
                return (true, (new PreparedVariantDto(key, "ready", variant, r.Revision), null));
            }, ct);
            return result;
        }
        catch (LibraryBusy) { return (null, Busy); }
    }

    /// <summary>
    /// Deletes a picture no saved world of the owner names. The picture is first marked (so no save can start naming
    /// it), then the owner's saved worlds are read; if one names it the mark is lifted and the delete refused. Published
    /// revisions keep their own copies: they are listed, not touched.
    /// </summary>
    internal async Task<(DeletedDto? Deleted, LibraryError? Error)> DeleteAsync(string owner, string id, string? ifMatch, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        if (string.IsNullOrEmpty(ifMatch)) return (null, PreconditionRequired);
        var token = NewRevision();
        try
        {
            var (marked, _) = await MutateAsync<LibraryError?>(owner, (index, now) =>
            {
                if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (false, NotFound);
                if (Unquote(ifMatch) != r.Revision) return (false, Stale);
                if (Deleting(r, now)) return (false, new LibraryError("in-use", 409, "This picture is already being deleted.", Uses: []));
                if (index.Reservations.Any(v => v.Ids.Contains(id)))
                    return (false, new LibraryError("in-use", 409, "A world that uses this picture is being saved right now. Try again in a moment.", Uses: []));
                (r.Deleting, r.DeletingUntil) = (token, now + limits.DeleteLease);
                return (true, null);
            }, ct);
            if (marked is not null) return (null, marked);
            var worlds = await savedWorlds(owner, ct);
            var uses = worlds.Where(w => PublishedAssetsSources.CreatorImageIds(w.Save).Contains(id)).Select(w => w.Name).Order(StringComparer.Ordinal).ToList();
            if (uses.Count > 0)
            {
                await MutateAsync<bool>(owner, (index, _) =>
                {
                    if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r || r.Deleting != token) return (false, false);
                    (r.Deleting, r.DeletingUntil) = (null, null);
                    return (true, true);
                }, CancellationToken.None);
                return (null, new("in-use", 409, $"This picture is still used by {string.Join(", ", uses)}. Remove it from there first.", Uses: uses));
            }
            var kept = versionsHolding(owner, worlds.Select(w => w.GameId), id);
            var (removed, _) = await MutateAsync<ImageRecord?>(owner, (index, _) =>
            {
                if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r || r.Deleting != token || !Deleting(r, DateTimeOffset.UtcNow)) return (false, null);
                index.Images.Remove(r);
                index.Requests.RemoveAll(q => q.ImageId == id);
                return (true, r);
            }, CancellationToken.None);
            if (removed is null) return (null, Stale);
            await DeleteBlobsAsync(owner, id, removed.Variants.Values.Select(v => v.BytesHash), CancellationToken.None);
            return (new DeletedDto(kept), null);
        }
        catch (LibraryBusy) { return (null, Busy); }
    }


    private async Task DeleteBlobsAsync(string owner, string id, IEnumerable<string> variantHashes, CancellationToken ct)
    {
        foreach (var path in new[] { MasterPath(owner, id), ThumbnailPath(owner, id) }.Concat(variantHashes.Select(h => VariantPath(owner, id, h))))
            await store.DeleteIfExistsAsync(path, ct);
    }

    // ICreatorReferenceFence: a save or move holds the pictures it names for the length of its write.
    public async Task<(string? Token, string? Problem)> ReserveAsync(string owner, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var token = NewRevision();
        try
        {
            var (problem, _) = await MutateAsync<string?>(owner, (index, now) =>
            {
                foreach (var id in ids)
                {
                    if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (false, $"The picture {id} isn't in your image library.");
                    if (Deleting(r, now)) return (false, $"The picture {id} is being deleted.");
                }
                index.Reservations.Add(new Reservation(token, [.. ids], now + limits.ReservationLease));
                return (true, null);
            }, ct);
            return problem is null ? (token, null) : (null, problem);
        }
        catch (LibraryBusy) { return (null, "Your image library is busy. Try again in a moment."); }
    }

    public async Task ReleaseAsync(string owner, string token, CancellationToken ct)
    {
        try
        {
            await MutateAsync<bool>(owner, (index, _) => index.Reservations.RemoveAll(r => r.Token == token) > 0 ? (true, true) : (false, false), ct);
        }
        catch (LibraryBusy) { /* the lease expires on its own */ }
    }

    // ICreatorPictures: the publishing owner's prepared variant, verified, or why not.
    public (CreatorVariant? Variant, string? Problem) Resolve(string owner, string id, string? fit, double? focusX, double? focusY)
    {
        if (!IdPattern.IsMatch(id)) return (null, null);
        if (CreatorPreloadScope.Current.Value is CreatorPreload preload) return preload.Resolve(owner, id, fit, focusX, focusY);
        // Production-shaped: never wait on storage inside the synchronous publish.
        if (limits.RequirePreload) return (null, $"the picture {id} wasn't read before publishing; save the world first, then try again.");
        // The local inline host: the in-memory store completes synchronously.
        var (index, _) = LoadAsync(owner, CancellationToken.None).GetAwaiter().GetResult();
        if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (null, $"the picture {id} is not in your image library.");
        if (PublishedAssetsSources.Framing(fit, focusX, focusY, out _, out _) is not { } framing) return (null, null);
        var key = $"v1:{r.ContentHash}{framing}";
        if (!r.Variants.TryGetValue(key, out var v)) return (null, $"the picture {id} hasn't been prepared with this framing yet.");
        var blob = store.DownloadAsync(VariantPath(owner, id, v.BytesHash), CancellationToken.None).GetAwaiter().GetResult();
        var bytes = blob?.Content.ToArray();
        if (bytes is null || PublishedAssets.Sha256Hex(bytes) != v.BytesHash) return (null, $"the picture {id}'s prepared copy is damaged.");
        return (new CreatorVariant(r.ContentHash, key, bytes), null);
    }
}
