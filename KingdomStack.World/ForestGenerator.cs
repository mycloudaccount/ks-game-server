namespace KingdomStack.World;

/// <summary>
/// The forest biome. A deterministic function of (seed, cx): every value comes from integer hashing
/// of global tile coordinates, so neighbouring chunks meet without seams and every run gives the
/// same chunk. It's a straight port of the phone-rendering experiment's TypeScript terrain
/// (ks-game-editor src/experiments/phone-rendering/chunk.ts), so the same seed looks the same.
///
/// Changing any output means bumping <see cref="Version"/>, which changes world version hashes and
/// therefore chunk URLs. The golden-chunk tests fail until that's done.
/// </summary>
public static class ForestGenerator
{
    public const string Version = "forest-1";

    private const int WaterLevel = 44;

    // Palette order is fixed, so palette indexes are stable within a generator version.
    private static readonly string[] Palette =
    [
        "minecraft_dirt",
        "minecraft_dirt_grass",
        "minecraft_sand",
        "minecraft_stone",
        "minecraft_water",
        "minecraft_waterfall",
    ];

    private const byte Empty = 0;
    private const byte Dirt = 1;
    private const byte Grass = 2;
    private const byte Sand = 3;
    private const byte Stone = 4;
    private const byte Water = 5;
    private const byte Waterfall = 6;

    public static Chunk Generate(WorldDefinition world, int cx)
    {
        if (!string.Equals(world.GeneratorVersion, Version, StringComparison.Ordinal))
        {
            throw new ArgumentException($"World {world.Id} uses generator {world.GeneratorVersion}, not {Version}.", nameof(world));
        }

        var seed = world.Seed;
        var cells = ChunkLayout.Width * ChunkLayout.Height;
        var background = new byte[cells];
        var main = new byte[cells];
        var foreground = new byte[cells];

        for (var lx = 0; lx < ChunkLayout.Width; lx++)
        {
            var gx = cx * ChunkLayout.Width + lx;

            // Stepped, uneven skyline: columns move in groups of 3 by -1..+2 tiles.
            var step = (int)Math.Floor(Hash(seed + 300, FloorDiv(gx, 3)) * 4) - 1;
            var bh = BackgroundSurfaceHeight(seed, gx) + step;
            var waterfall = Hash(seed + 7, FloorDiv(gx, 9)) < 0.18 && gx % 9 == 4;
            for (var y = 0; y < Math.Min(bh, ChunkLayout.Height); y++)
            {
                var opening = !waterfall && y < bh - 3 && y > 6 && Noise2(seed + 200, gx / 5.0, y / 4.0) > 0.72;
                if (opening)
                {
                    continue;
                }
                var tile = y == bh - 1 ? Grass : y >= bh - 4 ? Dirt : Stone;
                background[ChunkLayout.Index(lx, y)] = waterfall && y > WaterLevel ? Waterfall : tile;
            }

            var h = MainSurfaceHeight(seed, gx);
            var beach = h <= WaterLevel + 1;
            for (var y = 0; y < Math.Min(h, ChunkLayout.Height); y++)
            {
                var cave = y < h - 6 && y > 4 && Noise2(seed + 50, gx / 11.0, y / 7.0) > 0.68;
                if (cave)
                {
                    continue;
                }
                var top = y == h - 1;
                main[ChunkLayout.Index(lx, y)] = beach && y >= h - 3 ? Sand : top ? Grass : y >= h - 4 ? Dirt : Stone;
            }
            for (var y = Math.Max(h, 0); y < Math.Min(WaterLevel, ChunkLayout.Height); y++)
            {
                main[ChunkLayout.Index(lx, y)] = Water;
            }

            if (!beach && h is >= 0 and < ChunkLayout.Height && Hash(seed + 21, gx) < 0.07)
            {
                foreground[ChunkLayout.Index(lx, h)] = Grass;
            }
        }

        return new Chunk(cx, Palette, new Dictionary<string, byte[]>
        {
            ["background"] = background,
            ["main"] = main,
            ["foreground"] = foreground,
        });
    }

    /// <summary>Surface height of the main layer at a global x, in tiles. Shared by generation and spawning.</summary>
    public static int MainSurfaceHeight(int seed, int gx) => (int)Math.Floor(36 + 22 * Fbm1(seed, gx / 40.0));

    private static int BackgroundSurfaceHeight(int seed, int gx) => (int)Math.Floor(48 + 26 * Fbm1(seed + 100, gx / 70.0));

    /// <summary>Same as JavaScript's Math.floor(a / b) for integers, including negatives.</summary>
    private static int FloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);

    /// <summary>
    /// Integer hash to [0, 1). Matches the TypeScript version exactly: Math.imul is a wrapping 32-bit
    /// multiply (C# unchecked int *), and >>> is an unsigned shift.
    /// </summary>
    internal static double Hash(int seed, int x, int y = 0)
    {
        unchecked
        {
            var h = (seed ^ (int)0x9e3779b9) * (int)0x85ebca6b;
            h = (h ^ (x * 0x27d4eb2d)) * (int)0xc2b2ae35;
            h = (h ^ (y * 0x165667b1)) * (int)0x9e3779b1;
            h ^= (int)((uint)h >> 15);
            return (uint)h / 4294967296.0;
        }
    }

    private static double Smooth(double t) => t * t * (3 - 2 * t);

    private static double Noise1(int seed, double x)
    {
        var x0 = (int)Math.Floor(x);
        var t = Smooth(x - x0);
        return Hash(seed, x0) * (1 - t) + Hash(seed, x0 + 1) * t;
    }

    private static double Noise2(int seed, double x, double y)
    {
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var tx = Smooth(x - x0);
        var ty = Smooth(y - y0);
        var a = Hash(seed, x0, y0) * (1 - tx) + Hash(seed, x0 + 1, y0) * tx;
        var b = Hash(seed, x0, y0 + 1) * (1 - tx) + Hash(seed, x0 + 1, y0 + 1) * tx;
        return a * (1 - ty) + b * ty;
    }

    private static double Fbm1(int seed, double x) =>
        Noise1(seed, x) * 0.6 + Noise1(seed + 1, x * 2) * 0.3 + Noise1(seed + 2, x * 4) * 0.1;
}
