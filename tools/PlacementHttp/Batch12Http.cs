using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.CreatorMedia;
using SkiaSharp;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 12 (part 2): the creator image library over real HTTP on the test host, against Hazel's binding contract
// (#153 8110160367) and her #69 review: owner-scoped routes and DTOs, idempotent uploads, atomic quota, the variant
// limit, the save/delete fence, owner-bound publish resolution, retained published copies, and the memory budget.
internal static partial class Batch12Checks
{
    private const string Lib = "/api/image-library";

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(Dir, name));

    /// <summary>A small distinct PNG (solid colour from the seed), so uploads can be told apart.</summary>
    private static byte[] Tiny(int seed, int size = 16)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size));
        surface.Canvas.Clear(new SKColor((byte)(seed * 37), (byte)(seed * 91), (byte)(seed * 13)));
        using var snapshot = surface.Snapshot();
        using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, byte[] bytes, string type, string name, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Lib + "/uploads") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        request.Headers.Add("X-Image-Name", Uri.EscapeDataString(name));
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    private static async Task<(int Status, JsonNode Body)> Call(HttpClient client, HttpMethod method, string path, object? json = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = JsonContent.Create(json);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
    }

    private static string Code(JsonNode body) => body["code"]?.GetValue<string>() ?? "";

    private static async Task<JsonNode> Uploaded(HttpClient client, byte[] bytes, string name, string type = "image/png")
    {
        using var response = await Upload(client, bytes, type, name, Guid.NewGuid().ToString("N"));
        Require((int)response.StatusCode == 201, $"{name} uploads (201), got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await Body(response);
    }

    private static async Task Library()
    {
        FakePublication.UseAdapter = true;
        var host = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media(), creatorLibrary: true);
        try
        {
            using var alice = host.Client("alice");
            using var bob = host.Client("bob");
            using var guest = host.Client(null);
            // Upload: the DTO, server-made id and digests, no owner field.
            var key = "upload-1";
            using var first = await Upload(alice, Fixture("rgb.png"), "image/png", "Forest gate", key);
            Require((int)first.StatusCode == 201, $"an upload answers 201, got {(int)first.StatusCode} {await first.Content.ReadAsStringAsync()}");
            var image = await Body(first);
            var id = image["id"]!.GetValue<string>();
            Require(System.Text.RegularExpressions.Regex.IsMatch(id, "^img-[a-z0-9]{20}$") && image["name"]!.GetValue<string>() == "Forest gate" && image["status"]!.GetValue<string>() == "ready"
                && PublishedAssets.IsHash(image["contentHash"]!.GetValue<string>()) && image["master"]!["w"]!.GetValue<int>() == 64 && image["master"]!["h"]!.GetValue<int>() == 40
                && image["master"]!["type"]!.GetValue<string>() == "image/webp" && image["thumbnail"]!["w"]!.GetValue<int>() == 320 && image["variants"]!.AsObject().Count == 0
                && image["revision"] is not null && image["createdAt"] is not null && image.AsObject().ContainsKey("owner") == false
                && first.Headers.ETag?.Tag == $"\"{image["revision"]!.GetValue<string>()}\"" && first.Headers.CacheControl?.NoStore == true,
                $"the upload is Patches' CreatorImageDto with a server-made id, digest and revision, no owner, ETag and no-store: {image.ToJsonString()}");
            // Idempotency: scoped to the owner, the key and the exact request.
            using var replay = await Upload(alice, Fixture("rgb.png"), "image/png", "Forest gate", key);
            var replayed = await Body(replay);
            Require((int)replay.StatusCode == 201 && replayed["id"]!.GetValue<string>() == id && replay.Headers.Contains("Idempotent-Replayed"), "the same key and request replay the same picture");
            using var changed = await Upload(alice, Fixture("rgb.png"), "image/png", "Another name", key);
            Require((int)changed.StatusCode == 409 && Code(await Body(changed)) == "idempotency-conflict", "the same key with a different request is refused (409 idempotency-conflict)");
            using var bobs = await Upload(bob, Fixture("rgb.png"), "image/png", "Forest gate", key);
            Require((int)bobs.StatusCode == 201 && (await Body(bobs))["id"]!.GetValue<string>() != id, "another owner's identical key is their own request");
            // Refusals over HTTP, each with its code; nothing is stored.
            var before = (await Call(alice, HttpMethod.Get, Lib)).Body["quota"]!["count"]!.GetValue<int>();
            foreach (var (name, bytes, type, k, status, code) in new (string, byte[], string, string?, int, string)[]
                     {
                         ("no Idempotency-Key", Fixture("rgb.png"), "image/png", null, 428, "precondition-required"),
                         ("a type outside PNG, JPEG and WebP", Fixture("rgb.png"), "text/plain", "k-1", 415, "unsupported"),
                         ("PNG bytes sent as JPEG", Fixture("rgb.png"), "image/jpeg", "k-2", 415, "unsupported"),
                         ("a GIF", Fixture("anim.gif"), "image/png", "k-3", 415, "unsupported"),
                         ("a truncated PNG", Fixture("truncated.png"), "image/png", "k-4", 422, "damaged"),
                         ("an animated WebP", Fixture("anim.webp"), "image/webp", "k-5", 422, "animated"),
                         ("an 8001-pixel side", Fixture("side-8001.png"), "image/png", "k-6", 422, "too-big"),
                         ("over 8 MB", new byte[CreatorLimits.MaxInputBytes + 1], "image/png", "k-7", 413, "too-large"),
                     })
            {
                using var refused = await Upload(alice, bytes, type, "Refused", k);
                Require((int)refused.StatusCode == status && Code(await Body(refused)) == code, $"{name} is refused {status} {code}, got {(int)refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
            }
            using (var badName = await Upload(alice, Fixture("rgb.png"), "image/png", "two\nlines", "k-8"))
                Require((int)badName.StatusCode == 422 && Code(await Body(badName)) == "invalid", "a name that isn't one line is refused (422 invalid)");
            Require((await Call(alice, HttpMethod.Get, Lib)).Body["quota"]!["count"]!.GetValue<int>() == before, "no refused upload stored anything");
            // Owner isolation: list, get, bytes, rename, variants and delete all answer 404 for another owner, exactly like a missing id.
            var list = (await Call(alice, HttpMethod.Get, Lib)).Body;
            Require(list["images"]!.AsArray().Count == 1 && list["quota"]!["count"]!.GetValue<int>() == 1 && list["quota"]!["maxCount"]!.GetValue<int>() == 50
                && list["quota"]!["maxBytes"]!.GetValue<long>() == 100L * 1024 * 1024 && list["quota"]!["bytes"]!.GetValue<long>() > 0, $"the list is {{images, quota}}: {list.ToJsonString()}");
            var missing = "img-" + new string('a', 20);
            foreach (var (method, suffix, json) in new (HttpMethod, string, object?)[]
                     {
                         (HttpMethod.Get, "", null), (HttpMethod.Get, "/master", null), (HttpMethod.Get, "/thumbnail", null),
                         (HttpMethod.Patch, "", new { name = "x" }), (HttpMethod.Post, "/variants", new { fit = "contain" }), (HttpMethod.Delete, "", null),
                     })
            {
                var foreign = await Call(bob, method, $"{Lib}/{id}{suffix}", json, "\"x\"");
                var unknown = await Call(bob, method, $"{Lib}/{missing}{suffix}", json, "\"x\"");
                Require(foreign.Status == 404 && foreign.Status == unknown.Status && foreign.Body.ToJsonString() == unknown.Body.ToJsonString(),
                    $"{method} {suffix}: another owner's picture answers exactly like a missing one ({foreign.Status} {foreign.Body.ToJsonString()})");
            }
            Require((await Call(guest, HttpMethod.Get, Lib)).Status == 401, "signed out, the library answers 401");
            // Private bytes: owner only, verified, no-store and nosniff.
            using var master = await alice.GetAsync($"{Lib}/{id}/master");
            var masterBytes = await master.Content.ReadAsByteArrayAsync();
            Require(master.IsSuccessStatusCode && PublishedAssets.Sha256Hex(masterBytes) == image["contentHash"]!.GetValue<string>() && master.Content.Headers.ContentType?.MediaType == "image/webp"
                && master.Headers.CacheControl?.NoStore == true && master.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff", "the owner reads the master, hashed to contentHash, private, no-store and nosniff");
            // Rename: If-Match exact.
            var revision = image["revision"]!.GetValue<string>();
            Require((await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Gate" })).Status == 428, "a rename without If-Match is 428");
            Require((await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Gate" }, "\"stale\"")).Status == 412, "a rename with a stale revision is 412");
            var renamed = await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Gate" }, $"\"{revision}\"");
            Require(renamed.Status == 200 && renamed.Body["id"]!.GetValue<string>() == id && renamed.Body["name"]!.GetValue<string>() == "Gate" && renamed.Body["revision"]!.GetValue<string>() != revision, "a rename keeps the id and changes the revision");
            // Replay after a change: the same id with the picture's current state, still 201.
            using (var later = await Upload(alice, Fixture("rgb.png"), "image/png", "Forest gate", key))
                Require((int)later.StatusCode == 201 && (await Body(later))["id"]!.GetValue<string>() == id && (await Body(later))["name"]!.GetValue<string>() == "Gate", "a replay after a rename answers 201 with the same picture as it is now");
            // Variants: canonical key, synchronous answer, idempotent per key, limited to 16.
            var prepared = await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } });
            var contentHash = image["contentHash"]!.GetValue<string>();
            var variantKey = $"v1:{contentHash}:cover:0.50,0.40:1600x900";
            Require(prepared.Status == 200 && prepared.Body["key"]!.GetValue<string>() == variantKey && prepared.Body["status"]!.GetValue<string>() == "ready"
                && prepared.Body["variant"]!["w"]!.GetValue<int>() == 1600 && prepared.Body["variant"]!["type"]!.GetValue<string>() == "image/webp"
                && prepared.Body["variant"]!["framing"]!["fit"]!.GetValue<string>() == "cover" && prepared.Body["variant"]!["framing"]!["focus"]!["y"]!.GetValue<double>() == 0.4,
                $"preparing a framing answers {{key, status: ready, variant}} under variantKey: {prepared.Body.ToJsonString()}");
            // Preparing changes the picture's revision; the answer carries the new one (#69 review), and the ETag says the same.
            var afterPrepare = (await Call(alice, HttpMethod.Get, $"{Lib}/{id}")).Body["revision"]!.GetValue<string>();
            Require(prepared.Body["revision"]?.GetValue<string>() == afterPrepare && afterPrepare != renamed.Body["revision"]!.GetValue<string>(), "a prepared framing answers the picture's new revision");
            using (var withTag = await alice.PostAsJsonAsync($"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } }))
                Require(withTag.Headers.ETag?.Tag == $"\"{afterPrepare}\"", "and its ETag, also when the framing was already prepared");
            var again = await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.504, y = 0.4 } });
            Require(again.Status == 200 && again.Body["key"]!.GetValue<string>() == variantKey && again.Body["variant"]!["bytesHash"]!.ToString() == prepared.Body["variant"]!["bytesHash"]!.ToString()
                && again.Body["revision"]!.GetValue<string>() == afterPrepare, "the same canonical framing returns the same variant and the unchanged revision");
            Require((await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Gate" }, $"\"{renamed.Body["revision"]}\"")).Status == 412
                && (await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Gate" }, $"\"{afterPrepare}\"")).Status == 200, "a rename with the pre-prepare revision is stale (412); with the returned one it succeeds");
            using var variantBody = await alice.GetAsync($"{Lib}/{id}/variants/{Uri.EscapeDataString(variantKey)}");
            Require(variantBody.IsSuccessStatusCode && PublishedAssets.Sha256Hex(await variantBody.Content.ReadAsByteArrayAsync()) == prepared.Body["variant"]!["bytesHash"]!.GetValue<string>(), "the variant's bytes hash to its bytesHash");
            Require((await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 1.5, y = 0.4 } })).Status == 422
                && (await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "stretch" })).Status == 422, "bad framings are 422");
            for (var i = 1; i < 16; i++)
                Require((await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = i / 100.0, y = 0.5 } })).Status == 200, $"framing {i + 1} of 16 is prepared");
            var seventeenth = await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "contain" });
            Require(seventeenth.Status == 409 && Code(seventeenth.Body) == "variant-limit", $"a 17th framing is refused (409 variant-limit): {seventeenth.Body.ToJsonString()}");
            // Eight concurrent requests for one new framing make one variant.
            var other = await Uploaded(alice, Fixture("wide.png"), "Wide");
            var otherId = other["id"]!.GetValue<string>();
            var racing = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Call(alice, HttpMethod.Post, $"{Lib}/{otherId}/variants", new { fit = "contain" })));
            var afterRace = (await Call(alice, HttpMethod.Get, $"{Lib}/{otherId}")).Body;
            Require(racing.All(r => r.Status == 200 && r.Body["key"]!.ToString() == racing[0].Body["key"]!.ToString()) && afterRace["variants"]!.AsObject().Count == 1, "8 concurrent requests for one framing record one variant");
            Pass("library routes: an upload answers 201 with Patches' CreatorImageDto (server-made id, contentHash and revision, no owner, ETag, no-store); the same key and request replay it, a different request under the key is 409 idempotency-conflict, another owner's key is independent; 8 bad uploads are refused with their codes (428, 415 x3, 422 damaged/animated/too-big, 413) and a bad name with 422, storing nothing; list, get, bytes, rename, variants and delete answer another owner exactly like a missing id (404), and 401 signed out; private bytes are verified, no-store and nosniff; rename needs the exact revision (428/412); framings are canonical, idempotent per key and answer the picture's new revision and ETag (the pre-prepare revision is then stale), 16 at most (409 variant-limit); a replay after a rename answers 201 with the same picture as it is now, and 8 concurrent requests for one framing record one variant");

            await Quota();
            await Fence(host, alice, bob);
            await Publish(host, alice, guest);
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task Quota()
    {
        // Small limits so the races are cheap: 6 pictures, then bytes.
        var host = new ApiHost(new FakePublication(), catalog: true, creatorLibrary: true, creatorOptions: new CreatorLibraryOptions { MaxImages = 6 });
        try
        {
            using var carol = host.Client("carol");
            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Upload(carol, Tiny(i), "image/png", $"Tiny {i}", $"q-{i}")));
            var created = results.Count(r => (int)r.StatusCode == 201);
            var refused = 0;
            foreach (var r in results.Where(r => (int)r.StatusCode != 201))
                if ((int)r.StatusCode == 409 && Code(await Body(r)) == "quota") refused++;
            var count = (await Call(carol, HttpMethod.Get, Lib)).Body["quota"]!["count"]!.GetValue<int>();
            Require(created == 6 && refused == 4 && count == 6, $"10 concurrent uploads against a 6-picture quota: exactly 6 stored and 4 refused as quota ({created}/{refused}/{count})");
        }
        finally { await host.DisposeAsync(); }
        var bytesHost = new ApiHost(new FakePublication(), catalog: true, creatorLibrary: true, creatorOptions: new CreatorLibraryOptions { MaxBytes = 120_000 });
        try
        {
            using var dave = bytesHost.Client("dave");
            var a = await Uploaded(dave, Fixture("rgb.png"), "First");
            var used = (await Call(dave, HttpMethod.Get, Lib)).Body["quota"]!["bytes"]!.GetValue<long>();
            Require(used == a["master"]!["bytes"]!.GetValue<long>() + a["thumbnail"]!["bytes"]!.GetValue<long>(), "stored bytes count the master and the thumbnail");
            var variants = 0;
            (int Status, JsonNode Body) last = (200, new JsonObject());
            while (last.Status == 200 && variants < 16)
            {
                last = await Call(dave, HttpMethod.Post, $"{Lib}/{a["id"]}/variants", new { fit = "cover", focus = new { x = variants / 20.0, y = 0.5 } });
                if (last.Status == 200) variants++;
            }
            var quota = (await Call(dave, HttpMethod.Get, Lib)).Body["quota"]!;
            Require(variants >= 1 && last.Status == 409 && Code(last.Body) == "quota" && quota["bytes"]!.GetValue<long>() <= 120_000, $"variants count against the byte quota too: {variants} fit, then 409 quota ({quota["bytes"]} of 120000 bytes)");
            Pass($"atomic quota: 10 concurrent uploads against a 6-picture limit store exactly 6 and refuse 4 (409 quota); stored bytes are the master, thumbnail and every variant, and a variant that would pass the byte limit is refused ({variants} fitted under 120,000 bytes, then 409 quota)");
        }
        finally { await bytesHost.DisposeAsync(); }
    }

    private static JsonObject WorldWith(string gameId, string? imageId, string fit = "cover", double? x = 0.5, double? y = 0.4)
    {
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["document"]!["id"] = gameId;
        doc["document"]!["name"] = gameId;
        var screen = doc["game"]!["cutaways"]![0]!.AsObject();
        // The library sounds stay curated; only the picture is the creator's.
        screen["image"] = imageId is null ? null : fit == "contain"
            ? new JsonObject { ["library"] = "creator", ["id"] = imageId, ["fit"] = "contain" }
            : new JsonObject { ["library"] = "creator", ["id"] = imageId, ["fit"] = fit, ["focus"] = new JsonObject { ["x"] = x, ["y"] = y } };
        if (imageId is null) screen.Remove("image");
        return doc;
    }

    private static async Task<int> Save(HttpClient client, string gameId, JsonObject doc)
    {
        // This client edits Story Screens (it re-frames a screen's picture), so it declares them like a current Studio
        // (#153 8138260466: an undeclared save that changes a stored screen is refused).
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/games") { Content = JsonContent.Create(new { gameId, name = gameId, document = doc }) };
        request.Headers.Add(KingdomStackServer.Api.Publishing.StudioFields.Header, "effects-v1, story-screens-v1");
        using var response = await client.SendAsync(request);
        return (int)response.StatusCode;
    }

    private static async Task Fence(ApiHost host, HttpClient alice, HttpClient bob)
    {
        var image = await Uploaded(alice, Tiny(101), "Used");
        var id = image["id"]!.GetValue<string>();
        Require(await Save(alice, "uses-it", WorldWith("uses-it", id)) == 200, "a world naming the owner's picture saves");
        Require(await Save(alice, "unknown", WorldWith("unknown", "img-" + new string('z', 20))) == 400, "a world naming a picture that isn't in the library is refused");
        Require(await Save(bob, "borrowed", WorldWith("borrowed", id)) == 400, "another owner can't save a world naming it");
        var current = (await Call(alice, HttpMethod.Get, $"{Lib}/{id}")).Body["revision"]!.GetValue<string>();
        Require((await Call(alice, HttpMethod.Delete, $"{Lib}/{id}")).Status == 428 && (await Call(alice, HttpMethod.Delete, $"{Lib}/{id}", null, "\"stale\"")).Status == 412, "delete needs the exact revision (428/412)");
        var inUse = await Call(alice, HttpMethod.Delete, $"{Lib}/{id}", null, $"\"{current}\"");
        Require(inUse.Status == 409 && Code(inUse.Body) == "in-use" && inUse.Body["uses"]!.AsArray().Select(u => u!.GetValue<string>()).SequenceEqual(["uses-it"]),
            $"deleting a picture a saved world names is 409 in-use, naming the world: {inUse.Body.ToJsonString()}");
        Require((await Call(alice, HttpMethod.Get, $"{Lib}/{id}")).Status == 200, "and the picture is still there");
        // Races: a delete and a save naming the same picture, started together. Never both.
        int deletedFirst = 0, savedFirst = 0;
        for (var i = 0; i < 20; i++)
        {
            var racer = await Uploaded(alice, Tiny(200 + i), $"Racer {i}");
            var racerId = racer["id"]!.GetValue<string>();
            var gameId = $"race-{i}";
            var delete = Call(alice, HttpMethod.Delete, $"{Lib}/{racerId}", null, $"\"{racer["revision"]}\"");
            var save = Save(alice, gameId, WorldWith(gameId, racerId));
            await Task.WhenAll(delete, save);
            var (deleteStatus, saveStatus) = (delete.Result.Status, save.Result);
            var exists = (await Call(alice, HttpMethod.Get, $"{Lib}/{racerId}")).Status == 200;
            if (deleteStatus == 200)
            {
                Require(saveStatus == 400 && !exists, $"race {i}: the delete won, so the save naming it was refused (save {saveStatus})");
                deletedFirst++;
            }
            else
            {
                Require(deleteStatus == 409 && saveStatus == 200 && exists, $"race {i}: the save won, so the delete was refused as in-use (delete {deleteStatus}, save {saveStatus})");
                savedFirst++;
            }
        }
        // An unused picture deletes, and every byte goes with it.
        var unused = await Uploaded(alice, Tiny(102), "Unused");
        var unusedId = unused["id"]!.GetValue<string>();
        var deleted = await Call(alice, HttpMethod.Delete, $"{Lib}/{unusedId}", null, $"\"{unused["revision"]}\"");
        Require(deleted.Status == 200 && deleted.Body["keptSnapshots"]!.AsArray().Count == 0, $"an unused picture deletes (200 {{keptSnapshots: []}}): {deleted.Body.ToJsonString()}");
        Require((await Call(alice, HttpMethod.Get, $"{Lib}/{unusedId}")).Status == 404 && (await alice.GetAsync($"{Lib}/{unusedId}/master")).StatusCode == System.Net.HttpStatusCode.NotFound, "it is gone, bytes too");
        var store = new S3BlobStore(host.S3.Client, "fake-image-library", null);
        var left = new List<string>();
        await foreach (var item in store.ListAllAsync("", includeMetadata: false)) if (item.Name.Contains(unusedId, StringComparison.Ordinal)) left.Add(item.Name);
        Require(left.Count == 0, $"no stored object of the deleted picture is left ({string.Join(",", left)})");
        Pass($"save/delete fence: a world naming the owner's picture saves, one naming an unknown or another owner's picture is refused; delete needs the exact revision and is 409 in-use naming the saved world; 20 races of a delete against a save naming the same picture never let both win ({deletedFirst} deletes then refused saves, {savedFirst} saves then refused deletes); an unused picture deletes with all its stored objects");
    }

    private static async Task<JsonNode> PublishWorld(HttpClient owner, string gameId, string operation)
    {
        var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId, sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
        using var response = await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId, operationId = operation, placementTicket = preview["placementTicket"]!.GetValue<string>() });
        var text = await response.Content.ReadAsStringAsync();
        return new JsonObject { ["status"] = (int)response.StatusCode, ["body"] = JsonNode.Parse(text.Length == 0 ? "{}" : text.StartsWith('{') ? text : JsonSerializerQuote(text)) };
    }

    private static string JsonSerializerQuote(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private static async Task Publish(ApiHost host, HttpClient alice, HttpClient guest)
    {
        var image = await Uploaded(alice, Fixture("rgba.png"), "Published");
        var id = image["id"]!.GetValue<string>();
        var contentHash = image["contentHash"]!.GetValue<string>();
        Require(await Save(alice, "pub", WorldWith("pub", id)) == 200, "the world saves");
        var unprepared = await PublishWorld(alice, "pub", "p-0");
        Require(unprepared["status"]!.GetValue<int>() == 400 && (unprepared["body"]!["message"]?.GetValue<string>() ?? "").Contains("hasn't been prepared with this framing yet"), $"publishing an unprepared framing is refused by name: {unprepared.ToJsonString()}");
        var a = (await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "cover", focus = new { x = 0.5, y = 0.4 } })).Body;
        var published = await PublishWorld(alice, "pub", "p-1");
        Require(published["status"]!.GetValue<int>() == 200, $"once prepared it publishes: {published.ToJsonString()}");
        var versionA = published["body"]!["version"]!.GetValue<string>();
        var worldId = published["body"]!["worldId"]!.GetValue<string>();
        var payload = JsonNode.Parse(await (await guest.GetAsync($"/assets/{versionA}/manifest.json")).Content.ReadAsStringAsync())!;
        var entry = payload["images"]!.AsArray().Single(i => i!["library"]!.GetValue<string>() == "creator")!;
        var variant = entry["variants"]![0]!;
        var bytesHashA = variant["bytesHash"]!.GetValue<string>();
        Require(entry["id"]!.GetValue<string>() == id && entry["contentHash"]!.GetValue<string>() == contentHash && variant["key"]!.GetValue<string>() == a["key"]!.GetValue<string>()
            && variant["type"]!.GetValue<string>() == "image/webp" && bytesHashA == a["variant"]!["bytesHash"]!.GetValue<string>(), $"the payload pins the owner's prepared variant: {entry.ToJsonString()}");
        using var privateBytes = await alice.GetAsync($"{Lib}/{id}/variants/{Uri.EscapeDataString(a["key"]!.GetValue<string>())}");
        var variantBytesA = await privateBytes.Content.ReadAsByteArrayAsync();
        using var publicBytes = await guest.GetAsync($"/assets/{versionA}/{bytesHashA}");
        Require(publicBytes.IsSuccessStatusCode && (await publicBytes.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(variantBytesA) && publicBytes.Content.Headers.ContentType?.MediaType == "image/webp",
            "a signed-out player reads the published variant byte for byte from the version's own copy");
        Require((await guest.GetAsync($"/assets/{versionA}/{contentHash}")).StatusCode == System.Net.HttpStatusCode.NotFound
            && (await guest.GetAsync($"/assets/{versionA}/{PublishedAssets.Sha256Hex(await (await alice.GetAsync($"{Lib}/{id}/thumbnail")).Content.ReadAsByteArrayAsync())}")).StatusCode == System.Net.HttpStatusCode.NotFound,
            "the master and the thumbnail are never served by the public route");
        // Owner-bound resolution: the same id read for another owner is not there.
        var library = (CreatorLibrary)host.Services.GetService(typeof(CreatorLibrary))!;
        Require(library.Resolve("someone-else", id, "cover", 0.5, 0.4).Variant is null && library.Resolve("someone-else", id, "cover", 0.5, 0.4).Problem!.Contains("not in your image library"), "the publish resolver reads only the publishing owner's library");
        // B: a different framing; A stays readable with its own bytes.
        await Call(alice, HttpMethod.Post, $"{Lib}/{id}/variants", new { fit = "contain" });
        Require(await Save(alice, "pub", WorldWith("pub", id, "contain")) == 200, "the world is re-framed");
        var b = await PublishWorld(alice, "pub", "p-2");
        var versionB = b["body"]!["version"]!.GetValue<string>();
        Require(b["status"]!.GetValue<int>() == 200 && versionB != versionA, "B publishes as a new version");
        using (var stillA = await guest.GetAsync($"/assets/{versionA}/{bytesHashA}"))
            Require(stillA.IsSuccessStatusCode && (await stillA.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(variantBytesA), "A's picture is still served from A's copy while B is current");
        // Rollback to A's content: the same version, the same bytes.
        Require(await Save(alice, "pub", WorldWith("pub", id)) == 200, "the world goes back to A's framing");
        var rolled = await PublishWorld(alice, "pub", "p-3");
        Require(rolled["status"]!.GetValue<int>() == 200 && rolled["body"]!["version"]!.GetValue<string>() == versionA, $"rolling back republishes exactly version A ({rolled["body"]!["version"]})");
        // Rename and delete the source: published revisions keep their copies.
        var revision = (await Call(alice, HttpMethod.Get, $"{Lib}/{id}")).Body["revision"]!.GetValue<string>();
        revision = (await Call(alice, HttpMethod.Patch, $"{Lib}/{id}", new { name = "Renamed" }, $"\"{revision}\"")).Body["revision"]!.GetValue<string>();
        Require(await Save(alice, "pub", WorldWith("pub", null)) == 200, "the saved world stops naming the picture");
        var deleted = await Call(alice, HttpMethod.Delete, $"{Lib}/{id}", null, $"\"{revision}\"");
        var kept = deleted.Body["keptSnapshots"]?.AsArray().Select(v => v!.GetValue<string>()).ToList() ?? [];
        Require(deleted.Status == 200 && kept.Contains(versionA) && kept.Contains(versionB), $"the source deletes, listing the published versions that keep their copies: {deleted.Body.ToJsonString()}");
        using (var afterDelete = await guest.GetAsync($"/assets/{versionA}/{bytesHashA}"))
            Require(afterDelete.IsSuccessStatusCode && (await afterDelete.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(variantBytesA), "after the source is deleted, the current published version still serves its exact picture");
        // Unpublish revokes every version at once.
        using (var unpublish = await alice.DeleteAsync($"/api/worlds/{worldId}"))
            Require(unpublish.IsSuccessStatusCode, $"the world unpublishes, got {(int)unpublish.StatusCode}");
        Require((await guest.GetAsync($"/assets/{versionA}/{bytesHashA}")).StatusCode == System.Net.HttpStatusCode.NotFound && (await guest.GetAsync($"/assets/{versionB}/manifest.json")).StatusCode == System.Net.HttpStatusCode.NotFound,
            "and after unpublishing no version's picture is served");
        Pass("publish: an unprepared framing refuses by name; once prepared the payload pins the owner's variant (creator library, contentHash, key, WebP bytesHash) and a signed-out player reads it byte for byte from the version's own copy, while the master and thumbnail are never served publicly; the resolver reads only the publishing owner's library; B (contain) publishes while A stays readable with its bytes, rolling back republishes exactly A; renaming and deleting the source lists A and B as kept snapshots and A still serves its exact picture; unpublishing revokes every version");
    }

    /// <summary>
    /// #69 review: cancel and restart. A save that crashed holding a reservation, and a delete that crashed after its
    /// mark, block only until their leases run out, also across a restart (a new library over the same store); a slow
    /// delete that outlives its lease can't remove a picture a save named meanwhile; a cancelled upload stores nothing.
    /// </summary>
    private static async Task Leases()
    {
        var s3 = new CatalogWriterChecks.RecordingS3();
        var store = new S3BlobStore(s3.Client, "lease-lib", null);
        var worlds = new List<SavedWorld>();
        var scan = (Func<Task<IReadOnlyList<SavedWorld>>>)(() => Task.FromResult<IReadOnlyList<SavedWorld>>([.. worlds]));
        var options = new CreatorLibraryOptions { ReservationLease = TimeSpan.FromMilliseconds(400), DeleteLease = TimeSpan.FromMilliseconds(400) };
        CreatorLibrary Make() => new(store, (_, _) => scan(), (_, _, _) => [], options) { Pipeline = new SkiaCreatorPipeline() };
        const string owner = "lease-owner";
        var first = Make();
        var (x, _, _) = await first.UploadAsync(owner, Tiny(1), "image/png", "X", "x", default);
        // A save that crashed holding X: a restarted library refuses the delete until the lease runs out.
        var (token, _) = await first.ReserveAsync(owner, [x!.Id], default);
        Require(token is not null, "the save reserves X");
        var restarted = Make();
        var (blocked, blockedError) = await restarted.DeleteAsync(owner, x.Id, x.Revision, default);
        Require(blocked is null && blockedError!.Code == "in-use", $"while the crashed save's lease holds, the delete is in-use ({blockedError?.Code})");
        await Task.Delay(500);
        var (deleted, deleteError) = await restarted.DeleteAsync(owner, x.Id, x.Revision, default);
        Require(deleted is not null, $"after the lease, the delete goes through ({deleteError?.Code})");
        // A delete that crashed after its mark: a restarted library refuses saves naming Y until the mark's lease runs out, and Y is unchanged.
        var (y, _, _) = await first.UploadAsync(owner, Tiny(2), "image/png", "Y", "y", default);
        scan = () => throw new IOException("the process stopped while reading saved worlds");
        var crashed = false;
        try { await first.DeleteAsync(owner, y!.Id, y.Revision, default); } catch (IOException) { crashed = true; }
        scan = () => Task.FromResult<IReadOnlyList<SavedWorld>>([.. worlds]);
        Require(crashed, "the delete stopped after its mark");
        var (_, refused) = await restarted.ReserveAsync(owner, [y!.Id], default);
        Require(refused is not null && refused.Contains("being deleted"), $"while its mark holds, a save naming Y is refused ({refused})");
        await Task.Delay(500);
        var (saveToken, saveProblem) = await restarted.ReserveAsync(owner, [y.Id], default);
        Require(saveToken is not null && (await restarted.GetAsync(owner, y.Id, default)).Image?.Revision == y.Revision, $"after the mark's lease, the save goes ahead and Y is unchanged ({saveProblem})");
        await restarted.ReleaseAsync(owner, saveToken!, default);
        // A slow delete that outlives its lease: a save names Z meanwhile; the delete must not remove Z.
        var (z, _, _) = await first.UploadAsync(owner, Tiny(3), "image/png", "Z", "z", default);
        var missed = new List<SavedWorld>();
        scan = async () => { await Task.Delay(700); return missed; };
        var slow = first.DeleteAsync(owner, z!.Id, z.Revision, default);
        await Task.Delay(500);
        var (zToken, zProblem) = await restarted.ReserveAsync(owner, [z.Id], default);
        Require(zToken is not null, $"once the slow delete's lease has run out, a save can name Z ({zProblem})");
        worlds.Add(new SavedWorld("names-z", "Names Z", System.Text.Json.JsonDocument.Parse($"{{\"game\":{{\"cutaways\":[{{\"image\":{{\"library\":\"creator\",\"id\":\"{z.Id}\"}}}}]}}}}").RootElement));
        await restarted.ReleaseAsync(owner, zToken!, default);
        var (slowDeleted, slowError) = await slow;
        Require(slowDeleted is null && (await restarted.GetAsync(owner, z.Id, default)).Image is not null, $"the slow delete doesn't remove Z ({slowError?.Code})");
        scan = () => Task.FromResult<IReadOnlyList<SavedWorld>>([.. worlds]);
        // A cancelled upload stores nothing.
        var count = (await restarted.ListAsync(owner, default)).Images.Count;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var threw = false;
        try { await restarted.UploadAsync(owner, Tiny(4), "image/png", "W", "w", cancelled.Token); } catch (OperationCanceledException) { threw = true; }
        var objects = new List<string>();
        await foreach (var item in store.ListAllAsync("", includeMetadata: false)) if (item.Name.EndsWith("master.webp", StringComparison.Ordinal)) objects.Add(item.Name);
        Require(threw && (await restarted.ListAsync(owner, default)).Images.Count == count && objects.Count == count, $"a cancelled upload stores no record and no bytes ({objects.Count} masters for {count} pictures)");
        Pass("cancel and restart: a save that crashed holding a picture blocks its delete (409 in-use) only until the 400 ms lease runs out, across a restarted library over the same store; a delete that crashed after its mark refuses saves only until its lease runs out, and the picture is unchanged; a slow delete that outlives its lease can't remove a picture a save named meanwhile; a cancelled upload leaves no record and no bytes");
    }

    /// <summary>Two concurrent 40 MP uploads with EXIF orientation 6 in a fresh process: the real peak memory of the pipeline.</summary>
    private static async Task Memory()
    {
        var work = Directory.CreateTempSubdirectory("ks155-b12-mem-");
        try
        {
            var file = Path.Combine(work.FullName, "big.jpg");
            var script = "import sys\nfrom PIL import Image\nim = Image.linear_gradient('L').resize((5000, 8000)).convert('RGB')\nex = Image.Exif(); ex[0x0112] = 6\nim.save(sys.argv[1], 'JPEG', quality=85, exif=ex.tobytes())\n";
            var scriptPath = Path.Combine(work.FullName, "make.py");
            await File.WriteAllTextAsync(scriptPath, script);
            using (var make = Process.Start(new ProcessStartInfo("python", [scriptPath, file]) { RedirectStandardError = true })!)
            {
                await make.WaitForExitAsync();
                Require(make.ExitCode == 0, $"the 40 MP test picture was made: {await make.StandardError.ReadToEndAsync()}");
            }
            var exe = Environment.ProcessPath!;
            var dll = typeof(Batch12Checks).Assembly.Location;
            var start = exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) || exe.EndsWith("dotnet", StringComparison.Ordinal)
                ? new ProcessStartInfo(exe, [dll, "--creator-memory", file]) : new ProcessStartInfo(exe, ["--creator-memory", file]);
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var child = Process.Start(start)!;
            var output = await child.StandardOutput.ReadToEndAsync();
            var error = await child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync();
            Require(child.ExitCode == 0, $"the memory probe ran: {output} {error}");
            var report = JsonNode.Parse(output.Trim().Split('\n')[^1])!;
            Console.WriteLine($"  memory: {report.ToJsonString()}");
            var peak = report["peakWorkingSetMb"]!.GetValue<long>();
            Require(report["ok"]!.GetValue<int>() == 2 && report["master"]!.GetValue<string>() == "4096x2560", $"both 40 MP uploads normalize to a 4096x2560 master: {report.ToJsonString()}");
            Require(peak <= 1536, $"two concurrent 40 MP uploads (the slot limit) peak at {peak} MB, within a 1.5 GB budget");
            Pass($"memory budget: two concurrent 8000x5000 (40 MP, the pixel limit) JPEG uploads with EXIF orientation 6, at the {CreatorImages.MaxConcurrent}-slot limit, in a fresh process: both become 4096x2560 masters; peak working set {peak} MB (managed allocations {report["allocatedMb"]} MB; input {new FileInfo(file).Length / 1024} KB), within a 1.5 GB budget; decode, orientation copy, scaling surface and lossless encode included");
        }
        finally { work.Delete(recursive: true); }
    }

    /// <summary>The child side of Memory(): runs two normalizations at once and reports peak memory as one JSON line.</summary>
    internal static async Task MemoryProbe(string file)
    {
        var bytes = await File.ReadAllBytesAsync(file);
        var before = GC.GetTotalAllocatedBytes(true);
        var results = await Task.WhenAll(Task.Run(() => CreatorImages.Normalize(bytes)), Task.Run(() => CreatorImages.Normalize(bytes)));
        var allocated = (GC.GetTotalAllocatedBytes(true) - before) / (1024 * 1024);
        using var self = Process.GetCurrentProcess();
        self.Refresh();
        var ok = results.Count(r => r.Image is not null);
        var master = results[0].Image is { } m ? $"{m.Width}x{m.Height}" : results[0].Problem?.Message ?? "";
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ok, master, peakWorkingSetMb = self.PeakWorkingSet64 / (1024 * 1024), allocatedMb = allocated }));
    }
}
