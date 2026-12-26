using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;

// #155 slice 3: particle effects owned by the catalog and the chunk cache writer fenced, through the real API over HTTP.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-slice3
internal static class Slice3Checks
{
    private const string Gen = "placement-v1";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS slice3 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL slice3: " + text); }

    private static object FootTrail(string id, string color = "#ff0000") => new
    {
        id, type = "footTrail",
        config = new
        {
            shape = "circle", primaryColor = color, secondaryColor = "#00ff00", sizeMin = 1, sizeMax = 2, endSizeMin = 0, endSizeMax = 1,
            lifeMinMs = 100, lifeMaxMs = 200, spawnRateMs = 50, spawnCount = 1, stepMode = "alternate", leftOffset = new { x = 0, y = 0 }, rightOffset = new { x = 0, y = 0 },
        },
    };

    private static object LandingImpact(string id, int burst = 3) => new
    {
        id, type = "landingImpact",
        config = new
        {
            shape = "square", primaryColor = "#0000ff", secondaryColor = "#ffffff", sizeMin = 1, sizeMax = 3, lifeMinMs = 100, lifeMaxMs = 300,
            burstCount = burst, spreadAngleDeg = 90, forceMin = 1, forceMax = 2, originOffset = new { x = 0, y = 0 },
        },
    };

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        await EffectParity();
        var storage = new FakePublication();
        var host = new ApiHost(storage, catalog: true);
        var legacy = new ApiHost(new FakePublication(), catalog: false);
        try
        {
            await EffectsOwnedByCatalog(host, storage);
            await EffectsFenced(host, storage);
            await ChunkFence(host, legacy);
        }
        finally
        {
            await host.DisposeAsync();
            await legacy.DisposeAsync();
        }
        Console.WriteLine($"SLICE3 ALL PASS ({passed})");
    }

    private static async Task EffectParity()
    {
        var legacy = new ApiHost(new FakePublication(), catalog: false);
        var catalog = new ApiHost(new FakePublication(), catalog: true, registry: false);
        try
        {
            var expected = await EffectLifecycle(legacy);
            var actual = await EffectLifecycle(catalog);
            Require(expected.Count == actual.Count, "same number of steps");
            for (var i = 0; i < expected.Count; i++)
                Require(expected[i] == actual[i], $"step {i + 1} matches legacy:\n  legacy  {expected[i]}\n  catalog {actual[i]}");
            Pass($"legacy parity: {expected.Count} foot-trail and landing-impact responses (create, duplicate id, get, list, prefix list, update, stale If-Match 412, missing update, delete, repeat delete) match an ordinary legacy host");
        }
        finally
        {
            await legacy.DisposeAsync();
            await catalog.DisposeAsync();
        }
    }

    private static async Task<List<string>> EffectLifecycle(ApiHost host)
    {
        using var c = host.Client("parity");
        var results = new List<string>();
        async Task<JsonNode?> Step(Task<HttpResponseMessage> call)
        {
            using var response = await call;
            var text = await response.Content.ReadAsStringAsync();
            JsonNode? node = null;
            try { node = text.Length > 0 && (text[0] == '{' || text[0] == '[') ? JsonNode.Parse(text) : null; } catch (System.Text.Json.JsonException) { }
            results.Add($"{(int)response.StatusCode} {(node == null ? text : Normalize(node.DeepClone()))}");
            return node;
        }
        const string trails = "/api/assets/particle-effects/foot-trails";
        const string impacts = "/api/assets/particle-effects/landing-impacts";
        var trail = await Step(c.PostAsJsonAsync(trails, new { name = "Dust", effect = FootTrail("fx-dust") }));
        await Step(c.PostAsJsonAsync(trails, new { name = "Dust again", effect = FootTrail("fx-dust") }));
        await Step(c.PostAsJsonAsync(trails, new { name = "Wrong type", effect = LandingImpact("fx-wrong") }));
        await Step(c.GetAsync($"{trails}/fx-dust"));
        await Step(c.GetAsync(trails));
        await Step(c.GetAsync($"{trails}?prefix=fx-d"));
        var updated = await Step(c.PutAsJsonAsync($"{trails}/fx-dust", new { name = "Dust", eTag = ETag(trail!), effect = FootTrail("fx-dust", "#123456") }));
        await Step(c.PutAsJsonAsync($"{trails}/fx-dust", new { name = "Dust", eTag = ETag(trail!), effect = FootTrail("fx-dust") }));
        await Step(c.PutAsJsonAsync($"{trails}/fx-missing", new { name = "Missing", eTag = ETag(updated!), effect = FootTrail("fx-missing") }));
        await Step(c.GetAsync($"{trails}/fx-dust"));
        var impact = await Step(c.PostAsJsonAsync(impacts, new { name = "Thud", effect = LandingImpact("fx-thud") }));
        await Step(c.GetAsync($"{impacts}/fx-thud"));
        await Step(c.PutAsJsonAsync($"{impacts}/fx-thud", new { name = "Thud", eTag = ETag(impact!), effect = LandingImpact("fx-thud", 9) }));
        await Step(c.GetAsync(impacts));
        await Step(c.GetAsync($"{impacts}/fx-dust"));
        await Step(c.DeleteAsync($"{trails}/fx-dust"));
        await Step(c.GetAsync($"{trails}/fx-dust"));
        await Step(c.DeleteAsync($"{trails}/fx-dust"));
        await Step(c.DeleteAsync($"{impacts}/fx-thud"));
        await Step(c.GetAsync(impacts));
        return results;
    }

    private static async Task EffectsOwnedByCatalog(ApiHost host, FakePublication storage)
    {
        using var alice = host.Client("alice");
        using var bob = host.Client("bob");
        using var guest = host.Client(null);
        var created = await Json(alice.PostAsJsonAsync("/api/assets/particle-effects/foot-trails", new { name = "Sparks", effect = FootTrail("fx-sparks") }));
        await Json(alice.PutAsJsonAsync("/api/assets/particle-effects/foot-trails/fx-sparks", new { name = "Sparks", eTag = ETag(created), effect = FootTrail("fx-sparks", "#abcdef") }));
        Require(host.S3.WritesIn("fake-effects") == 0 && host.S3.ReadsIn("fake-effects") == 0, "no legacy effects-store call");
        await Expect(guest.GetAsync("/api/assets/particle-effects/foot-trails/fx-sparks"), 401);
        await Expect(bob.GetAsync("/api/assets/particle-effects/foot-trails/fx-sparks"), 404);
        Require((await Json(bob.GetAsync("/api/assets/particle-effects/foot-trails")))["items"]!.AsArray().Count == 0, "other owners list nothing");
        var catalog = new AsyncCatalog(new FakeCatalog(storage.db), new CatalogOptions { Table = LocalDynamo.TableName });
        var log = await catalog.ReplayAsync(Gen, 0, 10_000, default);
        var effectWrites = log.SelectMany(e => e.Ops).Count(op => op.Key.StartsWith(CatalogSources.BundlePartition("alice", "effect-footTrail"), StringComparison.Ordinal));
        Require(effectWrites == 2, $"both effect revisions are in the ordered log ({effectWrites})");
        Pass("particle effects in catalog mode: create and update go through the catalog only, each revision is in the ordered log, 401 signed out, 404 and empty list for other owners");
    }

    private static async Task EffectsFenced(ApiHost host, FakePublication storage)
    {
        using var alice = host.Client("alice");
        var current = await Json(alice.GetAsync("/api/assets/particle-effects/foot-trails/fx-sparks"));
        var frozen = storage.db.Rotate(storage.db.Read().Epoch, "frozen");
        await Expect(alice.PostAsJsonAsync("/api/assets/particle-effects/landing-impacts", new { name = "Boom", effect = LandingImpact("fx-boom") }), 409);
        await Expect(alice.PutAsJsonAsync("/api/assets/particle-effects/foot-trails/fx-sparks", new { name = "Sparks", eTag = ETag(current), effect = FootTrail("fx-sparks") }), 409);
        await Expect(alice.DeleteAsync("/api/assets/particle-effects/foot-trails/fx-sparks"), 409);
        await Expect(alice.GetAsync("/api/assets/particle-effects/foot-trails/fx-sparks"), 200);
        storage.db.Rotate(storage.db.Rotate(frozen, "validating"), "writable");
        await Expect(alice.DeleteAsync("/api/assets/particle-effects/foot-trails/fx-sparks"), 204);
        Pass("a frozen route answers 409 for particle-effect create, update and delete; reads continue; writes resume after reopening");
    }

    private static async Task ChunkFence(ApiHost catalogHost, ApiHost legacy)
    {
        var world = Worlds.All[0];
        var urls = new[] { 0, 1, -3 }.Select(cx => $"/chunks/{world.VersionHash}/{world.Scenes[0].Id}/{cx}.json").ToList();
        using var guestCatalog = catalogHost.Client(null);
        using var guestLegacy = legacy.Client(null);
        foreach (var url in urls)
        {
            using var fenced = await guestCatalog.GetAsync(url);
            using var ordinary = await guestLegacy.GetAsync(url);
            Require(fenced.StatusCode == HttpStatusCode.OK && ordinary.StatusCode == HttpStatusCode.OK, $"both hosts serve {url}");
            var a = await fenced.Content.ReadAsByteArrayAsync();
            var b = await ordinary.Content.ReadAsByteArrayAsync();
            Require(a.SequenceEqual(b), $"the fenced host serves the same bytes as an ordinary host for {url}");
            Require(fenced.Headers.CacheControl?.ToString() == ordinary.Headers.CacheControl?.ToString()
                && fenced.Headers.GetValues("X-Ks-Chunk-Source").Single() == "generated", "with the same cache headers");
        }
        Require(legacy.S3.WritesIn("fake-chunks") == urls.Count, "the ordinary host still writes the chunk cache (control)");
        Require(catalogHost.S3.WritesIn("fake-chunks") == 0, "the host with the injected registry writes nothing to the chunk cache");
        await Expect(guestCatalog.GetAsync($"/chunks/{world.VersionHash}/{world.Scenes[0].Id}/999999.json"), 404);
        Pass($"chunk cache fence: built-in chunks are served with identical bytes and headers to an ordinary host ({urls.Count} coordinates), the ordinary host writes {urls.Count} cache objects and the fenced host writes none");
    }

    private static string ETag(JsonNode node) => node.AsObject().First(p => p.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<string>();

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL slice3: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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

    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase) { "createdAt", "lastModified", "eTag", "traceId", "continuationToken" };

    private static string Normalize(JsonNode node)
    {
        void Strip(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (var key in o.Select(p => p.Key).Where(Volatile.Contains).ToList()) o.Remove(key);
                foreach (var p in o.ToList()) Strip(p.Value);
            }
            else if (n is JsonArray arr) foreach (var i in arr) Strip(i);
        }
        Strip(node);
        return node.ToJsonString();
    }
}
