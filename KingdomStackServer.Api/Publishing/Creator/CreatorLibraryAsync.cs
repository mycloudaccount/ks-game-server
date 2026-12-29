using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 13: the production-shaped creator upload, run locally (Hazel's #69 review of 39cacbf;
// docs/proposals/creator-media-deployment.md). The API never carries picture bytes: an upload is asked for (its
// declared length and SHA-256 hold a place in the quota), the bytes go to a private quarantine through a short-lived
// signed PUT, a storage event wakes the worker, and the worker verifies, normalizes and commits by the same CAS as
// the inline path. Private bytes are read through short-lived signed GET links. A sweep expires stale uploads and
// deletes unreferenced objects, re-checking the index before every delete. Nothing here is cloud: CreatorStorage
// stands in for the bucket's signed access and its event notification.

internal sealed record UploadTargetDto(string Method, string Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);
/// <summary>
/// An upload as asked for, or as it is now on a replay: a signed target only while it is still waiting for its bytes
/// (and never past its own lifetime), the picture once ready, the code and message once rejected.
/// </summary>
internal sealed record BeginUploadDto(string UploadId, string Status, DateTimeOffset ExpiresAt, UploadTargetDto? Target, CreatorImageDto? Image = null, string? Code = null, string? Message = null);
/// <summary>An upload's state for recovery after a reload: owner-only, no target.</summary>
internal sealed record UploadSummaryDto(string UploadId, string Name, string Status, DateTimeOffset ExpiresAt, string? ImageId, string? Code, string? Message);
internal sealed record UploadStatusDto(string UploadId, string Status, DateTimeOffset ExpiresAt, CreatorImageDto? Image, string? Code, string? Message);
internal sealed record LinkDto(string Url, DateTimeOffset ExpiresAt, long Bytes, string Sha256, string Type);
internal sealed record SweepReport(int Expired, int QuarantineDeleted, int OrphansDeleted, int FinishedDropped, int Requeued);

/// <summary>
/// The local stand-in for the private bucket: HMAC-signed URLs bound to one method, object key, exact length, SHA-256,
/// type and expiry, on its own origin; and the bucket's object-created notification, as a queue the worker reads.
/// The signing secret lives only in memory and is never written to a URL, a response or a log.
/// </summary>
/// <summary>
/// Signs the two kinds of private-storage access: a PUT of exactly one upload's bytes into quarantine, and a GET of one
/// stored object. Local: CreatorStorage. AWS: S3CreatorSigner (pre-signed S3 URLs, no network).
/// </summary>
internal interface ICreatorSigner
{
    /// <summary>The URL and the headers the browser must send with it (all of them signed).</summary>
    (string Url, IReadOnlyDictionary<string, string> Headers) SignPut(string key, long length, string sha256, string type, DateTimeOffset expires);
    string SignGet(string key, long length, string sha256, string type, DateTimeOffset expires);
}

/// <summary>
/// The worker's queue: upload events (re-queued by the sweep) and render jobs. Local: CreatorStorage's channels. AWS: a
/// job object in the quarantine bucket, which the bucket's notification delivers to the worker's SQS queue.
/// </summary>
internal interface ICreatorQueue
{
    ValueTask EnqueueUploadAsync(string objectKey, CancellationToken ct);
    ValueTask EnqueueVariantAsync(string folder, string imageId, string key, CancellationToken ct);
    /// <summary>Work queued and not yet taken, where it can be known cheaply (0 when only the cloud queue knows).</summary>
    int Backlog { get; }
}

/// <summary>The worker's real backlog where only the cloud queue knows it (AWS: the SQS queue's depth).</summary>
internal interface ICreatorBacklog
{
    /// <summary>Messages queued or in flight. A count that can't be read is reported as full (int.MaxValue): fail closed.</summary>
    ValueTask<int> CountAsync(CancellationToken ct);
}

internal sealed class CreatorStorage(string origin) : ICreatorSigner, ICreatorQueue
{
    public (string Url, IReadOnlyDictionary<string, string> Headers) SignPut(string key, long length, string sha256, string type, DateTimeOffset expires) =>
        (Sign("PUT", key, length, sha256, type, expires), new Dictionary<string, string> { ["Content-Type"] = type, ["x-amz-checksum-sha256"] = Convert.ToBase64String(Convert.FromHexString(sha256)) });
    public string SignGet(string key, long length, string sha256, string type, DateTimeOffset expires) => Sign("GET", key, length, sha256, type, expires);
    public ValueTask EnqueueUploadAsync(string objectKey, CancellationToken ct) => ObjectCreated.Writer.WriteAsync(objectKey, ct);
    public ValueTask EnqueueVariantAsync(string folder, string imageId, string key, CancellationToken ct) => VariantJobs.Writer.WriteAsync((folder, imageId, key), ct);
    public int Backlog => ObjectCreated.Reader.Count + VariantJobs.Reader.Count;
    private readonly byte[] secret = RandomNumberGenerator.GetBytes(32);
    internal string Origin { get; } = origin.TrimEnd('/');
    internal string Authority => new Uri(Origin).Authority;
    internal readonly Channel<string> ObjectCreated = Channel.CreateUnbounded<string>();
    internal readonly Channel<(string Folder, string ImageId, string Key)> VariantJobs = Channel.CreateUnbounded<(string, string, string)>();

    /// <summary>For the checks only: whether a string contains the secret in any of the encodings a leak would use.</summary>
    internal bool Leaks(string text) =>
        text.Contains(Convert.ToHexStringLower(secret), StringComparison.OrdinalIgnoreCase) || text.Contains(Convert.ToBase64String(secret), StringComparison.Ordinal);

    private string Signature(string method, string key, long length, string sha256, string type, long expires) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{method}\n{key}\n{length}\n{sha256}\n{type}\n{expires}")));

    internal string Sign(string method, string key, long length, string sha256, string type, DateTimeOffset expires)
    {
        var exp = expires.ToUnixTimeSeconds();
        var path = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        return $"{Origin}/_storage/{path}?len={length}&sha={sha256}&type={Uri.EscapeDataString(type)}&exp={exp}&sig={Signature(method, key, length, sha256, type, exp)}";
    }

    internal bool Verify(string method, string key, long length, string sha256, string type, long expires, string signature, DateTimeOffset now) =>
        expires > now.ToUnixTimeSeconds() &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Signature(method, key, length, sha256, type, expires)), Encoding.ASCII.GetBytes(signature));
}

