using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 14: the creator library's private storage on real S3, prepared offline (nothing here has been run
// against AWS). Pre-signing is a local computation with the role's credentials; it makes no network call.
//
// A pre-signed PUT binds, in its signed headers, exactly what the local stand-in enforces: Content-Length (the
// declared size), Content-Type, x-amz-checksum-sha256 (S3 refuses a body whose SHA-256 differs) and If-None-Match: *
// (S3's conditional write: a second PUT to the key fails 412). The browser must send exactly those headers; S3
// refuses a request whose signed headers differ. The URL lives no longer than the upload. A GET link is a plain
// pre-signed GET of one object for five minutes; the client checks length and SHA-256 itself.

internal sealed class S3CreatorSigner(IAmazonS3 s3, string bucket) : ICreatorSigner
{
    public (string Url, IReadOnlyDictionary<string, string> Headers) SignPut(string key, long length, string sha256, string type, DateTimeOffset expires)
    {
        var checksum = Convert.ToBase64String(Convert.FromHexString(sha256));
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            Expires = expires.UtcDateTime,
            ContentType = type,
        };
        request.Headers.ContentLength = length;
        request.Headers["x-amz-checksum-sha256"] = checksum;
        request.Headers["If-None-Match"] = "*";
        var url = s3.GetPreSignedURL(request);
        return (url, new Dictionary<string, string>
        {
            ["Content-Type"] = type,
            ["x-amz-checksum-sha256"] = checksum,
            ["If-None-Match"] = "*",
        });
    }

    public string SignGet(string key, long length, string sha256, string type, DateTimeOffset expires) =>
        s3.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Verb = HttpVerb.GET, Expires = expires.UtcDateTime });
}

/// <summary>
/// Render jobs as small objects under jobs/variants/ in the quarantine bucket: the bucket's object-created notification
/// delivers them to the worker's SQS queue like an upload. Uploads need no enqueue (their PUT is the event); the
/// worker's own sweep processes lost ones directly. The backlog is the SQS queue's depth, known to the alarm, not here.
/// </summary>
internal sealed class S3CreatorQueue(IBlobStore quarantine) : ICreatorQueue
{
    internal const string JobPrefix = "jobs/variants/";

    public ValueTask EnqueueUploadAsync(string objectKey, CancellationToken ct) => ValueTask.CompletedTask;

    public async ValueTask EnqueueVariantAsync(string folder, string imageId, string key, CancellationToken ct)
    {
        var name = $"{JobPrefix}{PublishedAssets.Sha256Hex(System.Text.Encoding.UTF8.GetBytes($"{folder}\n{imageId}\n{key}"))}.json";
        var body = JsonSerializer.SerializeToUtf8Bytes(new VariantJob(folder, imageId, key));
        try { await quarantine.UploadAsync(name, new MemoryStream(body), new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), ct); }
        catch (BlobConditionFailedException) { /* the same job is already waiting */ }
    }

    public int Backlog => 0;
}

/// <summary>A render job as the worker reads it.</summary>
internal sealed record VariantJob(string Folder, string ImageId, string Key);
