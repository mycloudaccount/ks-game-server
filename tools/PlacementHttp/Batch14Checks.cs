using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.Runtime;
using Amazon.S3;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.CreatorWorker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 14: deployment preparation, offline (Hazel, #153 8129457308). No AWS call is made anywhere here.
// 1. The S3 signer's pre-signed URLs (computed locally with placeholder credentials) bind exactly what the local stand-in
//    enforces: Content-Length, Content-Type, x-amz-checksum-sha256 and If-None-Match on the PUT, a bounded lifetime.
// 2. The worker Lambda function handles SQS-delivered S3 notifications: uploads and render jobs, duplicates, S3's test
//    event, unparseable bodies and foreign keys (acknowledged), and transient failures (reported for retry only).
// 3. The API's production composition is off by default and, enabled, serves only the production-shaped transport,
//    end to end with the worker function over the same (in-memory) bucket, through publish from the preload.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch14
internal static class Batch14Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch14 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch14: " + text); }

    internal static string FixtureDir
    {
        get
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                    if (File.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures", "manifest.json")))
                        return Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures");
            throw new InvalidDataException("FAIL batch14: creator-fixtures not found");
        }
    }
    internal static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(FixtureDir, name));

    internal static async Task Run()
    {
        Signer();
        await Worker();
        await Composition();
        await Release();
        Console.WriteLine($"BATCH14 ALL PASS ({passed})");
    }

    private static async Task Release()
    {
        // The curated release copy into an in-memory bucket (needs KS_CURATED_IMAGES and KS_CONTENT_DIR, as batch 11).
        var images = Batch11Checks.Root("KS_CURATED_IMAGES");
        var sounds = Path.Combine(Batch11Checks.Root("KS_CONTENT_DIR"), "sounds");
        var catalog = Path.Combine(Batch11Checks.Dir, "curated-media-v1.json");
        var s3 = new CatalogWriterChecks.RecordingS3();
        var target = new S3BlobStore(s3.Client, "assets", null);
        async Task<List<string>> Keys() { var keys = new List<string>(); await foreach (var i in target.ListAllAsync("", includeMetadata: false)) keys.Add(i.Name); return keys; }
        var dry = await CuratedRelease.RunAsync(catalog, images, sounds, target, apply: false, default);
        Require(dry.Problems.Count == 0 && dry.Verified == 33 && !dry.Applied && (await Keys()).Count == 0, $"a dry run verifies all 33 pinned files and writes nothing ({dry.Verified}, {dry.Problems.Count} problems)");
        var applied = await CuratedRelease.RunAsync(catalog, images, sounds, target, apply: true, default);
        var keys = await Keys();
        Require(applied.Applied && applied.Written == 33 && keys.Count == 34 && keys.Contains(CuratedRelease.Prefix + "curated-media-v1.json"), $"applied, it writes the 33 files and then the catalog ({applied.Written}, {keys.Count} objects)");
        var parsed = CuratedCatalog.Parse(System.IO.File.ReadAllText(catalog));
        foreach (var e in parsed.Images) Require(PublishedAssets.Sha256Hex((await target.DownloadAsync($"{CuratedRelease.Prefix}images/{e.File}", default))!.Content.ToArray()) == e.Sha256, $"{e.Id} is copied byte for byte");
        var again = await CuratedRelease.RunAsync(catalog, images, sounds, target, apply: true, default);
        Require(again.Written == 0 && again.AlreadyThere == 33 && again.Problems.Count == 0, "a second release finds everything in place and writes nothing");
        // A different object under a pinned key refuses the release: it never overwrites.
        await target.DeleteIfExistsAsync($"{CuratedRelease.Prefix}sounds/ui/click_pop.mp3", default);
        await target.UploadAsync($"{CuratedRelease.Prefix}sounds/ui/click_pop.mp3", new MemoryStream([1, 2, 3]), new BlobWriteOptions("audio/mpeg"), default);
        var clash = await CuratedRelease.RunAsync(catalog, images, sounds, target, apply: true, default);
        Require(clash.Problems.Any(p => p.Contains("never overwrites")) && !clash.Applied, "a different object under a pinned key refuses the whole release");
        // A local file that doesn't match its pin refuses it too.
        var copy = Directory.CreateTempSubdirectory("ks155-b14-release-");
        try
        {
            foreach (var f in Directory.GetFiles(images)) File.Copy(f, Path.Combine(copy.FullName, Path.GetFileName(f)));
            var bad = Path.Combine(copy.FullName, "05-moonlit-winter-forest.png");
            var bytes = File.ReadAllBytes(bad); bytes[^20] ^= 1; File.WriteAllBytes(bad, bytes);
            var tampered = await CuratedRelease.RunAsync(catalog, copy.FullName, sounds, new S3BlobStore(s3.Client, "assets-2", null), apply: true, default);
            Require(tampered.Problems.Any(p => p.Contains("doesn't match its pin")) && !tampered.Applied, "a local file that doesn't match its pin refuses the release");
        }
        finally { copy.Delete(recursive: true); }
        Pass("curated release copy: a dry run verifies all 33 pinned files (9 pictures, 24 sounds) and writes nothing; applied, it writes them under curated-media/v1/ byte for byte, then the catalog; a second run finds everything in place; a different object under a pinned key, or a local file that doesn't match its pin, refuses the whole release (never overwritten)");
    }

    private static Dictionary<string, string> Query(string url) =>
        new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "", StringComparer.OrdinalIgnoreCase);

    private static void Signer()
    {
        // Placeholder credentials: pre-signing is a local HMAC; nothing is sent anywhere.
        const string secret = "placeholder-secret-not-a-real-key-0000000000";
        using var s3 = new AmazonS3Client(new BasicAWSCredentials("AKIAPLACEHOLDER00000", secret), new AmazonS3Config { RegionEndpoint = Amazon.RegionEndpoint.USEast1 });
        var signer = new S3CreatorSigner(s3, "kingdom-stack-media-dev-placeholder");
        var bytes = Fixture("rgb.png");
        var sha = PublishedAssets.Sha256Hex(bytes);
        var key = $"quarantine/{new string('a', 32)}/up-{new string('b', 20)}";
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var (url, headers) = signer.SignPut(key, bytes.Length, sha, "image/png", expires);
        var q = Query(url);
        var signed = q["X-Amz-SignedHeaders"].Split(';');
        Require(url.StartsWith("https://", StringComparison.Ordinal) && new Uri(url).Host.StartsWith("kingdom-stack-media-dev-placeholder.s3", StringComparison.Ordinal), $"the PUT is https to the media bucket: {new Uri(url).Host}");
        foreach (var header in new[] { "content-length", "content-type", "x-amz-checksum-sha256", "if-none-match", "host" })
            Require(signed.Contains(header), $"the PUT signs {header} (signed: {q["X-Amz-SignedHeaders"]})");
        Require(int.Parse(q["X-Amz-Expires"]) is > 0 and <= 15 * 60, $"its lifetime is the upload's, at most 15 minutes ({q["X-Amz-Expires"]} s)");
        Require(headers["x-amz-checksum-sha256"] == Convert.ToBase64String(Convert.FromHexString(sha)) && headers["Content-Type"] == "image/png" && headers["If-None-Match"] == "*",
            "the browser is told to send exactly the signed headers: the type, the base64 SHA-256 and If-None-Match: *");
        Require(!url.Contains(secret, StringComparison.Ordinal) && !string.Join(";", headers.Values).Contains(secret, StringComparison.Ordinal), "the secret appears in neither");
        var get = signer.SignGet($"image-library/{new string('a', 32)}/img-{new string('c', 20)}/master.webp", 100, sha, "image/webp", DateTimeOffset.UtcNow.AddMinutes(5));
        var gq = Query(get);
        Require(gq["X-Amz-SignedHeaders"] == "host" && int.Parse(gq["X-Amz-Expires"]) <= 300 && !get.Contains(secret, StringComparison.Ordinal), $"a GET link is a pre-signed GET of one object for at most 5 minutes ({gq["X-Amz-Expires"]} s)");
        Pass($"S3 signer (offline, placeholder credentials): a PUT is https to the media bucket with SigV4 signed headers {q["X-Amz-SignedHeaders"]} (exact length, type, SHA-256 checksum, If-None-Match: * so S3 refuses a second write), living at most the upload's 15 minutes; the browser is told to send exactly those headers; a GET link signs only the host for at most 5 minutes; the secret is in neither");
    }

    internal sealed class Logger : ILambdaLogger
    {
        internal readonly List<string> Lines = [];
        public void Log(string message) { lock (Lines) Lines.Add(message); }
        public void LogLine(string message) { lock (Lines) Lines.Add(message); }
    }

    internal sealed class Context : ILambdaContext
    {
        internal readonly Logger Log = new();
        public string AwsRequestId => "local";
        public IClientContext ClientContext => null!;
        public string FunctionName => "CreatorWorker";
        public string FunctionVersion => "$LATEST";
        public ICognitoIdentity Identity => null!;
        public string InvokedFunctionArn => "arn:aws:lambda:us-east-1:000000000000:function:local";
        public ILambdaLogger Logger => Log;
        public string LogGroupName => "local";
        public string LogStreamName => "local";
        public int MemoryLimitInMB => 2048;
        public TimeSpan RemainingTime => TimeSpan.FromMinutes(2);
    }

    /// <summary>An S3 event notification as SQS delivers it (keys URL-encoded the way S3 encodes them).</summary>
    internal static SQSEvent Notification(string id, params string[] keys) => new()
    {
        Records = [new SQSEvent.SQSMessage
        {
            MessageId = id,
            Body = new JsonObject
            {
                ["Records"] = new JsonArray([.. keys.Select(k => (JsonNode)new JsonObject
                {
                    ["eventSource"] = "aws:s3", ["eventName"] = "ObjectCreated:Put",
                    ["s3"] = new JsonObject { ["bucket"] = new JsonObject { ["name"] = "media" }, ["object"] = new JsonObject { ["key"] = System.Net.WebUtility.UrlEncode(k), ["size"] = 1 } },
                })]),
            }.ToJsonString(),
        }],
    };

    private static SQSEvent Raw(string id, string body) => new() { Records = [new SQSEvent.SQSMessage { MessageId = id, Body = body }] };

    /// <summary>A store that fails its next N reads, as a transient storage error would.</summary>
    private sealed class Flaky(IBlobStore inner) : IBlobStore
    {
        internal int FailNext;
        private void Maybe() { if (Interlocked.Decrement(ref FailNext) >= 0) throw new IOException("transient"); }
        public string Location => inner.Location;
        public string GetUri(string blobName) => inner.GetUri(blobName);
        public Task<StoredBlob?> DownloadAsync(string blobName, CancellationToken ct) { Maybe(); return inner.DownloadAsync(blobName, ct); }
        public Task<StoredBlobStream?> OpenReadAsync(string blobName, CancellationToken ct) => inner.OpenReadAsync(blobName, ct);
        public Task<StoredBlobProperties?> GetPropertiesAsync(string blobName, CancellationToken ct) => inner.GetPropertiesAsync(blobName, ct);
        public Task<string?> GetReadUrlAsync(string blobName, TimeSpan lifetime, CancellationToken ct) => inner.GetReadUrlAsync(blobName, lifetime, ct);
        public Task<StoredBlobProperties> UploadAsync(string blobName, Stream content, BlobWriteOptions options, CancellationToken ct) => inner.UploadAsync(blobName, content, options, ct);
        public Task<bool> DeleteIfExistsAsync(string blobName, CancellationToken ct) => inner.DeleteIfExistsAsync(blobName, ct);
        public Task<StoredBlobPage> ListPageAsync(string prefix, bool includeMetadata, int? pageSize, string? continuationToken, CancellationToken ct) => inner.ListPageAsync(prefix, includeMetadata, pageSize, continuationToken, ct);
    }

    private static async Task Worker()
    {
        var s3 = new CatalogWriterChecks.RecordingS3();
        var media = new S3BlobStore(s3.Client, "media", null);
        var flaky = new Flaky(media);
        var function = new Function(flaky);
        // The API side of the same bucket: signs nothing real here, queues render jobs as objects.
        var api = new CreatorLibrary(media, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [],
            new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true }) { Signer = new CreatorStorage("https://media.invalid"), Queue = new S3CreatorQueue(media) };
        const string owner = "worker-owner";
        var bytes = Fixture("rgba.png");
        var (upload, _, _) = await api.BeginUploadAsync(owner, "Worker", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "w-1", default);
        var key = $"quarantine/{CreatorLibrary.OwnerHash(owner)}/{upload!.UploadId}";
        await media.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        var context = new Context();
        var first = await function.HandleAsync(Notification("m-1", key), context);
        var (status, _) = await api.UploadStatusAsync(owner, upload.UploadId, default);
        Require(first.BatchItemFailures.Count == 0 && status!.Status == "ready", $"an upload's notification makes it ready ({status?.Status})");
        Require((await function.HandleAsync(Notification("m-2", key), context)).BatchItemFailures.Count == 0 && (await api.ListAsync(owner, default)).Images.Count == 1, "a duplicate notification is acknowledged and changes nothing");
        var odd = await function.HandleAsync(new SQSEvent { Records = [Raw("t-1", """{"Service":"Amazon S3","Event":"s3:TestEvent","Bucket":"media"}""").Records[0], Raw("t-2", "not json").Records[0], Notification("t-3", "image-library/x/index.json").Records[0]] }, context);
        Require(odd.BatchItemFailures.Count == 0, "S3's test event, an unparseable body and a foreign key are acknowledged (retrying can't help)");
        // A render job: the API writes it as an object; its notification reaches the worker like an upload.
        var image = status.Image!;
        var (asked, code, _) = await api.RequestVariantAsync(owner, image.Id, "cover", 0.5, 0.4, default);
        var jobs = new List<string>();
        await foreach (var item in media.ListAllAsync(S3CreatorQueue.JobPrefix, includeMetadata: false)) jobs.Add(item.Name);
        Require(code == 202 && jobs.Count == 1, $"asking for a framing answers 202 and writes one job object ({jobs.Count})");
        Require((await function.HandleAsync(Notification("m-3", jobs[0]), context)).BatchItemFailures.Count == 0, "the job's notification is handled");
        var (ready, readyCode, _) = await api.RequestVariantAsync(owner, image.Id, "cover", 0.5, 0.4, default);
        var left = 0;
        await foreach (var _ in media.ListAllAsync(S3CreatorQueue.JobPrefix, includeMetadata: false)) left++;
        Require(readyCode == 200 && ready!.Variant is not null && left == 0, "the framing is ready and its job object is gone");
        // A transient storage failure: only that message is reported, so SQS retries it alone.
        var (second, _, _) = await api.BeginUploadAsync(owner, "Retry", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "w-2", default);
        var key2 = $"quarantine/{CreatorLibrary.OwnerHash(owner)}/{second!.UploadId}";
        await media.UploadAsync(key2, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        flaky.FailNext = 1;
        var batch = new SQSEvent { Records = [Notification("ok-1", key).Records[0], Notification("bad-1", key2).Records[0]] };
        var retried = await function.HandleAsync(batch, context);
        Require(retried.BatchItemFailures.Select(f => f.ItemIdentifier).SequenceEqual(["bad-1"]) || retried.BatchItemFailures.Select(f => f.ItemIdentifier).SequenceEqual(["ok-1"]),
            $"one transient failure reports exactly that message for retry ({string.Join(",", retried.BatchItemFailures.Select(f => f.ItemIdentifier))})");
        var again = await function.HandleAsync(Notification("bad-1", key2), context);
        Require(again.BatchItemFailures.Count == 0 && (await api.UploadStatusAsync(owner, second.UploadId, default)).Status!.Status == "ready", "the retried message then succeeds");
        // The scheduled sweep entry point runs.
        await function.SweepAsync(new MemoryStream("{}"u8.ToArray()), context);
        Require(context.Log.Lines.Any(l => l.StartsWith("sweep ", StringComparison.Ordinal)), "the scheduled sweep runs and reports");
        Require(context.Log.Lines.All(l => !l.Contains("X-Amz-Signature", StringComparison.Ordinal) && !l.Contains("sig=", StringComparison.Ordinal)), "no log line carries a signature or URL");
        Pass("worker Lambda function (offline, in-memory bucket): an S3 notification for an upload makes it ready, a duplicate changes nothing; S3's test event, an unparseable body and a foreign key are acknowledged; a render job object written by the API is handled and removed, and the framing is ready; a transient storage failure reports exactly that message for retry, which then succeeds; the scheduled sweep runs; logs carry no URLs or signatures");
    }

    private static async Task Composition()
    {
        FakePublication.UseAdapter = true;
        // Off by default: nothing of the library exists.
        var off = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media());
        try
        {
            Require(off.Services.GetService<CreatorLibrary>() is null && !off.Services.GetServices<IOptionalEndpoints>().Any() && off.Services.GetService<ICreatorReferenceFence>() is null, "with CreatorLibrary:Enabled unset nothing is registered");
            using var client = off.Client("alice");
            Require((await client.GetAsync("/api/image-library")).StatusCode == System.Net.HttpStatusCode.NotFound, "and no route exists");
        }
        finally { await off.DisposeAsync(); }
        var threw = false;
        try { await using var noBucket = new ApiHost(new FakePublication(), catalog: true, settings: new Dictionary<string, string> { ["CreatorLibrary:Enabled"] = "true" }); }
        catch (Exception e) when (e.ToString().Contains("CreatorLibrary:Bucket is required")) { threw = true; }
        Require(threw, "enabled without a bucket, startup refuses");
        // Enabled, end to end with the worker function over the same bucket (MemoryS3 stands in for S3).
        var host = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media(),
            settings: new Dictionary<string, string> { ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/worker", ["CreatorLibrary:AllowedOwners"] = "alice" },
            extraServices: services =>
            {
                services.RemoveAll<Amazon.SQS.IAmazonSQS>();
                services.AddSingleton(FakeSdk<Amazon.SQS.IAmazonSQS>.Create((_, _) => new Amazon.SQS.Model.GetQueueAttributesResponse { Attributes = new() { ["ApproximateNumberOfMessages"] = "0" } }));
            });
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            Require(library.Pipeline is null && library.Signer is S3CreatorSigner && library.Queue is S3CreatorQueue && library.Limits.RequirePreload && library.Limits.Transport == CreatorTransport.Async,
                "enabled, the API composes the production-shaped library: no decoder, the S3 signer, S3 job objects, preload required");
            using var alice = host.Client("alice");
            using var guest = host.Client(null);
            var media = new S3BlobStore(host.S3.Client, "media-dev", null);
            var worker = new Function(media);
            var context = new Context();
            var bytes = Fixture("rgba.png");
            var ask = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/image-library/uploads")
            {
                Content = JsonContent.Create(new { name = "Prod", contentType = "image/png", bytes = bytes.LongLength, sha256 = PublishedAssets.Sha256Hex(bytes) }),
                Headers = { { "Idempotency-Key", "prod-1" } },
            });
            var asked = JsonNode.Parse(await ask.Content.ReadAsStringAsync())!;
            Require((int)ask.StatusCode == 202 && asked["target"]!["method"]!.GetValue<string>() == "PUT" && asked["target"]!["headers"]!["If-None-Match"]!.GetValue<string>() == "*",
                $"an ask answers 202 with an S3-style signed PUT (If-None-Match: *): {asked.ToJsonString()}");
            Require((await alice.PostAsync("/api/image-library/uploads", new ByteArrayContent(bytes))).StatusCode != System.Net.HttpStatusCode.Created, "raw-byte uploads through the API don't exist here");
            var uploadId = asked["uploadId"]!.GetValue<string>();
            // Where S3 would put the browser's bytes.
            var keyStore = new List<string>();
            var quarantine = $"quarantine/{{0}}/{uploadId}";
            var index = new List<string>();
            await foreach (var item in media.ListAllAsync("image-library/", includeMetadata: false)) index.Add(item.Name);
            var ownerHash = index.Single(n => n.EndsWith("index.json", StringComparison.Ordinal)).Split('/')[1];
            var key = string.Format(quarantine, ownerHash);
            await media.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
            Require((await worker.HandleAsync(Notification("p-1", key), context)).BatchItemFailures.Count == 0, "the worker handles the bucket's notification");
            var status = JsonNode.Parse(await alice.GetStringAsync($"/api/image-library/uploads/{uploadId}"))!;
            Require(status["status"]!.GetValue<string>() == "ready", $"the API's poll answers ready: {status.ToJsonString()}");
            var id = status["image"]!["id"]!.GetValue<string>();
            var framing = new { fit = "cover", focus = new { x = 0.5, y = 0.4 } };
            var pending = await alice.PostAsJsonAsync($"/api/image-library/{id}/variants", framing);
            Require((int)pending.StatusCode == 202, "a framing answers 202 processing (the API doesn't render)");
            var jobs = new List<string>();
            await foreach (var item in media.ListAllAsync(S3CreatorQueue.JobPrefix, includeMetadata: false)) jobs.Add(item.Name);
            Require(jobs.Count == 1 && (await worker.HandleAsync(Notification("p-2", jobs[0]), context)).BatchItemFailures.Count == 0, "its job object is handled by the worker");
            var ready = await alice.PostAsJsonAsync($"/api/image-library/{id}/variants", framing);
            var variant = JsonNode.Parse(await ready.Content.ReadAsStringAsync())!;
            Require((int)ready.StatusCode == 200 && variant["status"]!.GetValue<string>() == "ready", "then it is ready");
            var link = JsonNode.Parse(await alice.GetStringAsync($"/api/image-library/{id}/master/link"))!;
            Require(link["url"]!.GetValue<string>().StartsWith("https://", StringComparison.Ordinal) && link["sha256"]!.GetValue<string>() == status["image"]!["contentHash"]!.GetValue<string>(), "a master link is a pre-signed https URL with the master's SHA-256");
            // Publish from the preload, through the verified registry the wiring gave the library to.
            var doc = Batch3Checks.StoryGame(additions: true);
            doc["game"]!["cutaways"]![0]!["image"] = new JsonObject { ["library"] = "creator", ["id"] = id, ["fit"] = "cover", ["focus"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.4 } };
            Require((await alice.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = doc })).IsSuccessStatusCode, "the world naming the picture saves (the fence is composed)");
            var preview = JsonNode.Parse(await (await alice.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            using var published = await alice.PostAsJsonAsync("/api/worlds/publish", new { gameId = "story", operationId = "p-1", placementTicket = preview["placementTicket"]!.GetValue<string>() });
            var result = JsonNode.Parse(await published.Content.ReadAsStringAsync())!;
            Require(published.IsSuccessStatusCode, $"the world publishes from the preload: {result.ToJsonString()}");
            var manifest = JsonNode.Parse(await guest.GetStringAsync($"/assets/{result["version"]}/manifest.json"))!;
            var pinned = manifest["images"]!.AsArray().Single(i => i!["library"]!.GetValue<string>() == "creator")!["variants"]![0]!["bytesHash"]!.GetValue<string>();
            Require(pinned == variant["variant"]!["bytesHash"]!.GetValue<string>() && (await guest.GetAsync($"/assets/{result["version"]}/{pinned}")).IsSuccessStatusCode, "the player reads the creator variant from the version's copy");
            Pass("API production composition: off by default (nothing registered, no route); enabled without a bucket, startup refuses; enabled, it composes the production-shaped library (no decoder, S3 signer, S3 job objects, preload required, fence and routes), and end to end with the worker function over the same bucket an ask answers an S3-style signed PUT, the worker makes the upload ready and renders the framing from its job object, links are pre-signed https URLs, and the world publishes from the preload with the creator variant served from the version's copy");
        }
        finally { await host.DisposeAsync(); }
    }
}