/// <summary>What a publish or preview read before the synchronous registry ran: the owner's prepared variants it names.</summary>
internal sealed class CreatorPreload(string owner, IReadOnlyDictionary<string, string> contentHashes, IReadOnlyDictionary<string, CreatorVariant> variants)
{
    internal string Owner { get; } = owner;

    internal (CreatorVariant? Variant, string? Problem) Resolve(string owner, string id, string? fit, double? focusX, double? focusY)
    {
        // A preload belongs to one owner; another owner's resolve finds nothing in it.
        if (owner != Owner || !contentHashes.TryGetValue(id, out var contentHash)) return (null, $"the picture {id} is not in your image library.");
        if (PublishedAssetsSources.Framing(fit, focusX, focusY, out _, out _) is not { } framing) return (null, null);
        return variants.TryGetValue($"v1:{contentHash}{framing}", out var variant)
            ? (variant, null) : (null, $"the picture {id} hasn't been prepared with this framing yet.");
    }
}

internal sealed partial class CreatorLibrary
{
    private static readonly System.Text.RegularExpressions.Regex UploadIdPattern = new("^up-[a-z0-9]{20}\\z");

    private CreatorStorage? storage;

    /// <summary>The local bucket stand-in (signer and queue at once). Null in the inline composition.</summary>
    internal CreatorStorage? Storage
    {
        get => storage;
        init { storage = value; Signer ??= value; Queue ??= value; }
    }

    /// <summary>Signs private-storage access (production-shaped transport).</summary>
    internal ICreatorSigner? Signer { get; init; }

    /// <summary>The worker's queue (production-shaped transport).</summary>
    internal ICreatorQueue? Queue { get; init; }

    /// <summary>The global backlog where the queue itself can't count it (AWS). Null: the queue's own count.</summary>
    internal ICreatorBacklog? BacklogGauge { get; init; }

    /// <summary>The decoder. Null in the API host (it never decodes); the worker and the local inline hosts have one.</summary>
    internal ICreatorPipeline? Pipeline { get; init; }

    private static string QuarantineKey(string ownerHash, string uploadId) => $"quarantine/{ownerHash}/{uploadId}";

    private static string NewUploadId() => "up-" + NewId()[4..];

    private UploadStatusDto Status(PendingUpload u, LibraryIndex index) =>
        new(u.UploadId, u.Status, u.ExpiresAt, u.Status == "ready" ? index.Images.FirstOrDefault(i => i.Id == u.ImageId) is { } r ? Dto(r) : null : null, u.Code, u.Message);

    private BeginUploadDto Target(string owner, PendingUpload u)
    {
        var (url, headers) = Signer!.SignPut(QuarantineKey(OwnerHash(owner), u.UploadId), u.Bytes, u.Sha256, u.Type, u.ExpiresAt);
        return new(u.UploadId, u.Status, u.ExpiresAt, new UploadTargetDto("PUT", url, headers, u.ExpiresAt));
    }

    /// <summary>
    /// What a replay answers: a fresh signature (bounded by the upload's own lifetime) only while it still waits for its
    /// bytes; otherwise its current state with no target, so a finished upload's key can never write bytes again.
    /// </summary>
    private BeginUploadDto Replay(string owner, LibraryIndex index, PendingUpload u) => u.Status switch
    {
        "pending" => Target(owner, u),
        "ready" => new(u.UploadId, u.Status, u.ExpiresAt, null, index.Images.FirstOrDefault(i => i.Id == u.ImageId) is { } r ? Dto(r) : null),
        "rejected" => new(u.UploadId, u.Status, u.ExpiresAt, null, null, u.Code, u.Message),
        _ => new(u.UploadId, u.Status, u.ExpiresAt, null),
    };

