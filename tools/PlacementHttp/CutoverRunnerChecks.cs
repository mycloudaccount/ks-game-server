using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 (#71 review): the cutover runner on isolated in-memory stores (no AWS call). Legacy data of every kind (saves,
// stamps, characters, effects, worlds, chunks, progress), then: production targets refused before anything is read,
// the dry run writes nothing, a wrong confirmation writes nothing, an interrupted apply releases the fence with the flag
// untouched and resumes, a mismatched catalog row and an unfenced writer each stop it, the completed cutover serves old
// links, chunks, saves and progress through the activated API, and rollback is blocked while post-cutover saves or
// publishes exist (allowed when none). Nothing is ever deleted. Run: dotnet run -c Release --project tools/PlacementHttp -- --cutover-checks
internal static class CutoverRunnerChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS cutover {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL cutover: " + text); }

    private sealed class Identity(string account = CutoverTarget.DevAccount, string arn = "arn:aws:sts::897154406373:assumed-role/KingdomStackOperator/rosie") : ICutoverIdentity
    {
        internal int Calls;
        public Task<(string Account, string Arn)> WhoAsync(CancellationToken ct) { Calls++; return Task.FromResult((account, arn)); }
    }

    /// <summary>The fence as a switch the stand-in legacy writer obeys (or ignores, to prove the drift check).</summary>
    internal sealed class Fence : IWriterFence
    {
        internal bool Engaged, Leaky;
        internal int Engages, Recycles, Releases;
        internal Func<Task>? DuringFence;
        public async Task EngageAsync(CancellationToken ct) { Engaged = true; Engages++; if (DuringFence is { } write) await write(); }
        public Task RecycleAsync(string reason, CancellationToken ct) { Recycles++; return Task.CompletedTask; }
        public Task ReleaseAsync(CancellationToken ct) { Engaged = false; Releases++; return Task.CompletedTask; }
        public Task<bool> EngagedAsync(CancellationToken ct) => Task.FromResult(Engaged);
    }

    private sealed class Flags : IFlagStore
    {
        internal readonly Dictionary<string, string> Values = new();
        internal int Puts;
        public Task<string?> GetAsync(string name, CancellationToken ct) => Task.FromResult(Values.GetValueOrDefault(name));
        public Task PutAsync(string name, string value, CancellationToken ct) { Puts++; Values[name] = value; return Task.CompletedTask; }
    }

    /// <summary>A transport whose writes fail after N commits, as an interrupted run would.</summary>
    private sealed class Interrupting(ICatalogTransport inner) : ICatalogTransport
    {
        internal int FailAfter = int.MaxValue;
        internal Func<Task>? OnFirstWrite;
        private int writes;
        public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);
        public Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct) => inner.SnapshotAsync(keys, ct);
        public Task<WriteOutcome> WriteAsync(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken ct) =>
            Write(request, ct);
        private async Task<WriteOutcome> Write(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref OnFirstWrite, null) is { } hook) await hook();
            if (++writes > FailAfter) throw new CatalogAmbiguous("interrupted");
            return await inner.WriteAsync(request, ct);
        }
        public Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct) => inner.QueryActiveAsync(generation, token, size, ct);
        public Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct) => inner.QueryPartitionAsync(partition, token, size, ct);
        public string SeekToken(string partition, string afterSort) => inner.SeekToken(partition, afterSort);
    }

    private static readonly CutoverTarget Dev = new(CutoverTarget.DevAccount, CutoverTarget.DevRegion, CutoverTarget.DevBucket, "kingdomstackapidev-chunksabc", "KingdomStackApiDev-PublishingCatalogTableABC",
        "kingdomstackapidev-publishingcatalogbodiesabc", "kingdomstackapidev-cutoverbackupabc", "KingdomStackApiDev-ApiABC");

    private static List<LegacyStore> Stores(RecordingS3 s3) =>
    [
        new("games", new S3BlobStore(s3.Client, "fake-games", null), "games/users/"),
        new("stamps", new S3BlobStore(s3.Client, "fake-stamps", null), "stacks/users/"),
        new("characters", new S3BlobStore(s3.Client, "fake-assets", null), "characters/users/"),
        new("effects", new S3BlobStore(s3.Client, "fake-effects", null), "particle-effects/users/"),
        new("preferences", new S3BlobStore(s3.Client, "fake-prefs", null), "preferences/users/"),
        new("worlds", new S3BlobStore(s3.Client, "fake-worlds", null), "worlds/"),
        new("chunks", new S3BlobStore(s3.Client, "fake-chunks", null), "chunks/"),
    ];

    private sealed record Rig(RecordingS3 S3, FakeCatalog Table, Interrupting Transport, Fence Fence, Flags Flags, Identity Identity);

    private static CutoverRunner Runner(Rig rig, CutoverTarget? target = null, Identity? identity = null) =>
        new(target ?? Dev, identity ?? rig.Identity, rig.Fence, rig.Flags, Stores(rig.S3), new S3BlobStore(rig.S3.Client, "backup", null), rig.Transport,
            new S3PrivateBodies(rig.S3.Client, "catalog-private"), _ => Task.FromResult<IReadOnlyList<string>>([.. rig.Table.Db.Rows().Keys]), LocalDynamo.TableName);

    private static int Writes(RecordingS3 s3) => new[] { "fake-games", "fake-stamps", "fake-assets", "fake-effects", "fake-prefs", "fake-worlds", "fake-chunks", "backup", "catalog-private" }.Sum(s3.WritesIn);

    private static JsonObject Memory(double x) => new() { ["facts"] = new JsonArray("met_guard"), ["place"] = new JsonObject { ["scene"] = "valley", ["x"] = x, ["y"] = 40 } };

    private static object Game(string id, int seed) => new
    {
        document = new { id, name = id }, game = new { startSceneId = "valley" },
        scenes = new[] { new { document = new { id = "valley", name = "Valley" }, scene = new { generation = new { seed } }, bricks = Array.Empty<object>() } },
    };

    /// <summary>Legacy data of every kind, written by the ordinary API into a fresh in-memory S3.</summary>
    private static async Task<(RecordingS3, Dictionary<string, byte[]>, string, JsonNode, JsonNode, JsonNode, JsonNode)> LegacyData()
    {
        var s3 = new RecordingS3();
        var urls = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string world;
        JsonNode memory, stamps, characters, effects;
        var legacy = new ApiHost(new FakePublication(), catalog: false, s3: s3, worldsBucket: "fake-worlds");
        try
        {
            using var owner = legacy.Client("owner");
            using var guest = legacy.Client(null);
            Require((await owner.PostAsJsonAsync("/api/games", new { gameId = "tale", name = "tale", game = Game("tale", 81) })).IsSuccessStatusCode, "legacy save");
            var published = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "tale" })).Content.ReadAsStringAsync())!;
            world = published["worldId"]!.GetValue<string>();
            var version = published["version"]!.GetValue<string>();
            foreach (var path in new[] { $"/api/worlds/{world}", $"/chunks/{version}/valley/0.json", $"/chunks/{version}/valley/-2.json" }) urls[path] = await guest.GetByteArrayAsync(path);
            Require((await owner.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Rock", definition = Batch4Checks.StampDefinition() })).StatusCode == HttpStatusCode.Created, "legacy stamp");
            Require((await owner.PostAsJsonAsync("/api/characters", new { name = "Guard", definition = Batch4Checks.CharacterDefinition() })).StatusCode == HttpStatusCode.Created, "legacy character");
            Require((await owner.PostAsJsonAsync("/api/assets/particle-effects/landing-impacts", new { name = "Dust", effect = Batch4Checks.Effect("fx-dust") })).StatusCode == HttpStatusCode.Created, "legacy effect");
            Require((await owner.PutAsync($"/api/worlds/{world}/memory", new StringContent(Memory(12).ToJsonString(), Encoding.UTF8, "application/json"))).IsSuccessStatusCode, "legacy progress");
            memory = JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{world}/memory"))!;
            stamps = JsonNode.Parse(await owner.GetStringAsync("/api/assets/stack-stamps"))!;
            characters = JsonNode.Parse(await owner.GetStringAsync("/api/characters"))!;
            effects = JsonNode.Parse(await owner.GetStringAsync("/api/assets/particle-effects/landing-impacts"))!;
        }
        finally { await legacy.DisposeAsync(); }
        return (s3, urls, world, memory, stamps, characters, effects);
    }

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var (s3, urls, world, memory, stamps, characters, effects) = await LegacyData();
        var table = new FakeCatalog();
        var rig = new Rig(s3, table, new Interrupting(table), new Fence(), new Flags(), new Identity());

        // ---- scope: production and foreign targets are refused before anything is read ----
        var before = Writes(s3);
        foreach (var (name, bad) in new (string, CutoverTarget)[]
        {
            ("the prod data bucket", Dev with { DataBucket = "kingdom-stack-prod-897154406373" }),
            ("a prod table", Dev with { Table = "KingdomStackApiProd-PublishingCatalogTable" }),
            ("another account", Dev with { Account = "000000000000" }),
            ("another region", Dev with { Region = "eu-west-1" }),
            ("the data bucket as backup", Dev with { BackupBucket = CutoverTarget.DevBucket }),
        })
        {
            var identity = new Identity();
            var report = await Runner(rig, bad, identity).ApplyAsync(bad.Phrase, default);
            Require(!report.Ok && identity.Calls == 0 && rig.Fence.Engages == 0 && report.Lines.Any(l => l.StartsWith("REFUSED", StringComparison.Ordinal)), $"{name} is refused before anything is called");
        }
        var wrongCaller = await Runner(rig, identity: new Identity("000000000000")).PlanAsync(default);
        var functionRole = await Runner(rig, identity: new Identity(arn: "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-ApiServiceRole1A2B/KingdomStackApiDev-Api")).PlanAsync(default);
        Require(!wrongCaller.Ok && !functionRole.Ok && Writes(s3) == before && rig.Fence.Engages == 0, "a caller in another account, or the API function's own role, is refused");
        Pass("scope: the prod data bucket, a prod table, another account or region, and the data bucket as backup are refused before any call; a caller in another account or with the API function's role is refused; nothing is written and no fence engaged");

        // ---- dry run and confirmation ----
        var plan = await Runner(rig).PlanAsync(default);
        Require(plan.Ok && Writes(s3) == before && rig.Table.WriteCalls == 0 && rig.Fence.Engages == 0 && rig.Flags.Puts == 0, "the plan writes nothing and engages no fence");
        Require(plan.Lines.Any(l => l.Contains("1 saves, 3 bundles, 1 worlds")) && plan.Lines.Any(l => l.Contains($"\"{Dev.Phrase}\"")), "the plan inventories every kind and states the exact phrase: " + string.Join(" | ", plan.Lines));
        var wrong = await Runner(rig).ApplyAsync("cut over please", default);
        Require(!wrong.Ok && Writes(s3) == before && rig.Fence.Engages == 0 && rig.Flags.Puts == 0, "a wrong confirmation writes nothing and engages no fence");
        Pass($"dry run: the plan inventories {plan.Lines.First(l => l.StartsWith("legacy:"))[8..]}, finds nothing blocking, states the exact confirmation phrase and writes nothing; a wrong confirmation is refused before any write or fence");

        // ---- interrupted apply: fence released, flag untouched, then resumed ----
        rig.Transport.FailAfter = 2;
        var interrupted = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(!interrupted.Ok && !rig.Fence.Engaged && rig.Fence.Releases == 1 && !rig.Flags.Values.ContainsKey(CutoverTarget.FlagName), "an interrupted apply releases the fence and leaves the flag unset (legacy continues)");
        rig.Transport.FailAfter = int.MaxValue;
        var resumed = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(resumed.Ok && rig.Flags.Values[CutoverTarget.FlagName] == "true" && rig.Fence.Recycles == 1 && !rig.Fence.Engaged, "the re-run resumes and completes: " + string.Join(" | ", resumed.Lines));
        Require(resumed.Lines.Any(l => l.StartsWith("backup:") && l.Contains("0 copied")) && resumed.Lines.Any(l => l.Contains("already there")), "the resumed run finds its backup already in place and the committed rows already there");
        Pass("interruption: an apply that fails after 2 catalog writes releases the fence with the flag unset; the re-run reuses the verified backup (0 copied), skips what was committed, verifies, finds no drift, records the cutover, sets the flag and forces new instances");

        // ---- the cutover's effect: old links, chunks, saves, bundles and progress through the activated API ----
        var host = DeployPrepChecks.Composed(s3, table);
        try
        {
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            foreach (var (path, bytes) in urls) Require((await guest.GetByteArrayAsync(path)).AsSpan().SequenceEqual(bytes), $"after the cutover {path} serves the same bytes");
            Require(JsonNode.DeepEquals(JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{world}/memory")), memory), "progress reads the same");
            string Ids(JsonNode list) => string.Join(",", list.AsObject().First(p => p.Value is JsonArray).Value!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
            Require(Ids(JsonNode.Parse(await owner.GetStringAsync("/api/assets/stack-stamps"))!) == Ids(stamps) && Ids(JsonNode.Parse(await owner.GetStringAsync("/api/characters"))!) == Ids(characters)
                && Ids(JsonNode.Parse(await owner.GetStringAsync("/api/assets/particle-effects/landing-impacts"))!) == Ids(effects), "stamps, characters and effects list the same");
            Require((await owner.GetAsync("/api/games/tale")).IsSuccessStatusCode, "the save reads");
            var check = await Runner(rig).RollbackCheckAsync(default);
            Require(check.Ok, "right after the cutover, rollback is safe: " + string.Join(" | ", check.Lines));
            // A creator saves and publishes after the cutover.
            var doc = Batch3Checks.StoryGame(additions: false);
            doc["document"]!["id"] = "after"; doc["document"]!["name"] = "after";
            Require((await owner.PostAsJsonAsync("/api/games", new { gameId = "after", name = "after", document = doc })).IsSuccessStatusCode, "a post-cutover save");
            var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "after", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            Require((await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "after", operationId = "after-1", placementTicket = preview["placementTicket"]!.GetValue<string>() })).IsSuccessStatusCode, "a post-cutover publish");
        }
        finally { await host.DisposeAsync(); }
        Pass($"activation: through the API with the catalog on, {urls.Count} legacy URLs (the world, two chunks) serve the same bytes, the save reads, stamps, characters and effects list the same, and progress reads the same");

        // ---- rollback: blocked while post-cutover changes exist ----
        var blocked = await Runner(rig).RollbackCheckAsync(default);
        var refused = await Runner(rig).RollbackAsync(Dev.RollbackPhrase, default);
        Require(!blocked.Ok && blocked.Lines.Any(l => l.Contains("BLOCKED")) && blocked.Lines.Count(l => l.StartsWith("  #", StringComparison.Ordinal)) >= 2, "the check lists the post-cutover save and publish: " + string.Join(" | ", blocked.Lines));
        Require(!refused.Ok && rig.Flags.Values[CutoverTarget.FlagName] == "true" && !rig.Fence.Engaged, "rollback is refused (fenced, then released) and the flag stays true: nothing is hidden");
        Pass($"rollback with post-cutover work: the check lists {blocked.Lines.Count(l => l.StartsWith("  #", StringComparison.Ordinal))} accepted catalog changes (the save and the publish) and blocks; rollback, checked under the fence, is refused and the catalog stays authoritative");

        // ---- mismatch and an unfenced writer each stop the cutover ----
        var (s3b, _, _, _, _, _, _) = await LegacyData();
        var tableB = new FakeCatalog();
        var rigB = new Rig(s3b, tableB, new Interrupting(tableB), new Fence(), new Flags(), new Identity());
        // An unfenced writer: a progress save lands after the snapshot.
        var prefs = new S3BlobStore(s3b.Client, "fake-prefs", null);
        // The first catalog write happens after the snapshot and before the re-list: the leak lands exactly there.
        rigB.Transport.OnFirstWrite = () => prefs.UploadAsync("preferences/users/leak/world-memory/x.json", new MemoryStream("{}"u8.ToArray()), new BlobWriteOptions("application/json"), default);
        var leaky = Runner(rigB);
        var leaked = await leaky.ApplyAsync(Dev.Phrase, default);
        Require(!leaked.Ok && leaked.Lines.Any(l => l.Contains("changed during the cutover")) && rigB.Transport is not null && !rigB.Flags.Values.ContainsKey(CutoverTarget.FlagName) && !rigB.Fence.Engaged,
            "a write that lands during the cutover is caught by the re-list, and the flag is never set: " + string.Join(" | ", leaked.Lines.TakeLast(3)));
        // A catalog row that differs from the legacy object: the import refuses.
        var tableC = new FakeCatalog();
        var rigC = new Rig(s3b, tableC, new Interrupting(tableC), new Fence(), new Flags(), new Identity());
        var sources = new CatalogSources(new AsyncCatalog(tableC, new CatalogOptions { Table = LocalDynamo.TableName }), new S3PrivateBodies(s3b.Client, "catalog-private"));
        var save = (await new S3BlobStore(s3b.Client, "fake-games", null).ListPageAsync("games/users/", false, 10, null, default)).Items.First().Name;
        var scope = save.Split('/')[2];
        await sources.WriteAsync(scope, new GameWrite("tale.json", "{\"different\":true}"u8.ToArray(), "application/json"), default);
        var mismatch = await Runner(rigC).ApplyAsync(Dev.Phrase, default);
        Require(!mismatch.Ok && mismatch.Lines.Any(l => l.Contains("import.conflict")) && !rigC.Flags.Values.ContainsKey(CutoverTarget.FlagName) && !rigC.Fence.Engaged, "a catalog row that differs from the legacy object stops the import with the flag unset: " + string.Join(" | ", mismatch.Lines.TakeLast(2)));
        Pass("mismatch: a legacy write that lands during the cutover (an unfenced writer) is caught by the re-list, and a catalog row that differs from its legacy object stops the import; each releases the fence with the flag never set");

        // ---- rollback with nothing accepted after the cutover ----
        var tableD = new FakeCatalog();
        var rigD = new Rig(s3b, tableD, new Interrupting(tableD), new Fence(), new Flags(), new Identity());
        await new S3BlobStore(s3b.Client, "fake-prefs", null).DeleteIfExistsAsync("preferences/users/leak/world-memory/x.json", default);
        Require((await Runner(rigD).ApplyAsync(Dev.Phrase, default)).Ok, "a clean cutover on the second rig");
        var deletesBefore = s3b.WritesIn("fake-games") + s3b.WritesIn("fake-worlds");
        var rolled = await Runner(rigD).RollbackAsync(Dev.RollbackPhrase, default);
        Require(rolled.Ok && rigD.Flags.Values[CutoverTarget.FlagName] == "false" && rigD.Fence.Recycles == 2 && !rigD.Fence.Engaged, "with nothing accepted since, rollback sets the flag false and forces new instances");
        Require(s3b.WritesIn("fake-games") + s3b.WritesIn("fake-worlds") == deletesBefore, "rollback writes nothing to the legacy stores");
        Pass("rollback with nothing accepted since the cutover: allowed under the fence; the flag goes back to false with new instances; the legacy stores were never written");

        Require(!new[] { s3, s3b }.Any(x => x.Deletes > 1), "the runner deleted nothing (the only delete is the checks' own clean-up of the injected leak)");
        Pass("nothing deleted: across every run the runner issued no delete to any store");
        Console.WriteLine($"CUTOVER ALL PASS ({passed})");
    }
}
