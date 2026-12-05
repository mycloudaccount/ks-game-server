using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Pass 1 (terrain). Unchanged since Experiment 3, and pinned to the TypeScript terrain.</summary>
public class ForestGeneratorTests
{
    private const int Seed = 1337;

    /// <summary>
    /// Golden terrain hashes (architecture section 11). The values were produced by the TypeScript terrain
    /// in ks-game-editor (chunk.ts, seed 1337), so passing also shows the C# port matches it exactly.
    /// If one of these changes, the terrain pass changed: bump the generator version, then update them.
    /// </summary>
    public static TheoryData<int, string> GoldenTerrain => new()
    {
        { -1000, "a9866bd99b31fd553c9f030bcc391c8192dcefa8571ef1a53df90804b5e9f102" },
        { -2, "419df16a8c796ae5f022d812689c027f97f1705f5e1261a1b8f0551137ead1df" },
        { -1, "d349045367fc261f1da2cd8c3a3de017559eb757109ee03cb001b3ab03988c67" },
        { 0, "26cbc2852a09f2f1a753fefad9a476ce74fc39b105a4c58081e5fd81d4694434" },
        { 1, "3510e4a51549f18f91f54e0cc40c359b6656b865427cbd331a72ad24e7b294e9" },
        { 2, "4be51a9c6498d177da65e79d9d0001ad1fc2c4115d542f1d7cf8e53b1ce61a34" },
        { 1000, "068cb180b9816e991cae99c025c55f2918e2c2e527fbf4ff613fd8e532b168f6" },
    };

    [Theory]
    [MemberData(nameof(GoldenTerrain))]
    public void Golden_terrain_hashes_do_not_change(int cx, string expectedHash)
    {
        Assert.Equal(expectedHash, Chunk.TerrainHash(ForestGenerator.Palette, ForestGenerator.GenerateTerrain(Seed, cx)));
    }

    [Fact]
    public void Hash_matches_the_typescript_terrain()
    {
        // Spot values of the shared integer hash, computed with the TypeScript version (Math.imul and >>>) in Node.
        Assert.Equal("0.4380264144856483", ForestGenerator.Hash(1337, 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0.6745803547091782", ForestGenerator.Hash(1337, -5, 9).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0.5786672385875136", ForestGenerator.Hash(1637, 123456).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(4)]
    public void Neighbouring_chunks_meet_without_a_seam(int cx)
    {
        // The surface across the boundary steps no more than it does between any two columns inside.
        var heights = Enumerable.Range(0, ChunkLayout.Width * 2)
            .Select(i => SurfaceHeight(ForestGenerator.GenerateTerrain(Seed, cx + i / ChunkLayout.Width)["main"], i % ChunkLayout.Width))
            .ToArray();
        var steps = heights.Zip(heights.Skip(1), (a, b) => Math.Abs(a - b)).ToArray();
        var boundaryStep = steps[ChunkLayout.Width - 1];
        var largestInside = steps.Where((_, i) => i != ChunkLayout.Width - 1).Max();
        Assert.True(boundaryStep <= largestInside, $"Boundary step {boundaryStep} is larger than any step inside ({largestInside}).");
    }

    [Fact]
    public void Terrain_matches_the_global_surface_function()
    {
        foreach (var cx in new[] { -2, 0, 3 })
        {
            var main = ForestGenerator.GenerateTerrain(Seed, cx)["main"];
            for (var x = 0; x < ChunkLayout.Width; x++)
            {
                var h = ForestGenerator.MainSurfaceHeight(Seed, cx * ChunkLayout.Width + x);
                Assert.NotEqual(0, main[ChunkLayout.Index(x, h - 1)]);
                if (h >= ForestGenerator.WaterLevel)
                {
                    Assert.Equal(0, main[ChunkLayout.Index(x, h)]);
                }
            }
        }
    }

    private static int SurfaceHeight(byte[] main, int x)
    {
        for (var y = ChunkLayout.Height - 1; y >= 0; y--)
        {
            if (main[ChunkLayout.Index(x, y)] != 0)
            {
                return y + 1;
            }
        }
        return 0;
    }
}