    /// <summary>Queued storage events and render jobs: the worker's backlog, across every owner.</summary>
    private async ValueTask<int> BacklogAsync(CancellationToken ct) => BacklogGauge is { } gauge ? await gauge.CountAsync(ct) : Queue?.Backlog ?? 0;

    private LibraryError BacklogFull => new("busy", 503, "Pictures are waiting to be processed right now. Try again in a moment.");

    /// <summary>
    /// Asks for an upload: checks the declared type, name and length (1 byte to 8 MB) and holds a place in the quota,
    /// replays the same request under the same key, refuses a different one, and answers a signed PUT for exactly
    /// those bytes. No picture bytes pass through here.
    /// </summary>
    internal async Task<(BeginUploadDto? Upload, bool Replayed, LibraryError? Error)> BeginUploadAsync(string owner, string? name, string? contentType, long bytes, string? sha256, string? key, CancellationToken ct)
    {
        if (Signer is null) return (null, false, new("unavailable", 503, "Uploads aren't available in this composition."));
        if (string.IsNullOrEmpty(key)) return (null, false, new("precondition-required", 428, "Send an Idempotency-Key with each upload."));
        if (!KeyPattern.IsMatch(key)) return (null, false, new("invalid", 422, "The Idempotency-Key isn't valid."));
        var type = contentType?.Trim().ToLowerInvariant();
        if (type is null || !AcceptedTypes.Contains(type)) return (null, false, new("unsupported", 415, "Send the picture as PNG, JPEG or WebP (image/png, image/jpeg or image/webp)."));
        if (NameProblem(name) is { } bad) return (null, false, new("invalid", 422, bad));
        if (bytes < 1) return (null, false, new("empty", 422, "The file is empty."));
        if (bytes > CreatorLimits.MaxInputBytes) return (null, false, new("too-large", 413, $"The file is {Mb(bytes)}; the most allowed is {Mb(CreatorLimits.MaxInputBytes)}."));
        if (sha256 is null || !PublishedAssets.IsHash(sha256)) return (null, false, new("invalid", 422, "Send the file's SHA-256 as 64 lowercase hex characters."));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"async\n{type}\n{name}\n{bytes}\n{sha256}")));
        var backlogFull = await BacklogAsync(ct) >= limits.MaxBacklog;
        try
        {
            var (result, _) = await MutateAsync<(BeginUploadDto?, bool, LibraryError?)>(owner, (index, now) =>
            {
                if (index.Uploads.FirstOrDefault(u => u.Key == key) is { } earlier)
                {
                    if (earlier.Digest != digest) return (false, (null, false, new LibraryError("idempotency-conflict", 409, "This Idempotency-Key was already used for a different upload.")));
                    // A replay past the upload's lifetime finds it expired, never re-signed.
                    var expire = earlier.Status == "pending" && earlier.ExpiresAt <= now;
                    if (expire) Reject(earlier, now, "expired", "The upload took too long. Try again.");
                    return (expire, (Replay(owner, index, earlier), true, null));
                }
                if (backlogFull) return (false, (null, false, BacklogFull));
                if (Held(index, now) + 1 > limits.MaxImages)
                    return (false, (null, false, new LibraryError("quota", 409, $"You already have {Held(index, now)} images and uploads, the most allowed. Delete one first.")));
                var active = index.Uploads.Where(u => u.Active(now)).ToList();
                if (active.Count + 1 > limits.MaxActiveUploads || active.Sum(u => u.Bytes) + bytes > limits.MaxPendingBytes)
                    return (false, (null, false, new LibraryError("busy", 429, $"You have {active.Count} uploads still under way. Wait for them to finish, then try again.")));
                var upload = new PendingUpload
                {
                    UploadId = NewUploadId(), ImageId = NewId(), Name = name!, Type = type, Bytes = bytes, Sha256 = sha256, Key = key, Digest = digest,
                    CreatedAt = now, ExpiresAt = now + limits.UploadTtl,
                };
                index.Uploads.Add(upload);
                return (true, (Target(owner, upload), false, null));
            }, ct);
            return result;
        }
        catch (LibraryBusy) { return (null, false, Busy); }
    }

    /// <summary>The owner's uploads still under way or rejected and not dismissed, for recovery after a reload.</summary>
    internal async Task<IReadOnlyList<UploadSummaryDto>> ListUploadsAsync(string owner, CancellationToken ct)
    {
        var index = await ReadListIndexAsync(owner, ct);
        return [.. index.Uploads.Where(u => u.Status != "ready").OrderBy(u => u.CreatedAt)
            .Select(u => new UploadSummaryDto(u.UploadId, u.Name, u.Status, u.ExpiresAt, u.Status == "rejected" ? null : u.ImageId, u.Code, u.Message))];
    }

    /// <summary>Dismisses a finished upload's record (a rejection the creator has seen). One under way can't be dismissed.</summary>
    internal async Task<LibraryError?> DismissUploadAsync(string owner, string uploadId, CancellationToken ct)
    {
        if (!UploadIdPattern.IsMatch(uploadId)) return NotFound;
        try
        {
            var (error, _) = await MutateAsync<LibraryError?>(owner, (index, now) =>
            {
                if (index.Uploads.FirstOrDefault(u => u.UploadId == uploadId) is not { } u) return (false, NotFound);
                if (u.Active(now)) return (false, new LibraryError("busy", 409, "This upload is still under way."));
                index.Uploads.Remove(u);
                return (true, null);
            }, ct);
            return error;
        }
        catch (LibraryBusy) { return Busy; }
    }

    /// <summary>For the checks: runs after an attempt has its bytes and before it writes or commits (to stall it).</summary>
    internal Func<string, Task>? BeforeCommit { get; set; }

    internal async Task<(UploadStatusDto? Status, LibraryError? Error)> UploadStatusAsync(string owner, string uploadId, CancellationToken ct)
    {
        if (!UploadIdPattern.IsMatch(uploadId)) return (null, NotFound);
        var (index, _) = await LoadAsync(owner, ct);
        return index.Uploads.FirstOrDefault(u => u.UploadId == uploadId) is { } u ? (Status(u, index), null) : (null, NotFound);
    }

    /// <summary>
    /// The worker, for one object-created event. Safe to run more than once, at once, or late: only an upload that is
    /// still waiting (or whose processing lease ran out) is taken; its object must have exactly the declared length and
    /// SHA-256; the result commits only if the upload is still taken by this attempt; a duplicate finds it finished.
    /// Answers what happened, for the checks and the log.
    /// </summary>
    internal async Task<string> ProcessUploadAsync(string objectKey, CancellationToken ct)
    {
        if (Pipeline is null) return "ignored: this composition doesn't process uploads";
        var parts = objectKey.Split('/');
        if (parts.Length != 3 || parts[0] != "quarantine" || parts[1].Length != 32 || !UploadIdPattern.IsMatch(parts[2])) return "ignored: not an upload key";
        var (ownerHash, uploadId) = (parts[1], parts[2]);
        var folder = FolderOf(ownerHash);
        var attempt = NewRevision();
        // Take the upload.
        var (taken, _) = await MutateFolderAsync<PendingUpload?>(folder, (index, now) =>
        {
            if (index.Uploads.FirstOrDefault(u => u.UploadId == uploadId) is not { } u) return (false, null);
            if (u.Status == "pending" && u.ExpiresAt <= now) { Reject(u, now, "expired", "The upload took too long. Try again."); return (true, null); }
            if (u.Status == "pending" || (u.Status == "processing" && u.ProcessingUntil <= now))
            {
                (u.Status, u.ProcessingUntil, u.Attempt) = ("processing", now + limits.ProcessingLease, attempt);
                return (true, u);
            }
            return (false, null);
        }, ct);
        if (taken is null)
        {
            var (now, _) = await LoadFolderAsync(folder, ct);
            var u = now.Uploads.FirstOrDefault(x => x.UploadId == uploadId);
            // A finished or unknown upload's object is no longer needed; a running one is left to its worker.
            if (u is null || !u.Active(DateTimeOffset.UtcNow)) await store.DeleteIfExistsAsync(objectKey, CancellationToken.None);
            return u is null ? "ignored: unknown upload" : $"ignored: {u.Status}";
        }
        // The object's size first: nothing is read or allocated past what was declared (and the 8 MB limit).
        var properties = await store.GetPropertiesAsync(objectKey, ct);
        if (properties is null)
        {
            // The event came before the bytes (or the object went away): give the upload back to wait for its bytes.
            await MutateFolderAsync<bool>(folder, (index, _) =>
                index.Uploads.FirstOrDefault(u => u.UploadId == uploadId) is { Status: "processing" } u && u.Attempt == attempt ? (true, Release(u)) : (false, false), CancellationToken.None);
            return "ignored: no object yet";
        }
        byte[]? bytes = null;
        if (properties.ContentLength == taken.Bytes && taken.Bytes <= CreatorLimits.MaxInputBytes)
            await using (var stream = (await store.OpenReadAsync(objectKey, ct))?.Content)
                bytes = stream is null ? null : CuratedMedia.ReadBounded(stream, (int)taken.Bytes);
        string outcome;
        if (bytes is null || bytes.Length != taken.Bytes || PublishedAssets.Sha256Hex(bytes) != taken.Sha256)
            outcome = await FinishAsync(folder, uploadId, attempt, null, ("integrity", "The uploaded file isn't the one that was declared (its length or SHA-256 differs)."));
        else
        {
            var (normalized, problem) = await Task.Run(() => Pipeline!.Normalize(bytes), ct);
            var (kind, _) = CreatorChecks.Sniff(bytes);
            if (normalized is null) outcome = await FinishAsync(folder, uploadId, attempt, null, (problem!.Code, problem.Message));
            else if ("image/" + kind != taken.Type) outcome = await FinishAsync(folder, uploadId, attempt, null, ("unsupported", $"The file is a {kind.ToUpperInvariant()} picture, but it was declared as {taken.Type}."));
            else
            {
                if (BeforeCommit is { } pause) await pause(uploadId);
                var id = taken.ImageId;
                // Bytes under the upload's own image id first; the pending upload names them, so the sweep keeps them.
                foreach (var (path, data) in new[] { ($"{folder}/{id}/master.webp", normalized.Master), ($"{folder}/{id}/thumbnail.webp", normalized.Thumbnail) })
                    try { await store.UploadAsync(path, new MemoryStream(data), new BlobWriteOptions("image/webp", null, BlobWriteCondition.IfNotExists), ct); }
                    catch (BlobConditionFailedException) { /* a concurrent attempt wrote the same deterministic bytes */ }
                outcome = await FinishAsync(folder, uploadId, attempt, normalized, null);
            }
        }
        // Only the attempt that finished the upload removes its quarantined object; a stale attempt (its lease taken
        // over) touches nothing, and the sweep cleans up whatever is left.
        if (!outcome.StartsWith("lost", StringComparison.Ordinal)) await store.DeleteIfExistsAsync(objectKey, CancellationToken.None);
        return outcome;
    }

    private static bool Release(PendingUpload u)
    {
        (u.Status, u.ProcessingUntil, u.Attempt) = ("pending", null, null);
        return true;
    }

    private static void Reject(PendingUpload u, DateTimeOffset now, string code, string message) =>
        (u.Status, u.Code, u.Message, u.FinishedAt, u.ProcessingUntil, u.Attempt) = ("rejected", code, message, now, null, null);

    private async Task<string> FinishAsync(string folder, string uploadId, string attempt, NormalizedImage? image, (string Code, string Message)? rejection)
    {
        var (outcome, _) = await MutateFolderAsync<string>(folder, (index, now) =>
        {
            if (index.Uploads.FirstOrDefault(u => u.UploadId == uploadId) is not { Status: "processing" } u || u.Attempt != attempt) return (false, "lost: another attempt or the sweep finished it");
            if (rejection is { } r) { Reject(u, now, r.Code, r.Message); return (true, "rejected: " + r.Code); }
            var record = new ImageRecord
            {
                Id = u.ImageId, Name = u.Name, ContentHash = image!.ContentHash, CreatedAt = now, Revision = NewRevision(),
                Master = new RenditionDto(image.Width, image.Height, image.Master.Length, "image/webp"),
                Thumbnail = new RenditionDto(CreatorLimits.ThumbW, CreatorLimits.ThumbH, image.Thumbnail.Length, "image/webp"),
                ThumbnailHash = PublishedAssets.Sha256Hex(image.Thumbnail),
            };
            // The place was held at ask time; the bytes are only known now.
            if (index.Images.Sum(i => i.StoredBytes) + record.StoredBytes > limits.MaxBytes)
            {
                Reject(u, now, "quota", $"This picture would take you past {Mb(limits.MaxBytes)}. Delete an image first.");
                return (true, "rejected: quota");
            }
            index.Images.Add(record);
            (u.Status, u.Code, u.Message, u.FinishedAt, u.ProcessingUntil, u.Attempt) = ("ready", null, null, now, null, null);
            return (true, "ready");
        }, CancellationToken.None);
        // Bytes are deleted only by the attempt whose own commit rejected them: a lost (stale) attempt shares its paths
        // with the attempt that took over, so it leaves them to that attempt or to the sweep.
        if (outcome.StartsWith("rejected", StringComparison.Ordinal) && image is not null)
        {
            var (index, _) = await LoadFolderAsync(folder, CancellationToken.None);
            var imageId = index.Uploads.First(u => u.UploadId == uploadId).ImageId;
            if (index.Images.All(i => i.Id != imageId))
                foreach (var name in new[] { "master.webp", "thumbnail.webp" }) await store.DeleteIfExistsAsync($"{folder}/{imageId}/{name}", CancellationToken.None);
        }
        return outcome;
    }

    /// <summary>
    /// Asks for a framing in the production-shaped transport: ready at once if it exists (200), otherwise recorded as
    /// pending (counting toward the 16) and rendered by the worker (202 processing). Asking again is the poll; a
    /// failed render is answered once with its code.
    /// </summary>
    internal async Task<(PreparedVariantDto? Variant, int Status, LibraryError? Error)> RequestVariantAsync(string owner, string id, string? fit, double? focusX, double? focusY, CancellationToken ct)
    {
        if (!IdPattern.IsMatch(id)) return (null, 404, NotFound);
        if (PublishedAssetsSources.Framing(fit, focusX, focusY, out _, out _) is not { } framing)
            return (null, 422, new("bad-framing", 422, "The framing isn't valid: cover with a focus between 0 and 1, or contain."));
        var backlogFull = await BacklogAsync(ct) >= limits.MaxBacklog;
        try
        {
            var queue = false;
            var (result, _) = await MutateAsync<(PreparedVariantDto?, int, LibraryError?)>(owner, (index, now) =>
            {
                queue = false;
                if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (false, (null, 404, NotFound));
                var key = $"v1:{r.ContentHash}{framing}";
                if (r.Variants.TryGetValue(key, out var ready)) return (false, (new PreparedVariantDto(key, "ready", ready, r.Revision), 200, null));
                if (r.FailedVariants.Remove(key, out var failed)) return (true, (null, failed.Status, new LibraryError(failed.Code, failed.Status, failed.Message)));
                if (r.PendingVariants.ContainsKey(key)) return (false, (new PreparedVariantDto(key, "processing", null, r.Revision), 202, null));
                if (backlogFull) return (false, (null, 503, BacklogFull));
                if (r.Variants.Count + r.PendingVariants.Count >= limits.MaxVariants)
                    return (false, (null, 409, new LibraryError("variant-limit", 409, $"This picture already has {r.Variants.Count + r.PendingVariants.Count} framings, the most allowed. Reuse one of them.")));
                var (canonicalFit, x, y) = CuratedRenditions.FramingOf(key, r.ContentHash)!.Value;
                r.PendingVariants[key] = new PendingVariant(canonicalFit, x, y, now);
                r.Revision = NewRevision();
                queue = true;
                return (true, (new PreparedVariantDto(key, "processing", null, r.Revision), 202, null));
            }, ct);
            if (queue && result.Item1 is { } pending)
            {
                // The pending framing is already durable. If its job can't be queued now (storage down, a crash right
                // here), the sweep queues it again once the render lease has passed, so the answer stays 202.
                try { await Queue!.EnqueueVariantAsync(Folder(owner), id, pending.Key, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { }
            }
            return result;
        }
        catch (LibraryBusy) { return (null, 503, Busy); }
    }

    /// <summary>The worker, for one variant job: renders from the verified master and commits it, or records why not.</summary>
    internal async Task<string> ProcessVariantAsync(string folder, string id, string key, CancellationToken ct)
    {
        if (Pipeline is null) return "ignored: this composition doesn't render";
        // Take the framing under a lease, so a duplicate event, a re-queued job and a late retry don't render at once.
        var attempt = NewRevision();
        PendingVariant? pending = null;
        (string ContentHash, long MasterBytes) source = default;
        var (refused, _) = await MutateFolderAsync<string?>(folder, (index, now) =>
        {
            if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r || !r.PendingVariants.TryGetValue(key, out var p)) return (false, "ignored: nothing pending");
            if (p.LeaseUntil > now) return (false, "ignored: another attempt is rendering it");
            if (p.Attempts >= limits.MaxRenderAttempts)
            {
                r.PendingVariants.Remove(key);
                r.FailedVariants[key] = new FailedVariant("render-failed", 503, "This framing couldn't be prepared. Try again.");
                r.Revision = NewRevision();
                return (true, "failed: render-failed");
            }
            pending = p with { LeaseUntil = now + limits.RenderLease, Attempts = p.Attempts + 1, Attempt = attempt };
            r.PendingVariants[key] = pending;
            source = (r.ContentHash, r.Master.Bytes);
            return (true, null);
        }, ct);
        if (refused is not null) return refused;
        // The master's size first, then a read bounded to it: nothing past the recorded length is read or allocated.
        var masterPath = $"{folder}/{id}/master.webp";
        byte[]? master = null;
        if (await store.GetPropertiesAsync(masterPath, ct) is { } properties && properties.ContentLength == source.MasterBytes && source.MasterBytes is > 0 and <= MaxMasterBytes)
            await using (var stream = (await store.OpenReadAsync(masterPath, ct))?.Content)
                master = stream is null ? null : await CuratedMedia.ReadBoundedAsync(stream, (int)source.MasterBytes, ct);
        LibraryError? failure = null;
        RenderedVariant? rendered = null;
        if (master is null || PublishedAssets.Sha256Hex(master) != source.ContentHash) failure = new("integrity", 503, "This picture's stored copy is damaged.");
        else
        {
            var (variant, problem) = await Task.Run(() => Pipeline!.Variant(master, source.ContentHash, pending!.Fit, pending.FocusX, pending.FocusY), ct);
            if (variant is null) failure = Map(problem!);
            else if (variant.Bytes.Length > MaxVariantBytes) failure = new("variant-too-large", 422, $"This framing makes a {Mb(variant.Bytes.Length)} picture; the most a story screen can use is {Mb(MaxVariantBytes)}.");
            else
            {
                rendered = variant;
                try { await store.UploadAsync($"{folder}/{id}/variants/{variant.BytesHash}.webp", new MemoryStream(variant.Bytes), new BlobWriteOptions("image/webp", null, BlobWriteCondition.IfNotExists), ct); }
                catch (BlobConditionFailedException) { }
            }
        }
        var (outcome, _) = await MutateFolderAsync<string>(folder, (fresh, _) =>
        {
            if (fresh.Images.FirstOrDefault(i => i.Id == id) is not { } r || !r.PendingVariants.TryGetValue(key, out var mine)) return (false, "lost");
            // A stale attempt (its lease ran out and another took the framing) commits nothing.
            if (mine.Attempt != attempt) return (false, "lost: superseded");
            r.PendingVariants.Remove(key);
            if (rendered is null) { r.FailedVariants[key] = new FailedVariant(failure!.Code, failure.Status, failure.Message); return (true, "failed: " + failure.Code); }
            if (fresh.Images.Sum(i => i.StoredBytes) + rendered.Bytes.Length > limits.MaxBytes)
            {
                r.FailedVariants[key] = new FailedVariant("quota", 409, $"This framing would take you past {Mb(limits.MaxBytes)}. Delete an image first.");
                return (true, "failed: quota");
            }
            r.Variants[key] = new VariantDto(PublishedAssetsSources.OutW, PublishedAssetsSources.OutH, rendered.Bytes.Length, "image/webp",
                new FramingDto(rendered.Fit, rendered.FocusX is { } x ? new FocusDto(x, rendered.FocusY!.Value) : null), rendered.BytesHash);
            r.Revision = NewRevision();
            return (true, "ready");
        }, CancellationToken.None);
        if (outcome != "ready" && rendered is not null)
        {
            var (after, _) = await LoadFolderAsync(folder, CancellationToken.None);
            // Only bytes nothing names and no attempt still renders (it may commit the same deterministic bytes).
            if (after.Images.FirstOrDefault(i => i.Id == id) is not { } r || (r.Variants.Values.All(v => v.BytesHash != rendered.BytesHash) && !r.PendingVariants.ContainsKey(key)))
                await store.DeleteIfExistsAsync($"{folder}/{id}/variants/{rendered.BytesHash}.webp", CancellationToken.None);
        }
        return outcome;
    }

    /// <summary>A short-lived signed GET for the owner's own private bytes: exact object, length, SHA-256 and type.</summary>
    internal async Task<(LinkDto? Link, LibraryError? Error)> LinkAsync(string owner, string id, string kind, string? key, CancellationToken ct)
    {
        if (Signer is null) return (null, new("unavailable", 503, "Links aren't available in this composition."));
        if (!IdPattern.IsMatch(id)) return (null, NotFound);
        var (index, _) = await LoadAsync(owner, ct);
        if (index.Images.FirstOrDefault(i => i.Id == id) is not { } r) return (null, NotFound);
        var (path, hash, bytes) = kind switch
        {
            "master" => (MasterPath(owner, id), r.ContentHash, r.Master.Bytes),
            "thumbnail" => (ThumbnailPath(owner, id), r.ThumbnailHash, r.Thumbnail.Bytes),
            _ => key is not null && r.Variants.TryGetValue(key, out var v) ? (VariantPath(owner, id, v.BytesHash), v.BytesHash, v.Bytes) : ("", "", 0L),
        };
        if (path.Length == 0) return (null, NotFound);
        var expires = DateTimeOffset.UtcNow + limits.LinkTtl;
        return (new LinkDto(Signer.SignGet(path, bytes, hash, "image/webp", expires), expires, bytes, hash, "image/webp"), null);
    }

    /// <summary>
    /// Expires uploads that never arrived, drops long-finished ones, deletes quarantine objects nothing waits for, and
    /// deletes stored objects no record or running upload names. Before every delete it reads the index again, so a
    /// write that commits meanwhile keeps its bytes.
    /// </summary>
    internal Task<SweepReport> SweepAsync(string owner, CancellationToken ct) => SweepFolderAsync(OwnerHash(owner), ct);

    /// <summary>Sweeps every owner's library (the background worker's periodic pass).</summary>
    internal async Task<SweepReport> SweepAllAsync(CancellationToken ct)
    {
        var owners = new SortedSet<string>(StringComparer.Ordinal);
        await foreach (var item in store.ListAllAsync("image-library/", includeMetadata: false))
            if (item.Name.Split('/') is [_, var hash, "index.json"] && hash.Length == 32) owners.Add(hash);
        var total = new SweepReport(0, 0, 0, 0, 0);
        foreach (var hash in owners)
        {
            var r = await SweepFolderAsync(hash, ct);
            total = new(total.Expired + r.Expired, total.QuarantineDeleted + r.QuarantineDeleted, total.OrphansDeleted + r.OrphansDeleted, total.FinishedDropped + r.FinishedDropped, total.Requeued + r.Requeued);
        }
        return total;
    }

    internal async Task<SweepReport> SweepFolderAsync(string ownerHash, CancellationToken ct)
    {
        var folder = FolderOf(ownerHash);
        var (counts, _) = await MutateFolderAsync<(int Expired, int Dropped)>(folder, (index, now) =>
        {
            var expired = 0;
            foreach (var u in index.Uploads.Where(u => u.Status == "pending" && u.ExpiresAt <= now)) { Reject(u, now, "expired", "The upload took too long. Try again."); expired++; }
            var dropped = index.Uploads.RemoveAll(u => !u.Active(now) && u.FinishedAt <= now - limits.FinishedKept);
            return (expired + dropped > 0, (expired, dropped));
        }, ct);
        bool Wanted(LibraryIndex index, string name, DateTimeOffset now)
        {
            if (name == folder + "/index.json") return true;
            var rest = name[(folder.Length + 1)..];
            var imageId = rest.Split('/')[0];
            if (index.Uploads.Any(u => u.ImageId == imageId && u.Active(now))) return true;
            if (index.Images.FirstOrDefault(i => i.Id == imageId) is not { } r) return false;
            if (rest == $"{imageId}/master.webp" || rest == $"{imageId}/thumbnail.webp") return true;
            // Variant bytes are written before their record: keep them all while any framing of this picture is pending.
            return r.PendingVariants.Count > 0 || r.Variants.Values.Any(v => rest == $"{imageId}/variants/{v.BytesHash}.webp");
        }
        var orphans = 0;
        var candidates = new List<string>();
        await foreach (var item in store.ListAllAsync(folder + "/", includeMetadata: false)) candidates.Add(item.Name);
        foreach (var name in candidates)
        {
            var (index, _) = await LoadFolderAsync(folder, ct);
            if (Wanted(index, name, DateTimeOffset.UtcNow)) continue;
            if (await store.DeleteIfExistsAsync(name, ct)) orphans++;
        }
        var quarantine = 0;
        var waiting = new List<string>();
        await foreach (var item in store.ListAllAsync($"quarantine/{ownerHash}/", includeMetadata: false)) waiting.Add(item.Name);
        foreach (var name in waiting)
        {
            var (index, _) = await LoadFolderAsync(folder, ct);
            var uploadId = name.Split('/')[^1];
            if (index.Uploads.Any(u => u.UploadId == uploadId && u.Active(DateTimeOffset.UtcNow))) continue;
            if (await store.DeleteIfExistsAsync(name, ct)) quarantine++;
        }
        // A lost storage event (the bytes are there, nothing woke the worker) or a lost lease (a worker that stopped
        // mid-way): queue the event again. Processing is idempotent, so an extra event is harmless.
        var requeued = 0;
        if (Queue is not null)
        {
            var (latest, _) = await LoadFolderAsync(folder, ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var u in latest.Uploads.Where(u => (u.Status == "pending" && u.ExpiresAt > now) || (u.Status == "processing" && u.ProcessingUntil <= now)))
            {
                var key = QuarantineKey(ownerHash, u.UploadId);
                if (await store.GetPropertiesAsync(key, ct) is null) continue;
                await Queue.EnqueueUploadAsync(key, ct);
                requeued++;
            }
            // A framing whose job never arrived (the enqueue failed, the job object or its event was lost) or whose
            // attempt stopped (lease ran out): queue it again, a bounded number per sweep. Attempts are counted, so a
            // framing that keeps failing ends as render-failed instead of looping.
            var renders = 0;
            foreach (var r in latest.Images)
                foreach (var (variantKey, p) in r.PendingVariants)
                {
                    if (renders >= limits.MaxSweepRenders) break;
                    if ((p.LeaseUntil ?? p.RequestedAt + limits.RenderLease) > now) continue;
                    await Queue.EnqueueVariantAsync(folder, r.Id, variantKey, ct);
                    requeued++;
                    renders++;
                }
        }
        return new SweepReport(counts.Expired, quarantine, orphans, counts.Dropped, requeued);
    }

    /// <summary>ICreatorPictures: every prepared variant of the owner's pictures the save names, read and verified now.</summary>
    public async Task<object?> PreloadAsync(string owner, JsonElement save, CancellationToken ct)
    {
        var (references, _) = PublishedAssetsSources.StoryScreenMedia(save);
        var wanted = references.Where(r => r.Kind == "image" && r.Library == "creator" && IdPattern.IsMatch(r.Id)).ToList();
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var variants = new Dictionary<string, CreatorVariant>(StringComparer.Ordinal);
        if (wanted.Count > 0)
        {
            var (index, _) = await LoadAsync(owner, ct);
            foreach (var reference in wanted)
            {
                if (index.Images.FirstOrDefault(i => i.Id == reference.Id) is not { } r) continue;
                hashes[r.Id] = r.ContentHash;
                if (PublishedAssetsSources.Framing(reference.Fit, reference.FocusX, reference.FocusY, out _, out _) is not { } framing) continue;
                var key = $"v1:{r.ContentHash}{framing}";
                if (variants.ContainsKey(key) || !r.Variants.TryGetValue(key, out var v)) continue;
                var bytes = (await store.DownloadAsync(VariantPath(owner, r.Id, v.BytesHash), ct))?.Content.ToArray();
                if (bytes is not null && PublishedAssets.Sha256Hex(bytes) == v.BytesHash) variants[key] = new CreatorVariant(r.ContentHash, key, bytes);
            }
        }
        return new CreatorPreload(owner, hashes, variants);
    }
}
