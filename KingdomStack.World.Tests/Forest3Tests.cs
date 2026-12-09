using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Generator forest-3: no terrain grass blocks on the Foreground layer; forest-2 worlds still generate.</summary>
public class Forest3Tests
{
    private static readonly WorldDefinition Current = Worlds.ForgottenKingdom;
    private static readonly WorldDefinition Published = Current with { GeneratorVersion = "forest-2" };

    private static int ForegroundCells(Chunk chunk) => chunk.Layers["foreground"].Count(cell => cell != 0);

    [Fact]
    public void Older_versions_are_still_generated()
    {
        Assert.Equal(SceneGenerator.Version, Current.GeneratorVersion);
        Assert.Contains("forest-2", SceneGenerator.SupportedVersions);
        Assert.Contains("forest-3", SceneGenerator.SupportedVersions);
    }

    [Fact]
    public void Forest_3_has_no_terrain_tiles_on_the_foreground_layer()
    {
        var overworld = Current.FindScene("overworld")!;
        for (var cx = -6; cx < 6; cx++)
        {
            Assert.Equal(0, ForegroundCells(SceneGenerator.Generate(Current, overworld, cx)));
        }
        // forest-2 had some, and still does.
        var before = Enumerable.Range(-6, 12).Sum(cx => ForegroundCells(SceneGenerator.Generate(Published, Published.FindScene("overworld")!, cx)));
        Assert.True(before > 0);
    }

    [Fact]
    public void Portals_stay_on_the_foreground_layer()
    {
        var valley = Current.FindScene("valley")!;
        var chunks = Enumerable.Range(-4, 8).Select(cx => SceneGenerator.Generate(Current, valley, cx)).ToList();
        Assert.Contains(chunks, chunk => chunk.Stamps.Any(stamp => stamp.Stamp == TestStamps.PortalId) && ForegroundCells(chunk) > 0);
        Assert.All(chunks.Where(chunk => !chunk.Stamps.Any(stamp => stamp.Layer == "foreground")), chunk => Assert.Equal(0, ForegroundCells(chunk)));
    }

    [Fact]
    public void Unknown_generator_versions_are_refused()
    {
        var old = Current with { GeneratorVersion = "forest-1" };
        Assert.Throws<ArgumentException>(() => SceneGenerator.Generate(old, old.FindScene("overworld")!, 0));
    }
}
