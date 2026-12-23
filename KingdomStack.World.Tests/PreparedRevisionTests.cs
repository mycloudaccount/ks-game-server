using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class PreparedRevisionTests
{
    private static readonly SceneDefinition Scene = Worlds.ForgottenKingdom.FindScene("valley")! with
    {
        Seed = 81, IntendedArea = new(0, 128, 16), HandPlaced = [],
        Rules = [TestStamps.PortalRule, TestStamps.TreeRule with { SameStampSpacing = 1200 },
            TestStamps.TreeRule with { SameStampSpacing = 600 }],
        Checkpoints = [new(64, 50)], Edits = new(null, [new("main", 12, 38)], [new(TestStamps.TreeId, 47)])
    };

    private static WorldDefinition World(SceneDefinition scene) =>
        new("bench", "Test", "forest-4", "v1", scene.Id, [scene]);

    [Fact]
    public void CaptureOwnsInputsAndUsesCanonicalVersion()
    {
        var cells = new[] { new LibraryStampCell(0, 0, "minecraft_stone") };
        var markers = new[] { new PlayerStart(8, null) };
        var rules = Scene.Rules.ToArray();
        var scene = Scene with
        {
            Rules = rules, Checkpoints = markers,
            Stamps = [new LibraryStamp("test", "foreground", 1, 1, cells)]
        };
        var world = World(scene);
        var frozen = new PlacementPlan.Prepared(world, scene.Id, 0);
        var version = world.VersionHash;
        Assert.Equal(version, frozen.Version);
        var first = JsonSerializer.Serialize(frozen.Chunk(0));

        void VerifyChange()
        {
            var changed = new PlacementPlan.Prepared(world, scene.Id, 0);
            Assert.NotEqual(version, changed.Version);
            version = world.VersionHash;
            Assert.Equal(version, changed.Version);
            Assert.Equal(first, JsonSerializer.Serialize(frozen.Chunk(0)));
        }
        rules[1] = rules[1] with { SameStampSpacing = 2000 };
        VerifyChange();
        markers[0] = new(63, 51);
        VerifyChange();
        cells[0] = new(0, 0, "minecraft_dirt");
        VerifyChange();
    }

    [Fact]
    public void SnapshotOwnsEveryEditListAcrossScenes()
    {
        var tiles = new[] { new PlacedTile("main", 3, 80, "minecraft_stone") };
        var erased = new[] { new ErasedCell("main", 11, 38) };
        var suppressed = new[] { new SuppressedStamp(TestStamps.TreeId, 47) };
        var scene = Scene with { Edits = new(tiles, erased, suppressed) };
        var other = Scene with { Id = "other", Edits = new([], null, []) };
        var world = World(scene) with { Scenes = [other, scene] };
        var original = new PlacementPlan.Prepared(world, scene.Id, 0);
        var prior = new PlacementPlan(scene, returnsPerSide: 0);
        var expected = JsonSerializer.Serialize(ChunkJson.ToDocument(SceneGenerator.Generate(world, scene, 0, prior), world));
        Assert.Equal(world.VersionHash, original.Version);
        tiles[0] = new("main", 4, 82, "minecraft_dirt");
        erased[0] = new("main", 3, 80);
        suppressed[0] = new(TestStamps.TreeId, 63);
        Assert.Equal(expected, JsonSerializer.Serialize(original.Chunk(0)));
        var next = new PlacementPlan.Prepared(world, scene.Id, 0);
        Assert.NotEqual(original.Version, next.Version);
        Assert.Equal(world.VersionHash, next.Version);
        Assert.NotEqual(original.Chunk(0).Hash, next.Chunk(0).Hash);
    }

    [Fact]
    public void ParallelReadsAndEvictionMatchUnindexedDocuments()
    {
        var world = World(Scene);
        var before = new PlacementPlan(Scene, returnsPerSide: 3);
        var after = new PlacementPlan.Prepared(world, Scene.Id, 3);
        int[] chunks = [-10000, -9, -8, -2, -1, 0, 1, 7, 8, 10000, 0, -1];
        void Compare(int x)
        {
            var original = ChunkJson.ToDocument(SceneGenerator.Generate(world, Scene, x, before), world);
            Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(after.Chunk(x)));
        }
        Parallel.ForEach(chunks, Compare);
        for (int i = 1; i <= 32; i++) Compare(i * 128);
        Assert.InRange(after.PageCount, 1, PlacementPlan.MaxPages);
        Assert.InRange(after.CandidateCount, 0, PlacementPlan.MaxCandidates);
        foreach (int x in chunks.Reverse()) Compare(x);
    }

    [Fact]
    public void SuppressingAnActualWinnerDoesNotPromoteItsNeighbors()
    {
        var scene = Scene with
        {
            Rules = [TestStamps.TreeRule with { SameStampSpacing = 600, Chance = 1 }],
            Edits = null, Checkpoints = null
        };
        var original = new PlacementPlan.Prepared(World(scene), scene.Id);
        var chunks = Enumerable.Range(-48, 96).ToArray();
        var trees = chunks.SelectMany(x => original.Chunk(x).Stamps).Distinct().OrderBy(s => s.X).ToArray();
        Assert.NotEmpty(trees);
        var winner = trees[trees.Length / 2];
        var edited = scene with { Edits = new(null, null, [new(winner.Id, winner.X)]) };
        var suppressed = new PlacementPlan.Prepared(World(edited), edited.Id);
        var kept = chunks.SelectMany(x => suppressed.Chunk(x).Stamps).Distinct().OrderBy(s => s.X).ToArray();
        Assert.Equal(trees.Where(t => t != winner).ToArray(), kept);
    }

    [Fact]
    public void WideRuleStressMatchesAtBothEdgesAndAcrossSeams()
    {
        var scene = Scene with
        {
            Rules = Enumerable.Repeat(TestStamps.TreeRule with { SameStampSpacing = 10000 }, 20).ToArray()
        };
        var world = World(scene);
        var before = new PlacementPlan(scene);
        var after = new PlacementPlan.Prepared(world, scene.Id);
        foreach (int x in new[] { -10000, -9, -8, -1, 0, 1, 7, 8, 9999, 10000, 0 })
            Assert.Equal(JsonSerializer.Serialize(ChunkJson.ToDocument(SceneGenerator.Generate(world, scene, x, before), world)),
                JsonSerializer.Serialize(after.Chunk(x)));
        Assert.InRange(after.PageCount, 1, PlacementPlan.MaxPages);
        Assert.InRange(after.CandidateCount, 1, PlacementPlan.MaxCandidates);
    }
}
