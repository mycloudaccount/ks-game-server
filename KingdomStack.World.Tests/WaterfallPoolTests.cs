using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Generator forest-4: every waterfall ends in a pool with a stone floor and walls.</summary>
public class WaterfallPoolTests
{
    private static readonly WorldDefinition Current = Worlds.ForgottenKingdom;
    private static readonly SceneDefinition Overworld = Current.FindScene("overworld")!;

    private static string? Background(WorldDefinition world, int gx, int y)
    {
        var cx = ForestGenerator.FloorDiv(gx, ChunkLayout.Width);
        return SceneGenerator.Generate(world, world.FindScene("overworld")!, cx).TileAt("background", gx - cx * ChunkLayout.Width, y);
    }

    private static List<int> Falls() =>
        Enumerable.Range(-640, 1280)
            .Where(gx => ForestGenerator.IsWaterfallColumn(Overworld.Seed, gx)
                && ForestGenerator.BackgroundSurfaceHeight(Overworld.Seed, gx) - 1 > ForestGenerator.WaterLevel + 1)
            .ToList();

    [Fact]
    public void Waterfalls_drop_into_a_pool_with_a_stone_floor_and_walls()
    {
        var falls = Falls();
        Assert.NotEmpty(falls);
        const int surface = ForestGenerator.WaterLevel;
        const int floor = ForestGenerator.WaterLevel - ForestGenerator.PoolDepth;
        foreach (var fall in falls)
        {
            Assert.Equal("minecraft_waterfall", Background(Current, fall, surface + 1));
            for (var offset = -2; offset <= 2; offset++)
            {
                for (var y = floor + 1; y <= surface; y++)
                {
                    Assert.Equal(Math.Abs(offset) <= 1 ? "minecraft_water" : "minecraft_stone", Background(Current, fall + offset, y));
                }
                Assert.Equal("minecraft_stone", Background(Current, fall + offset, floor));
                // Nothing empty right under the floor: it rests on the ground.
                Assert.NotNull(Background(Current, fall + offset, floor - 1));
            }
        }
    }

    [Fact]
    public void Forest_3_worlds_have_no_pools()
    {
        var forest3 = Current with { GeneratorVersion = "forest-3" };
        foreach (var fall in Falls())
        {
            Assert.NotEqual("minecraft_water", Background(forest3, fall, ForestGenerator.WaterLevel));
        }
    }
}
