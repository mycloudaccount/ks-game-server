using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 (#71 review): the cutover runner on isolated in-memory stores (no AWS call), including a failure at every
// boundary and a crash with restart at each phase. Legacy data of every kind (saves, stamps, characters, effects,
// worlds, chunks, progress) is written by the ordinary API. A stand-in legacy writer obeys the fence (reserved
// concurrency 0), so a held run is visibly fenced. Run: dotnet run -c Release --project tools/PlacementHttp -- --cutover-checks
internal static class CutoverRunnerChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS cutover {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL cutover: " + text); }

    private const string Operator = "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-CutoverOpsOperatorRoleABC123/rosie";

    private sealed class Identity(string account = CutoverTarget.DevAccount, string arn = Operator) : ICutoverIdentity
    {
        internal int Calls;
        public Task<(string Account, string Arn)> WhoAsync(CancellationToken ct) { Calls++; return Task.FromResult((account, arn)); }
    }

    /// <summary>The API function's reserved concurrency and configuration, with a fault or a hang at any operation.</summary>
    internal sealed class Fence(int? original) : IWriterFence
    {
        internal int? Concurrency = original;
        internal int Sets, Recycles;
        /// <summary>Operation ("fence", "restore", "read", "recycle") to fault once, and how: "throw" (no effect), "throw-after" (took effect).</summary>
        internal readonly Dictionary<string, string> Faults = new();
        /// <summary>Operation to hang forever after it takes effect (a crashed process).</summary>
        internal string? HangAfter;
        internal readonly TaskCompletionSource Hung = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Writable => Concurrency != 0;

        private async Task Step(string op, Action effect)
        {
            if (Faults.Remove(op, out var how) && how == "throw") throw new TimeoutException(op);
            effect();
            if (how == "throw-after") throw new TimeoutException(op);
            if (HangAfter == op) { HangAfter = null; Hung.TrySetResult(); await Task.Delay(Timeout.Infinite); }
        }
        public async Task<int?> ReadConcurrencyAsync(CancellationToken ct) { await Step("read", () => { }); return Concurrency; }
        public Task SetConcurrencyAsync(int? value, CancellationToken ct) { Sets++; return Step(value == 0 ? "fence" : "restore", () => Concurrency = value); }
        public Task DrainAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RecycleAsync(string reason, CancellationToken ct) => Step("recycle", () => Recycles++);
    }

    private sealed class Flags : IFlagStore
    {
        internal readonly Dictionary<string, string> Values = new();
        internal int Puts;
        internal string? PutFault, GetFault;
        internal bool HangAfterPut;
        internal readonly TaskCompletionSource Hung = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> GetAsync(string name, CancellationToken ct)
        {
            if (name == CutoverTarget.FlagName && GetFault is not null && Puts > 0) { GetFault = null; throw new TimeoutException("get"); }
            return Task.FromResult(Values.GetValueOrDefault(name));
        }
        public async Task PutAsync(string name, string value, CancellationToken ct)
        {
            Puts++;
            if (PutFault == "throw") { PutFault = null; throw new TimeoutException("put"); }
            Values[name] = value;
            if (PutFault == "throw-after") { PutFault = null; throw new TimeoutException("put"); }
            if (HangAfterPut) { HangAfterPut = false; Hung.TrySetResult(); await Task.Delay(Timeout.Infinite); }
        }
    }

    private sealed class Quiet : IQuiesceCheck
    {
        internal List<string> Problems = [];
        public Task<IReadOnlyList<string>> ProblemsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Problems);
    }

    /// <summary>A transport whose writes fail after N commits, cancel, or hang (a crash mid-import).</summary>
    private sealed class Interrupting(ICatalogTransport inner) : ICatalogTransport
    {
        internal int FailAfter = int.MaxValue;
        internal Func<Task>? OnFirstWrite;
        internal CancellationTokenSource? CancelOnWrite;
        internal bool HangOnWrite;
        internal readonly TaskCompletionSource Hung = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;
        public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);
        public Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct) => inner.SnapshotAsync(keys, ct);
        public async Task<WriteOutcome> WriteAsync(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref OnFirstWrite, null) is { } hook) await hook();
            if (Interlocked.Exchange(ref CancelOnWrite, null) is { } cancel) { cancel.Cancel(); ct.ThrowIfCancellationRequested(); }
            if (HangOnWrite) { HangOnWrite = false; Hung.TrySetResult(); await Task.Delay(Timeout.Infinite); }
            if (++writes > FailAfter) throw new CatalogAmbiguous("interrupted");
            return await inner.WriteAsync(request, ct);
        }
        public Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct) => inner.QueryActiveAsync(generation, token, size, ct);
        public Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct) => inner.QueryPartitionAsync(partition, token, size, ct);
        public string SeekToken(string partition, string afterSort) => inner.SeekToken(partition, afterSort);
    }

    private static readonly Dictionary<string, string> Outputs = new()
    {
        ["ChunksBucketName"] = "kingdomstackapidev-chunksabc", ["CatalogTableName"] = "KingdomStackApiDev-PublishingCatalogTableABC",
        ["CatalogBodiesBucketName"] = "kingdomstackapidev-publishingcatalogbodiesabc", ["CutoverBackupBucketName"] = "kingdomstackapidev-cutoveropsbackupabc",
        ["FunctionName"] = "KingdomStackApiDev-ApiABC", ["CutoverOperatorRoleArn"] = "arn:aws:iam::897154406373:role/KingdomStackApiDev-CutoverOpsOperatorRoleABC123",
    };
    private static readonly CutoverTarget Dev = CutoverTarget.FromOutputs(Outputs, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>()).Target!;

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

    private sealed record Rig(RecordingS3 S3, FakeCatalog Table, Interrupting Transport, Fence Fence, Flags Flags, Quiet Quiet, Identity Identity);

    private static async Task<Rig> NewRig(int? original = null) { var (s3, _, _, _, _, _, _) = await LegacyData(); return NewRig(s3, original); }
    private static Rig NewRig(RecordingS3 s3, int? original = null) { var table = new FakeCatalog(); return new(s3, table, new Interrupting(table), new Fence(original), new Flags(), new Quiet(), new Identity()); }

    private static CutoverRunner Runner(Rig rig, CutoverTarget? target = null, Identity? identity = null, List<LegacyStore>? stores = null) =>
        new(target ?? Dev, identity ?? rig.Identity, rig.Fence, rig.Flags, rig.Quiet, stores ?? Stores(rig.S3), new S3BlobStore(rig.S3.Client, "backup", null), rig.Transport,
            new S3PrivateBodies(rig.S3.Client, "catalog-private"), _ => Task.FromResult<IReadOnlyList<string>>([.. rig.Table.Db.Rows().Keys]), LocalDynamo.TableName);

    private static string Flag(Rig rig) => rig.Flags.Values.GetValueOrDefault(CutoverTarget.FlagName) ?? "unset";
    private static string Recover(CutoverJournalView j) => $"recover {j.RunId}";
    private sealed record CutoverJournalView(string RunId, string Phase, string? Reason);
    private static async Task<CutoverJournalView> Journal(Rig rig)
    {
        var blob = (await new S3BlobStore(rig.S3.Client, "backup", null).DownloadAsync(CutoverRunner.JournalKey, default))!;
        var j = System.Text.Json.JsonSerializer.Deserialize<CutoverJournal>(blob.Content.ToArray(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        return new(j.RunId, j.Phase, j.Reason);
    }
    private static string Show(CutoverReport r) => $"{r.Outcome}: " + string.Join(" | ", r.Lines.TakeLast(4));

    /// <summary>Counts body reads (downloads and streams), not listings or metadata.</summary>
    private sealed class BodyReads(IBlobStore inner) : IBlobStore
    {
        internal int Bodies;
        public string Location => inner.Location;
        public string GetUri(string blobName) => inner.GetUri(blobName);
        public Task<StoredBlob?> DownloadAsync(string blobName, CancellationToken ct) { Bodies++; return inner.DownloadAsync(blobName, ct); }
        public Task<StoredBlobStream?> OpenReadAsync(string blobName, CancellationToken ct) { Bodies++; return inner.OpenReadAsync(blobName, ct); }
        public Task<StoredBlobProperties?> GetPropertiesAsync(string blobName, CancellationToken ct) => inner.GetPropertiesAsync(blobName, ct);
        public Task<string?> GetReadUrlAsync(string blobName, TimeSpan lifetime, CancellationToken ct) => inner.GetReadUrlAsync(blobName, lifetime, ct);
        public Task<StoredBlobProperties> UploadAsync(string blobName, Stream content, BlobWriteOptions options, CancellationToken ct) => inner.UploadAsync(blobName, content, options, ct);
        public Task<bool> DeleteIfExistsAsync(string blobName, CancellationToken ct) => inner.DeleteIfExistsAsync(blobName, ct);
        public Task<StoredBlobPage> ListPageAsync(string prefix, bool includeMetadata, int? pageSize, string? continuationToken, CancellationToken ct) => inner.ListPageAsync(prefix, includeMetadata, pageSize, continuationToken, ct);
    }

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
        await Scope();
        await Preflight();
        await Restoration();
        await DefiniteFailures();
        await AmbiguousFailures();
        await Crashes();
        await Activation();
        Console.WriteLine($"CUTOVER ALL PASS ({passed})");
    }

    private static async Task Scope()
    {
        var rig = await NewRig();
        var before = Writes(rig.S3);
        var (_, mismatched) = CutoverTarget.FromOutputs(Outputs, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?> { ["--table"] = "KingdomStackApiDev-SomeOtherTable" });
        var missing = new Dictionary<string, string>(Outputs); missing.Remove("CutoverBackupBucketName");
        var (_, noBackup) = CutoverTarget.FromOutputs(missing, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>());
        var (_, foreign) = CutoverTarget.FromOutputs(Outputs, "000000000000", CutoverTarget.DevRegion, new Dictionary<string, string?>());
        Require(mismatched.Any(p => p.Contains("is not the KingdomStackApiDev stack's")) && noBackup.Any(p => p.Contains("no CutoverBackupBucketName")) && foreign.Any(p => p.Contains("not the dev account")),
            "a name that isn't the stack's output, a missing output and another account are refused");
        foreach (var (name, bad) in new (string, CutoverTarget)[]
        {
            ("the prod data bucket", Dev with { DataBucket = "kingdom-stack-prod-897154406373" }),
            ("a prod table", Dev with { Table = "KingdomStackApiProd-PublishingCatalogTable" }),
            ("another region", Dev with { Region = "eu-west-1" }),
            ("the data bucket as backup", Dev with { BackupBucket = CutoverTarget.DevBucket }),
            ("a prod operator role", Dev with { OperatorRoleArn = "arn:aws:iam::897154406373:role/KingdomStackApiProd-CutoverOpsOperatorRole" }),
        })
        {
            var identity = new Identity();
            var report = await Runner(rig, bad, identity).ApplyAsync(bad.Phrase, default);
            Require(report.Outcome == CutoverOutcome.Refused && identity.Calls == 0 && rig.Fence.Sets == 0, $"{name} is refused before any call");
        }
        foreach (var arn in new[] { "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-ApiServiceRole1A2B/KingdomStackApiDev-Api", "arn:aws:iam::897154406373:user/admin", "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-CutoverOpsOperatorRoleABC123-other/x" })
            Require((await Runner(rig, identity: new Identity(arn: arn)).ApplyAsync(Dev.Phrase, default)).Outcome == CutoverOutcome.Refused, $"the caller {arn} is refused");
        // #155 stage 2: the workflow's read-only role may run the plan and nothing else.
        var withPlan = new Dictionary<string, string>(Outputs) { ["Stage2PlanRoleArn"] = "arn:aws:iam::897154406373:role/KingdomStackApiDev-Stage2CiPlanRoleABC" };
        var devPlan = CutoverTarget.FromOutputs(withPlan, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>()).Target!;
        var planSession = new Identity(arn: "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-Stage2CiPlanRoleABC/GitHubActions");
        var byPlanRole = await Runner(rig, devPlan, planSession).PlanAsync(default);
        Require(byPlanRole.Ok && byPlanRole.Lines.Any(l => l.StartsWith("caller: ") && l.Contains("Stage2CiPlanRoleABC")), "the plan role runs the plan: " + Show(byPlanRole));
        Require((await Runner(rig, devPlan, planSession).ApplyAsync(devPlan.Phrase, default)).Outcome == CutoverOutcome.Refused
            && (await Runner(rig, devPlan, planSession).RollbackAsync(devPlan.RollbackPhrase, default)).Outcome == CutoverOutcome.Refused
            && (await Runner(rig, devPlan, planSession).RecoverAsync("recover x", default)).Outcome == CutoverOutcome.Refused
            && (await Runner(rig, devPlan, planSession).RollbackCheckAsync(default)).Outcome == CutoverOutcome.Refused, "the plan role is refused apply, rollback, recover and rollback-check");
        Require((await Runner(rig, identity: planSession).PlanAsync(default)).Outcome == CutoverOutcome.Refused, "without the stack's Stage2PlanRoleArn output, a plan-role session is refused the plan too");
        foreach (var bad in new[] { "arn:aws:iam::897154406373:role/KingdomStackApiProd-Stage2CiPlanRole", "arn:aws:iam::111111111111:role/KingdomStackApiDev-Stage2CiPlanRole", Outputs["CutoverOperatorRoleArn"] })
            Require(CutoverTarget.FromOutputs(new Dictionary<string, string>(Outputs) { ["Stage2PlanRoleArn"] = bad }, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>()).Target is null, $"a plan role output {bad} is refused");
        // #155 stage 3: the workflow's role with the operator's policy runs every command; only from the stack's own output.
        var withCi = new Dictionary<string, string>(withPlan) { ["Stage3CutoverRoleArn"] = "arn:aws:iam::897154406373:role/KingdomStackApiDev-Stage3Cutover" };
        var devCi = CutoverTarget.FromOutputs(withCi, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>()).Target!;
        var ciSession = new Identity(arn: "arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-Stage3Cutover/GitHubActions");
        var ciPlan = await Runner(rig, devCi, ciSession).PlanAsync(default);
        var ciCheck = await Runner(rig, devCi, ciSession).RollbackCheckAsync(default);
        var ciWrongPhrase = await Runner(rig, devCi, ciSession).ApplyAsync("cut over please", default);
        Require(ciPlan.Ok && ciPlan.Lines.Any(l => l.StartsWith("caller: ") && l.Contains("Stage3Cutover")) && ciCheck.Lines.Any(l => l.StartsWith("caller: ") && l.Contains("Stage3Cutover"))
            && ciWrongPhrase.Outcome == CutoverOutcome.Refused && ciWrongPhrase.Lines.Any(l => l.Contains("confirmation must be exactly")),
            "the stage 3 role is accepted like the operator (plan, rollback-check), and its apply still needs the exact phrase: " + Show(ciPlan));
        Require((await Runner(rig, devPlan, ciSession).ApplyAsync(devPlan.Phrase, default)).Outcome == CutoverOutcome.Refused, "without the stack's Stage3CutoverRoleArn output, a stage 3 session is refused");
        foreach (var bad in new[] { "arn:aws:iam::897154406373:role/KingdomStackApiProd-Stage3Cutover", Outputs["CutoverOperatorRoleArn"], withPlan["Stage2PlanRoleArn"] })
            Require(CutoverTarget.FromOutputs(new Dictionary<string, string>(withPlan) { ["Stage3CutoverRoleArn"] = bad }, CutoverTarget.DevAccount, CutoverTarget.DevRegion, new Dictionary<string, string?>()).Target is null, $"a stage 3 role output {bad} is refused");
        Require(CutoverRunner.Redact("VERIFY mismatch save/owner-scope-123/world: bytes differ") == "VERIFY mismatch (details redacted)"
            && CutoverRunner.Redact("  #42 op-1: save/owner-scope-123/a, receipt/x") == "  #42 (keys redacted)"
            && CutoverRunner.Redact("HELD: a legacy write during the cutover (games/users/owner-scope-123/saves/x.json). The fence stays on") == "HELD: a legacy write during the cutover (games/users/<redacted>/saves/x.json). The fence stays on",
            "verification problems, rollback-check's change listing and any users/<scope> path redact for a public log");
        Require(CutoverRunner.Redact("FINDING duplicate-id owner-scope-123 save my/world.json: two saves claim it") == "FINDING duplicate-id (details redacted)"
            && CutoverRunner.Redact("FINDING unclassified: games/users/owner-scope-123/x") == "FINDING unclassified (details redacted)"
            && CutoverRunner.Redact("legacy: 10 objects") == "legacy: 10 objects", "findings are redacted to their code for a public log; other lines are unchanged");
        Require(Writes(rig.S3) == before && rig.Fence.Sets == 0 && rig.Flags.Puts == 0, "nothing written, nothing fenced");
        Pass("scope: the target comes from the dev stack's exact outputs (a different name, a missing output or another account is refused); the prod data bucket, a prod table, another region, the data bucket as backup and a prod operator role are refused before any call; only a session of the stack's own operator role may run it (the API's role, an IAM user and a look-alike role are refused); the stage 2 workflow's read-only role (only from the stack's own Stage2PlanRoleArn output) may run the plan and is refused every other command; the stage 3 workflow role (only from the stack's own Stage3CutoverRoleArn output) is accepted like the operator and still needs the exact phrase; findings, verification problems, change listings and users/ paths redact for a public log; nothing is written or fenced");
    }

    private static async Task Preflight()
    {
        var rig = await NewRig();
        var before = Writes(rig.S3);
        var plan = await Runner(rig).PlanAsync(default);
        Require(plan.Ok && plan.Lines.Any(l => l.Contains("1 saves, 3 bundles, 1 worlds")) && plan.Lines.Any(l => l.Contains($"\"{Dev.Phrase}\"")) && Writes(rig.S3) == before && rig.Fence.Sets == 0, "the plan is read only: " + Show(plan));
        Require((await Runner(rig).ApplyAsync("cut over please", default)).Outcome == CutoverOutcome.Refused, "a wrong phrase is refused");
        rig.Quiet.Problems = ["/kingdom-stack/dev/config/CreatorLibrary/Enabled is true", "the creator worker queue holds 3 messages"];
        var noisy = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(noisy.Outcome == CutoverOutcome.Refused && noisy.Lines.Count(l => l.Contains("not quiet")) == 2, "anything not quiet refuses: " + Show(noisy));
        rig.Quiet.Problems = [];
        rig.Flags.Values[CutoverTarget.FlagName] = "true";
        var active = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(active.Outcome == CutoverOutcome.Refused && active.Lines.Any(l => l.Contains("is true, not false")), "an already active catalog refuses: " + Show(active));
        Require(Writes(rig.S3) == before && rig.Fence.Sets == 0 && rig.Flags.Puts == 0, "none of these writes or fences anything");
        Pass($"preflight: the plan inventories {plan.Lines.First(l => l.StartsWith("legacy:"))[8..]} read only and states the phrase; a wrong phrase, media flags on or a busy worker queue, and an already active catalog each refuse before anything is written or fenced");
    }

    private static async Task Restoration()
    {
        // Each original reserved concurrency is restored exactly: unreserved, a value, and a deliberate 0.
        foreach (var original in new int?[] { null, 7, 0 })
        {
            var rig = await NewRig(original);
            var applied = await Runner(rig).ApplyAsync(Dev.Phrase, default);
            Require(applied.Outcome == CutoverOutcome.Done && rig.Fence.Concurrency == original && Flag(rig) == "true" && rig.Fence.Recycles == 1 && (await Journal(rig)).Phase == "released", $"apply with {original?.ToString() ?? "unreserved"}: " + Show(applied));
            var rolled = await Runner(rig).RollbackAsync(Dev.RollbackPhrase, default);
            Require(rolled.Outcome == CutoverOutcome.Done && rig.Fence.Concurrency == original && Flag(rig) == "false" && rig.Fence.Recycles == 2, $"rollback with {original?.ToString() ?? "unreserved"}: " + Show(rolled));
            var again = await Runner(rig).ApplyAsync(Dev.Phrase, default);
            Require(again.Outcome == CutoverOutcome.Done && rig.Fence.Concurrency == original && again.Lines.Any(l => l.Contains("0 copied")), "a second cutover after a rollback reuses the verified backup: " + Show(again));
        }
        Pass("exact restoration: for an unreserved function, a reserved 7 and a deliberate 0, apply, rollback and a second apply each end with exactly the original reserved concurrency (read back), the flag read back, one configuration update each and the journal released; the second apply reuses the verified backup");
    }

    private static async Task DefiniteFailures()
    {
        // An import that fails: stopped, released, flag unchanged; the re-run resumes.
        var rig = await NewRig(5);
        rig.Transport.FailAfter = 2;
        var failed = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(failed.Outcome == CutoverOutcome.Stopped && rig.Fence.Concurrency == 5 && Flag(rig) == "unset" && (await Journal(rig)).Phase == "released", "a failed import stops safely: " + Show(failed));
        rig.Transport.FailAfter = int.MaxValue;
        Require((await Runner(rig).ApplyAsync(Dev.Phrase, default)).Outcome == CutoverOutcome.Done && rig.Fence.Concurrency == 5, "and the re-run completes");
        // A flag write that definitely failed (it reads back unchanged): stopped, released.
        rig = await NewRig(5);
        rig.Flags.PutFault = "throw";
        var noFlag = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(noFlag.Outcome == CutoverOutcome.Stopped && Flag(rig) == "unset" && rig.Fence.Concurrency == 5, "a flag write that failed and reads back unchanged stops safely: " + Show(noFlag));
        // An unfenced writer (drift) and a mismatched catalog row: stopped, released, flag never set.
        rig = await NewRig(5);
        var prefs = new S3BlobStore(rig.S3.Client, "fake-prefs", null);
        rig.Transport.OnFirstWrite = () => prefs.UploadAsync("preferences/users/leak/world-memory/x.json", new MemoryStream("{}"u8.ToArray()), new BlobWriteOptions("application/json"), default);
        var drift = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(drift.Outcome == CutoverOutcome.Stopped && drift.Lines.Any(l => l.Contains("changed during the cutover")) && Flag(rig) == "unset" && rig.Fence.Concurrency == 5, "drift stops safely: " + Show(drift));
        var metadataRig = await NewRig(5);
        var games = new S3BlobStore(metadataRig.S3.Client, "fake-games", null);
        var saveKey = (await games.ListPageAsync("games/users/", true, 10, null, default)).Items.First().Name;
        metadataRig.Transport.OnFirstWrite = async () =>
        {
            // Same bytes, different metadata: the re-list compares metadata and ETags too.
            var blob = (await games.DownloadAsync(saveKey, default))!;
            await games.UploadAsync(saveKey, new MemoryStream(blob.Content.ToArray()), new BlobWriteOptions(blob.Properties.ContentType ?? "application/json", new Dictionary<string, string>(blob.Properties.Metadata) { ["name"] = "renamed" }), default);
        };
        var metadataDrift = await Runner(metadataRig).ApplyAsync(Dev.Phrase, default);
        Require(metadataDrift.Outcome == CutoverOutcome.Stopped && metadataDrift.Lines.Any(l => l.Contains("changed during the cutover")), "a metadata-only change is drift too: " + Show(metadataDrift));
        rig = await NewRig(5);
        var sources = new CatalogSources(new AsyncCatalog(rig.Table, new CatalogOptions { Table = LocalDynamo.TableName }), new S3PrivateBodies(rig.S3.Client, "catalog-private"));
        var scope = (await new S3BlobStore(rig.S3.Client, "fake-games", null).ListPageAsync("games/users/", false, 10, null, default)).Items.First().Name.Split('/')[2];
        await sources.WriteAsync(scope, new GameWrite("tale.json", "{\"different\":true}"u8.ToArray(), "application/json"), default);
        var mismatch = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(mismatch.Outcome == CutoverOutcome.Stopped && mismatch.Lines.Any(l => l.Contains("import.conflict")) && Flag(rig) == "unset" && rig.Fence.Concurrency == 5, "a mismatched row stops safely: " + Show(mismatch));
        // Bounds before any read: an object over the per-object limit is refused from its listed size.
        rig = await NewRig(5);
        var big = new S3BlobStore(rig.S3.Client, "fake-chunks", null);
        await big.UploadAsync("chunks/0123456789abcdef/valley/9.json", new MemoryStream(new byte[CutoverRunner.MaxObjectBytes + 1]), new BlobWriteOptions("application/json"), default);
        var counted = new BodyReads(big);
        var stores = Stores(rig.S3).Select(s => s.Name == "chunks" ? s with { Store = counted } : s).ToList();
        var bounded = await Runner(rig, stores: stores).PlanAsync(default).ContinueWith(t => t.Exception?.InnerException?.Message ?? "no refusal");
        Require(bounded.Contains("is over") && counted.Bodies == 0, $"an object over {CutoverRunner.MaxObjectBytes} bytes is refused from its listed size before any body is read ({bounded}; {counted.Bodies} body reads)");
        Pass("definite failures stop safely: a failed import, a flag write that failed and reads back unchanged, a legacy write during the cutover, a metadata-only change to a legacy object, and a mismatched catalog row each read the flag back as unchanged, restore the exact reserved concurrency and release the journal; the failed import's re-run completes; an object over 64 MB is refused from its listed size before any read");
    }

    private static async Task AmbiguousFailures()
    {
        // A flag write that threw but took effect: resolved by reading it back, the cutover completes.
        var rig = await NewRig(4);
        rig.Flags.PutFault = "throw-after";
        var resolved = await Runner(rig).ApplyAsync(Dev.Phrase, default);
        Require(resolved.Outcome == CutoverOutcome.Done && Flag(rig) == "true" && rig.Fence.Concurrency == 4, "a flag write that threw but took effect is resolved by reading it back: " + Show(resolved));
        // Each unknown outcome holds with the fence on, and only recover continues.
        foreach (var (name, setup) in new (string, Action<Rig>)[]
        {
            ("the flag read-back fails", r => r.Flags.GetFault = "throw"),
            ("the configuration update isn't confirmed", r => r.Fence.Faults["recycle"] = "throw"),
            ("the restore fails", r => r.Fence.Faults["restore"] = "throw"),
            ("the fence write's outcome is unknown", r => r.Fence.Faults["fence"] = "throw-after"),
        })
        {
            rig = await NewRig(4);
            setup(rig);
            var held = await Runner(rig).ApplyAsync(Dev.Phrase, default);
            Require(held.Outcome == CutoverOutcome.Held && rig.Fence.Concurrency == 0 && !rig.Fence.Writable, $"{name}: held with the fence on: " + Show(held));
            var journal = await Journal(rig);
            Require(journal.Phase != "released" && journal.Reason?.StartsWith("held:", StringComparison.Ordinal) == true, $"{name}: the journal says why ({journal.Phase}, {journal.Reason})");
            Require((await Runner(rig).ApplyAsync(Dev.Phrase, default)).Outcome == CutoverOutcome.Refused && (await Runner(rig).RollbackAsync(Dev.RollbackPhrase, default)).Outcome == CutoverOutcome.Refused, $"{name}: apply and rollback are refused while held");
            Require((await Runner(rig).RecoverAsync("recover something", default)).Outcome == CutoverOutcome.Refused && rig.Fence.Concurrency == 0, $"{name}: recover needs its exact phrase");
            var recovered = await Runner(rig).RecoverAsync(Recover(journal), default);
            var expected = name == "the fence write's outcome is unknown" ? CutoverOutcome.Stopped : CutoverOutcome.Done;
            Require(recovered.Outcome == expected && rig.Fence.Concurrency == 4 && Flag(rig) == (expected == CutoverOutcome.Done ? "true" : "unset") && (await Journal(rig)).Phase == "released",
                $"{name}: recover {(expected == CutoverOutcome.Done ? "finishes" : "stops safely")} and restores 4: " + Show(recovered));
        }
        // Cancellation holds too (never unlocks); recover then stops safely and the next apply completes.
        rig = await NewRig(4);
        using (var cancel = new CancellationTokenSource())
        {
            rig.Transport.CancelOnWrite = cancel;
            var cancelled = await Runner(rig).ApplyAsync(Dev.Phrase, cancel.Token);
            Require(cancelled.Outcome == CutoverOutcome.Held && rig.Fence.Concurrency == 0, "a cancelled run holds with the fence on: " + Show(cancelled));
        }
        Require((await Runner(rig).RecoverAsync(Recover(await Journal(rig)), default)).Outcome == CutoverOutcome.Stopped && rig.Fence.Concurrency == 4 && Flag(rig) == "unset", "recover stops it safely");
        Require((await Runner(rig).ApplyAsync(Dev.Phrase, default)).Outcome == CutoverOutcome.Done && rig.Fence.Concurrency == 4, "and the next apply completes");
        Pass("ambiguous failures hold: a flag write that threw is resolved by reading it back; a failed flag read-back, an unconfirmed configuration update, a failed restore, a fence write of unknown outcome and a cancellation each hold with the fence on (the legacy writer can't run) and the reason journaled; apply and rollback are refused while held; recover needs its exact phrase, then finishes (flag is the target) or stops safely (flag unchanged), restoring exactly 4");
    }

    private static async Task Crashes()
    {
        // A crash is a process that stops mid-step: the run is abandoned there, and a new process (a new runner) restarts.
        foreach (var (name, setup, wait, expected, flag) in new (string, Action<Rig>, Func<Rig, Task>, CutoverOutcome, string)[]
        {
            ("after the fence is set", r => r.Fence.HangAfter = "fence", r => r.Fence.Hung.Task, CutoverOutcome.Stopped, "unset"),
            ("mid-import", r => r.Transport.HangOnWrite = true, r => r.Transport.Hung.Task, CutoverOutcome.Stopped, "unset"),
            ("after the flag is written", r => r.Flags.HangAfterPut = true, r => r.Flags.Hung.Task, CutoverOutcome.Done, "true"),
            ("after the configuration update", r => r.Fence.HangAfter = "recycle", r => r.Fence.Hung.Task, CutoverOutcome.Done, "true"),
            ("after the restore", r => r.Fence.HangAfter = "restore", r => r.Fence.Hung.Task, CutoverOutcome.Done, "true"),
        })
        {
            var rig = await NewRig(3);
            setup(rig);
            // Abandoned on its own thread (the import waits synchronously): it never returns.
            _ = Task.Run(() => Runner(rig).ApplyAsync(Dev.Phrase, default));
            await wait(rig).WaitAsync(TimeSpan.FromSeconds(60));
            var restarted = await Runner(rig).ApplyAsync(Dev.Phrase, default);
            Require(restarted.Outcome == CutoverOutcome.Refused && restarted.Lines.Any(l => l.Contains("is unfinished")), $"crash {name}: a restarted apply is refused: " + Show(restarted));
            var recovered = await Runner(rig).RecoverAsync(Recover(await Journal(rig)), default);
            Require(recovered.Outcome == expected && rig.Fence.Concurrency == 3 && Flag(rig) == flag && (await Journal(rig)).Phase == "released", $"crash {name}: recover ends {expected} with exactly 3 restored: " + Show(recovered));
        }
        Pass("crash and restart at each phase (after the fence is set, mid-import, after the flag is written, after the configuration update, after the restore): the restarted apply is refused as unfinished, and recover, from the journal and the real state, stops safely before the flag or finishes after it, each time with exactly the original reserved concurrency and the journal released");
    }

    private static async Task Activation()
    {
        var (s3, urls, world, memory, stamps, characters, effects) = await LegacyData();
        var rig = NewRig(s3, null);
        Require((await Runner(rig).ApplyAsync(Dev.Phrase, default)).Ok, "the cutover completes");
        var host = DeployPrepChecks.Composed(s3, rig.Table);
        try
        {
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            foreach (var (path, bytes) in urls) Require((await guest.GetByteArrayAsync(path)).AsSpan().SequenceEqual(bytes), $"after the cutover {path} serves the same bytes");
            Require(JsonNode.DeepEquals(JsonNode.Parse(await owner.GetStringAsync($"/api/worlds/{world}/memory")), memory), "progress reads the same");
            string Names(JsonNode list) => string.Join(",", list.AsObject().First(p => p.Value is JsonArray).Value!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
            Require(Names(JsonNode.Parse(await owner.GetStringAsync("/api/assets/stack-stamps"))!) == Names(stamps) && Names(JsonNode.Parse(await owner.GetStringAsync("/api/characters"))!) == Names(characters)
                && Names(JsonNode.Parse(await owner.GetStringAsync("/api/assets/particle-effects/landing-impacts"))!) == Names(effects) && (await owner.GetAsync("/api/games/tale")).IsSuccessStatusCode, "the save, stamps, characters and effects read the same");
            var doc = Batch3Checks.StoryGame(additions: false);
            doc["document"]!["id"] = "after"; doc["document"]!["name"] = "after";
            Require((await owner.PostAsJsonAsync("/api/games", new { gameId = "after", name = "after", document = doc })).IsSuccessStatusCode, "a post-cutover save");
            var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "after", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
            Require((await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "after", operationId = "after-1", placementTicket = preview["placementTicket"]!.GetValue<string>() })).IsSuccessStatusCode, "a post-cutover publish");
        }
        finally { await host.DisposeAsync(); }
        var check = await Runner(rig).RollbackCheckAsync(default);
        var refused = await Runner(rig).RollbackAsync(Dev.RollbackPhrase, default);
        Require(check.Outcome == CutoverOutcome.Refused && check.Lines.Count(l => l.StartsWith("  #", StringComparison.Ordinal)) >= 2, "the check lists the post-cutover save and publish: " + Show(check));
        Require(refused.Outcome == CutoverOutcome.Stopped && Flag(rig) == "true" && rig.Fence.Concurrency is null, "rollback, checked under the fence, stops and the flag stays true: " + Show(refused));
        Require(s3.Deletes == 0, "no delete anywhere");
        Pass($"activation: {urls.Count} legacy URLs serve the same bytes, the save, stamps, characters, effects and progress read the same; with a post-cutover save and publish, rollback-check lists them and rollback (checked under the fence) stops with the catalog authoritative and the fence released; no store saw a delete");
    }
}
