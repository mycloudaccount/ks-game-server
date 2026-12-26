using System.Text;
using System.Text.Json;
using KingdomStack.World;

namespace LegacyExtract;

/// <summary>Network-off acceptance checks for the extractor (proposal suite 2). Prints one PASS line per check.</summary>
public static class Checks
{
    private static readonly Identity DataId = new("111111111111", "us-east-1", "fake-data");
    private static readonly Identity ChunkId = new("111111111111", "us-east-1", "fake-chunks");
    private static int _passed;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync()
    {
        await CleanFixture();
        await Classification();
        await SaveFormatsAndIdentity();
        await Bundles();
        await WorldsAndHistory();
        await ChunkChecks();
        await CapsAndPagination();
        await DriftAndResume();
        await Staging();
        await ManifestGate();
        await NamespaceCoverage();
        await BudgetsAndUnknownRows();
        await StageDoesNotTrustCaller();
        await IdentityJoins();
        await HungCallsAndRelist();
        Console.WriteLine($"ALL PASS ({_passed})");
        return 0;
    }

    private static void Pass(string name) { _passed++; Console.WriteLine($"PASS {_passed:00} {name}"); }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("FAIL: " + message); }

    private static async Task Refuses(string code, Func<Task> action)
    {
        try { await action(); }
        catch (ExtractRefusal refusal) { Require(refusal.Code == code, $"expected {code}, got {refusal.Code}"); return; }
        throw new InvalidOperationException($"FAIL: expected refusal {code}");
    }

    // ---- fixture ----

    private static DevManifest Dev(Caps? caps = null, string[]? prefixes = null) => new(
        "111111111111", "us-east-1", "fake-data", "fake-chunks",
        prefixes ?? [Keys.SavesRoot, Keys.StampsRoot, Keys.CharactersRoot, Keys.WorldsRoot, Keys.ChunksRoot],
        "gen-1", caps ?? new Caps(), null, SignedOff: true, FullNamespaceReconciliation: true);

    private static (MemorySource Data, MemorySource Chunks, WorldDefinition World) Fixture()
    {
        var data = new MemorySource(DataId);
        var chunks = new MemorySource(ChunkId);
        var world = Worlds.All[0];
        var v = world.VersionHash;
        data.Put("user-games/games/users/alice/saves/quest.json", """{"document":{"schema":"ks.game","version":1,"id":"quest","name":"Quest"}}""",
                meta: new() { ["format"] = "canonical", ["name"] = "Quest" })
            .Put("user-games/games/users/alice/saves/old.json", """{"id":"old","title":"Old"}""", meta: new() { ["format"] = "legacy" })
            .Put("user-games/games/users/alice/saves/notes/readme.txt", "hi", "text/plain")
            .Put("game-assets/stacks/users/alice/stack-stamps/s1/definition.json", StampDef("s1", "alice"))
            .Put("game-assets/stacks/users/alice/stack-stamps/s1/preview.png", [1, 2, 3], "image/png")
            .Put("game-assets/characters/users/alice/characters/c1/definition.json", CharDef("c1"))
            .Put("game-assets/characters/users/alice/characters/c1/thumbnail.png", [4, 5], "image/png")
            .Put("game-assets/characters/users/alice/characters/c1/sprites.png", [6], "image/png")
            .Put("game-assets/characters/users/alice/characters/c1/sprites.json", "{}")
            .Put($"worlds/versions/{v}.json", JsonSerializer.SerializeToUtf8Bytes(world, Web))
            .Put($"worlds/published/{world.Id}.json", $$"""{"worldId":"{{world.Id}}","ownerKey":"alice","gameId":"quest","version":"{{v}}"}""")
            .Put("worlds/games/alice/quest.json", $$"""{"worldId":"{{world.Id}}"}""");
        chunks.Put($"chunks/{v}/valley/0.json", ChunkBytes(v, "valley", 0));
        return (data, chunks, world);
    }

    private static string StampDef(string id, string scope, string? icon = null, bool hasPreview = true) =>
        "{\"id\":\"" + id + "\",\"name\":\"" + id + "\",\"schemaVersion\":1,\"version\":1,\"hasPreview\":" + (hasPreview ? "true" : "false")
        + ",\"definition\":{\"scope\":\"" + scope + "\"" + (icon is null ? "" : ",\"icon\":\"" + icon + "\"") + "}}";

    private static string CharDef(string id, bool hasThumbnail = true) =>
        "{\"id\":\"" + id + "\",\"name\":\"" + id + "\",\"schemaVersion\":1,\"version\":1,\"hasThumbnail\":" + (hasThumbnail ? "true" : "false") + ",\"definition\":{}}";

    private static byte[] ChunkBytes(string version, string scene, int cx) => Encoding.UTF8.GetBytes($"{{\"v\":\"{version}\",\"s\":\"{scene}\",\"x\":{cx}}}");
    private static readonly ChunkReference Reference = ChunkBytes;

    private static Task<Manifest> Run(MemorySource data, MemorySource chunks, DevManifest? dev = null, IProgressStore? store = null, IClock? clock = null, ChunkReference? reference = null, int? stop = null) =>
        Inventory.RunAsync(dev ?? Dev(), data, chunks, store ?? new MemoryProgressStore(), clock ?? new FakeClock(), reference ?? Reference, default, stop);

    private static bool Has(Manifest m, string code, bool error = true) => m.Findings.Any(f => f.Code == code && f.IsError == error);

    // ---- checks ----

    private static async Task CleanFixture()
    {
        var (data, chunks, _) = Fixture();
        var m = await Run(data, chunks);
        Require(!m.Blocked, "clean fixture should not be blocked: " + string.Join(",", m.Findings.Where(f => f.IsError).Select(f => f.Code)));
        Require(m.Entries.Count == 13, "13 entries expected, got " + m.Entries.Count);
        Require(m.Entries.First(e => e.Key.EndsWith("quest.json") && e.Kind == Kind.Save).Metadata["format"] == "canonical", "metadata retained");
        Require(m.Findings.Any(f => f.Code == "upload.classified"), "upload classified separately");
        Pass("clean fixture: both save envelopes, bundles, worlds and chunks inventory without errors; bytes, ETag and metadata retained");
    }

    private static Task Classification()
    {
        Require(Keys.Classify("user-games/games/users/a/saves/x.json").Kind == Kind.Save, "save");
        Require(Keys.Classify("user-games/games/users/a/saves/dir/x.json").Kind == Kind.Upload, "nested upload");
        Require(Keys.Classify("user-games/games/users/a/saves/x.bin").Kind == Kind.Upload, "other upload");
        foreach (var bad in new[] { "user-games/games/users/a/saves//x.json", "worlds/../x", "worlds/versions/NOTHASH.json", "game-assets/stacks/users/a/stack-stamps/s/extra.bin", "other/x", "chunks/zz/valley/0.json", "worlds/games/a/b/c.json", "user-games/games/users/a b/saves/x.json", "worlds\\x" })
            Require(Keys.Classify(bad).Problem is not null, "should refuse " + bad);
        Pass("key classification: saves, uploads, bundles, worlds, chunks; ambiguous or unknown keys are refused");
        return Task.CompletedTask;
    }

    private static async Task SaveFormatsAndIdentity()
    {
        var (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/a-b.json", """{"id":"a-b"}""").Put("user-games/games/users/alice/saves/a b.json", """{"id":"a b"}""");
        Require(Has(await Run(data, chunks), "id.duplicateNormalized"), "duplicate normalized IDs");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/quest.json", """{"document":{"schema":"ks.game","version":1,"id":"other","name":"Q"}}""", meta: new() { ["format"] = "canonical" });
        Require(Has(await Run(data, chunks), "save.idMismatch"), "embedded id vs path");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/quest.json", """{"document":{"schema":"ks.game","version":1,"id":"quest","name":"Q"},"x":1}""", meta: new() { ["format"] = "canonical" });
        data.Put("user-games/games/users/alice/saves/zed.json", """{"document":{"schema":"ks.game","version":0,"id":"zed","name":"Z"}}""");
        data.Put("user-games/games/users/alice/saves/bad.json", "{not json");
        data.Put("user-games/games/users/alice/saves/arr.json", "[1]");
        var m = await Run(data, chunks);
        Require(Has(m, "save.unsupported") && Has(m, "save.unparseable"), "unsupported and unparseable saves");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/owned.json", """{"id":"owned","ownerKey":"bob"}""");
        Require(Has(await Run(data, chunks), "save.ownerMismatch"), "second owner evidence");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/bob/saves/x.json", """{"id":"x"}""");
        var dev = Dev() with { AllowedScopes = ["alice"] };
        Require(Has(await Run(data, chunks, dev), "scope.notAllowed"), "scope outside manifest");
        Pass("saves: duplicate normalized IDs, id and owner mismatches, unsupported and unparseable saves, scopes outside the manifest");
    }

    private static async Task Bundles()
    {
        var (data, chunks, _) = Fixture();
        data.Remove("game-assets/stacks/users/alice/stack-stamps/s1/preview.png");
        data.Remove("game-assets/characters/users/alice/characters/c1/sprites.json");
        var m = await Run(data, chunks);
        Require(m.Findings.Count(f => f.Code == "bundle.partial" && f.IsError) == 2, "missing preview and half sprites");

        (data, chunks, _) = Fixture();
        data.Remove("game-assets/characters/users/alice/characters/c1/sprites.png").Remove("game-assets/characters/users/alice/characters/c1/sprites.json");
        m = await Run(data, chunks);
        Require(!m.Blocked && Has(m, "bundle.absence", false), "no sprites is explicit absence");

        (data, chunks, _) = Fixture();
        data.Put("game-assets/stacks/users/alice/stack-stamps/s1/definition.json", StampDef("s1", "alice", "/users/bob/stack-stamps/x/preview.png"));
        data.Put("user-games/games/users/bob/saves/b.json", """{"id":"b"}""");
        Require(Has(await Run(data, chunks), "bundle.crossOwner"), "cross-owner reference");
        Pass("bundles: partial pairs, half sprite sets, recorded absence, cross-owner references");
    }

    private static async Task WorldsAndHistory()
    {
        var (data, chunks, world) = Fixture();
        var v = world.VersionHash;
        data.Put("worlds/versions/0123456789abcdef.json", JsonSerializer.SerializeToUtf8Bytes(world, Web));
        Require(Has(await Run(data, chunks), "world.hashMismatch"), "version name vs hash");

        (data, chunks, world) = Fixture();
        data.Remove($"worlds/versions/{v}.json");
        chunks.Remove($"chunks/{v}/valley/0.json");
        Require(Has(await Run(data, chunks), "world.orphanHead"), "head with missing version");

        (data, chunks, world) = Fixture();
        data.Remove($"worlds/published/{world.Id}.json");
        var m = await Run(data, chunks);
        Require(!m.Blocked && Has(m, "world.unpublishedLink", false) && Has(m, "world.historicalVersion", false), "unpublished link and historical version are kept, not promoted");

        (data, chunks, world) = Fixture();
        data.Remove("worlds/games/alice/quest.json");
        m = await Run(data, chunks);
        Require(!m.Blocked && Has(m, "world.headWithoutLink", false), "publication is not inferred from the head alone");

        (data, chunks, world) = Fixture();
        data.Put("worlds/games/bob/quest.json", $$"""{"worldId":"{{world.Id}}"}""");
        Require(Has(await Run(data, chunks), "world.linkAmbiguous"), "ambiguous publication evidence");

        (data, chunks, world) = Fixture();
        data.Put($"worlds/published/{world.Id}.json", "{}");
        Require(Has(await Run(data, chunks), "world.headUnreadable"), "unreadable head");
        Pass("worlds: hash mismatch, orphan head, unpublished links and historical versions kept, ambiguous links refused");
    }

    private static async Task ChunkChecks()
    {
        var (data, chunks, world) = Fixture();
        chunks.Put("chunks/ffffffffffffffff/valley/0.json", "{}");
        Require(Has(await Run(data, chunks), "chunk.unknownProvenance"), "unknown version");

        (data, chunks, world) = Fixture();
        chunks.Put($"chunks/{world.VersionHash}/valley/0.json", """{"stale":true}""");
        Require(Has(await Run(data, chunks), "chunk.collision"), "stale chunk bypasses the API");

        (data, chunks, world) = Fixture();
        var none = await Inventory.RunAsync(Dev(), data, chunks, new MemoryProgressStore(), new FakeClock(), null);
        Require(Has(none, "chunk.noGenerator"), "no generator");

        (data, chunks, world) = Fixture();
        chunks.Put($"chunks/{world.VersionHash}/valley/0.json", ChunkBytes(world.VersionHash, "valley", 0), "text/html");
        Require(Has(await Run(data, chunks), "chunk.contentType"), "content type");
        Pass("chunks: unknown provenance, collisions with stale bytes, missing generator and content-type mismatch stop the run");
    }

    private static async Task CapsAndPagination()
    {
        var (data, chunks, _) = Fixture();
        await Refuses("caps.objects", () => Run(data, chunks, Dev(new Caps(Objects: 5))));
        await Refuses("caps.bytes", () => Run(data, chunks, Dev(new Caps(Bytes: 20))));
        await Refuses("caps.metadata", () => Run(data, chunks, Dev(new Caps(MetadataRows: 5))));
        var many = new MemorySource(DataId);
        for (var i = 0; i < 40; i++) many.Put($"worlds/published/w{i:00}.json", $$"""{"worldId":"w{{i:00}}","ownerKey":"a","gameId":"g","version":"0123456789abcdef"}""");
        await Refuses("caps.heads", () => Run(many, new MemorySource(ChunkId), Dev(prefixes: [Keys.WorldsRoot])));
        var clock = new FakeClock();
        var ticking = new MemorySource(DataId);
        for (var i = 0; i < 70; i++) ticking.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        ticking.OnList = n => clock.Elapsed = TimeSpan.FromMinutes(11 * n);
        await Refuses("caps.time", () => Run(ticking, new MemorySource(ChunkId), Dev(prefixes: [Keys.SavesRoot]), clock: clock));

        var big = new MemorySource(DataId);
        for (var i = 0; i < 200; i++) big.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        var m = await Run(big, new MemorySource(ChunkId), Dev(prefixes: [Keys.SavesRoot]));
        Require(m.Entries.Count == 200 && big.ListCalls >= 8, "200 objects over 64-item pages: " + big.ListCalls + " list calls");

        big.LoopCursor = true;
        await Refuses("cursor.loop", () => Run(big, new MemorySource(ChunkId), Dev(prefixes: [Keys.SavesRoot])));
        big.LoopCursor = false;
        big.ReverseOrder = true;
        await Refuses("page.notAscending", () => Run(big, new MemorySource(ChunkId), Dev(prefixes: [Keys.SavesRoot])));
        Pass("caps (objects, bytes, metadata, heads, time) and pagination: 64-item pages, cursor loops and unordered pages are refused, nothing truncated");
    }

    private static async Task DriftAndResume()
    {
        var (data, chunks, _) = Fixture();
        var stable = await Run(data, chunks);

        var big = new MemorySource(DataId);
        for (var i = 0; i < 200; i++) big.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        var dev = Dev(prefixes: [Keys.SavesRoot]);
        var empty = new MemorySource(ChunkId);
        var whole = await Run(big, empty, dev);

        // restart: interrupted after 2 pages, resumed, same frozen manifest
        var store = new MemoryProgressStore();
        try { await Run(big, empty, dev, store, stop: 2); throw new InvalidOperationException("FAIL: should be interrupted"); }
        catch (OperationCanceledException) { }
        var resumed = await Run(big, empty, dev, store);
        Require(resumed.Digest == whole.Digest && resumed.Entries.Count == 200, "resume yields the identical manifest");

        // second restart is over the cap
        var store2 = new MemoryProgressStore();
        for (var i = 0; i < 2; i++) { try { await Run(big, empty, dev, store2, stop: 1); } catch (OperationCanceledException) { } }
        await Refuses("caps.restarts", () => Run(big, empty, dev, store2));

        // different manifest
        var store3 = new MemoryProgressStore();
        try { await Run(big, empty, dev, store3, stop: 1); } catch (OperationCanceledException) { }
        await Refuses("resume.differentManifest", () => Run(big, empty, dev with { SourceGeneration = "gen-2" }, store3));

        // the last verified page changes while the run is down
        var store4 = new MemoryProgressStore();
        try { await Run(big, empty, dev, store4, stop: 1); } catch (OperationCanceledException) { }
        big.Put("user-games/games/users/a/saves/g000.json", """{"id":"g000","changed":true}""");
        await Refuses("resume.drift", () => Run(big, empty, dev, store4));

        // second pass drift: a new object appears after the first pass finished
        var live = new MemorySource(DataId);
        for (var i = 0; i < 10; i++) live.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        live.OnList = n => { if (n == 2) live.Put("user-games/games/users/a/saves/late.json", """{"id":"late"}"""); };
        await Refuses("drift.secondPass", () => Run(live, empty, dev));

        // ETag changes while a page is still being read
        var racing = new MemorySource(DataId);
        for (var i = 0; i < 100; i++) racing.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        var wrapped = new RacingSource(racing);
        await Refuses("etag.changed", () => Inventory.RunAsync(dev, wrapped, empty, new MemoryProgressStore(), new FakeClock(), null));
        Require(stable.Entries.Count == 13, "stable");
        Pass("drift and resume: exact resume digest, one restart only, different-manifest and drifted-page resume refused, second-pass drift and ETag races refused");
    }

    private sealed class RacingSource(MemorySource inner) : IExtractSource
    {
        public Identity Identity => inner.Identity;
        public Task<Page> ListAsync(string prefix, string? token, int pageSize, CancellationToken ct) => inner.ListAsync(prefix, token, pageSize, ct);
        public async Task<ObjectData?> ReadAsync(string key, CancellationToken ct)
        {
            var read = await inner.ReadAsync(key, ct);
            return read is null ? null : read with { Info = read.Info with { ETag = read.Info.ETag + "-changed" } };
        }
    }

    private static async Task Staging()
    {
        var (data, chunks, _) = Fixture();
        var dev = Dev();
        var manifest = await Run(data, chunks, dev);
        var target = new MemoryTarget();
        var first = await Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, target, new FakeClock(), Reference, default);
        Require(first.Copied == manifest.Entries.Count && first.NamespaceReady, "all copied");
        var again = await Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, target, new FakeClock(), Reference, default);
        Require(again.Copied == 0 && again.AlreadyPresent == manifest.Entries.Count, "idempotent by digest");

        var corrupt = new MemoryTarget();
        corrupt.Objects[$"objects/{manifest.Entries[0].Digest}"] = [9, 9, 9];
        await Refuses("stage.duplicateMismatch", () => Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, corrupt, new FakeClock(), Reference, default));

        await Refuses("stage.differentManifest", () => Stager.StageAsync(manifest, "nope", dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default));

        var subsetDev = Dev(prefixes: [Keys.SavesRoot]);
        var subset = await Run(data, chunks, subsetDev);
        var sub = await Stager.StageAsync(subset, subset.Digest, subsetDev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default);
        Require(!sub.NamespaceReady, "a disposable subset never marks the namespace ready");

        data.Put("user-games/games/users/alice/saves/old.json", """{"id":"old","edited":true}""");
        await Refuses("drift.verify", () => Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default));

        var (bad, badChunks, _) = Fixture();
        bad.Put("user-games/games/users/alice/saves/bad.json", "{x");
        var blocked = await Run(bad, badChunks, dev);
        await Refuses("stage.blocked", () => Stager.StageAsync(blocked, blocked.Digest, dev, bad, badChunks, new MemoryTarget(), new FakeClock(), Reference, default));
        Pass("staging: copy by digest, idempotent rerun, byte-verified duplicates, frozen-manifest and drift refusals, subset never namespace-ready");
    }

    private static async Task ManifestGate()
    {
        var (data, chunks, _) = Fixture();
        await Refuses("manifest.unsigned", () => Run(data, chunks, Dev() with { SignedOff = false }));
        await Refuses("manifest.incomplete", () => Run(data, chunks, Dev() with { Bucket = " " }));
        await Refuses("manifest.noPrefixes", () => Run(data, chunks, Dev(prefixes: [])));
        await Refuses("manifest.badPrefix", () => Run(data, chunks, Dev(prefixes: ["secrets/"])));
        await Refuses("manifest.badPrefix", () => Run(data, chunks, Dev(prefixes: ["worlds"])));
        await Refuses("identity.mismatch", () => Run(data, chunks, Dev() with { Region = "eu-west-1" }));
        await Refuses("identity.mismatch", () => Run(data, chunks, Dev() with { Account = "999999999999" }));
        await Refuses("manifest.noChunksBucket", () => Run(data, chunks, Dev() with { ChunksBucket = null }));
        var rows = new MemorySource(DataId);
        rows.Put("user-games/games/users/alice/saves/x.json", "{}", meta: new() { ["a"] = "1" });
        var untouched = rows.Count;
        await Run(rows, chunks, Dev(prefixes: [Keys.SavesRoot]));
        Require(rows.Count == untouched, "read-only: the source is never written");
        Require(typeof(IExtractSource).GetMethods().All(m => !m.Name.Contains("Put") && !m.Name.Contains("Delete") && !m.Name.Contains("Write")), "the source interface has no write operations");
        Pass("manifest gate: unsigned, incomplete, bad prefixes, account/region/bucket mismatch refused; source interface is read-only");
    }

    private static async Task NamespaceCoverage()
    {
        var (data, chunks, _) = Fixture();
        async Task<StageResult> Stage(DevManifest dev)
        {
            var m = await Run(data, chunks, dev);
            return await Stager.StageAsync(m, m.Digest, dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default);
        }

        var fiveChildren = Dev(prefixes: ["user-games/games/users/alice/saves/", "game-assets/stacks/users/alice/", "game-assets/characters/users/alice/", "worlds/published/", "worlds/versions/"]);
        Require(fiveChildren.PrefixAllowlist.Count == Keys.Roots.Length, "counterexample has five prefixes");
        Require(!(await Stage(fiveChildren)).NamespaceReady, "five child prefixes are not whole-namespace coverage");
        Require((await Stage(Dev())).NamespaceReady, "five exact roots, all scopes, explicit reconciliation is ready");
        Require(!(await Stage(Dev() with { AllowedScopes = ["alice"] })).NamespaceReady, "a scope restriction is staging-only");
        Require(!(await Stage(Dev() with { FullNamespaceReconciliation = false })).NamespaceReady, "without the explicit reconciliation flag it is staging-only");
        await Refuses("manifest.overlappingPrefix", () => Run(data, chunks, Dev(prefixes: [Keys.WorldsRoot, "worlds/published/"])));
        await Refuses("manifest.overlappingPrefix", () => Run(data, chunks, Dev(prefixes: ["worlds/published/", Keys.WorldsRoot])));
        Pass("namespace coverage: five child prefixes, scope restrictions and a missing reconciliation flag stay staging-only; overlapping prefixes refused");
    }

    private static async Task BudgetsAndUnknownRows()
    {
        var empty = new MemorySource(ChunkId);
        var dev = Dev(prefixes: [Keys.SavesRoot]);

        var unknown = new MemorySource(DataId);
        for (var i = 0; i < 10; i++) unknown.Put($"user-games/games/users/a/saves//x{i}", "x");
        await Refuses("caps.objects", () => Run(unknown, empty, Dev(new Caps(Objects: 5), [Keys.SavesRoot])));
        await Refuses("caps.bytes", () => Run(unknown, empty, Dev(new Caps(Bytes: 5), [Keys.SavesRoot])));

        MemorySource Live()
        {
            var s = new MemorySource(DataId);
            for (var i = 0; i < 10; i++) s.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
            return s;
        }

        var appears = Live();
        appears.OnList = n => { if (n == 2) appears.Put("user-games/games/users/a/saves//late", "x"); };
        await Refuses("drift.secondPass", () => Run(appears, empty, dev));

        var changes = Live();
        changes.Put("user-games/games/users/a/saves//odd", "x");
        changes.OnList = n => { if (n == 2) changes.Put("user-games/games/users/a/saves//odd", "xyz"); };
        await Refuses("drift.secondPass", () => Run(changes, empty, dev));

        var metadata = Live();
        metadata.OnList = n => { if (n == 2) metadata.SetMetadata("user-games/games/users/a/saves/g003.json", new() { ["format"] = "legacy" }); };
        await Refuses("drift.secondPass", () => Run(metadata, empty, dev));

        var clock = new FakeClock();
        var slow = Live();
        slow.OnList = n => { if (n == 2) clock.Elapsed = TimeSpan.FromMinutes(11); };
        await Refuses("caps.time", () => Run(slow, empty, dev, clock: clock));

        var verifying = Live();
        var verifyClock = new FakeClock();
        var reads = 0;
        verifying.OnRead = _ => { if (++reads == 21) verifyClock.Elapsed = TimeSpan.FromMinutes(11); };
        await Refuses("caps.time", () => Run(verifying, empty, dev, clock: verifyClock));

        var resumeClock = new FakeClock();
        var big = new MemorySource(DataId);
        for (var i = 0; i < 200; i++) big.Put($"user-games/games/users/a/saves/g{i:000}.json", $$"""{"id":"g{{i:000}}"}""");
        var resuming = false;
        big.OnList = _ => { if (resuming) resumeClock.Elapsed = TimeSpan.FromMinutes(11); };
        var store = new MemoryProgressStore();
        try { await Run(big, empty, dev, store, resumeClock, stop: 1); } catch (OperationCanceledException) { }
        resuming = true;
        await Refuses("caps.time", () => Run(big, empty, dev, store, resumeClock));
        Pass("budgets: unclassifiable rows spend caps; a new or changed unknown key, metadata-only drift and timeouts in the second pass, verification and last-page resume are refused");
    }

    private static async Task StageDoesNotTrustCaller()
    {
        var (bad, badChunks, _) = Fixture();
        bad.Put("user-games/games/users/alice/saves/bad.json", "{x");
        var dev = Dev();
        var blocked = await Run(bad, badChunks, dev);
        Require(blocked.Blocked, "setup: blocked");

        var stripped = blocked with { Findings = [] };
        await Refuses("stage.differentManifest", () => Stager.StageAsync(stripped, blocked.Digest, dev, bad, badChunks, new MemoryTarget(), new FakeClock(), Reference, default));
        var recomputed = stripped with { Digest = stripped.Recompute() };
        await Refuses("stage.differentManifest", () => Stager.StageAsync(recomputed, blocked.Digest, dev, bad, badChunks, new MemoryTarget(), new FakeClock(), Reference, default));
        await Refuses("stage.blocked", () => Stager.StageAsync(recomputed, recomputed.Digest, dev, bad, badChunks, new MemoryTarget(), new FakeClock(), Reference, default));

        var (data, chunks, _) = Fixture();
        var good = await Run(data, chunks, dev);
        var fewer = good with { Entries = good.Entries.Skip(1).ToList() };
        fewer = fewer with { Digest = fewer.Recompute() };
        await Refuses("stage.differentManifest", () => Stager.StageAsync(fewer, good.Digest, dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default));

        data.SetMetadata("user-games/games/users/alice/saves/old.json", new() { ["format"] = "canonical" });
        await Refuses("drift.verify", () => Stager.StageAsync(good, good.Digest, dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default));

        var (slow, slowChunks, _) = Fixture();
        var m = await Run(slow, slowChunks, dev);
        var clock = new FakeClock();
        slow.OnRead = _ => clock.Elapsed = TimeSpan.FromMinutes(11);
        await Refuses("caps.time", () => Stager.StageAsync(m, m.Digest, dev, slow, slowChunks, new MemoryTarget(), clock, Reference, default));
        Pass("stage trusts nothing from the caller: stripped or recomputed findings, dropped entries, metadata drift and a stage-time timeout are refused");
    }

    // A source whose calls can hang until cancelled. Used with the real clock because only a real timer can cancel a hang.
    private sealed class HungSource(MemorySource inner) : IExtractSource
    {
        public bool HangList, HangRead;
        public Identity Identity => inner.Identity;
        public async Task<Page> ListAsync(string prefix, string? token, int pageSize, CancellationToken ct)
        {
            if (HangList) await Task.Delay(Timeout.Infinite, ct);
            return await inner.ListAsync(prefix, token, pageSize, ct);
        }
        public async Task<ObjectData?> ReadAsync(string key, CancellationToken ct)
        {
            if (HangRead) await Task.Delay(Timeout.Infinite, ct);
            return await inner.ReadAsync(key, ct);
        }
    }

    private static async Task HungCallsAndRelist()
    {
        var (data, chunks, _) = Fixture();
        var oneSecond = Dev(new Caps(TimeSeconds: 1));

        var hungRead = new HungSource(data) { HangRead = true };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await Refuses("caps.time", () => Inventory.RunAsync(oneSecond, hungRead, chunks, new MemoryProgressStore(), new SystemClock(), Reference));
        Require(timer.Elapsed < TimeSpan.FromSeconds(10), "a hung read ends near the cap");
        var hungList = new HungSource(data) { HangList = true };
        await Refuses("caps.time", () => Inventory.RunAsync(oneSecond, hungList, chunks, new MemoryProgressStore(), new SystemClock(), Reference));

        // The very last read finishes after the cap: it is refused, not accepted.
        var reads = 0;
        data.OnRead = _ => reads++;
        await Run(data, chunks);
        var total = reads;
        var clock = new FakeClock();
        reads = 0;
        data.OnRead = _ => { if (++reads == total) clock.Elapsed = TimeSpan.FromMinutes(11); };
        chunks.OnRead = null;
        await Refuses("caps.time", () => Run(data, chunks, clock: clock));
        data.OnRead = null;

        // Staging: a fresh listing after the last read must match, or there is no whole-namespace claim.
        var dev = Dev();
        var manifest = await Run(data, chunks, dev);
        async Task<StageResult> Stage() =>
            await Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, new MemoryTarget(), new FakeClock(), Reference, default);
        Require((await Stage()).NamespaceReady, "an unchanged namespace is claimed only after the re-list");
        data.Put("user-games/games/users/alice/saves/new.json", """{"id":"new"}""");
        await Refuses("drift.secondPass", Stage);
        data.Remove("user-games/games/users/alice/saves/new.json");
        data.Put("user-games/games/users/alice/saves//odd", "x");
        await Refuses("drift.secondPass", Stage);
        data.Remove("user-games/games/users/alice/saves//odd");
        var staleClock = new FakeClock();
        data.OnList = _ => staleClock.Elapsed = TimeSpan.FromMinutes(11);
        await Refuses("caps.time", () => Stager.StageAsync(manifest, manifest.Digest, dev, data, chunks, new MemoryTarget(), staleClock, Reference, default));
        data.OnList = null;
        Pass("time cap: hung listings and reads are cancelled, the last read cannot finish past the cap, and a stage claims a namespace only after a fresh matching re-list");
    }

    private static async Task IdentityJoins()
    {
        var (data, chunks, world) = Fixture();
        var other = world with { Id = "other-world", Name = "Other" };
        data.Put($"worlds/versions/{other.VersionHash}.json", JsonSerializer.SerializeToUtf8Bytes(other, Web));
        data.Put($"worlds/published/{world.Id}.json", $$"""{"worldId":"{{world.Id}}","ownerKey":"alice","gameId":"quest","version":"{{other.VersionHash}}"}""");
        Require(Has(await Run(data, chunks), "world.headWorldMismatch"), "world A pointing at world B's valid hash");

        (data, chunks, world) = Fixture();
        data.Put($"worlds/published/{world.Id}.json", $$"""{"worldId":"{{world.Id}}","ownerKey":"alice","gameId":"quest","version":"{{world.VersionHash}}","sceneCount":99}""");
        Require(Has(await Run(data, chunks), "world.headEvidenceMismatch"), "head evidence vs definition");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/quest.json", """{"document":{"schema":"ks.game","version":1,"id":"quest","name":"Quest"}}""",
            meta: new() { ["format"] = "canonical", ["gameid"] = "other", ["schemaversion"] = "7", ["name"] = "Different" });
        var m = await Run(data, chunks);
        Require(m.Findings.Count(f => f.Code == "save.metadataMismatch") == 3, "gameid, schemaversion and name metadata");

        (data, chunks, _) = Fixture();
        data.Put("user-games/games/users/alice/saves/a.json", """{"document":{"schema":"ks.game","version":1,"id":"a","name":"A"},"ownerKey":"bob"}""", meta: new() { ["format"] = "canonical" });
        data.Put("user-games/games/users/alice/saves/b.json", """{"document":{"schema":"ks.game","version":1,"id":"b","name":"B","owner":"bob"}}""", meta: new() { ["format"] = "canonical" });
        m = await Run(data, chunks);
        Require(m.Findings.Count(f => f.Code == "save.ownerMismatch") == 2, "owner evidence at root and in the document");

        (data, chunks, _) = Fixture();
        data.Put("game-assets/stacks/users/alice/stack-stamps/s1/definition.json", StampDef("s1", "alice", "/users/zed/stack-stamps/x/preview.png"));
        Require(Has(await Run(data, chunks), "bundle.crossOwner"), "reference to an owner that was never scanned");

        foreach (var bad in new[] { "[]", "{\"id\":\"s1\"}", StampDef("s1", "alice", hasPreview: false), StampDef("other", "alice"), "{" })
        {
            (data, chunks, _) = Fixture();
            data.Put("game-assets/stacks/users/alice/stack-stamps/s1/definition.json", bad);
            Require(await Run(data, chunks) is { Blocked: true }, "malformed stamp definition blocks: " + bad);
        }
        (data, chunks, _) = Fixture();
        data.Put("game-assets/characters/users/alice/characters/c1/definition.json", CharDef("c1", hasThumbnail: false));
        Require(Has(await Run(data, chunks), "bundle.sidecarUnexpected"), "thumbnail flag vs sidecar");
        Pass("identity joins: world A cannot use world B's hash, head evidence, metadata, owner evidence at root and document, unscanned cross-owner references and malformed bundle definitions all block");
    }
}
