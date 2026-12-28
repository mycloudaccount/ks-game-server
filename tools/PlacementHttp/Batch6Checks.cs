using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 batch 6: the cold/warm cache gate for importing legacy published worlds and rolling back (#59 review): the same
// player URLs and revisions before and after the switch, the direct API, S3 holding exactly what the API serves (the
// edge-miss path), a never-requested coordinate served without a cache write, play across the boundary, rollback and
// repeat, and retained cache objects kept byte-identical (no purge). Also the world import's findings, an interrupted
// import resumed against the same legacy bucket, and extra-row detection.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch6
internal static class Batch6Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch6 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch6: " + text); }
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static JsonElement Game(string id, string name, int seed) => JsonSerializer.SerializeToElement(new
    {
        document = new { id, name }, game = new { startSceneId = "valley" },
        scenes = new[] { new { document = new { id = "valley", name = "Valley" }, scene = new { generation = new { seed } }, bricks = Array.Empty<object>() } },
    });

    private sealed record Url(string Path, byte[] Bytes, string? Cache, string? Source);

    internal static async Task Run()
    {
        var shared = new RecordingS3();
        // ---- ordinary (legacy) mode: two worlds, one republished, players fill part of the chunk cache ----
        var legacy = new ApiHost(new FakePublication(), catalog: false, s3: shared, worldsBucket: "fake-worlds");
        string worldA, worldB, v1, v2, vB;
        var before = new Dictionary<string, Url>();
        string[] played, never;
        try
        {
            using var owner = legacy.Client("owner");
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "tale", name = "Tale", game = Game("tale", "Tale", 81) }), 200);
            var first = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "tale" }));
            worldA = first.GetProperty("worldId").GetString()!;
            v1 = first.GetProperty("version").GetString()!;
            using var guest = legacy.Client(null);
            await Expect(guest.GetAsync($"/chunks/{v1}/valley/0.json"), 200);
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "tale", name = "Tale", game = Game("tale", "Tale", 82) }), 200);
            var second = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "tale" }));
            Require(second.GetProperty("worldId").GetString() == worldA, "a republish keeps the world id");
            v2 = second.GetProperty("version").GetString()!;
            Require(v2 != v1, "the republish is a new version");
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "saga", name = "Saga", game = Game("saga", "Saga", 7) }), 200);
            var other = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "saga" }));
            worldB = other.GetProperty("worldId").GetString()!;
            vB = other.GetProperty("version").GetString()!;
            played = [$"/chunks/{v1}/valley/0.json", $"/chunks/{v2}/valley/0.json", $"/chunks/{v2}/valley/1.json", $"/chunks/{vB}/valley/-1.json"];
            never = [$"/chunks/{v2}/valley/5.json", $"/chunks/{v1}/valley/-3.json"];
            foreach (var path in played) before[path] = await Get(guest, path);
            foreach (var path in new[] { $"/api/worlds/{worldA}", $"/api/worlds/{worldB}" }) before[path] = await Get(guest, path);
            before["status"] = await Get(owner, "/api/worlds/published-game/tale");
            // Ordinary mode stores every chunk it generates (a repeat request rewrites the same object).
        }
        finally { await legacy.DisposeAsync(); }
        var cache = await Bucket(shared, "fake-chunks");
        Require(cache.Count == played.Length && played.All(p => cache.ContainsKey(p.TrimStart('/'))) && never.All(p => !cache.ContainsKey(p.TrimStart('/'))), $"the cache holds exactly the {played.Length} played coordinates");

        // ---- import the legacy worlds bucket into the isolated registry (new generation) ----
        var objects = await LegacyWorldsOf(shared);
        Require(WorldImport.Check(objects).Count == 0, "the legacy worlds bucket has no blocking findings");
        FakePublication.UseAdapter = true;
        var registry = new FakePublication();
        var interrupted = new FailingCommits(registry, failOn: 2);
        try { WorldImport.Apply(objects, interrupted); throw new InvalidDataException("FAIL batch6: the interrupted import must stop"); }
        catch (IOException) { }
        var partial = WorldImport.Verify(objects, registry, Keys(registry));
        Require(partial.Count > 0 && partial.All(f => f.Code == "verify.world"), "after the interruption Verify is not clean (missing rows), so the generation can never be activated half-imported");
        var resumed = WorldImport.Apply(objects, registry);
        Require(resumed.AlreadyPresent == 1 && resumed.Committed == 1, $"the resumed import skips the world committed before the interruption and finishes the other (present {resumed.AlreadyPresent}, committed {resumed.Committed})");
        var again = WorldImport.Apply(objects, registry);
        Require(again.Committed == 0 && again.AlreadyPresent == 2, "a third run writes nothing");
        Require(WorldImport.Verify(objects, registry, Keys(registry)).Count == 0, "every imported row reads back and no extra row exists: "
            + string.Join("; ", WorldImport.Verify(objects, registry, Keys(registry)).Select(f => $"{f.Code} {f.Subject}")));
        Pass($"world import: 2 worlds (3 versions, one republished) from the legacy worlds bucket; an import interrupted at its 2nd transaction leaves Verify unclean (so it cannot be activated) and resumes against the same bucket, skipping the committed world and finishing the other; a re-run writes nothing; every stored artifact's bytes match its digest and the frozen legacy definition and thaw to it, heads and links match, and no extra registry row exists");

        // ---- switch: warm host, then a cold host, over the same S3 and the imported registry ----
        var writesBefore = shared.WritesIn("fake-chunks");
        var neverBytes = new Dictionary<string, byte[]>();
        foreach (var round in new[] { "warm", "cold" })
        {
            var switched = new ApiHost(registry, catalog: true, s3: shared, worldsBucket: "fake-worlds");
            try
            {
                using var guest = switched.Client(null);
                using var owner = switched.Client("owner");
                foreach (var path in played.Concat([$"/api/worlds/{worldA}", $"/api/worlds/{worldB}"]))
                {
                    var after = await Get(guest, path);
                    Require(after.Bytes.AsSpan().SequenceEqual(before[path].Bytes) && after.Cache == before[path].Cache, $"{round}: {path} serves the same bytes and Cache-Control after the switch");
                }
                var status = await Get(owner, "/api/worlds/published-game/tale");
                Require(Same(status.Bytes, before["status"].Bytes, "publishedAt"), $"{round}: the owner's published-game status names the same world and version");
                // The edge-miss path: CloudFront asks S3 first, so the cached object must be exactly what the API serves.
                foreach (var path in played)
                    Require(cache[path.TrimStart('/')] == Sha(before[path].Bytes), $"{round}: the cached S3 object for {path} equals the API's bytes");
                foreach (var path in never)
                {
                    var served = await Get(guest, path);
                    neverBytes.TryAdd(path, served.Bytes);
                    Require(served.Bytes.AsSpan().SequenceEqual(neverBytes[path]), $"{round}: {path} (never requested before) serves the same bytes on every host");
                }
                Require(shared.WritesIn("fake-chunks") == writesBefore, $"{round}: the switched host writes nothing to the chunk cache");
            }
            finally { await switched.DisposeAsync(); }
        }
        var cacheAfter = await Bucket(shared, "fake-chunks");
        Require(cacheAfter.Count == cache.Count && cacheAfter.All(p => cache.TryGetValue(p.Key, out var digest) && digest == p.Value), "the retained cache objects are byte-identical and none was removed");
        foreach (var path in never)
        {
            var m = Regex.Match(path, "/chunks/(?<v>[0-9a-f]{16})/(?<s>[^/]+)/(?<x>-?[0-9]+)\\.json");
            var definition = JsonSerializer.Deserialize<WorldDefinition>(objects.Versions[m.Groups["v"].Value], new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var scene = definition.FindScene(m.Groups["s"].Value)!;
            Require(ChunkJson.Serialize(SceneGenerator.Generate(definition, scene, int.Parse(m.Groups["x"].Value)), definition).AsSpan().SequenceEqual(neverBytes[path]),
                $"{path} is the generator's own output for the imported version");
        }
        Pass($"switch (warm and cold hosts): {played.Length} played chunk URLs, both world documents and the owner's status serve the same bytes and Cache-Control as before; each cached S3 object equals the API's bytes (edge miss, S3 hit); {never.Length} never-requested coordinates serve the generator's output with no cache write; the chunk bucket's {cache.Count} objects are unchanged");

        // ---- rollback to ordinary mode over the same S3, then switch again ----
        var rolledBack = new ApiHost(new FakePublication(), catalog: false, s3: shared, worldsBucket: "fake-worlds");
        try
        {
            using var guest = rolledBack.Client(null);
            foreach (var path in played.Concat([$"/api/worlds/{worldA}", $"/api/worlds/{worldB}"]))
                Require((await Get(guest, path)).Bytes.AsSpan().SequenceEqual(before[path].Bytes), $"rollback: {path} serves the same bytes");
            foreach (var path in never)
                Require((await Get(guest, path)).Bytes.AsSpan().SequenceEqual(neverBytes[path]), $"rollback: {path} serves what the switched hosts served");
        }
        finally { await rolledBack.DisposeAsync(); }
        var cacheRolledBack = await Bucket(shared, "fake-chunks");
        Require(cache.All(p => cacheRolledBack[p.Key] == p.Value), "rollback keeps every retained object identical");
        Require(never.All(p => cacheRolledBack[p.TrimStart('/')] == Sha(neverBytes[p])), "ordinary mode caches the newly played coordinates with the same bytes the switched hosts served");
        var again2 = new ApiHost(registry, catalog: true, s3: shared, worldsBucket: "fake-worlds");
        try
        {
            using var guest = again2.Client(null);
            foreach (var path in played.Concat(never))
            {
                var served = await Get(guest, path);
                Require(served.Bytes.AsSpan().SequenceEqual(before.TryGetValue(path, out var b) ? b.Bytes : neverBytes[path]), $"switch again: {path} serves the same bytes");
                Require(cacheRolledBack[path.TrimStart('/')] == Sha(served.Bytes), $"switch again: S3 and the API agree on {path}");
            }
        }
        finally { await again2.DisposeAsync(); }
        Pass("rollback and repeat: ordinary mode over the same S3 serves every URL with the same bytes, keeps the retained objects and caches the newly played coordinates with the bytes the switched hosts served; switching again serves the same bytes and agrees with S3 for every URL");

        Findings(objects);
        Extra(objects, registry);
        Console.WriteLine($"BATCH6 ALL PASS ({passed})");
    }

    private static void Findings(LegacyWorlds objects)
    {
        var first = objects.Versions.First();
        var head = objects.Published.First();
        var broken = new LegacyWorlds(
            new Dictionary<string, byte[]>(objects.Published) { ["lost-world"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(head.Value).Replace(head.Key, "lost-world")) },
            new Dictionary<string, byte[]>(objects.Versions) { ["00000000000000aa"] = first.Value },
            [.. objects.Links, (objects.Links[0].Owner, "copycat", objects.Links[0].Link), ("stranger", "theirs", Encoding.UTF8.GetBytes("{\"worldId\":\"nowhere\"}")),
             (objects.Links[1].Owner, objects.Links[1].Game, objects.Links[0].Link)]);
        var got = WorldImport.Check(broken).Select(f => $"{f.Code} {f.Subject}").ToList();
        foreach (var want in new[] { "world.badVersion 00000000000000aa", "world.headMismatch lost-world", $"world.ambiguousLink {Encoding.UTF8.GetString(objects.Links[0].Link).Split('"')[3]}", "world.orphanLink theirs", $"world.duplicateLinkKey {objects.Links[1].Game}" })
            Require(got.Contains(want), $"finding '{want}'; got: {string.Join(" | ", got)}");
        var store = new FakePublication();
        try { WorldImport.Apply(broken, store); throw new InvalidDataException("FAIL batch6: a blocked import must not apply"); }
        catch (ImportBlocked) { }
        Require(Keys(store).Count(k => k.StartsWith("version/") || k.StartsWith("head/") || k.StartsWith("game/")) == 0, "a blocked import writes no row");
        Pass($"world import refusals: a version file that hashes differently, a head whose version is another world's, two games linking one world, one owner/game key linking two worlds and a link to a world with no version are blocking findings ({got.Count}); nothing is written");
    }

    private static void Extra(LegacyWorlds objects, FakePublication registry)
    {
        var state = registry.Snapshot([CatalogWrite.Epoch, "head/ghost"]);
        var write = state.Write();
        write.Add("head/ghost", null, JsonSerializer.Serialize(new HeadRow("x", "owner", "ghost", null)));
        Require(registry.Commit(write), "the stray row commits");
        var problems = WorldImport.Verify(objects, registry, Keys(registry));
        Require(problems.Count == 1 && problems[0].Code == "verify.extraRow" && problems[0].Subject == "head/ghost", "verification reports the stray head row: " + string.Join("; ", problems.Select(p => $"{p.Code} {p.Subject}")));
        Pass("reconciliation finds a registry row the legacy bucket does not account for (verify.extraRow head/ghost)");
    }

    /// <summary>Logical row keys of a store, without the generation prefix the adapter adds.</summary>
    private static List<string> Keys(FakePublication store) =>
        store.db.Rows().Keys.Select(k => Regex.Replace(k, "^placement-v1/", "")).ToList();

    private static bool Same(byte[] a, byte[] b, string ignore)
    {
        var x = System.Text.Json.Nodes.JsonNode.Parse(a)!.AsObject();
        var y = System.Text.Json.Nodes.JsonNode.Parse(b)!.AsObject();
        x.Remove(ignore); y.Remove(ignore);
        return System.Text.Json.Nodes.JsonNode.DeepEquals(x, y);
    }

    private static async Task<Url> Get(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Require(response.IsSuccessStatusCode, $"GET {path} succeeds, got {(int)response.StatusCode} {Encoding.UTF8.GetString(bytes)[..Math.Min(200, bytes.Length)]}");
        return new Url(path, bytes, response.Headers.CacheControl?.ToString(),
            response.Headers.TryGetValues("X-Ks-Chunk-Source", out var source) ? source.Single() : null);
    }

    /// <summary>Every object in a bucket of the in-memory S3, key to SHA-256.</summary>
    private static async Task<Dictionary<string, string>> Bucket(RecordingS3 s3, string bucket)
    {
        var store = new S3BlobStore(s3.Client, bucket, null);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var item in store.ListAllAsync("", includeMetadata: false))
            result[item.Name] = Sha((await store.DownloadAsync(item.Name, default))!.Content.ToArray());
        return result;
    }

    /// <summary>The legacy worlds bucket read verbatim, as the extractor would hand it over.</summary>
    private static async Task<LegacyWorlds> LegacyWorldsOf(RecordingS3 s3)
    {
        var store = new S3BlobStore(s3.Client, "fake-worlds", null);
        var published = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var versions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var links = new List<(string, string, byte[])>();
        await foreach (var item in store.ListAllAsync("", includeMetadata: false))
        {
            var bytes = (await store.DownloadAsync(item.Name, default))!.Content.ToArray();
            if (Regex.Match(item.Name, "(^|/)published/(?<id>[^/]+)\\.json$") is { Success: true } p) published[p.Groups["id"].Value] = bytes;
            else if (Regex.Match(item.Name, "(^|/)versions/(?<h>[0-9a-f]{16})\\.json$") is { Success: true } v) versions[v.Groups["h"].Value] = bytes;
            else if (Regex.Match(item.Name, "(^|/)games/(?<o>[^/]+)/(?<g>[^/]+)\\.json$") is { Success: true } g) links.Add((g.Groups["o"].Value, g.Groups["g"].Value, bytes));
            else throw new InvalidDataException("FAIL batch6: unclassified key in the worlds bucket: " + item.Name);
        }
        Require(published.Count == 2 && versions.Count == 3 && links.Count == 2, $"the worlds bucket holds 2 heads, 3 versions and 2 links (got {published.Count}/{versions.Count}/{links.Count})");
        return new LegacyWorlds(published, versions, links);
    }

    /// <summary>A registry store whose Nth commit fails as if the process died at that transaction.</summary>
    private sealed class FailingCommits(FakePublication inner, int failOn) : IPlacementObjects
    {
        private int commits;
        public DateTimeOffset Now => inner.Now;
        public PublicationIndex Read() => inner.Read();
        public PublicationIndex Snapshot(string[] keys) => inner.Snapshot(keys);
        public IReadOnlyList<PublishedWorld> ListPublished() => inner.ListPublished();
        public byte[] Fetch(BlobRef reference, int maxBytes) => inner.Fetch(reference, maxBytes);
        public BlobRef Stage(byte[] data) => inner.Stage(data);
        public bool Commit(CatalogWrite write) => ++commits == failOn ? throw new IOException("interrupted") : inner.Commit(write);
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch6: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        }
        return response;
    }

    private static async Task<JsonElement> Json(Task<HttpResponseMessage> call)
    {
        var response = await Expect(call, 200);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }
}
