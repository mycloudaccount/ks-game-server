using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.CreatorMedia;
using Microsoft.Extensions.DependencyInjection;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 13: the production-shaped creator upload, locally (Hazel's #69 review of 39cacbf). The API never carries
// picture bytes: ask (202, a signed PUT on the storage origin), put the bytes to quarantine, the storage event wakes
// the worker, poll. Private bytes come through short-lived signed links. Checked: the signed URLs' strictness, the
// quota an asked-for upload holds, exact length and SHA-256, terminal rejections, duplicate, early and racing events,
// expiry and a sweep that is safe against concurrent writes, asynchronous variants, owner isolation, publish from a
// preload only, and that the signing secret never appears anywhere. The inline path (batch 12) stays the regression.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch13
internal static class Batch13Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch13 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch13: " + text); }
    private const string Lib = "/api/image-library";
    private static readonly List<string> Seen = [];

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(FixtureDir, name));
    private static string FixtureDir
    {
        get
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                    if (File.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures", "manifest.json")))
                        return Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures");
            throw new InvalidDataException("FAIL batch13: creator-fixtures not found");
        }
    }

    private static readonly List<CreatorStorage> Storages = [];

    private static ApiHost Host(CreatorLibraryOptions? options = null, bool worker = false)
    {
        var host = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media(), creatorLibrary: true,
            creatorOptions: options ?? new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true }, creatorWorker: worker);
        Storages.Add(host.Services.GetRequiredService<CreatorStorage>());
        return host;
    }

    private static async Task<(int Status, JsonNode Body, HttpResponseMessage Response)> Send(HttpClient client, HttpMethod method, string path, object? json = null, string? key = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = JsonContent.Create(json);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        lock (Seen) Seen.Add(text + " " + string.Join(";", response.Headers.Select(h => h.Key + "=" + string.Join(",", h.Value))));
        return ((int)response.StatusCode, text.Length == 0 || !text.TrimStart().StartsWith('{') ? new JsonObject() : JsonNode.Parse(text)!, response);
    }

    private static object Ask(byte[] bytes, string type, string name) => new { name, contentType = type, bytes = bytes.LongLength, sha256 = PublishedAssets.Sha256Hex(bytes) };

    /// <summary>The browser's PUT to the signed target: no credentials, only the headers the target names.</summary>
    private static async Task<int> Put(HttpClient storage, JsonNode target, byte[] bytes, Action<HttpRequestMessage>? tamper = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, target["url"]!.GetValue<string>()) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(target["headers"]!["Content-Type"]!.GetValue<string>());
        request.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", target["headers"]!["x-amz-checksum-sha256"]!.GetValue<string>());
        tamper?.Invoke(request);
        using var response = await storage.SendAsync(request);
        return (int)response.StatusCode;
    }

    /// <summary>The same target with its URL changed (the URL itself, not its JSON spelling).</summary>
    private static JsonNode WithUrl(JsonNode target, Func<string, string> change)
    {
        var copy = JsonNode.Parse(target.ToJsonString())!;
        var url = target["url"]!.GetValue<string>();
        var changed = change(url);
        Require(changed != url, "the tampered URL differs");
        copy["url"] = changed;
        return copy;
    }

    private static async Task<string> Deliver(CreatorLibrary library, CreatorStorage storage)
    {
        Require(storage.ObjectCreated.Reader.TryRead(out var key), "a storage event is waiting");
        return await library.ProcessUploadAsync(key!, default);
    }

    private static async Task<JsonNode> UploadReady(HttpClient owner, HttpClient storage, CreatorLibrary library, CreatorStorage events, byte[] bytes, string name)
    {
        var asked = await Send(owner, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", name), Guid.NewGuid().ToString("N"));
        Require(asked.Status == 202, $"{name} is asked for (202), got {asked.Status} {asked.Body.ToJsonString()}");
        Require(await Put(storage, asked.Body["target"]!, bytes) == 200, $"{name}'s bytes are put");
        var outcome = await Deliver(library, events);
        Require(outcome == "ready", $"{name} is processed: {outcome}");
        var status = await Send(owner, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}");
        return status.Body["image"]!;
    }

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        await Flow();
        await Strict();
        await HeldQuota();
        await Rejections();
        await Events();
        await Sweep();
        await Variants();
        await Publish();
        await Replays();
        await Recovery();
        await StaleAttempt();
        await Bounds();
        await LostEvents();
        Secret();
        Console.WriteLine($"BATCH13 ALL PASS ({passed})");
    }

    

    private static async Task Flow()
    {
        var host = Host();
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var bob = host.Client("bob");
            using var browser = host.Client(null);
            var bytes = Fixture("rgb.png");
            var asked = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Forest gate"), "flow-1");
            var target = asked.Body["target"]!;
            var url = new Uri(target["url"]!.GetValue<string>());
            Require(asked.Status == 202 && asked.Body["status"]!.GetValue<string>() == "pending" && System.Text.RegularExpressions.Regex.IsMatch(asked.Body["uploadId"]!.GetValue<string>(), "^up-[a-z0-9]{20}$")
                && target["method"]!.GetValue<string>() == "PUT" && url.Authority == "storage.local" && url.AbsolutePath.StartsWith("/_storage/quarantine/"),
                $"asking answers 202 pending with a signed PUT on the storage origin: {asked.Body.ToJsonString()}");
            Require(!asked.Body.ToJsonString().Contains("null"), "absent fields are left out, not null");
            var pending = await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}");
            Require(pending.Body["status"]!.GetValue<string>() == "pending" && pending.Body["image"] is null, "before its bytes arrive the upload is pending");
            Require(await Put(browser, target, bytes) == 200, "the browser puts the bytes to the storage origin, with no session");
            Require((await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}")).Body["status"]!.GetValue<string>() == "pending", "and until the worker runs it is still pending");
            Require(await Deliver(library, storage) == "ready", "the storage event makes it ready");
            var done = await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}");
            var image = done.Body["image"]!;
            Require(done.Body["status"]!.GetValue<string>() == "ready" && image["master"]!["w"]!.GetValue<int>() == 64 && image["name"]!.GetValue<string>() == "Forest gate", $"the poll answers ready with the picture: {done.Body.ToJsonString()}");
            Require((await Send(alice, HttpMethod.Get, Lib)).Body["images"]!.AsArray().Count == 1, "and it is in the library");
            var quarantined = new List<string>();
            await foreach (var item in new S3BlobStore(host.S3.Client, "fake-image-library", null).ListAllAsync("quarantine/", includeMetadata: false)) quarantined.Add(item.Name);
            Require(quarantined.Count == 0, "the quarantined object is gone");
            // Private bytes: a short-lived signed link, not the bytes and not a redirect.
            var id = image["id"]!.GetValue<string>();
            Require((await Send(alice, HttpMethod.Get, $"{Lib}/{id}/master")).Status == 404, "the inline bytes route isn't there in this transport");
            var link = (await Send(alice, HttpMethod.Get, $"{Lib}/{id}/master/link")).Body;
            var linkUrl = new Uri(link["url"]!.GetValue<string>());
            using var got = await browser.GetAsync(linkUrl);
            var master = await got.Content.ReadAsByteArrayAsync();
            Require(got.IsSuccessStatusCode && linkUrl.Authority == "storage.local" && PublishedAssets.Sha256Hex(master) == image["contentHash"]!.GetValue<string>() && master.Length == link["bytes"]!.GetValue<long>()
                && link["sha256"]!.GetValue<string>() == image["contentHash"]!.GetValue<string>() && got.Headers.CacheControl?.NoStore == true && got.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff"
                && !got.Headers.Contains("Access-Control-Allow-Credentials"),
                "the owner's link reads the master from the storage origin: exact length and SHA-256, no-store, nosniff, never with credentials");
            Require((await browser.GetAsync(linkUrl.ToString().Replace("http://storage.local", "http://localhost"))).StatusCode == HttpStatusCode.NotFound, "the same link on the API's origin is nothing");
            Require((await Send(bob, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}")).Status == 404 && (await Send(bob, HttpMethod.Get, $"{Lib}/{id}/master/link")).Status == 404
                && (await Send(bob, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "contain" })).Status == 404, "another owner can't poll the upload, link its bytes or frame it (404)");
            Require((await Send(browser, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "x"), "anon")).Status == 401, "signed out, asking is 401");
            Pass("production-shaped upload: asking answers 202 pending with a signed PUT on the storage origin (no picture bytes through the API, no null fields); the browser puts the bytes there without a session; the upload stays pending until the storage event runs the worker, then the poll answers ready with the picture and the quarantined object is gone; private bytes come only through a short-lived signed link on the storage origin (exact length and SHA-256, no-store, nosniff, no credentials), not on the API origin; another owner gets 404 and signed out is 401");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Strict()
    {
        var host = Host(new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true, LinkTtl = TimeSpan.FromSeconds(3) });
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            var bytes = Fixture("rgb.png");
            var asked = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Strict"), "strict-1");
            var target = asked.Body["target"]!;
            var url = target["url"]!.GetValue<string>();
            var other = Fixture("rgba.png");
            var refusals = new (string Name, Func<Task<int>> Put, int Expect)[]
            {
                ("other bytes", () => Put(browser, target, other), 403),
                ("one byte short", () => Put(browser, target, bytes[..^1]), 403),
                ("the same length, other content", () => Put(browser, target, bytes.Select((b, i) => i == 100 ? (byte)(b ^ 1) : b).ToArray()), 400),
                ("another type", () => Put(browser, target, bytes, r => r.Content!.Headers.ContentType = new MediaTypeHeaderValue("image/webp")), 403),
                ("another checksum header", () => Put(browser, target, bytes, r => { r.Headers.Remove("x-amz-checksum-sha256"); r.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", Convert.ToBase64String(new byte[32])); }), 403),
                ("a changed signature", () => Put(browser, WithUrl(target, u => u[..^6] + "000000"), bytes), 403),
                ("a longer expiry", () => Put(browser, WithUrl(target, u => u.Replace("&exp=", "&exp=9")), bytes), 403),
                ("another object key", () => Put(browser, WithUrl(target, u => u.Replace("/_storage/quarantine/", "/_storage/quarantine/x")), bytes), 403),
                ("the API's origin", () => Put(browser, WithUrl(target, u => u.Replace("http://storage.local", "http://localhost")), bytes), 404),
            };
            foreach (var (name, put, expect) in refusals) Require(await put() == expect, $"a PUT with {name} is refused ({expect})");
            Require(!storage.ObjectCreated.Reader.TryRead(out _), "no refused PUT reached the worker");
            // A signed GET can't be bent to another object, the index, or past its expiry.
            Require(await Put(browser, target, bytes) == 200 && await Deliver(library, storage) == "ready", "the exact PUT is accepted and processed");
            var image = (await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}")).Body["image"]!;
            var link = (await Send(alice, HttpMethod.Get, $"{Lib}/{image["id"]}/thumbnail/link")).Body["url"]!.GetValue<string>();
            Require((await browser.GetAsync(link.Replace("/thumbnail.webp", "/master.webp"))).StatusCode == HttpStatusCode.Forbidden, "a thumbnail link doesn't read the master");
            Require((await browser.GetAsync(link.Replace($"/{image["id"]}/thumbnail.webp", "/index.json"))).StatusCode == HttpStatusCode.Forbidden, "nor the owner's index");
            Require((await browser.GetAsync(link)).IsSuccessStatusCode, "the link itself reads");
            await Task.Delay(4100);
            Require((await browser.GetAsync(link)).StatusCode == HttpStatusCode.Forbidden, "after its lifetime the link is refused");
            Pass($"signed URLs are exact: a PUT with {refusals.Length} kinds of difference (other bytes, short, same length other content, another type, another checksum, a changed signature, a stretched expiry, another key, the API's origin) is refused and never reaches the worker; a GET link reads only its own object (not the master, not the index) and only within its lifetime");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task HeldQuota()
    {
        var host = Host(new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true, MaxImages = 3 });
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            var asks = new List<JsonNode>();
            var gif = Fixture("anim.gif");
            asks.Add((await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(gif, "image/png", "Gif"), "q-0")).Body);
            for (var i = 1; i < 3; i++) asks.Add((await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgb.png"), "image/png", $"P{i}"), $"q-{i}")).Body);
            var fourth = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", "P3"), "q-3");
            Require(fourth.Status == 409 && fourth.Body["code"]!.GetValue<string>() == "quota", $"three asked-for uploads hold the 3-picture quota, so a fourth is refused: {fourth.Body.ToJsonString()}");
            // Concurrent asks can't pass the quota either.
            var racing = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", $"R{i}"), $"race-{i}")));
            Require(racing.All(r => r.Status == 409), "and neither can six concurrent ones");
            // Same key and request replay; a different request under the key is refused.
            var replay = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgb.png"), "image/png", "P1"), "q-1");
            Require(replay.Status == 202 && replay.Body["uploadId"]!.ToString() == asks[1]["uploadId"]!.ToString() && replay.Response.Headers.Contains("Idempotent-Replayed"), "the same key and request replay the same upload");
            Require((await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", "P1"), "q-1")).Body["code"]!.GetValue<string>() == "idempotency-conflict", "a different request under the key is idempotency-conflict");
            // A rejected upload gives its place back.
            Require(await Put(browser, asks[0]["target"]!, gif) == 200 && (await Deliver(library, storage)).StartsWith("rejected: unsupported"), "the GIF is rejected by the worker");
            Require((await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", "P3"), "q-3b")).Status == 202, "and its place is free again");
            Pass("held quota: asked-for uploads hold their place, so a fourth against a 3-picture quota is refused, as are six concurrent asks; the same key and request replay the same upload (Idempotent-Replayed), a different request under it is idempotency-conflict; a rejected upload gives its place back");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Rejections()
    {
        var host = Host();
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            var store = new S3BlobStore(host.S3.Client, "fake-image-library", null);
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            async Task<JsonNode> Rejected(byte[] declared, string type, byte[]? actual, string name)
            {
                var asked = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(declared, type, name), "rj-" + name);
                var target = asked.Body["target"]!;
                if (actual is null) Require(await Put(browser, target, declared) == 200, $"{name}: the bytes are put");
                else
                {
                    // A bucket that accepted other bytes under the key (the worker must not trust the upload path).
                    var key = Uri.UnescapeDataString(new Uri(target["url"]!.GetValue<string>()).AbsolutePath["/_storage/".Length..]);
                    await store.UploadAsync(key, new MemoryStream(actual), new BlobWriteOptions(type), default);
                    await storage.ObjectCreated.Writer.WriteAsync(key);
                }
                var outcome = await Deliver(library, storage);
                Require(outcome.StartsWith("rejected:"), $"{name} is rejected: {outcome}");
                return (await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}")).Body;
            }
            var integrity = await Rejected(Fixture("rgb.png"), "image/png", Fixture("rgba.png"), "swapped");
            var unsupported = await Rejected(Fixture("anim.gif"), "image/png", null, "gif");
            var damaged = await Rejected(Fixture("truncated.png"), "image/png", null, "truncated");
            var mislabelled = await Rejected(Fixture("rgb.png"), "image/webp", null, "mislabelled");
            var animated = await Rejected(Fixture("anim.webp"), "image/webp", null, "animated");
            foreach (var (body, code) in new[] { (integrity, "integrity"), (unsupported, "unsupported"), (damaged, "damaged"), (mislabelled, "unsupported"), (animated, "animated") })
                Require(body["status"]!.GetValue<string>() == "rejected" && body["code"]!.GetValue<string>() == code && body["message"]!.GetValue<string>().Length > 0 && body["image"] is null,
                    $"the poll answers rejected with {code} and a message: {body.ToJsonString()}");
            var stored = new List<string>();
            await foreach (var item in store.ListAllAsync("", includeMetadata: false)) if (!item.Name.EndsWith("index.json")) stored.Add(item.Name);
            Require(stored.Count == 0 && (await Send(alice, HttpMethod.Get, Lib)).Body["images"]!.AsArray().Count == 0, $"no rejected upload left a record, a picture byte or a quarantined object ({string.Join(",", stored)})");
            Pass("terminal rejections: bytes that differ from the declared length and SHA-256 (integrity), a GIF, a truncated PNG, PNG bytes declared as WebP and an animated WebP are each rejected by the worker; the poll answers rejected with the contract's code and a message; nothing is left behind (no record, no picture bytes, no quarantined object)");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Events()
    {
        var host = Host();
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            var bytes = Fixture("rgba.png");
            var asked = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Events"), "ev-1");
            var target = asked.Body["target"]!;
            var key = Uri.UnescapeDataString(new Uri(target["url"]!.GetValue<string>()).AbsolutePath["/_storage/".Length..]);
            // An event before the bytes (out of order): the upload waits for them.
            Require(await library.ProcessUploadAsync(key, default) == "ignored: no object yet", "an event before the bytes leaves the upload waiting");
            Require((await Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}")).Body["status"]!.GetValue<string>() == "pending", "still pending");
            Require(await Put(browser, target, bytes) == 200, "the bytes arrive");
            Require(storage.ObjectCreated.Reader.TryRead(out var evt) && evt == key, "their event is the same key");
            // The event delivered four times at once, then twice more late: one picture.
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => library.ProcessUploadAsync(key, default))));
            var late = new[] { await library.ProcessUploadAsync(key, default), await library.ProcessUploadAsync(key, default) };
            Require(outcomes.Count(o => o == "ready") == 1 && outcomes.Concat(late).Count(o => o.StartsWith("ignored")) == 5, $"four concurrent and two late deliveries make the picture once: {string.Join(" | ", outcomes.Concat(late))}");
            Require((await Send(alice, HttpMethod.Get, Lib)).Body["images"]!.AsArray().Count == 1, "exactly one picture");
            Require(await library.ProcessUploadAsync("quarantine/" + new string('a', 32) + "/up-" + new string('b', 20), default) == "ignored: unknown upload"
                && await library.ProcessUploadAsync("image-library/x/index.json", default) == "ignored: not an upload key", "events for unknown uploads or other keys are ignored");
            // A PUT repeated after processing (a browser retry) only re-delivers an event, which finds the upload finished.
            Require(await Put(browser, target, bytes) == 200 && (await Deliver(library, storage)).StartsWith("ignored"), "a repeated PUT after processing changes nothing");
            Require((await Send(alice, HttpMethod.Get, Lib)).Body["images"]!.AsArray().Count == 1, "still one picture");
            Pass("events: one before the bytes leaves the upload waiting (out of order); four concurrent and two late deliveries of the same event make the picture exactly once; events for unknown uploads or other keys are ignored; a browser's repeated PUT after processing finds the upload finished and changes nothing");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Sweep()
    {
        // Directly on the library (the owner known), with short lifetimes.
        var s3 = new CatalogWriterChecks.RecordingS3();
        var store = new S3BlobStore(s3.Client, "sweep-lib", null);
        var storage = new CreatorStorage("http://storage.local");
        Storages.Add(storage);
        var library = new CreatorLibrary(store, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [],
            new CreatorLibraryOptions { Transport = CreatorTransport.Async, UploadTtl = TimeSpan.FromMilliseconds(600), FinishedKept = TimeSpan.FromMilliseconds(1) }) { Storage = storage, Pipeline = new SkiaCreatorPipeline() };
        const string owner = "sweep-owner";
        var hash = CreatorLibrary.OwnerHash(owner);
        static string KeyOf(BeginUploadDto u) => Uri.UnescapeDataString(new Uri(u.Target.Url).AbsolutePath["/_storage/".Length..]);
        var bytes = Fixture("rgb.png");
        var sha = PublishedAssets.Sha256Hex(bytes);
        // Never arrives; arrives too late; arrives in time.
        var (never, _, _) = await library.BeginUploadAsync(owner, "Never", "image/png", bytes.Length, sha, "s-1", default);
        var (late, _, _) = await library.BeginUploadAsync(owner, "Late", "image/png", bytes.Length, sha, "s-2", default);
        var (fine, _, _) = await library.BeginUploadAsync(owner, "Fine", "image/png", bytes.Length, sha, "s-3", default);
        await store.UploadAsync(KeyOf(fine!), new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        // A sweep racing the worker's commit, over and over, never takes the bytes of the upload it is committing.
        using var stop = new CancellationTokenSource();
        var sweeps = 0;
        var racer = Task.Run(async () => { while (!stop.IsCancellationRequested) { await library.SweepAsync(owner, default); sweeps++; } });
        var outcome = await library.ProcessUploadAsync(KeyOf(fine!), default);
        stop.Cancel();
        await racer;
        var (status, _) = await library.UploadStatusAsync(owner, fine!.UploadId, default);
        var image = status!.Image!;
        Require(outcome == "ready" && (await store.DownloadAsync($"image-library/{hash}/{image.Id}/master.webp", default)) is not null && (await store.DownloadAsync($"image-library/{hash}/{image.Id}/thumbnail.webp", default)) is not null,
            $"{sweeps} sweeps racing the worker's commit left the committed picture's bytes ({outcome})");
        await Task.Delay(700);
        await store.UploadAsync(KeyOf(late!), new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        // A stray object no record names (a crash between writing and committing), and one under the committed picture.
        await store.UploadAsync($"image-library/{hash}/img-{new string('q', 20)}/master.webp", new MemoryStream(bytes), new BlobWriteOptions("image/webp"), default);
        await store.UploadAsync($"image-library/{hash}/{image.Id}/variants/{new string('e', 64)}.webp", new MemoryStream(bytes), new BlobWriteOptions("image/webp"), default);
        var report = await library.SweepAsync(owner, default);
        var (neverStatus, _) = await library.UploadStatusAsync(owner, never!.UploadId, default);
        Require(report.Expired == 2 && neverStatus is null or { Status: "rejected", Code: "expired" }, $"the two uploads that didn't finish in time are expired ({report})");
        Require(report.QuarantineDeleted == 1 && report.OrphansDeleted == 2, $"the late arrival's quarantined object and the two stray objects are deleted ({report})");
        Require(await library.ProcessUploadAsync(KeyOf(late!), default) is var lateOutcome && lateOutcome.StartsWith("ignored"), $"a late event for an expired upload does nothing ({lateOutcome})");
        Require((await store.DownloadAsync($"image-library/{hash}/{image.Id}/master.webp", default)) is not null && (await library.ListAsync(owner, default)).Images.Count == 1, "the committed picture is untouched");
        var again = await library.SweepAsync(owner, default);
        Require(again.Expired == 0 && again.OrphansDeleted == 0 && again.QuarantineDeleted == 0, $"a second sweep has nothing to do ({again})");
        Pass($"expiry and cleanup: uploads that never arrived or arrived late are expired, the late arrival's quarantined object and stray objects (an uncommitted master, an unrecorded variant) are deleted, and a late event for an expired upload does nothing; {sweeps} sweeps racing the worker's commit never took the committed picture's bytes, because each delete re-reads the index and a running upload names its own; a second sweep finds nothing");
    }

    private static async Task Variants()
    {
        var host = Host();
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            var image = await UploadReady(alice, browser, library, storage, Fixture("rgb.png"), "Framed");
            var id = image["id"]!.GetValue<string>();
            var asked = await Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } });
            var key = $"v1:{image["contentHash"]}:cover:0.50,0.40:1600x900";
            Require(asked.Status == 202 && asked.Body["status"]!.GetValue<string>() == "processing" && asked.Body["key"]!.GetValue<string>() == key && asked.Body["variant"] is null
                && asked.Response.Headers.ETag?.Tag == $"\"{asked.Body["revision"]}\"", $"asking for a framing answers 202 processing with the key and the revision: {asked.Body.ToJsonString()}");
            Require((await Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } })).Status == 202, "asking again is the poll: still processing");
            Require(storage.VariantJobs.Reader.TryRead(out var job) && !storage.VariantJobs.Reader.TryRead(out _), "exactly one render job is queued");
            Require(await library.ProcessVariantAsync(job.Folder, job.ImageId, job.Key, default) == "ready", "the worker renders it");
            var ready = await Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } });
            var current = (await Send(alice, HttpMethod.Get, $"{Lib}/{id}")).Body["revision"]!.GetValue<string>();
            Require(ready.Status == 200 && ready.Body["status"]!.GetValue<string>() == "ready" && ready.Body["variant"]!["w"]!.GetValue<int>() == 1600 && ready.Body["revision"]!.GetValue<string>() == current,
                "then it answers 200 ready with the variant and the picture's current revision");
            var link = (await Send(alice, HttpMethod.Get, $"{Lib}/{id}/variants/{Uri.EscapeDataString(key)}/link")).Body;
            using (var bytes = await browser.GetAsync(link["url"]!.GetValue<string>()))
                Require(bytes.IsSuccessStatusCode && PublishedAssets.Sha256Hex(await bytes.Content.ReadAsByteArrayAsync()) == ready.Body["variant"]!["bytesHash"]!.GetValue<string>(), "its link reads exactly its bytes");
            // Pending framings count toward the 16.
            for (var i = 1; i < 16; i++) Require((await Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = i / 100.0, y = 0.5 } })).Status == 202, $"pending framing {i + 1}");
            Require((await Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "contain" })).Body["code"]!.GetValue<string>() == "variant-limit", "a 17th framing, with 15 still pending, is variant-limit");
            while (storage.VariantJobs.Reader.TryRead(out var next)) await library.ProcessVariantAsync(next.Folder, next.ImageId, next.Key, default);
            // A framing that can't be rendered is answered once with its code.
            var thin = await UploadReady(alice, browser, library, storage, Fixture("thin-wide.png"), "Thin");
            Require((await Send(alice, HttpMethod.Post, $"{Lib}/{thin["id"]}/variants", new { fit = "contain" })).Status == 202, "contain of an 8000x1 picture is accepted for rendering");
            Require(storage.VariantJobs.Reader.TryRead(out var thinJob) && (await library.ProcessVariantAsync(thinJob.Folder, thinJob.ImageId, thinJob.Key, default)) == "failed: bad-framing", "the worker can't render it");
            var failed = await Send(alice, HttpMethod.Post, $"{Lib}/{thin["id"]}/variants", new { fit = "contain" });
            Require(failed.Status == 422 && failed.Body["code"]!.GetValue<string>() == "bad-framing", $"the next poll answers 422 bad-framing: {failed.Body.ToJsonString()}");
            Pass("asynchronous variants: asking answers 202 processing with the canonical key, the revision and its ETag; asking again is the poll; one render job is queued; after the worker renders it the answer is 200 ready with the variant and the picture's current revision, and its signed link reads exactly its bytes; pending framings count toward the 16 (variant-limit); a framing the worker can't render (contain of 8000x1) is answered on the next poll with 422 bad-framing");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Publish()
    {
        // The background worker on, as in a deployment; publish only from a preload.
        var host = Host(worker: true);
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            async Task<JsonNode> Poll(Func<Task<(int Status, JsonNode Body, HttpResponseMessage Response)>> ask, Func<JsonNode, bool> done)
            {
                for (var i = 0; i < 200; i++)
                {
                    var (_, body, _) = await ask();
                    if (done(body)) return body;
                    await Task.Delay(25);
                }
                throw new InvalidDataException("FAIL batch13: the worker didn't finish");
            }
            var bytes = Fixture("rgba.png");
            var asked = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Published"), "pub-1");
            Require(await Put(browser, asked.Body["target"]!, bytes) == 200, "the bytes are put");
            var image = (await Poll(() => Send(alice, HttpMethod.Get, $"{Lib}/uploads/{asked.Body["uploadId"]}"), b => b["status"]!.GetValue<string>() == "ready"))["image"]!;
            var id = image["id"]!.GetValue<string>();
            var variant = await Poll(() => Send(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } }), b => b["status"]?.GetValue<string>() == "ready");
            var doc = Batch3Checks.StoryGame(additions: true);
            doc["game"]!["cutaways"]![0]!["image"] = new JsonObject { ["library"] = "creator", ["id"] = id, ["fit"] = "cover", ["focus"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.4 } };
            using (var save = await alice.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = doc }))
                Require(save.IsSuccessStatusCode, $"the world naming the picture saves ({(int)save.StatusCode})");
            using var previewed = await alice.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } });
            var previewText = await previewed.Content.ReadAsStringAsync();
            Require(previewed.IsSuccessStatusCode, $"the preview reads the picture from the preload ({(int)previewed.StatusCode}): {previewText}");
            var preview = JsonNode.Parse(previewText)!;
            using var published = await alice.PostAsJsonAsync("/api/worlds/publish", new { gameId = "story", operationId = "p-1", placementTicket = preview["placementTicket"]!.GetValue<string>() });
            var result = JsonNode.Parse(await published.Content.ReadAsStringAsync())!;
            Require(published.IsSuccessStatusCode, $"the world publishes from the preload: {result.ToJsonString()}");
            var version = result["version"]!.GetValue<string>();
            var payload = JsonNode.Parse(await (await browser.GetAsync($"/assets/{version}/manifest.json")).Content.ReadAsStringAsync())!;
            var entry = payload["images"]!.AsArray().Single(i => i!["library"]!.GetValue<string>() == "creator")!["variants"]![0]!;
            using var body = await browser.GetAsync($"/assets/{version}/{entry["bytesHash"]}");
            Require(body.IsSuccessStatusCode && entry["bytesHash"]!.GetValue<string>() == variant["variant"]!["bytesHash"]!.GetValue<string>(), "a player reads the creator variant from the version's own copy");
            // Without a preload the resolver refuses rather than waiting on storage; a preload serves only its owner.
            var (none, why) = library.Resolve("anyone", id, "cover", 0.5, 0.4);
            Require(none is null && why!.Contains("wasn't read before publishing"), $"outside a preload the resolver refuses instead of blocking: {why}");
            var preload = await library.PreloadAsync("someone-else", System.Text.Json.JsonDocument.Parse(doc.ToJsonString()).RootElement, default);
            KingdomStackServer.Api.Publishing.CreatorPreloadScope.Current.Value = preload;
            try { Require(library.Resolve("someone-else", id, "cover", 0.5, 0.4).Variant is null, "another owner's preload holds none of this owner's pictures"); }
            finally { KingdomStackServer.Api.Publishing.CreatorPreloadScope.Current.Value = null; }
            var worker = host.Services.GetRequiredService<CreatorWorker>();
            Pass($"publish from a preload: with the worker running in the background, an upload and its framing finish by polling; the world naming the picture publishes, the publish endpoint having read the variant first, and a player reads it from the version's own copy; outside a preload the resolver refuses instead of waiting on storage; a preload holds only its owner's pictures (worker outcomes: {string.Join(", ", worker.Outcomes.Distinct())})");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Replays()
    {
        var host = Host(new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true, UploadTtl = TimeSpan.FromSeconds(3) });
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var browser = host.Client(null);
            var bytes = Fixture("rgb.png");
            var first = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Replay"), "rp-1");
            var pending = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Replay"), "rp-1");
            Require(pending.Status == 202 && pending.Body["target"] is not null && pending.Body["uploadId"]!.ToString() == first.Body["uploadId"]!.ToString()
                && pending.Body["expiresAt"]!.ToString() == first.Body["expiresAt"]!.ToString(), "while it waits for its bytes, a replay re-signs within the same lifetime");
            Require(await Put(browser, first.Body["target"]!, bytes) == 200 && await Put(browser, first.Body["target"]!, bytes) == 412, "a second PUT before processing is 412: it never overwrites");
            Require(await Deliver(library, storage) == "ready", "the upload is processed");
            var ready = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(bytes, "image/png", "Replay"), "rp-1");
            Require(ready.Status == 200 && ready.Body["status"]!.GetValue<string>() == "ready" && ready.Body["target"] is null && ready.Body["image"]?["id"] is not null,
                $"after processing, a replay answers 200 ready with the picture and no target: {ready.Body.ToJsonString()}");
            // The old target still has lifetime left, but its upload is finished: the bytes it writes are never used.
            Require(await Put(browser, first.Body["target"]!, bytes) == 200 && (await Deliver(library, storage)).StartsWith("ignored"), "a PUT through the old target after processing is ignored by the worker");
            Require((await Send(alice, HttpMethod.Get, Lib)).Body["images"]!.AsArray().Count == 1, "and no second picture appears");
            var gif = Fixture("anim.gif");
            var bad = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(gif, "image/png", "Bad"), "rp-2");
            Require(await Put(browser, bad.Body["target"]!, gif) == 200 && (await Deliver(library, storage)).StartsWith("rejected"), "a GIF is rejected");
            var rejected = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(gif, "image/png", "Bad"), "rp-2");
            Require(rejected.Status == 200 && rejected.Body["status"]!.GetValue<string>() == "rejected" && rejected.Body["code"]!.GetValue<string>() == "unsupported" && rejected.Body["target"] is null, "a replay of a rejected upload answers its code, no target");
            var late = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", "Late"), "rp-3");
            await Task.Delay(3200);
            var expired = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgba.png"), "image/png", "Late"), "rp-3");
            Require(expired.Status == 200 && expired.Body["status"]!.GetValue<string>() == "rejected" && expired.Body["code"]!.GetValue<string>() == "expired" && expired.Body["target"] is null,
                $"a replay past the upload's lifetime finds it expired and is never re-signed: {expired.Body.ToJsonString()}");
            Require(await Put(browser, late.Body["target"]!, Fixture("rgba.png")) == 403, "and its old target no longer signs");
            Pass("replays answer the upload as it is: re-signed within the same lifetime while it waits for its bytes; 200 ready with the picture and no target once processed (a PUT through the old target is then ignored, no second picture); 200 rejected with its code and no target; expired, never re-signed, past its lifetime (its old target is refused). A second PUT before processing is 412: quarantine is never overwritten");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Recovery()
    {
        var host = Host();
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var bob = host.Client("bob");
            using var browser = host.Client(null);
            var waiting = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Fixture("rgb.png"), "image/png", "Waiting"), "rc-1");
            var gif = Fixture("anim.gif");
            var bad = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(gif, "image/png", "Bad"), "rc-2");
            Require(await Put(browser, bad.Body["target"]!, gif) == 200 && (await Deliver(library, storage)).StartsWith("rejected"), "one upload is rejected");
            await UploadReady(alice, browser, library, storage, Fixture("rgba.png"), "Done");
            var list = (await Send(alice, HttpMethod.Get, $"{Lib}/uploads")).Body["uploads"]!.AsArray();
            Require(list.Count == 2 && list.Any(u => u!["name"]!.GetValue<string>() == "Waiting" && u["status"]!.GetValue<string>() == "pending" && u["target"] is null)
                && list.Any(u => u!["name"]!.GetValue<string>() == "Bad" && u["status"]!.GetValue<string>() == "rejected" && u["code"]!.GetValue<string>() == "unsupported"),
                $"after a reload the owner's pending and rejected uploads are listed (no targets; finished ones are in the library): {list.ToJsonString()}");
            Require((await Send(bob, HttpMethod.Get, $"{Lib}/uploads")).Body["uploads"]!.AsArray().Count == 0, "another owner sees none of them");
            Require((await Send(bob, HttpMethod.Delete, $"{Lib}/uploads/{bad.Body["uploadId"]}")).Status == 404, "nor can dismiss them");
            Require((await Send(alice, HttpMethod.Delete, $"{Lib}/uploads/{waiting.Body["uploadId"]}")).Status == 409, "an upload under way can't be dismissed");
            Require((await Send(alice, HttpMethod.Delete, $"{Lib}/uploads/{bad.Body["uploadId"]}")).Status == 204, "a rejected one is dismissed");
            Require((await Send(alice, HttpMethod.Get, $"{Lib}/uploads")).Body["uploads"]!.AsArray().Count == 1 && (await Send(alice, HttpMethod.Delete, $"{Lib}/uploads/{bad.Body["uploadId"]}")).Status == 404, "and is gone");
            Pass("recovery after a reload: GET /uploads lists the owner's pending and rejected uploads (with codes, never targets; finished ones are in the library); another owner sees and dismisses none; an upload under way can't be dismissed (409); a rejected one is dismissed (204) and is gone");
        }
        finally { await host.DisposeAsync(); }
    }

    private static (CreatorLibrary Library, CreatorStorage Storage, S3BlobStore Store) Direct(CreatorLibraryOptions options)
    {
        var s3 = new CatalogWriterChecks.RecordingS3();
        var store = new S3BlobStore(s3.Client, "direct-lib", null);
        var storage = new CreatorStorage("http://storage.local");
        Storages.Add(storage);
        return (new CreatorLibrary(store, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [], options) { Storage = storage, Pipeline = new SkiaCreatorPipeline() }, storage, store);
    }

    private static string KeyOf(BeginUploadDto u) => Uri.UnescapeDataString(new Uri(u.Target!.Url).AbsolutePath["/_storage/".Length..]);

    private static async Task StaleAttempt()
    {
        var (library, _, store) = Direct(new CreatorLibraryOptions { Transport = CreatorTransport.Async, ProcessingLease = TimeSpan.FromMilliseconds(300) });
        const string owner = "stale-owner";
        var bytes = Fixture("rgba.png");
        var (upload, _, _) = await library.BeginUploadAsync(owner, "Stale", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "st-1", default);
        await store.UploadAsync(KeyOf(upload!), new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        // The first attempt stalls after reading its bytes; its lease runs out and a second attempt finishes the upload.
        var stall = new TaskCompletionSource();
        var calls = 0;
        library.BeforeCommit = _ => Interlocked.Increment(ref calls) == 1 ? stall.Task : Task.CompletedTask;
        var stale = library.ProcessUploadAsync(KeyOf(upload!), default);
        while (calls == 0) await Task.Delay(10);
        await Task.Delay(400);
        var second = await library.ProcessUploadAsync(KeyOf(upload!), default);
        Require(second == "ready", $"after the stalled attempt's lease, a second attempt takes over and finishes ({second})");
        var (status, _) = await library.UploadStatusAsync(owner, upload!.UploadId, default);
        var id = status!.Image!.Id;
        stall.SetResult();
        var first = await stale;
        Require(first.StartsWith("lost"), $"the stalled attempt finds the upload no longer its own ({first})");
        var hash = CreatorLibrary.OwnerHash(owner);
        Require((await store.DownloadAsync($"image-library/{hash}/{id}/master.webp", default)) is not null && (await store.DownloadAsync($"image-library/{hash}/{id}/thumbnail.webp", default)) is not null,
            "and deletes nothing of the picture the second attempt committed");
        var (link, _) = await library.LinkAsync(owner, id, "master", null, default);
        Require(link is not null && (await library.ListAsync(owner, default)).Images.Count == 1, "which stays whole and linkable");
        library.BeforeCommit = null;
        Pass("fenced cleanup: an attempt that stalls past its 300 ms processing lease is overtaken by a second attempt, which commits; when the stale attempt resumes it finds the upload no longer its own and deletes nothing (not the quarantined object, not the committed master or thumbnail it shares paths with)");
    }

    private static async Task Bounds()
    {
        var host = Host(new CreatorLibraryOptions { Transport = CreatorTransport.Async, RequirePreload = true, MaxActiveUploads = 3, MaxPendingBytes = 40_000, MaxBacklog = 8 });
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var storage = host.Services.GetRequiredService<CreatorStorage>();
            using var alice = host.Client("alice");
            using var carol = host.Client("carol");
            using var browser = host.Client(null);
            var small = Fixture("rgb.png");
            for (var i = 0; i < 3; i++) Require((await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Tiny(i), "image/png", $"A{i}"), $"b-{i}")).Status == 202, $"active upload {i + 1} of 3");
            var fourth = await Send(alice, HttpMethod.Post, $"{Lib}/uploads", Ask(Tiny(9), "image/png", "A3"), "b-3");
            Require(fourth.Status == 429 && fourth.Body["code"]!.GetValue<string>() == "busy", $"a 4th upload under way is 429 busy: {fourth.Body.ToJsonString()}");
            var bigBytes = new byte[39_900];
            var big = await Send(carol, HttpMethod.Post, $"{Lib}/uploads", Ask(bigBytes, "image/png", "Big"), "c-0");
            Require(big.Status == 202 && (await Send(carol, HttpMethod.Post, $"{Lib}/uploads", Ask(small, "image/png", "More"), "c-1")).Status == 429, "declared bytes under way are bounded too (40,000 per owner)");
            // The global backlog: the worker's queue past its bound makes new work wait.
            for (var i = 0; i < 8; i++) await storage.ObjectCreated.Writer.WriteAsync($"quarantine/{new string('0', 32)}/up-{new string('x', 20)}");
            var dave = host.Client("dave");
            var waitAsk = await Send(dave, HttpMethod.Post, $"{Lib}/uploads", Ask(small, "image/png", "Wait"), "d-0");
            Require(waitAsk.Status == 503 && waitAsk.Body["code"]!.GetValue<string>() == "busy", $"with 8 events queued (the bound), a new upload is 503 busy: {waitAsk.Body.ToJsonString()}");
            while (storage.ObjectCreated.Reader.TryRead(out var key)) await library.ProcessUploadAsync(key, default);
            Require((await Send(dave, HttpMethod.Post, $"{Lib}/uploads", Ask(small, "image/png", "Wait"), "d-1")).Status == 202, "once the backlog drains, it is accepted");
            // The worker never reads past what was declared: an object larger than declared is rejected from its size.
            var declared = await Send(dave, HttpMethod.Post, $"{Lib}/uploads", Ask(small, "image/png", "Larger"), "d-2");
            var store = new S3BlobStore(host.S3.Client, "fake-image-library", null);
            var key2 = Uri.UnescapeDataString(new Uri(declared.Body["target"]!["url"]!.GetValue<string>()).AbsolutePath["/_storage/".Length..]);
            await store.UploadAsync(key2, new MemoryStream(new byte[9 * 1024 * 1024]), new BlobWriteOptions("image/png"), default);
            Require((await library.ProcessUploadAsync(key2, default)) == "rejected: integrity", "a 9 MB object under a declared small upload is rejected as integrity from its size, never read");
            Pass("bounds: at most 3 uploads under way per owner (a 4th is 429 busy) and 40,000 declared bytes under way per owner; past the worker's backlog bound (8 queued events) new uploads are 503 busy until it drains; the worker checks an object's size before reading and never reads past what was declared (a 9 MB object under a small declared upload is rejected as integrity)");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task LostEvents()
    {
        var (library, storage, store) = Direct(new CreatorLibraryOptions { Transport = CreatorTransport.Async, ProcessingLease = TimeSpan.FromMilliseconds(300) });
        const string owner = "lost-owner";
        var bytes = Fixture("rgb.png");
        // A lost storage event: the bytes are there, nothing wakes the worker; the sweep queues it again.
        var (a, _, _) = await library.BeginUploadAsync(owner, "Lost event", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "le-1", default);
        await store.UploadAsync(KeyOf(a!), new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        var swept = await library.SweepAsync(owner, default);
        Require(swept.Requeued == 1 && storage.ObjectCreated.Reader.TryRead(out var requeued) && await library.ProcessUploadAsync(requeued!, default) == "ready", $"a lost event is queued again by the sweep and the upload finishes ({swept})");
        // A lost lease: a worker that stopped mid-way; after its lease the sweep queues the event again.
        var other = Fixture("rgba.png");
        var (b, _, _) = await library.BeginUploadAsync(owner, "Lost lease", "image/png", other.Length, PublishedAssets.Sha256Hex(other), "le-2", default);
        await store.UploadAsync(KeyOf(b!), new MemoryStream(other), new BlobWriteOptions("image/png"), default);
        library.BeforeCommit = _ => throw new IOException("the worker stopped");
        var crashed = false;
        try { await library.ProcessUploadAsync(KeyOf(b!), default); } catch (IOException) { crashed = true; }
        library.BeforeCommit = null;
        var (mid, _) = await library.UploadStatusAsync(owner, b!.UploadId, default);
        Require(crashed && mid!.Status == "processing", "the worker stopped with the upload taken");
        Require((await library.SweepAsync(owner, default)).Requeued == 0, "while its lease holds, the sweep leaves it alone");
        await Task.Delay(400);
        var after = await library.SweepAsync(owner, default);
        Require(after.Requeued == 1 && storage.ObjectCreated.Reader.TryRead(out var again) && await library.ProcessUploadAsync(again!, default) == "ready", $"after the lease, the sweep queues it again and it finishes ({after})");
        Require((await library.ListAsync(owner, default)).Images.Count == 2, "both uploads became pictures");
        Pass("lost events and leases: bytes whose storage event was lost are found by the sweep and queued again; a worker that stopped mid-way holds the upload only for its lease, after which the sweep queues it again; both finish as pictures");
    }

    private static byte[] Tiny(int seed)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(16, 16));
        surface.Canvas.Clear(new SkiaSharp.SKColor((byte)(seed * 37), (byte)(seed * 91), (byte)(seed * 13)));
        using var snapshot = surface.Snapshot();
        using var png = snapshot.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static void Secret()
    {
        // Every response body and header the checks saw, and the URLs inside them.
        Require(Storages.Count >= 7 && Seen.Count > 20, "responses were collected");
        Require(Seen.All(text => Storages.All(s => !s.Leaks(text))), "no response or header contained any host's signing secret");
        Pass($"secret hygiene: none of the {Seen.Count} responses and headers these checks saw (targets, links, errors, polls) contains the signing secret in hex or base64; URLs carry only an HMAC of the method, key, length, SHA-256, type and expiry");
    }
}
