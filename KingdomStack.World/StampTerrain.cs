namespace KingdomStack.World;

internal readonly record struct SurfaceChange(int X, int Before, int After)
{
    // Cutting exposes a new grass cap. Filling replaces the old cap with dirt.
    public int Cells => Math.Abs(After - Before) + 1;
}

internal sealed record Site(int X, int Y, SurfaceChange[] Changes)
{
    public int Cost { get; } = Changes.Sum(c => c.Cells);
    public int Peak { get; } = Changes.Length == 0 ? 0 : Changes.Max(c => Math.Abs(c.After - c.Before));
}

/// <summary>Sample one bounded window per target. No changes to the underlying height function.</summary>
internal sealed class StampTerrain
{
    public const int Shoulder = 3;
    private const int MaxDelta = 2;
    private const int MaxCells = 32;
    private readonly int seed;
    private readonly int origin;
    private readonly bool background;
    private readonly int[] heights;
    private readonly bool[] forbidden;

    public StampTerrain(int seed, StampFit fit, int first, int last)
    {
        this.seed = seed;
        background = fit == StampFit.FlatBackground;
        origin = first - Shoulder - 1;
        heights = new int[last + Shoulder + 2 - origin];
        forbidden = new bool[heights.Length];
        for (int i = 0; i < heights.Length; i++)
        {
            int x = origin + i;
            heights[i] = background ? ForestGenerator.BackgroundSurfaceHeight(seed, x)
                : ForestGenerator.MainSurfaceHeight(seed, x);
            forbidden[i] = background
                ? ForestGenerator.IsWaterfallColumn(seed, x) || ForestGenerator.PoolOffset(seed, x) != null
                : heights[i] <= ForestGenerator.WaterLevel + 1;
        }
    }

    private int H(int x) => heights[x - origin];
    private bool Protected(int x) => forbidden[x - origin];

    public int? Natural(StampFit fit, Stamp stamp, int x)
    {
        int end = x + stamp.Width - 1;
        int level = H(x);
        bool gap = fit == StampFit.Gap;
        int row = gap ? level - 1 : level;
        if (row < 0 || row + stamp.Height > ChunkLayout.Height ||
            Protected(x) || Protected(end) || H(end) != level) return null;
        bool dip = false;
        for (int i = x + 1; i < end; i++)
        {
            if (!gap && (Protected(i) || H(i) != level)) return null;
            if (gap && H(i) >= level) return null;
            dip |= H(i) <= level - 2;
        }
        if (gap && (!dip || Math.Abs(H(x - 1) - level) > 1 || Math.Abs(H(end + 1) - level) > 1))
            return null;
        return row;
    }

    // Forest main caves start more than six rows below the surface. Only touch the top two
    // rows and cap. Never carve a background cave, beach, pool or waterfall.
    public int BaseLevel(int x, int width, bool gap)
    {
        if (gap) return (H(x) + H(x + width - 1)) / 2;
        Span<int> values = stackalloc int[LibraryStamps.MaxWidth];
        heights.AsSpan(x - origin, width).CopyTo(values);
        values[..width].Sort();
        return values[width / 2];
    }

    public Site? Prepare(Stamp stamp, int x, bool gap, int level, int left, int right)
    {
        int end = x + stamp.Width - 1;
        int row = gap ? level - 1 : level;
        if (level <= ForestGenerator.WaterLevel + 1 || row + stamp.Height > ChunkLayout.Height)
            return null;

        Span<SurfaceChange> patch = stackalloc SurfaceChange[MaxCells / 2];
        int count = 0, cost = 0;
        for (int i = x; i <= end; i++)
        {
            int target = level;
            if (gap && i > x && i < end)
            {
                // Keep the low ground clear. Never fill under the deck.
                target = Math.Min(H(i), level - (i == x + stamp.Width / 2 ? 2 : 1));
            }
            if (!TryColumn(i, target, patch, ref count, ref cost)) return null;
        }

        for (int direction = -1; direction <= 1; direction += 2)
        {
            int previous = level;
            int edge = direction < 0 ? x : end;
            for (int j = 1; j <= Shoulder + 1; j++)
            {
                int i = edge + j * direction;
                if (Math.Abs(H(i) - previous) <= 1) break;
                if (j > Shoulder || i < left || i > right) return null;
                previous += Math.Sign(H(i) - previous);
                if (!TryColumn(i, previous, patch, ref count, ref cost)) return null;
            }
        }
        return count == 0 ? null : new Site(x, row, patch[..count].ToArray());
    }

    private bool TryColumn(int x, int after, Span<SurfaceChange> patch, ref int count, ref int cost)
    {
        if (Protected(x) || after <= ForestGenerator.WaterLevel + 1) return false;
        if (after == H(x)) return true;
        if (Math.Abs(after - H(x)) > MaxDelta || ForestGenerator.IsWaterfallColumn(seed, x)
            || ForestGenerator.PoolOffset(seed, x) != null) return false;
        var change = new SurfaceChange(x, H(x), after);
        cost += change.Cells;
        if (cost > MaxCells) return false;
        patch[count++] = change;
        return true;
    }
}
