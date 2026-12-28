using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class LegacyPlacementTests
{
    // Recorded before introducing the planner, including the forest-4 pools and decorations.
    [Theory]
    [InlineData("overworld", -1, "73d3668671a95ff10406440d013abe3a3d67e5c41d9673e3780080195bf96004")]
    [InlineData("overworld", 0, "e157e032bd4245032f582e18b7761185baa51b8fcdc79b97fd1df889ddcea02b")]
    [InlineData("overworld", 1, "d862663bccc19c2dc2223ef2fa4e156544e85f0bd178974b8be23050d5b02941")]
    [InlineData("valley", -1, "c0eb03e6bc643d8ff280caeb2279f423b8a3aa3a9b0acd52b966bdf900799f05")]
    [InlineData("valley", 0, "291261fd4a36e29e9e6c815f1d2ea2b10cf621633fa37dfdc8971d29a6cd0281")]
    [InlineData("valley", 1, "c6605c1da5c5f847652457401437e72147e382a38c1c5b04029060a09d36bbac")]
    public void PublishedForest4(string scene, int cx, string hash)
    {
        var world = Worlds.ForgottenKingdom with { GeneratorVersion = "forest-4" };
        Assert.Equal("56d51a5f8849c4ed", world.VersionHash);
        Assert.Equal(hash, SceneGenerator.Generate(world, world.FindScene(scene)!, cx).Hash);
    }
}
