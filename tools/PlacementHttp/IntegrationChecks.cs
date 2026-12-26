using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;

// #155 integration-acceptance corrections, batch 1: machine-readable outcomes, durable Idempotency-Key receipts,
// bounded uploads and the chunk-cache fence for published worlds and the mode switch. Real API over HTTP.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-integration
internal static class IntegrationChecks
{
    private const string Gen = "placement-v1";
    private const string Png1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    private static int passed;
    private static readonly List<string> findings = new();
    private static void Pass(string text) => Console.WriteLine($"PASS integration {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL integration: " + text); }

    private static object Canonical(string id, string name, int marker) =>
        new { gameId = id, name, document = new { document = new { schema = "ks.game", version = 1, id, name }, marker } };

    private static object StampDefinition(string tile = "minecraft_stone") => new
    {
        schemaVersion = 1, origin = new { dx = 0, dy = 0 },
        entries = new[] { new { entryId = "e1", entityType = "tile", entitySubtype = (string?)null, dx = 0, dy = 0, payload = new { tileId = tile } } },
    };

    internal static async Task Run(LocalPlacementHost.Inputs input)
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        storage.Save("stamp", "stack-accent", input.Stamps["stack-accent"]);
        var a = new ApiHost(storage, catalog: true);
        var quick = new ApiHost(storage, catalog: true, registry: false, options: new CatalogOptions
        {
            Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Deadline = TimeSpan.FromMilliseconds(400), ResolveDeadline = TimeSpan.FromMilliseconds(300),
        });
        try
        {
            await Outcomes(a, quick, storage);
            await Idempotent(a, quick, storage);
            await Bounds(a, quick, storage);
            await PublishedChunks(a, storage, input);
        }
        finally
        {
            await a.DisposeAsync();
            await quick.DisposeAsync();
        }
        await ModeSwitch(input);
        foreach (var finding in findings) Console.WriteLine("FINDING " + finding);
        Console.WriteLine($"INTEGRATION ALL PASS ({passed})");
    }

    // ---- outcomes ----

    private static async Task Outcomes(ApiHost a, ApiHost quick, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var aliceQuick = quick.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("o1", "Outcome", 1)), 200);

        a.Transport.BeforeWrite = async () => { a.Transport.BeforeWrite = null; await Expect(aliceQuick.PostAsJsonAsync("/api/games", Canonical("o1", "Outcome", 2)), 200); };
        await Outcome(alice.PostAsJsonAsync("/api/games", Canonical("o1", "Outcome", 3)), 409, CatalogOutcomes.Stale);

        a.Transport.DropBeforeApply = 1;
        await Outcome(alice.PostAsJsonAsync("/api/games", Canonical("o1", "Outcome", 4)), 409, CatalogOutcomes.Retry);

        var frozen = storage.db.Rotate(storage.db.Read().Epoch, "frozen");
        await Outcome(alice.PostAsJsonAsync("/api/games", Canonical("o1", "Outcome", 5)), 409, CatalogOutcomes.Fenced);
        await Outcome(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "F", definition = StampDefinition() }), 409, CatalogOutcomes.Fenced);
        storage.db.Rotate(storage.db.Rotate(frozen, "validating"), "writable");

        // Applied, then the acknowledgement and every resolving read are lost: the outcome is genuinely unknown.
        quick.Transport.LoseAck = 1;
        quick.Transport.AfterApply = () => { quick.Transport.AfterApply = null; quick.Transport.HangReads = true; };
        var key = Guid.NewGuid().ToString("N");
        await Outcome(Keyed(aliceQuick, key, c => c.PostAsJsonAsync("/api/games", Canonical("o2", "Unknown", 1))), 503, CatalogOutcomes.Unknown);
        quick.Transport.HangReads = false;
        var seq = Seq(storage);
        var recovered = await Json(Keyed(aliceQuick, key, c => c.PostAsJsonAsync("/api/games", Canonical("o2", "Unknown", 1))));
        Require(Seq(storage) == seq && recovered["gameId"]!.GetValue<string>() == "o2", "resending with the same key after an unknown outcome recovers the committed write without writing again");

        // Admitted saves are held at their write until every other request has been answered, so the flood overlaps
        // deterministically instead of depending on machine timing (it passed or failed by load before).
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Transport.BeforeWrite = () => gate.Task;
        var flood = Enumerable.Range(0, 30).Select(i => alice.PostAsJsonAsync("/api/games", Canonical($"busy{i}", "Busy", i))).ToList();
        var settled = System.Diagnostics.Stopwatch.StartNew();
        var answered = -1;
        while (settled.Elapsed < TimeSpan.FromSeconds(10))
        {
            var now = flood.Count(t => t.IsCompleted);
            if (now == answered && now > 0 && settled.Elapsed > TimeSpan.FromSeconds(1)) break;
            answered = now;
            await Task.Delay(100);
        }
        a.Transport.BeforeWrite = null;
        gate.SetResult();
        await Task.WhenAll(flood);
        var busy = flood.Where(t => t.Result.StatusCode == HttpStatusCode.ServiceUnavailable).ToList();
        Require(busy.Count > 0 && busy.All(t => t.Result.Headers.TryGetValues(CatalogOutcomes.Header, out var v) && v.Single() == CatalogOutcomes.Busy), "admission refusals say busy: " + string.Join(", ", flood.GroupBy(t => $"{(int)t.Result.StatusCode}/{(t.Result.Headers.TryGetValues(CatalogOutcomes.Header, out var o) ? o.Single() : "-")}").Select(g => $"{g.Key} x{g.Count()}")));
        Pass($"machine-readable outcomes: a lost race answers 409 stale, a closed attempt 409 retry, a frozen route 409 fenced, an unrecoverable commit 503 unknown (resolved by resending the same key, no second write), and {busy.Count} admission refusals 503 busy");
    }

    // ---- idempotency ----

    private static async Task Idempotent(ApiHost a, ApiHost quick, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var bob = a.Client("bob");

        // Same key, same request: one write, the original result.
        var key = Guid.NewGuid().ToString("N");
        var seq = Seq(storage);
        var first = await Json(Keyed(alice, key, c => c.PostAsJsonAsync("/api/games", Canonical("k1", "Keyed", 1))));
        var again = await Json(Keyed(alice, key, c => c.PostAsJsonAsync("/api/games", Canonical("k1", "Keyed", 1))));
        Require(Seq(storage) == seq + 1 && JsonNode.DeepEquals(first, again), "a repeated request with the same key returns the original result and writes once");
        await Outcome(Keyed(alice, key, c => c.PostAsJsonAsync("/api/games", Canonical("k1", "Keyed", 2))), 422, CatalogOutcomes.KeyReused);
        Require(Seq(storage) == seq + 1 && (await Json(alice.GetAsync("/api/games/k1")))["document"]!["marker"]!.GetValue<int>() == 1, "a reused key with a different request writes nothing");
        var bobFirst = await Json(Keyed(bob, key, c => c.PostAsJsonAsync("/api/games", Canonical("k1", "Bob", 7))));
        Require(bobFirst["name"]!.GetValue<string>() == "Bob", "keys are scoped to the owner: bob's request with the same key is his own write");

        var deleteKey = Guid.NewGuid().ToString("N");
        await Expect(Keyed(alice, deleteKey, c => c.DeleteAsync("/api/games/k1")), 204);
        await Expect(Keyed(alice, deleteKey, c => c.DeleteAsync("/api/games/k1")), 204);
        await Expect(alice.DeleteAsync("/api/games/k1"), 404);

        // Two clients editing one stamp. The winner's response is lost; it restarts and resends with its key. The other
        // client's stale draft is refused without overwriting, reloads, and resolves explicitly.
        var stamp = await Json(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Shared", definition = StampDefinition(), previewImageBase64 = Png1 }));
        var id = stamp["id"]!.GetValue<string>();
        var etag = ETag(stamp);
        var winnerKey = Guid.NewGuid().ToString("N");
        var update = new { name = "Shared", eTag = etag, definition = StampDefinition("minecraft_dirt") };
        using (var lost = await Keyed(alice, winnerKey, c => c.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", update))) { }
        seq = Seq(storage);
        var restarted = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            using var winner = restarted.Client("alice");
            var recovered = await Json(Keyed(winner, winnerKey, c => c.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", update)));
            Require(Seq(storage) == seq && recovered["definition"]!.ToJsonString().Contains("minecraft_dirt"), "the restarted winner recovers its one receipt instead of a 412 or a second write");
            using var other = restarted.Client("alice");
            using var staleDraft = await Keyed(other, Guid.NewGuid().ToString("N"), c => c.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Shared", eTag = etag, definition = StampDefinition("minecraft_sand") }));
            Require(staleDraft.StatusCode == HttpStatusCode.PreconditionFailed, "the other client's stale draft is refused (412), not applied");
            var current = await Json(other.GetAsync($"/api/assets/stack-stamps/{id}"));
            Require(current["definition"]!.ToJsonString().Contains("minecraft_dirt"), "the winner's edit was not overwritten");
            await Json(Keyed(other, Guid.NewGuid().ToString("N"), c => c.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Shared", eTag = ETag(current), definition = StampDefinition("minecraft_sand") })));
        }
        finally { await restarted.DisposeAsync(); }
        Pass("Idempotency-Key receipts: same key and request returns the original result once; a different request with the key is refused (422 key-reused) and writes nothing; keys are per owner; a repeated delete replays 204; a winner whose response was lost recovers its single receipt after restart while the other client's stale draft is refused, reloaded and resolved explicitly");
    }

    // ---- bounds ----

    private static async Task Bounds(ApiHost gated, ApiHost ungated, FakePublication storage)
    {
        static MultipartFormDataContent Big()
        {
            var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(new byte[CatalogSources.MaxBody + 1]), "file", "big.bin");
            form.Add(new StringContent("notes/big.bin"), "blobPath");
            return form;
        }
        var rows = storage.db.Rows().Count;
        // With the registry gate, the declared length is refused before the body is read.
        await Expect(gated.Client("alice").PostAsync("/api/assets/games", Big()), 413);
        // Without it, the catalog reader stops at the limit instead of buffering the whole upload.
        await Expect(ungated.Client("alice").PostAsync("/api/assets/games", Big()), 422);
        Require(storage.db.Rows().Count == rows, "nothing was stored for either oversized upload");
        Pass($"an upload one byte over {CatalogSources.MaxBody} bytes is refused before reading at the registry gate (413) and while reading without it (422); nothing is stored");
    }

    // ---- chunks ----

    private static async Task PublishedChunks(ApiHost a, FakePublication storage, LocalPlacementHost.Inputs input)
    {
        using var owner = a.Client("owner");
        await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "game", name = "Game", game = input.Document }), 200);
        var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }));
        var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "pub-1", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
        var version = published["version"]!.GetValue<string>();
        var urls = new[] { 0, 1, -2 }.Select(cx => $"/chunks/{version}/valley/{cx}.json").ToList();
        using var guest = a.Client(null);
        var served = new List<(byte[] Bytes, string? Cache)>();
        foreach (var url in urls)
        {
            using var response = await guest.GetAsync(url);
            Require(response.StatusCode == HttpStatusCode.OK, $"the published chunk {url} is served");
            served.Add((await response.Content.ReadAsByteArrayAsync(), response.Headers.CacheControl?.ToString()));
        }
        var coldRegistryHost = (ApiHost?)null;
        try
        {
            await a.DisposeAsync();
            coldRegistryHost = new ApiHost(storage, catalog: true);
            using var coldGuest = coldRegistryHost.Client(null);
            for (var i = 0; i < urls.Count; i++)
            {
                using var response = await coldGuest.GetAsync(urls[i]);
                var bytes = await response.Content.ReadAsByteArrayAsync();
                Require(bytes.SequenceEqual(served[i].Bytes) && response.Headers.CacheControl?.ToString() == served[i].Cache, $"a cold host rebuilds identical bytes and headers for {urls[i]}");
            }
            Require(a.S3.WritesIn("fake-chunks") == 0 && coldRegistryHost.S3.WritesIn("fake-chunks") == 0, "no chunk-cache write for an authored, published world");
        }
        finally
        {
            if (coldRegistryHost != null) await coldRegistryHost.DisposeAsync();
        }
        Pass($"chunk-cache fence for an authored, published world: {urls.Count} chunks served, a cold host rebuilds identical bytes and cache headers, and neither host writes the chunk cache");
    }

    private static async Task ModeSwitch(LocalPlacementHost.Inputs input)
    {
        // Ordinary mode publishes a world through the legacy registry and fills the chunk cache. Then the same storage is
        // served with the isolated registry injected, before any import.
        var shared = new RecordingS3();
        var legacy = new ApiHost(new FakePublication(), catalog: false, s3: shared, worldsBucket: "fake-worlds");
        string url;
        try
        {
            using var owner = legacy.Client("owner");
            // Ordinary mode predates planned placement, so the legacy-published world is a minimal seeded scene.
            var doc = JsonSerializer.SerializeToElement(new { document = new { id = "game", name = "Game" }, game = new { startSceneId = "valley" }, scenes = new[] { new { document = new { id = "valley", name = "Valley" }, scene = new { generation = new { seed = 81 } }, bricks = Array.Empty<object>() } } });
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "game", name = "Game", game = doc }), 200);
            var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game" }));
            url = $"/chunks/{published["version"]!.GetValue<string>()}/valley/0.json";
            await Expect(legacy.Client(null).GetAsync(url), 200);
            Require(shared.WritesIn("fake-chunks") == 1, "ordinary mode stores the chunk in the cache");
        }
        finally { await legacy.DisposeAsync(); }

        FakePublication.UseAdapter = true;
        var switched = new ApiHost(new FakePublication(), catalog: true, s3: shared, worldsBucket: "fake-worlds");
        try
        {
            using var guest = switched.Client(null);
            using var response = await guest.GetAsync(url);
            Require(shared.WritesIn("fake-chunks") == 1, "the switched host writes nothing to the chunk cache");
            findings.Add($"mode switch before import: a legacy-published world's chunk answers {(int)response.StatusCode} from the API with the isolated registry injected, while its cached chunk object stays in the chunk bucket. CloudFront tries S3 first, so the cached object would still be served. Legacy worlds need the extractor import and a cache reconciliation before the switch (proposal item 1); this is a held gate, not fixed here.");
            Require(response.StatusCode == HttpStatusCode.NotFound, $"the API itself no longer serves the unimported legacy world (got {(int)response.StatusCode})");
        }
        finally { await switched.DisposeAsync(); }
        Pass("mode switch: ordinary mode writes the chunk cache; after switching, the fenced host writes nothing and does not serve an unimported legacy world (recorded as a held gate)");
    }

    // ---- helpers ----

    private static long Seq(FakePublication storage) => long.Parse(storage.db.Read().Body($"{Gen}/seq") ?? "0");

    private static Task<HttpResponseMessage> Keyed(HttpClient client, string key, Func<HttpClient, Task<HttpResponseMessage>> call)
    {
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", key);
        var task = call(client);
        return task.ContinueWith(t => { client.DefaultRequestHeaders.Remove("Idempotency-Key"); return t; }).Unwrap();
    }

    private static async Task Outcome(Task<HttpResponseMessage> call, int status, string outcome)
    {
        using var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require((int)response.StatusCode == status, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} answers {status}, got {(int)response.StatusCode} {text[..Math.Min(200, text.Length)]}");
        Require(response.Headers.TryGetValues(CatalogOutcomes.Header, out var header) && header.Single() == outcome, $"the {CatalogOutcomes.Header} header says {outcome}");
        Require(JsonNode.Parse(text)?["outcome"]?.GetValue<string>() == outcome, $"the problem body's outcome says {outcome}");
    }

    private static string ETag(JsonNode node) => node.AsObject().First(p => p.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<string>();

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL integration: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        }
        return response;
    }

    private static async Task<JsonNode> Json(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} succeeds, got {(int)response.StatusCode} {text[..Math.Min(300, text.Length)]}");
        return JsonNode.Parse(text)!;
    }
}
