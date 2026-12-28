using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class RevisionPlanTests
{
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom;
    private static SceneDefinition Fixture() => World.FindScene("valley")! with
    {
        IntendedArea = new(0, 128, 16), HandPlaced = [], Seed = 81,
        Rules = [TestStamps.PortalRule, TestStamps.TreeRule]
    };

    [Fact]
    public void FiniteObligationsPreserveGridAndOrder()
    {
        var scene = Fixture();
        Assert.Equal(62, Assert.Single(new PlacementPlan(scene, returnsPerSide: 0).Results).Anchor);
        var finite = new PlacementPlan(scene, returnsPerSide: 3);
        Assert.Equal(new[] { 62, -197, 320, -389, 512, -581, 704 }, finite.Results.Select(t => t.Anchor));
        Assert.Equal(2, finite.Results.Count(t => t.Problem != null));
        Assert.True(finite.Blocked);
        Assert.Equal(6666, new PlacementPlan(scene).Results.Count);
    }

    [Fact]
    public void NoPartialScheduleForInvalidRequests()
    {
        var scene = Fixture();
        var rejected = new PlacementPlan(scene, maxChunk: 6, returnsPerSide: 2);
        Assert.Contains("extent", Assert.Single(rejected.Results).Problem);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlacementPlan(scene, returnsPerSide: -1));
        Assert.Throws<OperationCanceledException>(() => new PlacementPlan(scene, cancellation: new(true)));
    }

    [Fact]
    public void RestoredIndexReplaysDiagnosticsAndChunkHashes()
    {
        var scene = Fixture() with { Checkpoints = [new(64, 60)] };
        var plan = new PlacementPlan(scene, returnsPerSide: 3);
        var restored = PlacementPlan.Restore(scene, 3, plan.Results);
        Assert.Equal(plan.Results.ToArray(), restored.Results.ToArray());
        foreach (int x in new[] { 10000, 11, 10, 5, 4, 1, 0, -1, -3, -4, -7, -10, -10000 })
            Assert.Equal(SceneGenerator.Generate(World, scene, x, plan).Hash,
                SceneGenerator.Generate(World, scene, x, restored).Hash);
    }

    [Fact]
    public void RejectMissingOrMismatchedTargets()
    {
        var scene = Fixture();
        var targets = new PlacementPlan(scene, returnsPerSide: 3).Results.ToArray();
        Assert.Throws<InvalidDataException>(() => PlacementPlan.Restore(scene, 3, targets[..^1]));
        targets[0] = targets[0] with { Anchor = 63 };
        Assert.Throws<InvalidDataException>(() => PlacementPlan.Restore(scene, 3, targets));
    }

    [Fact]
    public void MarkerEditInvalidatesPreview()
    {
        var scene = Fixture() with { IntendedArea = new(62, 67, 16) };
        var plan = new PlacementPlan(scene, returnsPerSide: 0);
        var edited = scene with { Checkpoints = [new(64, 60)] };
        Assert.Throws<ArgumentException>(() => SceneGenerator.Generate(World, edited, 0, plan));
        Assert.True(new PlacementPlan(edited, returnsPerSide: 0).Blocked);
    }
}
