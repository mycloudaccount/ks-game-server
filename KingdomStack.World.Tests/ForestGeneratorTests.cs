using KingdomStack.World;

namespace KingdomStack.World.Tests;

public class ForestGeneratorTests
{
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom;

    /// <summary>
    /// Golden chunks (architecture section 10). The values were produced by the TypeScript terrain in
    /// ks-game-editor (chunk.ts, seed 1337), so passing also shows the C# port matches it exactly.
    /// If one of these changes, the generator's output changed:
    /// bump ForestGenerator.Version (which changes the world version hash and every chunk URL), then
    /// update the values here.
    /// </summary>
    public static TheoryData<int, string> GoldenChunks => new()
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
    [MemberData(nameof(GoldenChunks))]
    public void Golden_chunk_hashes_do_not_change(int cx, string expectedHash)
    {
        Assert.Equal(expectedHash, ForestGenerator.Generate(World, cx).Hash);
    }

    [Fact]
    public void World_version_hash_does_not_change()
    {
        // Part of every chunk URL; changing it moves the world to new URLs.
        Assert.Equal("bc8abe186f637602", World.VersionHash);
    }

    [Theory]
    [InlineData(-37)]
    [InlineData(0)]
    [InlineData(5)]
    public void Generating_twice_gives_identical_chunks_and_json(int cx)
    {
        var first = ForestGenerator.Generate(World, cx);
        var second = ForestGenerator.Generate(World, cx);
        Assert.Equal(first.Hash, second.Hash);
        Assert.Equal(ChunkJson.Serialize(first, World), ChunkJson.Serialize(second, World));
    }

    [Fact]
    public void Different_seeds_give_different_chunks()
    {
        var other = World with { Seed = World.Seed + 1 };
        Assert.NotEqual(ForestGenerator.Generate(World, 0).Hash, ForestGenerator.Generate(other, 0).Hash);
        Assert.NotEqual(World.VersionHash, other.VersionHash);
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(4)]
    public void Neighbouring_chunks_meet_without_a_seam(int cx)
    {
        // The surface across the boundary between cx and cx + 1 steps no more than the surface does
        // between any two neighbouring columns inside those chunks.
        var left = ForestGenerator.Generate(World, cx);
        var right = ForestGenerator.Generate(World, cx + 1);
        var heights = Enumerable.Range(0, ChunkLayout.Width).Select(x => SurfaceHeight(left, x))
            .Concat(Enumerable.Range(0, ChunkLayout.Width).Select(x => SurfaceHeight(right, x)))
            .ToArray();
        var steps = heights.Zip(heights.Skip(1), (a, b) => Math.Abs(a - b)).ToArray();
        var boundaryStep = steps[ChunkLayout.Width - 1];
        var largestInside = steps.Where((_, i) => i != ChunkLayout.Width - 1).Max();
        Assert.True(boundaryStep <= largestInside, $"Boundary step {boundaryStep} is larger than any step inside ({largestInside}).");
    }

    [Fact]
    public void Chunk_matches_the_global_surface_function()
    {
        // The main layer's top solid-or-water cell sits right under MainSurfaceHeight, so chunks are
        // samples of one global terrain rather than separately generated pieces.
        foreach (var cx in new[] { -2, 0, 3 })
        {
            var chunk = ForestGenerator.Generate(World, cx);
            for (var x = 0; x < ChunkLayout.Width; x++)
            {
                var gx = cx * ChunkLayout.Width + x;
                var h = ForestGenerator.MainSurfaceHeight(World.Seed, gx);
                Assert.NotNull(chunk.TileAt("main", x, h - 1));
                if (h >= 44)
                {
                    Assert.Null(chunk.TileAt("main", x, h));
                }
            }
        }
    }

    [Fact]
    public void Json_round_trips_and_follows_the_format()
    {
        var chunk = ForestGenerator.Generate(World, 2);
        var document = ChunkJson.Deserialize(ChunkJson.Serialize(chunk, World));
        Assert.NotNull(document);
        Assert.Equal(1, document.Format);
        Assert.Equal(World.VersionHash, document.WorldVersion);
        Assert.Equal(2, document.Cx);
        Assert.Equal(chunk.Hash, document.Hash);
        Assert.Equal(ChunkLayout.Layers.Select(layer => layer.Name), document.Layers.Select(layer => layer.Name));
        foreach (var layer in document.Layers)
        {
            var cells = Convert.FromBase64String(layer.Tiles);
            Assert.Equal(ChunkLayout.Width * ChunkLayout.Height, cells.Length);
            Assert.All(cells, cell => Assert.InRange(cell, 0, document.Palette.Count));
            Assert.Equal(chunk.Layers[layer.Name], cells);
        }
    }

    [Fact]
    public void Hash_matches_the_typescript_terrain()
    {
        // Spot values of the shared integer hash, computed with the TypeScript version
        // (Math.imul and >>>) in Node. If these fail, the port no longer matches the test page.
        Assert.Equal("0.4380264144856483", ForestGenerator.Hash(1337, 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0.6745803547091782", ForestGenerator.Hash(1337, -5, 9).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0.5786672385875136", ForestGenerator.Hash(1637, 123456).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static int SurfaceHeight(Chunk chunk, int x)
    {
        for (var y = ChunkLayout.Height - 1; y >= 0; y--)
        {
            if (chunk.TileAt("main", x, y) is not null)
            {
                return y + 1;
            }
        }
        return 0;
    }
}
