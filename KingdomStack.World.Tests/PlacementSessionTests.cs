using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class PlacementSessionTests
{
    private const string Owner = "owner";
    private static readonly Dictionary<string, StackStampSource> Stamps = new();
    private static readonly Dictionary<string, WorldCharacter> Characters = new();
    private static PlacementSession Session() => new(Owner, "game", "world");
    private static StudioGame Game(int seed = 81, int? repeats = 0, bool more = false,
        int interval = 192, string? version = "planned-v1", bool required = true, string stamp = "portal") =>
        new("game", "Example", "valley", [new StudioScene("valley", "Valley",
            JsonSerializer.SerializeToElement(new
            {
                seed, placementVersion = version, intendedArea = new { startX = 0, endX = 128, fadeWidth = 16 },
                rules = new[] { new { stamp, fit = "FlatMain", sameStampSpacing = 96,
                    anyStampSpacing = 12, chance = 1, required, repeatPastEdge = interval,
                    guaranteedRepeatsPerSide = repeats, continueNaturally = more } }
            }))]);

    private static PlacementSession.Preview Prepare(PlacementSession session, StudioGame game) =>
        session.Prepare(Owner, game, Stamps, Characters);

    [Fact]
    public void LegacyBytesAndVersionAreUnchanged()
    {
        var game = new StudioGame("game", "Example", "valley", [new StudioScene("valley", "Valley")]);
        var world = GameWorldBuilder.Build("world", game, null);
        var session = Session();
        var info = Prepare(session, game);
        session.Publish(Owner, info.Revision);
        foreach (var x in new[] { -10000, -1, 0, 1, 10000 })
        {
            var baseline = ChunkJson.Serialize(SceneGenerator.Generate(world, world.Scenes[0], x), world);
            Assert.Equal(baseline, session.PublishedChunk(Owner, info.Revision, "valley", x));
        }
        var json = JsonSerializer.Serialize(world);
        Assert.DoesNotContain("PlacementVersion", json);
        Assert.DoesNotContain("GuaranteedRepeatsPerSide", json);
        Assert.DoesNotContain("ContinueNaturally", json);
    }

    [Fact]
    public void NoImplicitUpgradeOrInvalidRepeatPolicy()
    {
        foreach (var game in new[] { Game(version: null), Game(version: "future"), Game(repeats: null),
            Game(repeats: -1), Game(repeats: 1, interval: 0), Game(more: true, interval: 0),
            Game(required: false, repeats: 1) })
            Assert.Throws<PublishException>(() => Prepare(Session(), game));
        Assert.Throws<PublishException>(() => GameWorldBuilder.Build("world", Game(), null));
        Assert.Throws<PublishException>(() => GameWorldBuilder.BuildScene("game", Game().Scenes[0], "valley", "Valley"));
        Assert.Empty(Prepare(Session(), Game(interval: 0)).Issues);
    }

    [Fact]
    public void ParallelPreviewAndPublicationShareOnePlan()
    {
        var session = Session();
        var game = Game(more: true);
        var info = Prepare(session, game);
        Assert.Empty(info.Issues);
        Parallel.For(0, 8, _ => Assert.Equal(info.Revision, Prepare(session, game).Revision));
        var chunks = Enumerable.Range(-80, 161).ToDictionary(x => x,
            x => session.PreviewChunk(Owner, info.Revision, "valley", x));
        session.Publish(Owner, info.Revision);
        Parallel.ForEach(chunks.Reverse(), p =>
            Assert.Equal(p.Value, session.PublishedChunk(Owner, info.Revision, "valley", p.Key)));
        var stamps = chunks.Values.SelectMany(b => ChunkJson.Deserialize(b)!.Stamps).Distinct().ToList();
        Assert.Single(stamps, t => t.X >= 0 && t.X < 128);
        Assert.Contains(stamps, t => t.X < 0);
        Assert.Contains(stamps, t => t.X >= 128);
        foreach (var t in stamps.Where(t => t.X < 0 || t.X >= 128))
        {
            Assert.Equal(0, (t.X < 0 ? -5 - t.X : t.X - 128) % 192);
            Assert.Equal(t.Y, new StampTerrain(81, StampFit.FlatMain, t.X, t.X + 4)
                .Natural(StampFit.FlatMain, TestStamps.Portal, t.X));
        }
        session.DiscardPreview(Owner);
        Assert.Throws<InvalidOperationException>(() => session.PreviewChunk(Owner, info.Revision, "valley", 0));
        Assert.Equal(info.Revision, Prepare(session, game).Revision);
        Assert.Equal(1, session.BuildCount);
    }

    [Fact]
    public void BlockedOrStaleDraftCannotReplacePublishedRevision()
    {
        var session = Session();
        var ok = Prepare(session, Game());
        var bytes = session.PreviewChunk(Owner, ok.Revision, "valley", 0);
        session.Publish(Owner, ok.Revision);
        var blocked = Prepare(session, Game(seed: 2024, repeats: 3));
        Assert.Contains(blocked.Issues, d => d.Side == "center" && d.Anchor == 62);
        Assert.Contains(blocked.Issues, d => d.Side == "right" && d.Occurrence == 3 && d.Anchor == 704);
        Assert.NotEmpty(session.PreviewChunk(Owner, blocked.Revision, "valley", 0));
        Assert.Throws<PublishException>(() => session.Publish(Owner, blocked.Revision));
        Assert.Throws<InvalidOperationException>(() => session.Publish(Owner, ok.Revision));
        Assert.Throws<UnauthorizedAccessException>(() => session.Publish("other", blocked.Revision));
        Assert.Throws<UnauthorizedAccessException>(() => session.PublishedChunk("other", ok.Revision, "valley", 0));
        Assert.Throws<UnauthorizedAccessException>(() => Prepare(session, Game() with { Id = "another" }));
        Assert.Throws<OperationCanceledException>(() => session.Prepare(Owner, Game(), Stamps, Characters, new(true)));
        Assert.Equal(bytes, session.PublishedChunk(Owner, ok.Revision, "valley", 0));
    }

    [Fact]
    public void AuthoredTilesAndPatrolInteriorsAreProtected()
    {
        var session = Session();
        var game = Game();
        var authored = game with { Scenes = [game.Scenes[0] with
        {
            Tiles = Enumerable.Range(28, 78).Select(x => new StudioTile("details", x, -47, "minecraft_stone")).ToArray()
        }] };
        Assert.Contains(Prepare(session, authored).Issues, d => d.Message.Contains("Protected"));
        var scene = GameWorldBuilder.BuildCore("world", game, null, Stamps, Characters, true).Scenes[0];
        var movement = new NpcMovement("patrol", Points: [new(130, 45)]);
        var route = scene with { Enemies = [new("imp", "main", -10, 40, 1, movement)] };
        Assert.True(new PlacementPlan(route).Blocked);
        Assert.True(new PlacementPlan(scene with
        {
            Npcs = [new("npc", "main", -10, 40, 1, new(movement, false))]
        }).Blocked);
    }

    [Fact]
    public void CountsBelongToRulesAndContinuationIsOffByDefault()
    {
        var scene = GameWorldBuilder.BuildCore("world", Game(), null, Stamps, Characters, true).Scenes[0];
        var first = scene.Rules[0];
        var plan = new PlacementPlan(scene with
        {
            Rules = [first, first with { GuaranteedRepeatsPerSide = 2 }]
        });
        Assert.Single(plan.Results, t => t.RuleIndex == 0);
        Assert.Equal(5, plan.Results.Count(t => t.RuleIndex == 1));
        Assert.Contains(plan.Results, t => t.RuleIndex == 1 && t.Anchor == 62 && t.Problem != null);
        var session = Session();
        var info = Prepare(session, Game());
        foreach (int x in new[] { -10000, -4, 5, 8, 11, 10000 })
            Assert.Empty(ChunkJson.Deserialize(session.PreviewChunk(Owner, info.Revision, "valley", x))!.Stamps);
    }

    [Fact]
    public void LibraryChangesInvalidateWithoutMutatingActivePlan()
    {
        var session = Session();
        var game = Game(stamp: "stack-wall");
        var library = new Dictionary<string, StackStampSource> { ["stack-wall"] =
            new("stack-wall", "Wall", [new(0, 0, "minecraft_stone")]) };
        var first = session.Prepare(Owner, game, library, Characters);
        var bytes = session.PreviewChunk(Owner, first.Revision, "valley", 0);
        session.Publish(Owner, first.Revision);
        library["stack-wall"] = new("stack-wall", "Wall", [new(0, 0, "minecraft_dirt")]);
        var next = session.Prepare(Owner, game, library, Characters);
        Assert.NotEqual(first.Revision, next.Revision);
        Assert.Equal(bytes, session.PublishedChunk(Owner, first.Revision, "valley", 0));
    }

    [Fact]
    public async Task DestinationHintUsesOnlyThePublishedRevision()
    {
        var session = Session();
        var info = Prepare(session, Game(more: true));
        session.Publish(Owner, info.Revision);
        Assert.True(await session.PrefetchDestination(Owner, info.Revision, "valley", 750));
        var first = session.PublishedChunk(Owner, info.Revision, "valley", 750);
        var saved = first.ToArray();
        first[0] ^= 1;
        Assert.Equal(saved, session.PreviewChunk(Owner, info.Revision, "valley", 750));
        for (int i = 0; i < 12; i++) session.PublishedChunk(Owner, info.Revision, "valley", i);
        Assert.True(await session.PrefetchDestination(Owner, info.Revision, "valley", 750));
        Assert.Equal(saved, session.PublishedChunk(Owner, info.Revision, "valley", 750));
        var next = Prepare(session, Game());
        session.Publish(Owner, next.Revision);
        Assert.Equal(saved, session.PublishedChunk(Owner, info.Revision, "valley", 750));
        Assert.NotEmpty(session.PublishedChunk(Owner, info.Revision, "valley", -903));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.PrefetchDestination(Owner, info.Revision, "valley", 750));
        Assert.Equal(2, session.BuildCount);
    }

    [Fact]
    public async Task HintAndDemandCoalesceAndFaultsCanRetry()
    {
        int calls = 0;
        using var release = new ManualResetEventSlim();
        var cache = new RevisionChunks((_, cx) =>
        {
            int n = Interlocked.Increment(ref calls);
            if (cx == 0 && n == 1) throw new InvalidDataException();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return [(byte)cx];
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.Prefetch("scene", 0));
        var hint = cache.Prefetch("scene", 0);
        Assert.False(await cache.Prefetch("scene", 1));
        var clients = Enumerable.Range(0, 8).Select(_ => Task.Run(() => cache.Read("scene", 0))).ToArray();
        release.Set();
        Assert.True(await hint);
        Assert.All(await Task.WhenAll(clients), bytes => Assert.Equal(new byte[] { 0 }, bytes));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ByteLimitAndEntryLimitBothEvict()
    {
        int calls = 0;
        var cache = new RevisionChunks((_, x) =>
        {
            Interlocked.Increment(ref calls);
            return new byte[RevisionChunks.ByteBudget / 2 + 1];
        });
        cache.Read("scene", 1);
        cache.Read("scene", 2);
        cache.Read("scene", 1);
        Assert.Equal(3, calls);
        var small = new RevisionChunks((_, x) => [(byte)Interlocked.Increment(ref calls)]);
        var first = small.Read("scene", 0);
        for (int x = 1; x <= RevisionChunks.Capacity; x++) small.Read("scene", x);
        Assert.NotEqual(first[0], small.Read("scene", 0)[0]);
    }

    [Fact]
    public void OversizedPaletteCannotSilentlyDropAuthoredTiles()
    {
        var game = Game();
        var authored = game with { Scenes = [game.Scenes[0] with
        {
            Tiles = Enumerable.Range(0, 256).Select(x =>
                new StudioTile("details", x % 64, -(x / 64), $"tile_{x}")).ToArray()
        }] };
        Assert.Contains("palette", Assert.Throws<PublishException>(() => Prepare(Session(), authored)).Message);
    }

    [Fact]
    public void MixedWorldKeepsUntouchedSceneOnLegacyGenerator()
    {
        var game = Game();
        var mixed = game with { Scenes = [game.Scenes[0], new StudioScene("old", "Old")] };
        var session = Session();
        var preview = Prepare(session, mixed);
        var normalized = GameWorldBuilder.BuildCore("world", mixed, null, Stamps, Characters, true);
        var old = normalized.FindScene("old")!;
        Assert.Null(old.PlacementVersion);
        var expected = ChunkJson.Serialize(SceneGenerator.Generate(normalized, old, -1), normalized);
        Assert.Equal(expected, session.PreviewChunk(Owner, preview.Revision, "old", -1));
        session.Publish(Owner, preview.Revision);
        Assert.Equal(expected, session.PublishedChunk(Owner, preview.Revision, "old", -1));
    }

    [Fact]
    public void ExplicitBoundsAndInvalidationPreventPartialOrStalePublication()
    {
        var session = Session();
        var game = Game();
        var preview = Prepare(session, game);
        var changed = System.Text.Json.Nodes.JsonNode.Parse(game.Scenes[0].Generation!.Value.GetRawText())!;
        changed["checkpoints"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["x"] = 60, ["y"] = 50 });
        var edit = game with { Scenes = [game.Scenes[0] with { Generation = JsonSerializer.SerializeToElement(changed) }] };
        var next = Prepare(session, edit);
        Assert.NotEqual(preview.Revision, next.Revision);
        Assert.Throws<InvalidOperationException>(() => session.Publish(Owner, preview.Revision));
        var invalid = Prepare(session, Game(repeats: int.MaxValue));
        Assert.Contains(invalid.Issues, d => d.Message.Contains("extent"));
        Assert.Throws<PublishException>(() => session.Publish(Owner, invalid.Revision));
        Assert.Throws<PublishException>(() => Prepare(session, Game(repeats: 5000, interval: 16)));
        Assert.Throws<InvalidOperationException>(() => session.Publish(Owner, next.Revision));
    }

    private sealed class PausedScenes(StudioScene scene, TaskCompletionSource entered, ManualResetEventSlim resume)
        : IReadOnlyList<StudioScene>
    {
        public int Count
        {
            get
            {
                entered.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                return 1;
            }
        }

        public StudioScene this[int index] => index == 0 ? scene : throw new ArgumentOutOfRangeException();
        public IEnumerator<StudioScene> GetEnumerator() { yield return scene; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalReadersFinishWhileCreatorIsPausedInsideNormalization(bool cold)
    {
        var folder = Directory.CreateTempSubdirectory("placement-reader-");
        using var resume = new ManualResetEventSlim();
        try
        {
            var writer = new PlacementSession(Owner, "game", "world", folder.FullName);
            var a = Prepare(writer, Game(more: true));
            var expected = writer.PreviewChunk(Owner, a.Revision, "valley", -760);
            writer.Publish(Owner, a.Revision);
            var version = writer.Head!;
            var b = Prepare(writer, Game());
            writer.Publish(Owner, b.Revision);
            var session = cold ? new PlacementSession(Owner, "game", "world", folder.FullName) : writer;
            int initial = session.RestoreCount;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var c = Game(interval: 256);
            var planning = Task.Factory.StartNew(() => Prepare(session, c with
            {
                Scenes = new PausedScenes(c.Scenes[0], entered, resume)
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var clients = Enumerable.Range(0, 8).Select(_ =>
                    Task.Run(() => session.PublicChunk(version, "valley", -760)));
                var bytes = await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(8));
                Assert.All(bytes, result => Assert.Equal(expected, result));
                Assert.Equal(expected, session.PublishedChunk(Owner, a.Revision, "valley", -760));
                Assert.Equal(cold ? 1 : 0, session.RestoreCount - initial);
                Assert.False(planning.IsCompleted);
            }
            finally
            {
                resume.Set();
                await planning;
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
