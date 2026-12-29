using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.CreatorWorker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 deployment preparation, the #71 review pass (Hazel, PR #71 8131118586). Offline: no AWS call anywhere here.
// 1. The production composition of the verified catalog registry (PublishingCatalog), off by default, and a cutover
//    rehearsal through it on isolated fixtures: legacy writes, backup, dry run, import, activation (legacy links,
//    chunks, saves and progress preserved; nothing written to the legacy stores), storage outage (503, no fallback),
//    rollback (the legacy store is byte-identical to the backup), re-activation and a restore drill.
// 2. The curated library from its released S3 prefix, pinned by the catalog's SHA-256 (CuratedMedia).
// 3. Durable render jobs: enqueue failure, lost job or event, lost or stale attempt, attempt cap, bounded reads, the
//    real global backlog (SQS depth, fail closed) and the late PUT after the quarantined object was deleted.
// 4. Flags: no flag-only path (creator or curated without the catalog refuses to start), and published revisions stay
//    readable after the creator library is turned off. Config precedence (SSM over environment) is in StartupProof.
// 5. The whole dev composition at once: catalog + curated release + creator library, end to end with the worker.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --deploy-prep   (needs KS_CURATED_IMAGES, KS_CONTENT_DIR)
internal static class DeployPrepChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS deploy-prep {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL deploy-prep: " + text); }

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        await CompositionOff();
        await DynamoFailsClosed();
        await Rehearsal();
        await Curated();
        await Variants();
        await Backlog();
        await LatePut();
        await Flags();
        await WholeDev();
        await CuratedRollback();
        Console.WriteLine($"DEPLOY-PREP ALL PASS ({passed})");
    }

    // ---- shared ----

    internal static Dictionary<string, string> CatalogOn(Dictionary<string, string>? extra = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["PublishingCatalog:Enabled"] = "true", ["PublishingCatalog:Table"] = LocalDynamo.TableName,
            ["PublishingCatalog:PrivateBucket"] = "catalog-private", ["Worlds:BucketName"] = "fake-worlds",
        };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        return settings;
    }

    /// <summary>A catalog transport that can be taken down: every call then fails as DynamoDB being unreachable does.</summary>
    internal sealed class Outage(ICatalogTransport inner) : ICatalogTransport
    {
        internal volatile bool Down;
        internal int Refused;
        private void Check() { if (Down) { Interlocked.Increment(ref Refused); throw new CatalogTransient("Catalog storage is unavailable."); } }
        public Task<string?> GetAsync(string key, CancellationToken ct) { Check(); return inner.GetAsync(key, ct); }
        public Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct) { Check(); return inner.SnapshotAsync(keys, ct); }
        public Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct) { Check(); return inner.WriteAsync(request, ct); }
        public Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct) { Check(); return inner.QueryActiveAsync(generation, token, size, ct); }
        public Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct) { Check(); return inner.QueryPartitionAsync(partition, token, size, ct); }
        public string SeekToken(string partition, string afterSort) => inner.SeekToken(partition, afterSort);
    }

    /// <summary>The API's own production composition (Program.cs), with only the DynamoDB transport replaced by the local table.</summary>
    internal static ApiHost Composed(RecordingS3 s3, ICatalogTransport transport, Dictionary<string, string>? extra = null, Action<IServiceCollection>? more = null) =>
        new(new FakePublication(), catalog: false, s3: s3, worldsBucket: "fake-worlds", composed: true, settings: CatalogOn(extra), extraServices: services =>
        {
            services.RemoveAll<ICatalogTransport>();
            services.AddSingleton(transport);
            more?.Invoke(services);
        });

    private static async Task<(int Status, string Body, HttpResponseMessage Response)> Send(Task<HttpResponseMessage> call)
    {
        var response = await call;
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static string Outcome(HttpResponseMessage r) => r.Headers.TryGetValues(CatalogOutcomes.Header, out var v) ? v.Single() : "";

    private static JsonElement Game(string id, string name, int seed) => JsonSerializer.SerializeToElement(new
    {
        document = new { id, name }, game = new { startSceneId = "valley" },
        scenes = new[] { new { document = new { id = "valley", name = "Valley" }, scene = new { generation = new { seed } }, bricks = Array.Empty<object>() } },
    });

    private static JsonObject Memory(double x) => new()
    {
        ["facts"] = new JsonArray("met_guard"), ["place"] = new JsonObject { ["scene"] = "valley", ["x"] = x, ["y"] = 40 },
        ["storyScreens"] = new JsonObject { ["seen"] = new JsonObject { ["opening|cutaway-intro"] = true }, ["pending"] = new JsonObject(), ["completed"] = new JsonObject() },
    };

    private static async Task<Dictionary<string, string>> Bucket(RecordingS3 s3, string bucket)
    {
        var store = new S3BlobStore(s3.Client, bucket, null);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var item in store.ListAllAsync("", includeMetadata: false))
            result[item.Name] = PublishedAssets.Sha256Hex((await store.DownloadAsync(item.Name, default))!.Content.ToArray());
        return result;
    }

    private static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b) => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    // ---- 1. catalog composition ----

    private static async Task CompositionOff()
    {
        var off = new ApiHost(new FakePublication(), catalog: false, composed: true);
        try
        {
            Require(off.Services.GetService<CatalogSources>() is null && off.Services.GetService<ConditionalRegistry>() is null && off.Services.GetService<ICatalogTransport>() is null
                && off.Services.GetRequiredService<WorldRegistry>().Verified is null, "with PublishingCatalog:Enabled unset nothing of the catalog is registered");
        }
        finally { await off.DisposeAsync(); }
        var refused = false;
        try { await using var bad = new ApiHost(new FakePublication(), catalog: false, composed: true, settings: new Dictionary<string, string> { ["PublishingCatalog:Enabled"] = "true" }); _ = bad.Server; }
        catch (Exception e) when (e.ToString().Contains("PublishingCatalog:Table and PublishingCatalog:PrivateBucket are required")) { refused = true; }
        Require(refused, "enabled without its table and bodies bucket, startup refuses");
        Pass("catalog composition: off by default (no catalog, registry or transport registered; the ordinary registry); enabled without its table and private bodies bucket, startup refuses");
    }

    private static async Task DynamoFailsClosed()
    {
        // The real composition, DynamoDB transport included; DynamoDB itself answers 500 to everything.
        var calls = 0;
        var dynamo = FakeSdk<IAmazonDynamoDB>.Create((_, _) => { Interlocked.Increment(ref calls); throw new AmazonServiceException("unavailable") { ErrorCode = "InternalServerError", StatusCode = HttpStatusCode.InternalServerError }; });
        var s3 = new RecordingS3();
        var host = new ApiHost(new FakePublication(), catalog: false, s3: s3, worldsBucket: "fake-worlds", composed: true, settings: CatalogOn(),
            extraServices: services => { services.RemoveAll<IAmazonDynamoDB>(); services.AddSingleton(dynamo); });
        try
        {
            Require(host.Services.GetRequiredService<ICatalogTransport>() is DynamoCatalogTransport && host.Services.GetRequiredService<IPrivateBodies>() is S3PrivateBodies
                && host.Services.GetRequiredService<IPlacementObjects>() is CatalogPlacementObjects && host.Services.GetRequiredService<WorldRegistry>().Verified is not null,
                "enabled, the API composes DynamoDB rows, S3 private bodies and the verified registry");
            using var guest = host.Client(null);
            using var owner = host.Client("owner");
            var list = await Send(guest.GetAsync("/api/worlds"));
            var games = await Send(owner.GetAsync("/api/games"));
            var chunk = await Send(guest.GetAsync("/chunks/0123456789abcdef/valley/0.json"));
            var publish = await Send(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "tale", operationId = "p", placementTicket = "t" }));
            Require(list.Status == 503 && Outcome(list.Response) == CatalogOutcomes.Retry, $"the world list answers 503 retry, not an empty or legacy list ({list.Status} {Outcome(list.Response)})");
            Require(games.Status == 503, $"the saved games list answers 503 ({games.Status})");
            Require(chunk.Status == 503 && publish.Status == 503, $"a chunk and a publish answer 503 ({chunk.Status}, {publish.Status})");
            Require(calls > 0 && s3.ReadsIn("fake-worlds") == 0 && s3.WritesIn("fake-worlds") == 0 && s3.WritesIn("fake-chunks") == 0 && s3.ReadsIn("fake-games") == 0,
                "nothing falls back to the legacy worlds, games or chunk stores");
        }
        finally { await host.DisposeAsync(); }
        // A table without its routing row (bootstrap not run yet): every catalog route answers 503 too.
        var empty = new FakeCatalog();
        empty.Hide.Add(CatalogWrite.Epoch);
        var fresh = Composed(new RecordingS3(), empty);
        try
        {
            using var guest = fresh.Client(null);
            var list = await Send(guest.GetAsync("/api/worlds"));
            Require(list.Status == 503, $"before the bootstrap writes the routing row, the world list answers 503 ({list.Status})");
        }
        finally { await fresh.DisposeAsync(); }
        Pass("catalog composition fails closed: with DynamoDB answering 500 the world list (503 retry), saved games, chunks and publish all answer 503 and nothing reads or writes the legacy worlds, games or chunk stores; a table without its routing row answers 503 until the bootstrap");
    }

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
            else throw new InvalidDataException("FAIL deploy-prep: unclassified key in the worlds bucket: " + item.Name);
        }
        return new LegacyWorlds(published, versions, links);
    }

    private static async Task<List<LegacySave>> LegacySavesOf(RecordingS3 s3)
    {
        var saves = new List<LegacySave>();
        var games = new S3BlobStore(s3.Client, "fake-games", null);
        await foreach (var item in games.ListAllAsync("", includeMetadata: true))
        {
            var m = Regex.Match(item.Name, "users/(?<scope>[^/]+)/saves/(?<path>.+)$");
            Require(m.Success, "every games key is a save: " + item.Name);
            var blob = (await games.DownloadAsync(item.Name, default))!;
            string? Meta(string key) => blob.Properties.Metadata.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
            saves.Add(new LegacySave(m.Groups["scope"].Value, new GameWrite(m.Groups["path"].Value, blob.Content.ToArray(), blob.Properties.ContentType ?? "application/json",
                Meta("gameid"), Meta("name"), Meta("format"), Meta("schema"), int.TryParse(Meta("schemaversion"), out var v) ? v : null),
                new ImportTimes(blob.Properties.CreatedOn, blob.Properties.LastModified)));
        }
        return saves;
    }

    private static readonly Func<string, byte[], DescribedBundle> Describe = KingdomStackServer.Api.AzureBlobProxyService.DescribeLegacyBundle;
    private static readonly string[] DataBuckets = ["fake-games", "fake-worlds", "fake-prefs", "fake-chunks"];

    private static async Task Rehearsal()
    {
        var s3 = new RecordingS3();
        // ---- legacy (ordinary) mode: saves, two worlds (one republished), played chunks, progress ----
        var before = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string worldA, worldB, v1, v2, vB;
        string[] played;
        JsonNode legacyGames, legacyMemory;
        var legacy = new ApiHost(new FakePublication(), catalog: false, s3: s3, worldsBucket: "fake-worlds");
        try
        {
            using var owner = legacy.Client("owner");
            using var guest = legacy.Client(null);
            async Task<JsonNode> Publish(string gameId, int seed)
            {
                Require((await owner.PostAsJsonAsync("/api/games", new { gameId, name = gameId, game = Game(gameId, gameId, seed) })).IsSuccessStatusCode, $"legacy save {gameId}");
                var r = await Send(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId }));
                Require(r.Status == 200, $"legacy publish {gameId}: {r.Status} {r.Body}");
                return JsonNode.Parse(r.Body)!;
            }
            var first = await Publish("tale", 81);
            (worldA, v1) = (first["worldId"]!.GetValue<string>(), first["version"]!.GetValue<string>());
            v2 = (await Publish("tale", 82))["version"]!.GetValue<string>();
            var other = await Publish("saga", 7);
            (worldB, vB) = (other["worldId"]!.GetValue<string>(), other["version"]!.GetValue<string>());
            played = [$"/chunks/{v1}/valley/0.json", $"/chunks/{v2}/valley/1.json", $"/chunks/{vB}/valley/-1.json", $"/api/worlds/{worldA}", $"/api/worlds/{worldB}"];
            foreach (var path in played) before[path] = await guest.GetByteArrayAsync(path);
            Require((await Send(owner.PutAsync($"/api/worlds/{worldA}/memory", new StringContent(Memory(12).ToJsonString(), Encoding.UTF8, "application/json")))).Status == 204, "legacy progress saves");
            legacyMemory = JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{worldA}/memory"))!;
            legacyGames = JsonNode.Parse(await owner.GetStringAsync("/api/games"))!;
            before["status"] = await owner.GetByteArrayAsync("/api/worlds/published-game/tale");
        }
        finally { await legacy.DisposeAsync(); }

        // ---- backup: every object of the data stores, copied and verified by SHA-256 ----
        var snapshot = new Dictionary<string, Dictionary<string, string>>();
        foreach (var bucket in DataBuckets)
        {
            var source = new S3BlobStore(s3.Client, bucket, null);
            var copy = new S3BlobStore(s3.Client, "backup-" + bucket, null);
            snapshot[bucket] = await Bucket(s3, bucket);
            foreach (var key in snapshot[bucket].Keys)
            {
                var blob = (await source.DownloadAsync(key, default))!;
                await copy.UploadAsync(key, new MemoryStream(blob.Content.ToArray()), new BlobWriteOptions(blob.Properties.ContentType ?? "application/octet-stream", null, BlobWriteCondition.IfNotExists), default);
            }
            Require(SameMap(await Bucket(s3, "backup-" + bucket), snapshot[bucket]), $"the backup of {bucket} matches it object for object");
        }
        var objects = snapshot.Values.Sum(b => b.Count);
        Pass($"rehearsal backup: {objects} legacy objects (saves, 2 worlds with 3 versions and their links, played chunks, progress) copied to backup stores and verified by SHA-256");

        // ---- dry run: findings only, nothing written anywhere ----
        var worlds = await LegacyWorldsOf(s3);
        var saves = await LegacySavesOf(s3);
        var table = new FakeCatalog();
        var writes = DataBuckets.Sum(s3.WritesIn) + s3.WritesIn("catalog-private");
        var rows = table.Db.Rows().Count;
        Require(WorldImport.Check(worlds).Count == 0 && CatalogImport.Check(saves, [], Describe).Count == 0, "the dry run finds no blocking findings");
        Require(DataBuckets.Sum(s3.WritesIn) + s3.WritesIn("catalog-private") == writes && table.Db.Rows().Count == rows && table.WriteCalls == 0, "the dry run writes nothing (no S3 object, no catalog row)");
        Pass($"rehearsal dry run: the import checks of {saves.Count} saves and {worlds.Published.Count} worlds ({worlds.Versions.Count} versions, {worlds.Links.Count} links) find nothing blocking and write nothing");

        // ---- import through the production composition's own objects ----
        var outage = new Outage(table);
        var host = Composed(s3, outage);
        string freshWorld;
        try
        {
            var importWrites = DataBuckets.ToDictionary(b => b, s3.WritesIn);
            var store = host.Services.GetRequiredService<IPlacementObjects>();
            var sources = host.Services.GetRequiredService<CatalogSources>();
            var report = WorldImport.Apply(worlds, store);
            var imported = await CatalogImport.ApplyAsync(sources, saves, [], Describe, default);
            List<string> Keys() => table.Db.Rows().Keys.Select(k => Regex.Replace(k, "^placement-v1/", "")).ToList();
            var problems = WorldImport.Verify(worlds, store, Keys()).Concat(await CatalogImport.VerifyAsync(sources, saves, [], Describe, default)).ToList();
            Require(report.Committed == 2 && imported.Imported == saves.Count && problems.Count == 0, $"the import commits 2 worlds and {saves.Count} saves and verifies clean ({string.Join("; ", problems.Select(p => p.Code + " " + p.Subject))})");
            Require(WorldImport.Apply(worlds, store).Committed == 0 && (await CatalogImport.ApplyAsync(sources, saves, [], Describe, default)).Imported == 0, "a re-run writes nothing");
            Require(s3.WritesIn("catalog-private") > 0 && DataBuckets.All(b => s3.WritesIn(b) == importWrites[b]), "the frozen versions and saves are staged as private bodies, and the import writes nothing to the legacy stores");
            Pass("rehearsal import: through the production composition's registry storage and catalog sources, both worlds and every save commit, verify clean (rows and bodies read back, no extra row) and a re-run writes nothing");

            // ---- activation: the same URLs, saves and progress; nothing written to the legacy stores ----
            var legacyWrites = DataBuckets.ToDictionary(b => b, s3.WritesIn);
            using var guest = host.Client(null);
            using var owner = host.Client("owner");
            foreach (var path in played)
                Require((await guest.GetByteArrayAsync(path)).AsSpan().SequenceEqual(before[path]), $"after activation {path} serves the same bytes");
            var status = JsonNode.Parse(await owner.GetByteArrayAsync("/api/worlds/published-game/tale"))!.AsObject();
            var statusBefore = JsonNode.Parse(before["status"])!.AsObject();
            status.Remove("publishedAt"); statusBefore.Remove("publishedAt");
            Require(JsonNode.DeepEquals(status, statusBefore), "the owner's published-game status names the same world and version");
            var games = JsonNode.Parse(await owner.GetStringAsync("/api/games"))!;
            string Ids(JsonNode list) => string.Join(",", list.AsObject().First(p => p.Value is JsonArray).Value!.AsArray().Select(g => (g!["gameId"] ?? g["id"])!.GetValue<string>() + ":" + g["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
            Require(Ids(games) == Ids(legacyGames), $"the saved games list the same games ({Ids(games)})");
            Require(JsonNode.DeepEquals(JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{worldA}/memory")), legacyMemory), "the player's progress reads the same");
            // A new world publishes through the catalog.
            var doc = Batch3Checks.StoryGame(additions: false);
            doc["document"]!["id"] = "fresh"; doc["document"]!["name"] = "Fresh";
            Require((await owner.PostAsJsonAsync("/api/games", new { gameId = "fresh", name = "Fresh", document = doc })).IsSuccessStatusCode, "a new world saves to the catalog");
            var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "fresh", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            var published = await Send(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "fresh", operationId = "fresh-1", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
            Require(published.Status == 200, $"and publishes through the verified registry: {published.Status} {published.Body}");
            freshWorld = JsonNode.Parse(published.Body)!["worldId"]!.GetValue<string>();
            Require((await guest.GetAsync($"/api/worlds/{freshWorld}")).IsSuccessStatusCode, "the new world is served");
            Require((await Send(owner.PutAsync($"/api/worlds/{worldA}/memory", new StringContent(Memory(30).ToJsonString(), Encoding.UTF8, "application/json")))).Status == 204, "progress saves while the catalog is active");
            Require(DataBuckets.Where(b => b != "fake-prefs").All(b => s3.WritesIn(b) == legacyWrites[b]), "the activated API writes nothing to the legacy games, worlds or chunk stores (progress stays in the preferences store)");
            Pass($"rehearsal activation: {played.Length} legacy URLs (chunks of all 3 versions, both world documents) serve the same bytes, the published-game status, the saved games and the player's progress read the same, a new world saves and publishes through the catalog, and nothing is written to the legacy games, worlds or chunk stores");

            // ---- storage outage while active: 503, never the legacy stores ----
            var (worldReads, gameReads) = (s3.ReadsIn("fake-worlds"), s3.ReadsIn("fake-games"));
            outage.Down = true;
            foreach (var path in new[] { "/api/worlds", $"/api/worlds/{worldA}", played[0] })
            {
                var r = await Send(guest.GetAsync(path));
                Require(r.Status == 503, $"with the catalog down {path} answers 503 ({r.Status})");
            }
            Require((await Send(owner.GetAsync("/api/games"))).Status == 503, "and the saved games answer 503");
            Require(s3.ReadsIn("fake-worlds") == worldReads && s3.ReadsIn("fake-games") == gameReads, "nothing falls back to reading the legacy worlds or games");
            outage.Down = false;
            Require((await guest.GetByteArrayAsync(played[0])).AsSpan().SequenceEqual(before[played[0]]), "back up, it serves the same bytes again");
            Pass("rehearsal outage: with the catalog's storage down the world list, a world, a chunk and the saved games answer 503 (no fallback read of the legacy worlds or games); when it returns the same bytes are served");
        }
        finally { await host.DisposeAsync(); }

        // ---- rollback: ordinary mode over the same stores ----
        var rolledBack = new ApiHost(new FakePublication(), catalog: false, s3: s3, worldsBucket: "fake-worlds");
        try
        {
            using var guest = rolledBack.Client(null);
            using var owner = rolledBack.Client("owner");
            foreach (var path in played)
                Require((await guest.GetByteArrayAsync(path)).AsSpan().SequenceEqual(before[path]), $"after rollback {path} serves the same bytes");
            var memory = JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{worldA}/memory"))!;
            Require(memory["place"]!["x"]!.GetValue<double>() == 30, "progress saved while the catalog was active is kept");
            Require((await guest.GetAsync($"/api/worlds/{freshWorld}")).StatusCode == HttpStatusCode.NotFound, "a world first published through the catalog is not in the legacy store (it returns with re-activation)");
        }
        finally { await rolledBack.DisposeAsync(); }
        foreach (var bucket in DataBuckets.Where(b => b != "fake-prefs"))
            Require(SameMap(await Bucket(s3, bucket), snapshot[bucket]), $"after the catalog period {bucket} is byte-identical to its backup");
        Pass("rehearsal rollback: ordinary mode over the same stores serves every legacy URL with the same bytes and keeps the progress saved meanwhile; the legacy games, worlds and chunk stores are byte-identical to the backup; a world first published through the catalog is not in the legacy store");

        // ---- re-activation, then a restore drill from the backup ----
        var again = Composed(s3, table);
        try
        {
            using var guest = again.Client(null);
            Require((await guest.GetAsync($"/api/worlds/{freshWorld}")).IsSuccessStatusCode && (await guest.GetByteArrayAsync(played[1])).AsSpan().SequenceEqual(before[played[1]]), "re-activated, the catalog's world is back and legacy URLs still match");
        }
        finally { await again.DisposeAsync(); }
        var worldsStore = new S3BlobStore(s3.Client, "fake-worlds", null);
        var lost = snapshot["fake-worlds"].Keys.First(k => k.Contains("/versions/") || k.StartsWith("versions/"));
        await worldsStore.DeleteIfExistsAsync(lost, default);
        var backupStore = new S3BlobStore(s3.Client, "backup-fake-worlds", null);
        foreach (var (key, sha) in snapshot["fake-worlds"])
            if (await worldsStore.GetPropertiesAsync(key, default) is null)
            {
                var copy = (await backupStore.DownloadAsync(key, default))!;
                Require(PublishedAssets.Sha256Hex(copy.Content.ToArray()) == sha, "the backup copy matches its recorded SHA-256");
                await worldsStore.UploadAsync(key, new MemoryStream(copy.Content.ToArray()), new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), default);
            }
        Require(SameMap(await Bucket(s3, "fake-worlds"), snapshot["fake-worlds"]), "after the restore drill the worlds store matches the backup");
        Pass("rehearsal re-activation and restore: switching back to the catalog restores its world with legacy URLs unchanged; a deleted legacy version object is restored from the backup, checked against its recorded SHA-256");
    }

    // ---- 2. curated release from S3 ----

    private static CuratedCatalog CatalogFile => CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json")));
    private static string CatalogSha => PublishedAssets.Sha256Hex(File.ReadAllBytes(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json")));

    internal static async Task<S3BlobStore> Released(RecordingS3 s3, string bucket = "media-dev")
    {
        var media = new S3BlobStore(s3.Client, bucket, null);
        var report = await CuratedRelease.RunAsync(Path.Combine(Batch11Checks.Dir, "curated-media-v1.json"), Batch11Checks.Root("KS_CURATED_IMAGES"),
            Path.Combine(Batch11Checks.Root("KS_CONTENT_DIR"), "sounds"), media, apply: true, default);
        Require(report.Applied && report.Problems.Count == 0, "the curated release applies: " + string.Join("; ", report.Problems));
        return media;
    }

    private sealed class Faulty(IBlobStore inner) : IBlobStore
    {
        internal int FailNext;
        private void Maybe() { if (Interlocked.Decrement(ref FailNext) >= 0) throw new Amazon.S3.AmazonS3Exception("slow down") { StatusCode = HttpStatusCode.ServiceUnavailable }; }
        public string Location => inner.Location;
        public string GetUri(string blobName) => inner.GetUri(blobName);
        public Task<StoredBlob?> DownloadAsync(string blobName, CancellationToken ct) { Maybe(); return inner.DownloadAsync(blobName, ct); }
        public Task<StoredBlobStream?> OpenReadAsync(string blobName, CancellationToken ct) { Maybe(); return inner.OpenReadAsync(blobName, ct); }
        public Task<StoredBlobProperties?> GetPropertiesAsync(string blobName, CancellationToken ct) { Maybe(); return inner.GetPropertiesAsync(blobName, ct); }
        public Task<string?> GetReadUrlAsync(string blobName, TimeSpan lifetime, CancellationToken ct) => inner.GetReadUrlAsync(blobName, lifetime, ct);
        public Task<StoredBlobProperties> UploadAsync(string blobName, Stream content, BlobWriteOptions options, CancellationToken ct) => inner.UploadAsync(blobName, content, options, ct);
        public Task<bool> DeleteIfExistsAsync(string blobName, CancellationToken ct) => inner.DeleteIfExistsAsync(blobName, ct);
        public Task<StoredBlobPage> ListPageAsync(string prefix, bool includeMetadata, int? pageSize, string? continuationToken, CancellationToken ct) => inner.ListPageAsync(prefix, includeMetadata, pageSize, continuationToken, ct);
    }

    private static async Task Curated()
    {
        var s3 = new RecordingS3();
        var media = await Released(s3);
        var files = new S3CuratedFiles(media, CuratedRelease.Prefix, CatalogSha);
        var source = files.Media;
        Require(source.Image("curated", "voxel-env-03-autumn-woodland-bridge") is null, "before its preload the release resolves nothing (the registry is only reached after one)");
        await ((ICuratedPreload)source).PreloadAsync(default);
        var reads = files.Reads;
        await ((ICuratedPreload)source).PreloadAsync(default);
        Require(files.Reads == reads && reads == 1 + 2 * 33, $"the pinned pack loads once per instance: the catalog, then each of the 33 files' size and bytes ({reads} reads), and a second preload reads nothing");
        var local = Batch11Checks.Library();
        var catalog = CatalogFile;
        foreach (var e in catalog.Sounds)
        {
            var (a, b) = (source.Sound(e.Id), local.Sound(e.Id));
            Require(a is not null && b is not null && a.Bytes.AsSpan().SequenceEqual(b.Bytes) && a.Frames == b.Frames && a.SampleRate == b.SampleRate, $"{e.Id} reads and measures the same from the release as from the local roots");
        }
        foreach (var id in new[] { "voxel-env-03-autumn-woodland-bridge", "voxel-env-09-teal-arch-waterfall" })
        {
            var img = source.Image("curated", id)!;
            var key = $"v1:{img.ContentHash}:cover:0.50,0.40:1600x900";
            Require(img.ContentHash == catalog.Images.Single(e => e.Id == id).Sha256 && source.Rendition(img, key)!.AsSpan().SequenceEqual(local.Rendition(local.Image("curated", id)!, key)), $"{id} renders byte-identical from the release");
        }
        Require(catalog.Images.All(e => source.Image("curated", e.Id) is not null), "all 9 pictures resolve by their actual Studio ids");
        Pass($"curated release from S3: before its preload nothing resolves; the pinned catalog and its 33 files load once per instance ({reads} storage reads, none on a second preload); all 24 sounds read and measure, and renditions are byte-identical to the local library's, under the actual Studio ids");

        // A changed catalog: refused, nothing served.
        var wrongPin = new S3CuratedFiles(media, CuratedRelease.Prefix, new string('0', 64));
        var thrown = false;
        try { await ((ICuratedPreload)wrongPin.Media).PreloadAsync(default); } catch (InvalidDataException e) when (e.Message.Contains("doesn't match its configured pin")) { thrown = true; }
        Require(thrown && wrongPin.Media.Image("curated", "voxel-env-03-autumn-woodland-bridge") is null, "a catalog that doesn't hash to the configured pin refuses the whole release");
        // A replaced file (same key, other bytes): only that id is refused.
        var tamperedS3 = new RecordingS3();
        var tampered = await Released(tamperedS3, "media-t");
        var victim = catalog.Sounds[0];
        await tampered.DeleteIfExistsAsync($"{CuratedRelease.Prefix}sounds/{victim.File}", default);
        await tampered.UploadAsync($"{CuratedRelease.Prefix}sounds/{victim.File}", new MemoryStream([1, 2, 3]), new BlobWriteOptions("audio/mpeg"), default);
        var t = new S3CuratedFiles(tampered, CuratedRelease.Prefix, CatalogSha);
        await ((ICuratedPreload)t.Media).PreloadAsync(default);
        Require(t.Media.Sound(victim.Id) is null && t.Media.Sound(catalog.Sounds[1].Id) is not null && t.Library!.LastProblem?.Contains("doesn't match its pinned SHA-256") == true, "a replaced file is refused alone; the rest of the release serves");
        // A transient storage failure: 503 (CatalogTransient), and the next preload completes.
        var faulty = new Faulty(media) { FailNext = 1 };
        var f = new S3CuratedFiles(faulty, CuratedRelease.Prefix, CatalogSha);
        var transient = false;
        try { await ((ICuratedPreload)f.Media).PreloadAsync(default); } catch (CatalogTransient) { transient = true; }
        await ((ICuratedPreload)f.Media).PreloadAsync(default);
        Require(transient && f.Media.Image("curated", "voxel-env-03-autumn-woodland-bridge") is not null, "a transient storage failure is a retryable 503, and the next preload completes");
        Require(!S3CuratedFiles.IsReleasePrefix("curated/") && !S3CuratedFiles.IsReleasePrefix("curated/latest/") && S3CuratedFiles.IsReleasePrefix("curated/v1/"), "only a versioned release prefix (curated/v1/) is accepted");
        Pass("curated release refusals: a catalog that doesn't hash to its configured pin refuses the whole release; a file replaced under its key is refused alone while the rest serves; a transient storage failure is a retryable 503 and the next preload completes; only a versioned prefix is accepted");

        // Through the API: the curated release composed with the catalog; a world on real curated media publishes.
        var host = Composed(s3, new FakeCatalog(), new Dictionary<string, string>
        {
            ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = CuratedRelease.Prefix, ["CuratedMedia:CatalogSha256"] = CatalogSha,
        });
        try
        {
            Require(host.Services.GetRequiredService<WorldRegistry>().Verified!.Media is ICuratedPreload, "enabled, the verified registry's media is the S3 release");
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            var doc = Batch11Checks.RealStoryGame("real");
            Require((await owner.PostAsJsonAsync("/api/games", new { gameId = "real", name = "real", document = doc })).IsSuccessStatusCode, "the world on curated media saves");
            var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "real", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            var published = await Send(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "real", operationId = "r-1", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
            Require(published.Status == 200, $"and publishes from the release: {published.Status} {published.Body}");
            var version = JsonNode.Parse(published.Body)!["version"]!.GetValue<string>();
            var manifest = JsonNode.Parse(await guest.GetStringAsync($"/assets/{version}/manifest.json"))!;
            var bridge = manifest["images"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == "voxel-env-03-autumn-woodland-bridge")!;
            var key = bridge["variants"]![0]!["key"]!.GetValue<string>();
            var expected = local.Rendition(local.Image("curated", "voxel-env-03-autumn-woodland-bridge")!, key)!;
            Require(bridge["variants"]![0]!["bytesHash"]!.GetValue<string>() == PublishedAssets.Sha256Hex(expected), "the published variant is the same rendition the local library makes");
            Require(manifest["sounds"]!.AsArray().Count == 3, "and its three sounds are pinned");
        }
        finally { await host.DisposeAsync(); }
        Pass("curated release through the API: composed with the catalog, the registry's media is the S3 release, and a world on real curated media publishes with the same pinned rendition as the local library and its three sounds");
    }

    // ---- 3. durable render jobs ----

    /// <summary>The real decoder, with faults: a render that throws, or waits on a gate.</summary>
    private sealed class Controlled(ICreatorPipeline inner) : ICreatorPipeline
    {
        internal int ThrowNext;
        internal TaskCompletionSource? Gate;
        internal TaskCompletionSource? Entered;
        internal int Renders;
        public (NormalizedImage? Image, UploadProblem? Problem) Normalize(byte[] bytes) => inner.Normalize(bytes);
        public (RenderedVariant? Variant, UploadProblem? Problem) Variant(byte[] master, string contentHash, string? fit, double? focusX, double? focusY)
        {
            Interlocked.Increment(ref Renders);
            if (Interlocked.Decrement(ref ThrowNext) >= 0) throw new IOException("worker stopped");
            if (Interlocked.Exchange(ref Gate, null) is { } gate) { Entered?.TrySetResult(); gate.Task.Wait(TimeSpan.FromSeconds(30)); }
            return inner.Variant(master, contentHash, fit, focusX, focusY);
        }
    }

    /// <summary>A queue that loses work, fails, or hands it to a library directly (as the worker's sweep does).</summary>
    private sealed class TestQueue : ICreatorQueue
    {
        internal CreatorLibrary? Worker;
        internal bool Lose, Fail;
        internal int Variants;
        public ValueTask EnqueueUploadAsync(string objectKey, CancellationToken ct) => Worker is { } w && !Lose ? new ValueTask(w.ProcessUploadAsync(objectKey, ct)) : ValueTask.CompletedTask;
        public async ValueTask EnqueueVariantAsync(string folder, string imageId, string key, CancellationToken ct)
        {
            Interlocked.Increment(ref Variants);
            if (Fail) throw new IOException("queue unavailable");
            if (!Lose && Worker is { } w) await w.ProcessVariantAsync(folder, imageId, key, ct);
        }
        public int Backlog => 0;
    }

    /// <summary>Counts reads of everything but the library indexes (which every mutation reads).</summary>
    private sealed class CountingStore(IBlobStore inner) : IBlobStore
    {
        internal int Opens, Downloads;
        private static bool Counted(string name) => !name.EndsWith("/index.json", StringComparison.Ordinal);
        public string Location => inner.Location;
        public string GetUri(string blobName) => inner.GetUri(blobName);
        public Task<StoredBlob?> DownloadAsync(string blobName, CancellationToken ct) { if (Counted(blobName)) Interlocked.Increment(ref Downloads); return inner.DownloadAsync(blobName, ct); }
        public Task<StoredBlobStream?> OpenReadAsync(string blobName, CancellationToken ct) { if (Counted(blobName)) Interlocked.Increment(ref Opens); return inner.OpenReadAsync(blobName, ct); }
        public Task<StoredBlobProperties?> GetPropertiesAsync(string blobName, CancellationToken ct) => inner.GetPropertiesAsync(blobName, ct);
        public Task<string?> GetReadUrlAsync(string blobName, TimeSpan lifetime, CancellationToken ct) => inner.GetReadUrlAsync(blobName, lifetime, ct);
        public Task<StoredBlobProperties> UploadAsync(string blobName, Stream content, BlobWriteOptions options, CancellationToken ct) => inner.UploadAsync(blobName, content, options, ct);
        public Task<bool> DeleteIfExistsAsync(string blobName, CancellationToken ct) => inner.DeleteIfExistsAsync(blobName, ct);
        public Task<StoredBlobPage> ListPageAsync(string prefix, bool includeMetadata, int? pageSize, string? continuationToken, CancellationToken ct) => inner.ListPageAsync(prefix, includeMetadata, pageSize, continuationToken, ct);
    }

    private static readonly TimeSpan Lease = TimeSpan.FromMilliseconds(400);

    private static (CreatorLibrary Api, CreatorLibrary Worker, TestQueue Queue, Controlled Pipeline, CountingStore Store) Libraries(int maxAttempts = 3)
    {
        var s3 = new RecordingS3();
        var store = new CountingStore(new S3BlobStore(s3.Client, "media", null));
        var options = new CreatorLibraryOptions { Transport = CreatorTransport.Async, RenderLease = Lease, MaxRenderAttempts = maxAttempts };
        var pipeline = new Controlled(new KingdomStackServer.CreatorMedia.SkiaCreatorPipeline());
        var queue = new TestQueue();
        var worker = new CreatorLibrary(store, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [], options) { Pipeline = pipeline, Queue = queue };
        queue.Worker = worker;
        var api = new CreatorLibrary(store, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [], options) { Signer = new CreatorStorage("https://media.invalid"), Queue = queue };
        return (api, worker, queue, pipeline, store);
    }

    private static async Task<string> Ready(CreatorLibrary api, CreatorLibrary worker, IBlobStore store, string owner, string key)
    {
        var bytes = Batch14Checks.Fixture("rgba.png");
        var (upload, _, _) = await api.BeginUploadAsync(owner, "Pic", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), key, default);
        var objectKey = $"quarantine/{CreatorLibrary.OwnerHash(owner)}/{upload!.UploadId}";
        await store.UploadAsync(objectKey, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        Require(await worker.ProcessUploadAsync(objectKey, default) == "ready", "the upload is ready");
        return (await api.UploadStatusAsync(owner, upload.UploadId, default)).Status!.Image!.Id;
    }

    private static string Folder(string owner) => "image-library/" + CreatorLibrary.OwnerHash(owner);

    private static async Task Variants()
    {
        const string owner = "durable";
        // Enqueue failure: the framing is durable, the answer stays 202, and the sweep queues it again.
        var (api, worker, queue, pipeline, store) = Libraries();
        var id = await Ready(api, worker, store, owner, "u-1");
        queue.Fail = true;
        var (asked, code, _) = await api.RequestVariantAsync(owner, id, "cover", 0.5, 0.4, default);
        Require(code == 202 && asked!.Status == "processing", $"with the job queue failing, asking answers 202 processing (the pending framing is durable): {code}");
        queue.Fail = false;
        var early = await worker.SweepAsync(owner, default);
        Require(early.Requeued == 0, "a sweep inside the render lease leaves the fresh framing alone");
        await Task.Delay(Lease + TimeSpan.FromMilliseconds(100));
        await worker.SweepAsync(owner, default);
        var (ready, readyCode, _) = await api.RequestVariantAsync(owner, id, "cover", 0.5, 0.4, default);
        Require(readyCode == 200 && ready!.Variant is not null, $"after the lease the sweep queues it again and it renders ({readyCode})");
        Pass("render jobs, enqueue failure: the pending framing is committed before its job, so a failing queue still answers 202; a sweep inside the render lease leaves it alone; after the lease the sweep queues it again and it renders");

        // Lost job or event: same recovery.
        (api, worker, queue, pipeline, store) = Libraries();
        id = await Ready(api, worker, store, owner, "u-2");
        queue.Lose = true;
        await api.RequestVariantAsync(owner, id, "contain", null, null, default);
        queue.Lose = false;
        await Task.Delay(Lease + TimeSpan.FromMilliseconds(100));
        var swept = await worker.SweepAsync(owner, default);
        Require(swept.Requeued >= 1 && (await api.RequestVariantAsync(owner, id, "contain", null, null, default)).Status == 200, "a lost job or event: the sweep queues the framing again and it renders");
        // A lost attempt: it took the lease and stopped. A duplicate inside the lease is ignored; after it, the sweep retries.
        (api, worker, queue, pipeline, store) = Libraries();
        id = await Ready(api, worker, store, owner, "u-3");
        queue.Lose = true;
        await api.RequestVariantAsync(owner, id, "cover", 0.2, 0.8, default);
        queue.Lose = false;
        var variantKey = (await api.RequestVariantAsync(owner, id, "cover", 0.2, 0.8, default)).Variant!.Key;
        pipeline.ThrowNext = 1;
        var crashed = false;
        try { await worker.ProcessVariantAsync(Folder(owner), id, variantKey, default); } catch (IOException) { crashed = true; }
        Require(crashed && await worker.ProcessVariantAsync(Folder(owner), id, variantKey, default) == "ignored: another attempt is rendering it", "a duplicate during a stopped attempt's lease is ignored (no second render at once)");
        await Task.Delay(Lease + TimeSpan.FromMilliseconds(100));
        await worker.SweepAsync(owner, default);
        Require((await api.RequestVariantAsync(owner, id, "cover", 0.2, 0.8, default)).Status == 200, "after the lease the sweep's retry renders it");
        Pass("render jobs, lost work: a lost job or event is queued again by the sweep and renders; an attempt that stopped holds its lease, a duplicate during it is ignored, and after it the sweep's retry renders");

        // Attempt cap: a framing that keeps failing ends as render-failed, answered once; asking again starts over.
        (api, worker, queue, pipeline, store) = Libraries(maxAttempts: 2);
        id = await Ready(api, worker, store, owner, "u-4");
        queue.Lose = true;
        var (pending, _, _) = await api.RequestVariantAsync(owner, id, "cover", 0.7, 0.7, default);
        queue.Lose = false;
        pipeline.ThrowNext = 100;
        for (var i = 0; i < 2; i++) { try { await worker.ProcessVariantAsync(Folder(owner), id, pending!.Key, default); } catch (IOException) { } await Task.Delay(Lease + TimeSpan.FromMilliseconds(50)); }
        Require(await worker.ProcessVariantAsync(Folder(owner), id, pending!.Key, default) == "failed: render-failed", "after its attempts the framing fails");
        var (_, failedCode, failed) = await api.RequestVariantAsync(owner, id, "cover", 0.7, 0.7, default);
        pipeline.ThrowNext = 0;
        var (_, againCode, _) = await api.RequestVariantAsync(owner, id, "cover", 0.7, 0.7, default);
        Require(failedCode == 503 && failed!.Code == "render-failed" && againCode is 200 or 202, $"render-failed is answered once (503), then asking again starts over ({failedCode} {failed?.Code}, then {againCode})");
        Pass("render jobs, attempt cap: a framing whose attempts all fail ends as render-failed (503), answered once; asking again starts it over");

        // A stale attempt: paused past its lease, overtaken; when it resumes it commits nothing and the bytes stay whole.
        (api, worker, queue, pipeline, store) = Libraries();
        id = await Ready(api, worker, store, owner, "u-5");
        queue.Lose = true;
        var (slow, _, _) = await api.RequestVariantAsync(owner, id, "cover", 0.1, 0.1, default);
        queue.Lose = false;
        pipeline.Gate = new TaskCompletionSource();
        pipeline.Entered = new TaskCompletionSource();
        var gate = pipeline.Gate;
        var stale = Task.Run(() => worker.ProcessVariantAsync(Folder(owner), id, slow!.Key, default));
        await pipeline.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(Lease + TimeSpan.FromMilliseconds(100));
        Require(await worker.ProcessVariantAsync(Folder(owner), id, slow!.Key, default) == "ready", "a second attempt takes the expired lease and commits");
        gate.SetResult();
        var staleOutcome = await stale;
        var (done, doneCode, _) = await api.RequestVariantAsync(owner, id, "cover", 0.1, 0.1, default);
        var link = await api.LinkAsync(owner, id, "variant", slow.Key, default);
        var bytes = await store.DownloadAsync($"{Folder(owner)}/{id}/variants/{done!.Variant!.BytesHash}.webp", default);
        Require(staleOutcome.StartsWith("lost", StringComparison.Ordinal) && doneCode == 200 && link.Link is not null && bytes is not null && PublishedAssets.Sha256Hex(bytes.Content.ToArray()) == done.Variant.BytesHash,
            $"the stale attempt commits nothing ({staleOutcome}); the committed variant and its bytes stay whole and linkable");
        Pass($"render jobs, stale attempt: an attempt paused past its lease is overtaken by a second that commits; when it resumes it commits nothing ({staleOutcome}) and the committed variant's bytes stay whole and linkable");

        // Bounded reads: a master whose size differs from its record is refused before it is opened.
        (api, worker, queue, pipeline, store) = Libraries();
        id = await Ready(api, worker, store, owner, "u-6");
        queue.Lose = true;
        var (big, _, _) = await api.RequestVariantAsync(owner, id, "contain", null, null, default);
        queue.Lose = false;
        var master = $"{Folder(owner)}/{id}/master.webp";
        await store.DeleteIfExistsAsync(master, default);
        await store.UploadAsync(master, new MemoryStream(new byte[3 * 1024 * 1024]), new BlobWriteOptions("image/webp"), default);
        var (opens, downloads) = (store.Opens, store.Downloads);
        Require(await worker.ProcessVariantAsync(Folder(owner), id, big!.Key, default) == "failed: integrity" && store.Opens == opens && store.Downloads == downloads, "a master whose size isn't its record's is refused as damaged without being read");
        // A job object over 4 KB is acknowledged unread.
        var mediaS3 = new RecordingS3();
        var jobs = new CountingStore(new S3BlobStore(mediaS3.Client, "media", null));
        var function = new Function(jobs);
        var jobKey = S3CreatorQueue.JobPrefix + new string('a', 64) + ".json";
        await jobs.UploadAsync(jobKey, new MemoryStream(new byte[Function.MaxJobBytes + 1]), new BlobWriteOptions("application/json"), default);
        (opens, downloads) = (jobs.Opens, jobs.Downloads);
        Require(await function.DispatchAsync(jobKey, default) == "variant ignored: unreadable job" && jobs.Opens == opens && jobs.Downloads == downloads, "a job object over 4 KB is acknowledged without being read");
        Pass("render jobs, bounded reads: a stored master whose size differs from its record is refused as damaged before it is opened; a job object over 4 KB is acknowledged without being read");
    }

    private static async Task Backlog()
    {
        var depth = 0;
        var fail = false;
        var calls = 0;
        var sqs = FakeSdk<IAmazonSQS>.Create((method, request) =>
        {
            Interlocked.Increment(ref calls);
            Require(method == "GetQueueAttributesAsync" && request is GetQueueAttributesRequest { QueueUrl: "https://sqs.invalid/worker" } q
                && q.AttributeNames.Order(StringComparer.Ordinal).SequenceEqual(["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesDelayed", "ApproximateNumberOfMessagesNotVisible"]), $"only the queue's depth is read ({method})");
            if (fail) throw new AmazonServiceException("unavailable") { StatusCode = HttpStatusCode.InternalServerError };
            return new GetQueueAttributesResponse { Attributes = new() { ["ApproximateNumberOfMessages"] = depth.ToString(), ["ApproximateNumberOfMessagesNotVisible"] = "1", ["ApproximateNumberOfMessagesDelayed"] = "0" } };
        });
        var time = new ManualClock();
        var gauge = new SqsCreatorBacklog(sqs, "https://sqs.invalid/worker", time);
        var s3 = new RecordingS3();
        var store = new S3BlobStore(s3.Client, "media", null);
        var api = new CreatorLibrary(store, (_, _) => Task.FromResult<IReadOnlyList<SavedWorld>>([]), (_, _, _) => [],
            new CreatorLibraryOptions { Transport = CreatorTransport.Async, MaxBacklog = 8 }) { Signer = new CreatorStorage("https://media.invalid"), Queue = new TestQueue(), BacklogGauge = gauge };
        var bytes = Batch14Checks.Fixture("rgba.png");
        async Task<int> Ask(string owner, string key) => (await api.BeginUploadAsync(owner, "B", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), key, default)) is { Upload: not null } ? 202 : 503;
        Require(await Ask("a", "k1") == 202 && await Ask("b", "k2") == 202 && calls == 1, $"below the limit uploads are asked for, and the depth is read once for many asks ({calls} reads)");
        depth = 7;
        Require(await Ask("c", "k3") == 202, "within its 10 seconds the cached depth is used");
        time.Advance(SqsCreatorBacklog.Fresh + TimeSpan.FromSeconds(1));
        var refused = await api.BeginUploadAsync("d", "B", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "k4", default);
        Require(refused.Error is { Code: "busy", Status: 503 } && calls == 2, $"when the queue holds 8 (7 waiting + 1 in flight), a new upload from any owner answers 503 busy ({refused.Error?.Code})");
        depth = 0;
        fail = true;
        time.Advance(SqsCreatorBacklog.Fresh + TimeSpan.FromSeconds(1));
        var unknown = await api.BeginUploadAsync("e", "B", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "k5", default);
        Require(unknown.Error is { Code: "busy" }, "a depth that can't be read counts as full (fail closed)");
        fail = false;
        time.Advance(SqsCreatorBacklog.FailedFor + TimeSpan.FromMilliseconds(10));
        Require(await Ask("e", "k6") == 202, "and is read again 2 seconds later");
        Pass("global backlog: the worker queue's real depth (waiting, in flight and delayed messages; read at most every 10 seconds) bounds every owner's new uploads (503 busy at the limit); a depth that can't be read counts as full and is read again after 2 seconds");
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan by) => now += by;
    }

    private static async Task LatePut()
    {
        // D2's late retry, locally: the upload is ready and its quarantined object deleted; a retried PUT through the old
        // URL then creates the object again (If-None-Match: * passes on an absent key). The worker leaves the terminal
        // state alone and deletes the late object.
        var (api, worker, _, _, store) = Libraries();
        const string owner = "late";
        var bytes = Batch14Checks.Fixture("rgba.png");
        var (upload, _, _) = await api.BeginUploadAsync(owner, "Late", "image/png", bytes.Length, PublishedAssets.Sha256Hex(bytes), "l-1", default);
        var key = $"quarantine/{CreatorLibrary.OwnerHash(owner)}/{upload!.UploadId}";
        await store.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
        Require(await worker.ProcessUploadAsync(key, default) == "ready" && await store.GetPropertiesAsync(key, default) is null, "the upload is ready and its quarantined object is gone");
        var before = (await api.UploadStatusAsync(owner, upload.UploadId, default)).Status!;
        await store.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions("image/png", null, BlobWriteCondition.IfNotExists), default);
        var outcome = await worker.ProcessUploadAsync(key, default);
        var after = (await api.UploadStatusAsync(owner, upload.UploadId, default)).Status!;
        Require(outcome == "ignored: ready" && await store.GetPropertiesAsync(key, default) is null && after.Status == "ready" && after.Image!.Id == before.Image!.Id && (await api.ListAsync(owner, default)).Images.Count == 1,
            $"the late object is deleted and the terminal state is unchanged ({outcome})");
        Pass("late PUT (checklist D2, locally): after an upload is ready and its quarantined object deleted, a retried PUT recreates the object; the worker leaves the ready upload and its one picture alone and deletes the late object");
    }

    // ---- 4. flags ----

    private static async Task<string?> StartupRefusal(Func<ApiHost> make)
    {
        try { await using var host = make(); _ = host.Server; return null; }
        catch (Exception e) { return e.ToString(); }
    }

    private static readonly IAmazonSQS QuietSqs = FakeSdk<IAmazonSQS>.Create((_, _) => new GetQueueAttributesResponse { Attributes = new() { ["ApproximateNumberOfMessages"] = "0" } });
    private static void Sqs(IServiceCollection services) { services.RemoveAll<IAmazonSQS>(); services.AddSingleton(QuietSqs); }

    private static async Task Flags()
    {
        var creatorOnly = await StartupRefusal(() => new ApiHost(new FakePublication(), catalog: false, composed: true, settings: new Dictionary<string, string>
            { ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/q", ["CreatorLibrary:AllowedOwners"] = "alice" }, extraServices: Sqs));
        Require(creatorOnly?.Contains("needs the verified catalog registry") == true, "the creator library without the catalog refuses to start: " + creatorOnly?[..Math.Min(300, creatorOnly.Length)]);
        var noMedia = await StartupRefusal(() => Composed(new RecordingS3(), new FakeCatalog(), new Dictionary<string, string>
            { ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/q", ["CreatorLibrary:AllowedOwners"] = "alice" }, Sqs));
        Require(noMedia?.Contains("needs the server's media") == true, "the creator library with the catalog but without the server's media refuses to start");
        var curatedOnly = await StartupRefusal(() => new ApiHost(new FakePublication(), catalog: false, composed: true, settings: new Dictionary<string, string>
            { ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = "curated/v1/", ["CuratedMedia:CatalogSha256"] = CatalogSha }));
        Require(curatedOnly?.Contains("CuratedMedia:Enabled needs the verified catalog registry") == true, "the curated release without the catalog refuses to start");
        var unversioned = await StartupRefusal(() => Composed(new RecordingS3(), new FakeCatalog(), new Dictionary<string, string>
            { ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = "curated/", ["CuratedMedia:CatalogSha256"] = CatalogSha }));
        Require(unversioned?.Contains("versioned release prefix") == true, "an unversioned curated prefix refuses to start");
        var creator = new Dictionary<string, string>
        {
            ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = CuratedRelease.Prefix, ["CuratedMedia:CatalogSha256"] = CatalogSha,
            ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/q",
        };
        var unrestricted = await StartupRefusal(() => Composed(new RecordingS3(), new FakeCatalog(), creator, Sqs));
        var both = await StartupRefusal(() => Composed(new RecordingS3(), new FakeCatalog(), new Dictionary<string, string>(creator) { ["CreatorLibrary:AllowedOwners"] = "alice", ["CreatorLibrary:OpenToAll"] = "true" }, Sqs));
        Require(unrestricted?.Contains("needs CreatorLibrary:AllowedOwners") == true && both?.Contains("can't both be set") == true, "the creator library without an allowlist (or explicit OpenToAll), or with both, refuses to start");
        Pass("no flag-only path: the creator library without the verified catalog, or without the server's media in it, and the curated release without the catalog each refuse to start (so nothing can be uploaded or picked that the ordinary publish would silently leave out); an unversioned curated prefix refuses too; the creator library is restricted by default: without CreatorLibrary:AllowedOwners or an explicit OpenToAll (or with both) it refuses to start");
    }

    // ---- 5. the whole dev composition ----

    private static async Task WholeDev()
    {
        var s3 = new RecordingS3();
        await Released(s3);
        var table = new FakeCatalog();
        var dev = new Dictionary<string, string>
        {
            ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = CuratedRelease.Prefix, ["CuratedMedia:CatalogSha256"] = CatalogSha,
            ["CreatorLibrary:Enabled"] = "true", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/worker",
            ["CreatorLibrary:AllowedOwners"] = "alice",
        };
        string version, creatorHash;
        var host = Composed(s3, table, dev, Sqs);
        try
        {
            var library = host.Services.GetRequiredService<CreatorLibrary>();
            var verified = host.Services.GetRequiredService<WorldRegistry>().Verified!;
            Require(library.BacklogGauge is SqsCreatorBacklog && library.Pipeline is null && verified.Creator == library && verified.Media is ICuratedPreload,
                "the dev composition: the verified catalog registry, the curated release as its media, the creator library (no decoder, SQS backlog) as its creator source");
            using var alice = host.Client("alice");
            using var guest = host.Client(null);
            // Restricted activation: only the listed account sees the library; anyone else gets 404 as if it were off.
            using (var bob = host.Client("bob"))
            {
                var bobList = await bob.GetAsync("/api/image-library");
                var bobAsk = await bob.PostAsJsonAsync("/api/image-library/uploads", new { name = "x", contentType = "image/png", bytes = 10, sha256 = new string('a', 64) });
                Require(bobList.StatusCode == HttpStatusCode.NotFound && bobAsk.StatusCode == HttpStatusCode.NotFound && (await alice.GetAsync("/api/image-library")).IsSuccessStatusCode,
                    $"restricted to alice: bob's list and ask answer 404 ({(int)bobList.StatusCode}, {(int)bobAsk.StatusCode}), alice's list answers 200");
            }
            var media = new S3BlobStore(s3.Client, "media-dev", null);
            var worker = new Function(media);
            var context = new Batch14Checks.Context();
            var bytes = Batch14Checks.Fixture("rgba.png");
            var ask = JsonNode.Parse(await (await alice.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/image-library/uploads")
            {
                Content = JsonContent.Create(new { name = "Dev", contentType = "image/png", bytes = bytes.LongLength, sha256 = PublishedAssets.Sha256Hex(bytes) }),
                Headers = { { "Idempotency-Key", "dev-1" } },
            })).Content.ReadAsStringAsync())!;
            var uploadId = ask["uploadId"]!.GetValue<string>();
            var key = $"quarantine/{CreatorLibrary.OwnerHash("alice")}/{uploadId}";
            await media.UploadAsync(key, new MemoryStream(bytes), new BlobWriteOptions("image/png"), default);
            Require((await worker.HandleAsync(Batch14Checks.Notification("d-1", key), context)).BatchItemFailures.Count == 0, "the worker processes the upload");
            var id = JsonNode.Parse(await alice.GetStringAsync($"/api/image-library/uploads/{uploadId}"))!["image"]!["id"]!.GetValue<string>();
            var framing = new { fit = "cover", focus = new { x = 0.5, y = 0.4 } };
            Require((int)(await alice.PostAsJsonAsync($"/api/image-library/{id}/variants", framing)).StatusCode == 202, "a framing is asked for");
            var jobs = new List<string>();
            await foreach (var item in media.ListAllAsync(S3CreatorQueue.JobPrefix, includeMetadata: false)) jobs.Add(item.Name);
            Require(jobs.Count == 1 && (await worker.HandleAsync(Batch14Checks.Notification("d-2", jobs[0]), context)).BatchItemFailures.Count == 0, "and rendered by the worker from its job");
            var variant = JsonNode.Parse(await (await alice.PostAsJsonAsync($"/api/image-library/{id}/variants", framing)).Content.ReadAsStringAsync())!;
            creatorHash = variant["variant"]!["bytesHash"]!.GetValue<string>();
            // One world with a creator picture on the opening screen and the curated sounds.
            var doc = Batch11Checks.RealStoryGame("devworld");
            doc["game"]!["cutaways"]![0]!["image"] = new JsonObject { ["library"] = "creator", ["id"] = id, ["fit"] = "cover", ["focus"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.4 } };
            var saved = await Send(alice.PostAsJsonAsync("/api/games", new { gameId = "devworld", name = "devworld", document = doc }));
            Require(saved.Status is >= 200 and < 300, $"the world saves (the creator fence is composed): {saved.Status} {saved.Body}");
            var preview = JsonNode.Parse(await (await alice.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "devworld", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            var published = await Send(alice.PostAsJsonAsync("/api/worlds/publish", new { gameId = "devworld", operationId = "dev-p", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
            Require(published.Status == 200, $"the world publishes: {published.Status} {published.Body}");
            version = JsonNode.Parse(published.Body)!["version"]!.GetValue<string>();
            var manifest = JsonNode.Parse(await guest.GetStringAsync($"/assets/{version}/manifest.json"))!;
            Require(manifest["images"]!.AsArray().Any(i => i!["library"]!.GetValue<string>() == "creator" && i["variants"]![0]!["bytesHash"]!.GetValue<string>() == creatorHash)
                && manifest["images"]!.AsArray().Any(i => i!["library"]!.GetValue<string>() == "curated") && manifest["sounds"]!.AsArray().Count == 3, "its manifest pins the creator variant, the curated picture and the three curated sounds");
            Require((await guest.GetAsync($"/assets/{version}/{creatorHash}")).IsSuccessStatusCode, "and a player reads the creator variant from the version's copy");
        }
        finally { await host.DisposeAsync(); }
        Pass("the whole dev composition (catalog + curated release + creator library restricted to one account: another account's list and ask answer 404; worker over the same bucket): upload through the signed PUT and the worker, a framing rendered from its job, a world with the creator picture and curated media saved, previewed and published from the preloads, and its manifest and creator variant served to a player");

        // Rollback of the creator library: off again, the routes are gone and the published revision still reads.
        var off = Composed(s3, table, new Dictionary<string, string>
        {
            ["CuratedMedia:Enabled"] = "true", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = CuratedRelease.Prefix, ["CuratedMedia:CatalogSha256"] = CatalogSha,
        });
        try
        {
            using var alice = off.Client("alice");
            using var guest = off.Client(null);
            Require((await alice.GetAsync("/api/image-library")).StatusCode == HttpStatusCode.NotFound && off.Services.GetService<CreatorLibrary>() is null, "with CreatorLibrary off the library's routes are gone");
            Require((await guest.GetAsync($"/assets/{version}/manifest.json")).IsSuccessStatusCode && (await guest.GetAsync($"/assets/{version}/{creatorHash}")).IsSuccessStatusCode, "and the published revision's manifest and creator variant still read");
            Require((await alice.GetAsync("/api/worlds/published-game/devworld")).IsSuccessStatusCode, "the world stays published");
        }
        finally { await off.DisposeAsync(); }
        Pass("creator library rollback: turned off (catalog and curated still on), its routes are gone, and the already published revision's manifest and creator variant still read; the world stays published");
    }

    /// <summary>Every bytesHash a published manifest pins (images' variants and sounds).</summary>
    private static List<string> Hashes(JsonNode? node)
    {
        var found = new List<string>();
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o) foreach (var (k, v) in o) { if (k == "bytesHash" && v is JsonValue s) found.Add(s.GetValue<string>()); else Walk(v); }
            else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        Walk(node);
        return found.Distinct().ToList();
    }

    /// <summary>
    /// #155 Stage A (#153 8191956720): the curated release on by the template value alone (creator library off, no
    /// allowlist), then its rollback (the template back to "false"), then its re-activation, over the same stores.
    /// </summary>
    private static async Task CuratedRollback()
    {
        var s3 = new RecordingS3();
        await Released(s3);
        var table = new FakeCatalog();
        // The dev template's values: the release pinned, the creator library known but "false".
        Dictionary<string, string> Template(bool curated) => new()
        {
            ["CuratedMedia:Enabled"] = curated ? "true" : "false", ["CuratedMedia:Bucket"] = "media-dev", ["CuratedMedia:Prefix"] = CuratedRelease.Prefix, ["CuratedMedia:CatalogSha256"] = CatalogSha,
            ["CreatorLibrary:Enabled"] = "false", ["CreatorLibrary:Bucket"] = "media-dev", ["CreatorLibrary:QueueUrl"] = "https://sqs.invalid/worker",
        };
        string version;
        byte[] manifestBytes, chunkBytes;
        var pinned = new Dictionary<string, byte[]>();
        async Task<(int Status, string Body)> Publish(HttpClient client, string id, string op)
        {
            var preview = await Send(client.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = id, sceneId = "valley", cx = new[] { 0 } }));
            var ticket = preview.Status == 200 ? JsonNode.Parse(preview.Body)!["placementTicket"]?.GetValue<string>() : null;
            if (ticket is null) return (preview.Status, preview.Body);
            var published = await Send(client.PostAsJsonAsync("/api/worlds/publish", new { gameId = id, operationId = op, placementTicket = ticket }));
            return (published.Status, published.Body);
        }

        // 1. Stage A on: curated media resolves, the creator library doesn't exist.
        var on = Composed(s3, table, Template(true), Sqs);
        try
        {
            Require(on.Services.GetRequiredService<WorldRegistry>().Verified!.Media is ICuratedPreload && on.Services.GetService<CreatorLibrary>() is null, "Stage A: the registry's media is the S3 release and no creator library is composed");
            using var owner = on.Client("owner");
            using var guest = on.Client(null);
            Require((await owner.GetAsync("/api/image-library")).StatusCode == HttpStatusCode.NotFound && (await guest.GetAsync("/api/image-library")).StatusCode == HttpStatusCode.NotFound, "Stage A: the creator library's route answers 404, signed in or not");
            Require((await Send(owner.PostAsJsonAsync("/api/games", new { gameId = "stagea", name = "stagea", document = Batch11Checks.RealStoryGame("stagea") }))).Status is >= 200 and < 300, "Stage A: a world on curated pictures and sounds saves");
            var published = await Publish(owner, "stagea", "a-1");
            Require(published.Status == 200, $"Stage A: and publishes from the release: {published.Status} {published.Body}");
            version = JsonNode.Parse(published.Body)!["version"]!.GetValue<string>();
            manifestBytes = await guest.GetByteArrayAsync($"/assets/{version}/manifest.json");
            var manifest = JsonNode.Parse(manifestBytes)!;
            Require(manifest["images"]!.AsArray().Count > 0 && manifest["images"]!.AsArray().All(i => i!["library"]!.GetValue<string>() == "curated") && manifest["sounds"]!.AsArray().Count == 3, "Stage A: its manifest pins curated pictures only and the three curated sounds");
            foreach (var hash in Hashes(manifest)) pinned[hash] = await guest.GetByteArrayAsync($"/assets/{version}/{hash}");
            chunkBytes = await guest.GetByteArrayAsync($"/chunks/{version}/valley/0.json");
        }
        finally { await on.DisposeAsync(); }
        Pass($"Stage A on (template CuratedMedia true, CreatorLibrary false, no allowlist): /api/image-library answers 404 signed in and out; a world on curated media saves and publishes, its manifest pins curated pictures only and 3 sounds ({pinned.Count} pinned files read by a player)");

        // 2. Rollback (template back to "false"): the published copy keeps serving the same bytes; nothing new resolves curated media.
        var off = Composed(s3, table, Template(false), Sqs);
        try
        {
            Require(off.Services.GetRequiredService<WorldRegistry>().Verified!.Media is null && off.Services.GetService<S3CuratedFiles>() is null, "rolled back: no curated release is composed");
            using var owner = off.Client("owner");
            using var guest = off.Client(null);
            Require((await guest.GetByteArrayAsync($"/assets/{version}/manifest.json")).AsSpan().SequenceEqual(manifestBytes), "rolled back: the published manifest serves the same bytes");
            foreach (var (hash, bytes) in pinned) Require((await guest.GetByteArrayAsync($"/assets/{version}/{hash}")).AsSpan().SequenceEqual(bytes), $"rolled back: pinned file {hash} serves the same bytes");
            Require((await guest.GetByteArrayAsync($"/chunks/{version}/valley/0.json")).AsSpan().SequenceEqual(chunkBytes), "rolled back: the published chunk serves the same bytes");
            Require((await owner.GetAsync("/api/worlds/published-game/stagea")).IsSuccessStatusCode, "rolled back: the world stays published");
            var again = await Publish(owner, "stagea", "a-2");
            Require(again.Status == 400, $"rolled back: publishing the curated world again is refused (400): {again.Status} {again.Body}");
            var saved = await Send(owner.PostAsJsonAsync("/api/games", new { gameId = "stagea-new", name = "stagea-new", document = Batch11Checks.RealStoryGame("stagea-new") }));
            var fresh = saved.Status is >= 200 and < 300 ? await Publish(owner, "stagea-new", "n-1") : (saved.Status, saved.Body);
            Require(saved.Status is >= 200 and < 300 && fresh.Status == 400, $"rolled back: a new world on curated media saves (Studio keeps its choices) but doesn't publish (400): save {saved.Status}, publish {fresh.Status}");
            Require((await guest.GetByteArrayAsync($"/assets/{version}/manifest.json")).AsSpan().SequenceEqual(manifestBytes), "rolled back: the refused publishes left the published copy unchanged");
            Console.WriteLine($"  rollback refusals: republish {again.Status}; new world save {saved.Status}, publish {fresh.Status}");
        }
        finally { await off.DisposeAsync(); }
        Pass($"Stage A rollback (template CuratedMedia false): the published manifest, all {pinned.Count} pinned files and the chunk serve byte-identical and the world stays published; a republish and a new curated world's publish are refused (400; the save itself is kept) and change nothing");

        // 3. Re-activation (the reviewed change applied again): the same copy still serves and curated publishing works again.
        var back = Composed(s3, table, Template(true), Sqs);
        try
        {
            using var owner = back.Client("owner");
            using var guest = back.Client(null);
            Require((await guest.GetByteArrayAsync($"/assets/{version}/manifest.json")).AsSpan().SequenceEqual(manifestBytes), "re-activated: the first published copy is unchanged");
            var republished = await Publish(owner, "stagea", "a-3");
            Require(republished.Status == 200, $"re-activated: the curated world publishes again: {republished.Status} {republished.Body}");
        }
        finally { await back.DisposeAsync(); }
        Pass("Stage A re-activation: the first published copy is unchanged and the curated world publishes again");
    }
}
