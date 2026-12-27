using System.Net;
using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using Amazon.S3;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.CreatorMedia;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace KingdomStackServer.CreatorWorker;

// #155 batch 14: the media worker on Lambda (prepared offline). The media bucket notifies object-created events under
// quarantine/ (an upload's bytes) and jobs/variants/ (a framing to render) to an SQS queue; this function takes one
// message at a time (batch size 1, reserved concurrency), runs the same CreatorLibrary worker code the local proofs
// run, and reports a failed message so only it is retried (and moved to the DLQ after maxReceiveCount). A message it
// can't parse, or a key it doesn't handle, is logged and acknowledged: retrying it can't help. The scheduled sweep
// (EventBridge, every 5 minutes) expires stale uploads, processes lost events and leases directly and removes orphans.
// Logs carry message ids, outcomes and object keys under hashed owner folders, never URLs or credentials.
public sealed class Function
{
    private readonly CreatorLibrary library;
    private readonly IBlobStore store;

    /// <summary>The Lambda composition: the media bucket from MEDIA_BUCKET, the Skia pipeline, no signer (it never signs).</summary>
    public Function()
    {
        var bucket = Environment.GetEnvironmentVariable("MEDIA_BUCKET") ?? throw new InvalidOperationException("MEDIA_BUCKET is not set.");
        var s3 = new AmazonS3Client();
        store = new S3BlobStore(s3, bucket, null);
        library = Compose(store);
    }

    internal Function(IBlobStore store, CreatorLibraryOptions? options = null)
    {
        this.store = store;
        library = Compose(store, options);
    }

    internal CreatorLibrary Library => library;

    private CreatorLibrary Compose(IBlobStore media, CreatorLibraryOptions? options = null)
    {
        // The worker processes what its own sweep finds directly instead of queueing it.
        var direct = new DirectQueue();
        var composed = new CreatorLibrary(media, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [],
            options ?? new CreatorLibraryOptions { Transport = CreatorTransport.Async })
        { Pipeline = new SkiaCreatorPipeline(), Queue = direct };
        direct.Library = composed;
        return composed;
    }

    private sealed class DirectQueue : ICreatorQueue
    {
        internal CreatorLibrary? Library { get; set; }
        public async ValueTask EnqueueUploadAsync(string objectKey, CancellationToken ct) => await Library!.ProcessUploadAsync(objectKey, ct);
        public async ValueTask EnqueueVariantAsync(string folder, string imageId, string key, CancellationToken ct) => await Library!.ProcessVariantAsync(folder, imageId, key, ct);
        public int Backlog => 0;
    }

    /// <summary>The SQS-triggered entry point: one or more messages, each an S3 notification (or S3's test event).</summary>
    public async Task<SQSBatchResponse> HandleAsync(SQSEvent sqs, ILambdaContext context)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();
        foreach (var message in sqs.Records ?? [])
        {
            try
            {
                foreach (var key in ObjectKeys(message.Body))
                {
                    var outcome = await DispatchAsync(key, CancellationToken.None);
                    context.Logger.LogInformation($"message {message.MessageId}: {key} -> {outcome}");
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Transient (storage, CAS exhausted, cancelled): retried by SQS, then the DLQ.
                context.Logger.LogError($"message {message.MessageId}: {e.GetType().Name}");
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = message.MessageId });
            }
        }
        return new SQSBatchResponse(failures);
    }

    /// <summary>The scheduled entry point: sweep every owner's library.</summary>
    public async Task SweepAsync(Stream input, ILambdaContext context)
    {
        var report = await library.SweepAllAsync(CancellationToken.None);
        context.Logger.LogInformation($"sweep {report}");
    }

    /// <summary>The object keys an S3 notification names (URL-decoded, as S3 encodes them). Anything else names none.</summary>
    internal static IReadOnlyList<string> ObjectKeys(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length > 64 * 1024) return [];
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("Records", out var records) || records.ValueKind != JsonValueKind.Array) return [];
            var keys = new List<string>();
            foreach (var record in records.EnumerateArray())
                if (record.TryGetProperty("eventName", out var name) && name.GetString()?.StartsWith("ObjectCreated:", StringComparison.Ordinal) == true
                    && record.TryGetProperty("s3", out var s3) && s3.TryGetProperty("object", out var obj) && obj.TryGetProperty("key", out var key) && key.GetString() is { } raw)
                    keys.Add(WebUtility.UrlDecode(raw));
            return keys;
        }
        catch (JsonException) { return []; }
    }

    internal const int MaxJobBytes = 4096;

    internal async Task<string> DispatchAsync(string key, CancellationToken ct)
    {
        if (key.StartsWith("quarantine/", StringComparison.Ordinal)) return await library.ProcessUploadAsync(key, ct);
        if (!key.StartsWith(S3CreatorQueue.JobPrefix, StringComparison.Ordinal) || !key.EndsWith(".json", StringComparison.Ordinal)) return "ignored: not a media key";
        // The job's size first, then a read bounded to 4 KB: a job object is a few hundred bytes.
        var properties = await store.GetPropertiesAsync(key, ct);
        if (properties is null) return "ignored: job already done";
        VariantJob? job = null;
        if (properties.ContentLength <= MaxJobBytes && await store.OpenReadAsync(key, ct) is { } blob)
        {
            byte[]? body;
            await using (var content = blob.Content) body = await CuratedMedia.ReadBoundedAsync(content, MaxJobBytes, ct);
            if (body is not null)
                try { job = JsonSerializer.Deserialize<VariantJob>(body); } catch (JsonException) { }
        }
        var outcome = job is null ? "ignored: unreadable job" : await library.ProcessVariantAsync(job.Folder, job.ImageId, job.Key, ct);
        await store.DeleteIfExistsAsync(key, ct);
        return "variant " + outcome;
    }
}
