namespace KingdomStack.World;

/// <summary>
/// Pass 1 of generation (architecture D16): the forest biome's terrain. A deterministic function of
/// (seed, cx): every value comes from integer hashing of global tile coordinates, so neighbouring
/// chunks meet without seams. It's a straight port of the phone-rendering experiment's TypeScript
/// terrain (ks-game-editor src/experiments/phone-rendering/chunk.ts), so the same seed looks the same.
///
/// Terrain is also a pure function of x, so stamp placement (pass 2) can ask about the ground at any
/// x without generating the chunk there.
/// </summary>
public static class ForestGenerator
{
    /// <summary>Version of the terrain pass alone. Experiment 3's golden chunks pin its output.</summary>
    public const string TerrainVersion = "forest-1";

    public const int WaterLevel = 44;

    // Palette order is fixed, so palette indexes are stable within a generator version.
    public static readonly IReadOnlyList<string> Palette =
    [
        "minecraft_dirt",
        "minecraft_dirt_grass",
        "minecraft_sand",
        "minecraft_stone",
        "minecraft_water",
        "minecraft_waterfall",
    ];

    public const byte Empty = 0;
    public const byte Dirt = 1;
    public const byte Grass = 2;
    public const byte Sand = 3;
    public const byte Stone = 4;
    public const byte Water = 5;
    public const byte Waterfall = 6;

    /// <summary>
    /// Terrain cells for one chunk, keyed by layer name (see <see cref="ChunkLayout"/>). foregroundGrass:
    /// the odd grass block on the Foreground layer above the ground (forest-1 and forest-2; forest-3
    /// leaves them out). waterfallPools: each waterfall drops into a pool (forest-4).
    /// </summary>
    public static Dictionary<string, byte[]> GenerateTerrain(int seed, int cx, bool foregroundGrass = true, bool waterfallPools = false)
    {
        var cells = ChunkLayout.Width * ChunkLayout.Height;
        var background = new byte[cells];
        var main = new byte[cells];
        var foreground = new byte[cells];

        for (var lx = 0; lx < ChunkLayout.Width; lx++)
        {
            var gx = cx * ChunkLayout.Width + lx;

            var bh = BackgroundSurfaceHeight(seed, gx);
            var waterfall = IsWaterfallColumn(seed, gx);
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
            if (waterfallPools && PoolOffset(seed, gx) is { } offset)
            {
                // The pool's rows: water under the fall and one column either side, stone walls beyond.
                for (var y = WaterLevel - PoolDepth + 1; y <= WaterLevel; y++)
                {
                    background[ChunkLayout.Index(lx, y)] = Math.Abs(offset) <= 1 ? Water : Stone;
                }
                // A stone floor, carried down to solid ground, so the pool never hangs in the air.
                var floor = WaterLevel - PoolDepth;
                for (var y = floor; y >= 0 && (y == floor || background[ChunkLayout.Index(lx, y)] == Empty); y--)
                {
                    background[ChunkLayout.Index(lx, y)] = Stone;
                }
            }

            var h = MainSurfaceHeight(seed, gx);
            var beach = IsBeach(seed, gx);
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

            if (foregroundGrass && !beach && h is >= 0 and < ChunkLayout.Height && Hash(seed + 21, gx) < 0.07)
            {
                foreground[ChunkLayout.Index(lx, h)] = Grass;
            }
        }

        return new Dictionary<string, byte[]>
        {
            ["background"] = background,
            ["main"] = main,
            ["foreground"] = foreground,
        };
    }

    /// <summary>Surface height of the main layer at a global x, in tiles (the first empty row above ground).</summary>
    public static int MainSurfaceHeight(int seed, int gx) => (int)Math.Floor(36 + 22 * Fbm1(seed, gx / 40.0));

    /// <summary>Surface height of the background layer at a global x, including its stepped skyline.</summary>
    public static int BackgroundSurfaceHeight(int seed, int gx)
    {
        // Stepped, uneven skyline: columns move in groups of 3 by -1..+2 tiles.
        var step = (int)Math.Floor(Hash(seed + 300, FloorDiv(gx, 3)) * 4) - 1;
        return (int)Math.Floor(48 + 26 * Fbm1(seed + 100, gx / 70.0)) + step;
    }

    /// <summary>Main-layer columns at or just above the water line are sand beaches.</summary>
    public static bool IsBeach(int seed, int gx) => MainSurfaceHeight(seed, gx) <= WaterLevel + 1;

    /// <summary>Under water: the main surface is below the water line, so water fills the column above it.</summary>
    public static bool IsUnderWater(int seed, int gx) => MainSurfaceHeight(seed, gx) < WaterLevel;

    public static bool IsWaterfallColumn(int seed, int gx) => Hash(seed + 7, FloorDiv(gx, 9)) < 0.18 && gx % 9 == 4;

    /// <summary>Rows of water in a waterfall's pool (forest-4), with its surface at <see cref="WaterLevel"/>.</summary>
    public const int PoolDepth = 2;

    /// <summary>
    /// Where a column sits in a waterfall's pool (forest-4): -2 to 2 from the fall, or null if it isn't
    /// part of one. Only falls at least 2 tiles tall get a pool; falls are at least 9 columns apart, so
    /// pools never overlap.
    /// </summary>
    public static int? PoolOffset(int seed, int gx)
    {
        for (var offset = -2; offset <= 2; offset++)
        {
            var fall = gx - offset;
            if (IsWaterfallColumn(seed, fall) && BackgroundSurfaceHeight(seed, fall) - 1 > WaterLevel + 1)
            {
                return offset;
            }
        }
        return null;
    }

    /// <summary>Same as JavaScript's Math.floor(a / b) for integers, including negatives.</summary>
    public static int FloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);

    /// <summary>
    /// Integer hash to [0, 1). Matches the TypeScript version exactly: Math.imul is a wrapping 32-bit
    /// multiply (C# unchecked int *), and >>> is an unsigned shift.
    /// </summary>
    public static double Hash(int seed, int x, int y = 0)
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
