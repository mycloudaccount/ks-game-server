namespace KingdomStack.World;

/// <summary>
/// Generates one chunk of a scene in three passes (architecture D16, section 6.2):
/// 1. terrain from the biome (<see cref="ForestGenerator"/>),
/// 2. generated stamps placed by rules on a global placement grid,
/// 3. hand-placed stamps at exact positions.
/// It also computes the scene's edge value per column (D15).
///
/// Every placement decision depends only on the seed, a slot's position and the terrain near it, and
/// terrain is a pure function of x. So a chunk comes out the same whichever chunk is generated first,
/// and a stamp that crosses a chunk boundary is placed identically from both sides.
/// </summary>
public static class SceneGenerator
{
    /// <summary>
    /// Output version: terrain forest-1 plus stamps and edges. Changing any output means bumping this,
    /// which changes the world version hash and every chunk URL; the golden tests fail until then.
    /// </summary>
    public const string Version = "forest-4";

    /// <summary>
    /// Versions still generated, so worlds published before a bump keep their chunks. forest-2 has the odd
    /// terrain grass block on the Foreground layer; forest-3 doesn't; forest-4 also ends each waterfall in
    /// a pool.
    /// </summary>
    public static IReadOnlySet<string> SupportedVersions { get; } = new HashSet<string>(StringComparer.Ordinal) { "forest-2", "forest-3", Version };

    /// <summary>Width of a placement slot. Each slot offers at most one candidate per rule.</summary>
    public const int SlotSize = 16;

    /// <summary>Required stamps look this far either side of their target for a spot that fits.</summary>
    public const int RequiredSearchRadius = 32;


    public static Chunk Generate(WorldDefinition world, SceneDefinition scene, int cx) =>
        Generate(world, scene, cx, null);

    // An upgraded scene must never fall back to the legacy placement pass.
    internal static Chunk Generate(WorldDefinition world, SceneDefinition scene, int cx, PlacementPlan? plan)
    {
        if (scene.PlacementVersion != null && plan == null)
            throw new InvalidOperationException("Prepare this scene before generating chunks.");
        if (plan != null && !ReferenceEquals(plan.Scene, scene)) throw new ArgumentException(nameof(plan));
        if (!SupportedVersions.Contains(world.GeneratorVersion))
        {
            throw new ArgumentException($"World {world.Id} uses generator {world.GeneratorVersion}, which isn't supported.", nameof(world));
        }

        var layers = ForestGenerator.GenerateTerrain(
            scene.Seed,
            cx,
            foregroundGrass: world.GeneratorVersion == "forest-2",
            waterfallPools: world.GeneratorVersion == "forest-4");
        var x0 = cx * ChunkLayout.Width;
        var x1 = x0 + ChunkLayout.Width - 1;

        var placements = plan?.ApplyTo(layers, x0, x1) ?? PlacementsAffecting(scene, x0, x1);
        var edits = scene.Edits;
        if (plan == null && edits?.Suppressed is { Count: > 0 } suppressed)
        {
            // Removed after spacing is settled, so taking one stamp out never makes another appear.
            placements = placements
                .Where(p => !suppressed.Any(s => s.X == p.X && string.Equals(s.Stamp, p.Rule.Stamp, StringComparison.Ordinal)))
                .ToList();
        }
        foreach (var placement in placements)
        {
            Apply(placement, layers, x0);
        }

        var palette = SceneStamps.For(scene).Palette;
        if (edits is not null && !edits.IsEmpty)
        {
            palette = ApplyEdits(edits, palette, layers, x0, x1);
        }

        var edge = new byte[ChunkLayout.Width];
        for (var lx = 0; lx < ChunkLayout.Width; lx++)
        {
            edge[lx] = (byte)Math.Round(Edge(scene, x0 + lx) * 255);
        }

        var stamps = placements
            .Select(p => new PlacedStamp(p.Rule.Stamp, p.Stamp.Layer, p.X, p.Y, p.Stamp.Width, p.Stamp.Height))
            .OrderBy(stamp => stamp.X).ThenBy(stamp => stamp.Stamp, StringComparer.Ordinal)
            .ToList();
        // Decorations last, so they follow the finished terrain (stamps and Studio edits included).
        var decorations = DecorationPlacer.Place(scene, palette, layers, x0);
        if (plan != null)
            decorations = decorations.Where(d =>
            {
                int x = (int)Math.Floor(d.X);
                return !plan.ExcludesDecoration(x) && !stamps.Any(s => s.X <= x && s.X + s.Width > x);
            }).ToArray();
        return new Chunk(cx, scene.Id, palette, layers, stamps, edge, decorations);
    }

    /// <summary>
    /// Pass 3 edits (Phase 4c): erase cells, then write placed tiles. Tiles the scene's palette doesn't
    /// have are appended to this chunk's palette in a fixed order, so the chunk stays deterministic.
    /// </summary>
    private static IReadOnlyList<string> ApplyEdits(SceneEdits edits, IReadOnlyList<string> scenePalette, Dictionary<string, byte[]> layers, int x0, int x1)
    {
        foreach (var cell in edits.Erased ?? [])
        {
            if (cell.X >= x0 && cell.X <= x1 && cell.Y is >= 0 and < ChunkLayout.Height && layers.TryGetValue(cell.Layer, out var cells))
            {
                cells[ChunkLayout.Index(cell.X - x0, cell.Y)] = ForestGenerator.Empty;
            }
        }

        var inChunk = (edits.Tiles ?? [])
            .Where(tile => tile.X >= x0 && tile.X <= x1 && tile.Y is >= 0 and < ChunkLayout.Height && layers.ContainsKey(tile.Layer))
            .ToList();
        if (inChunk.Count == 0)
        {
            return scenePalette;
        }
        var palette = scenePalette.ToList();
        foreach (var extra in inChunk.Select(tile => tile.Tile).Distinct().Where(tile => !palette.Contains(tile)).Order(StringComparer.Ordinal))
        {
            if (palette.Count >= 255)
            {
                break;
            }
            palette.Add(extra);
        }
        foreach (var tile in inChunk)
        {
            var index = palette.IndexOf(tile.Tile);
            if (index >= 0)
            {
                layers[tile.Layer][ChunkLayout.Index(tile.X - x0, tile.Y)] = (byte)(index + 1);
            }
        }
        return palette;
    }

    /// <summary>    /// Scene edge value at a global x (D15): 0 inside the intended area, rising linearly to 1 over the
    /// fade width on both sides. Always 0 in fully open scenes.
    /// </summary>
    public static double Edge(SceneDefinition scene, int x)
    {
        if (scene.IntendedArea is not { } area)
        {
            return 0;
        }
        var outside = x < area.StartX ? area.StartX - x : x >= area.EndX ? x - area.EndX + 1 : 0;
        return Math.Clamp(outside / (double)area.FadeWidth, 0, 1);
    }

    /// <summary>Every kept placement (generated, required and hand-placed) with any tile in [x0, x1].</summary>
    public static IReadOnlyList<PlacementCandidate> PlacementsAffecting(SceneDefinition scene, int x0, int x1)
    {
        var maxSpacing = scene.Rules.Select(rule => Math.Max(rule.SameStampSpacing, rule.AnyStampSpacing)).DefaultIfEmpty(0).Max();
        // Anchors that can reach into the chunk, plus everything that could conflict with them.
        var anchorFrom = x0 - SceneStamps.For(scene).MaxWidth + 1;
        var anchorTo = x1;
        var candidates = Candidates(scene, anchorFrom - maxSpacing, anchorTo + maxSpacing);

        return candidates
            .Where(c => c.X <= anchorTo && c.X + c.Stamp.Width - 1 >= x0)
            .Where(c => c.Fixed || IsKept(c, candidates))
            // Lower priority first, so higher-priority stamps are drawn on top where they overlap.
            .OrderBy(c => c.Priority).ThenBy(c => c.X)
            .ToList();
    }

    /// <summary>
    /// A generated candidate is kept if no higher-priority candidate is within its spacing. The other
    /// candidate counts even if it's dropped itself; that keeps the decision local, so every chunk
    /// reaches the same answer.
    /// </summary>
    private static bool IsKept(PlacementCandidate candidate, IReadOnlyList<PlacementCandidate> all)
    {
        foreach (var other in all)
        {
            if (ReferenceEquals(other, candidate) || !Outranks(other, candidate))
            {
                continue;
            }
            var spacing = other.Rule.Stamp == candidate.Rule.Stamp
                ? Math.Max(other.Rule.SameStampSpacing, candidate.Rule.SameStampSpacing)
                : Math.Max(other.Rule.AnyStampSpacing, candidate.Rule.AnyStampSpacing);
            if (Math.Abs(other.X - candidate.X) < spacing)
            {
                return false;
            }
        }
        return true;
    }

    internal static bool Outranks(PlacementCandidate a, PlacementCandidate b) =>
        a.Priority != b.Priority ? a.Priority > b.Priority
        : a.X != b.X ? a.X < b.X
        : string.CompareOrdinal(a.Rule.Stamp, b.Rule.Stamp) < 0;

    /// <summary>All candidates with an anchor in [from, to]: generated, required and hand-placed.</summary>
    private static List<PlacementCandidate> Candidates(SceneDefinition scene, int from, int to)
    {
        var result = new List<PlacementCandidate>();
        var stamps = SceneStamps.For(scene);

        // Pass 2: generated stamps, one candidate per slot and rule.
        for (var slot = ForestGenerator.FloorDiv(from, SlotSize); slot <= ForestGenerator.FloorDiv(to, SlotSize); slot++)
        {
            for (var r = 0; r < scene.Rules.Count; r++)
            {
                var rule = scene.Rules[r];
                if (rule.Required || !rule.Biomes.Contains(scene.Biome))
                {
                    continue;
                }
                if (ForestGenerator.Hash(scene.Seed + 500 + r, slot) >= rule.Chance)
                {
                    continue;
                }
                var x = slot * SlotSize + (int)(ForestGenerator.Hash(scene.Seed + 400 + r, slot) * SlotSize);
                if (x < from || x > to)
                {
                    continue;
                }
                var edge = Edge(scene, x);
                if (edge < rule.EdgeMin || edge > rule.EdgeMax)
                {
                    continue;
                }
                var stamp = stamps.Get(rule.Stamp);
                if (Fit(scene.Seed, rule.Fit, stamp, x) is { } y)
                {
                    // Priority in [0, 1); fixed placements use 2 and 3, so they always win.
                    result.Add(new PlacementCandidate(rule, stamp, x, y, ForestGenerator.Hash(scene.Seed + 600 + r, slot), Fixed: false));
                }
            }
        }

        // Required stamps (portals): one inside the intended area, then every RepeatPastEdge tiles past it.
        foreach (var rule in scene.Rules.Where(rule => rule.Required && scene.IntendedArea is not null))
        {
            var area = scene.IntendedArea!;
            var stamp = stamps.Get(rule.Stamp);
            var targets = new List<int> { (area.StartX + area.EndX) / 2 - stamp.Width / 2 };
            if (rule.RepeatPastEdge > 0)
            {
                // Only the repeats that can land in [from, to].
                var reach = RequiredSearchRadius + rule.RepeatPastEdge;
                for (var k = 1; area.EndX + k * rule.RepeatPastEdge - reach <= to; k++)
                {
                    targets.Add(area.EndX + k * rule.RepeatPastEdge);
                }
                for (var k = 1; area.StartX - k * rule.RepeatPastEdge + reach >= from; k++)
                {
                    targets.Add(area.StartX - k * rule.RepeatPastEdge - stamp.Width);
                }
            }
            foreach (var target in targets)
            {
                var (x, y) = FindRequiredSpot(scene.Seed, rule, stamp, target);
                if (x >= from && x <= to)
                {
                    result.Add(new PlacementCandidate(rule, stamp, x, y, Priority: 2, Fixed: true));
                }
            }
        }

        // Pass 3: hand-placed stamps go exactly where the author put them.
        foreach (var hand in scene.HandPlaced.Where(hand => hand.X >= from && hand.X <= to))
        {
            var stamp = stamps.Get(hand.Stamp);
            var rule = scene.Rules.FirstOrDefault(r => r.Stamp == hand.Stamp)
                ?? new StampRule(hand.Stamp, [scene.Biome], StampFit.FlatMain, 0, 12, 1);
            var y = stamp.Layer == "background"
                ? ForestGenerator.BackgroundSurfaceHeight(scene.Seed, hand.X)
                : ForestGenerator.MainSurfaceHeight(scene.Seed, hand.X);
            result.Add(new PlacementCandidate(rule, stamp, hand.X, y, Priority: 3, Fixed: true));
        }

        return result;
    }

    /// <summary>The nearest spot to the target that fits (0, +1, -1, +2, ...), or the target itself.</summary>
    private static (int X, int Y) FindRequiredSpot(int seed, StampRule rule, Stamp stamp, int target)
    {
        for (var offset = 0; offset <= RequiredSearchRadius; offset++)
        {
            foreach (var x in offset == 0 ? new[] { target } : new[] { target + offset, target - offset })
            {
                if (Fit(seed, rule.Fit, stamp, x) is { } y)
                {
                    return (x, y);
                }
            }
        }
        return (target, ForestGenerator.MainSurfaceHeight(seed, target));
    }

    /// <summary>Checks the terrain at anchor x and returns the anchor row, or null if the stamp doesn't fit.</summary>
    private static int? Fit(int seed, StampFit fit, Stamp stamp, int x)
    {
        var last = x + stamp.Width - 1;
        int? y = fit switch
        {
            StampFit.Gap => GapDeckRow(seed, x, last),
            StampFit.FlatBackground => FlatRow(x, last, gx => ForestGenerator.BackgroundSurfaceHeight(seed, gx), gx => !ForestGenerator.IsWaterfallColumn(seed, gx)),
            StampFit.FlatMain => FlatRow(x, last, gx => ForestGenerator.MainSurfaceHeight(seed, gx), gx => !ForestGenerator.IsBeach(seed, gx)),
            _ => null,
        };
        return y is { } row && row >= 0 && row + stamp.Height <= ChunkLayout.Height ? row : null;
    }

    /// <summary>
    /// A dip in the main layer: both ends within one tile of each other, and the ground between them
    /// at least 2 tiles lower. The deck sits on the top row of the higher end.
    /// </summary>
    private static int? GapDeckRow(int seed, int x, int last)
    {
        var left = ForestGenerator.MainSurfaceHeight(seed, x);
        var right = ForestGenerator.MainSurfaceHeight(seed, last);
        if (Math.Abs(left - right) > 1)
        {
            return null;
        }
        var lowest = int.MaxValue;
        for (var gx = x + 1; gx < last; gx++)
        {
            lowest = Math.Min(lowest, ForestGenerator.MainSurfaceHeight(seed, gx));
        }
        return lowest <= Math.Min(left, right) - 2 ? Math.Max(left, right) - 1 : null;
    }

    /// <summary>The same surface height across [x, last], where every column is allowed.</summary>
    private static int? FlatRow(int x, int last, Func<int, int> surface, Func<int, bool> allowed)
    {
        var height = surface(x);
        for (var gx = x; gx <= last; gx++)
        {
            if (surface(gx) != height || !allowed(gx))
            {
                return null;
            }
        }
        return height;
    }

    private static void Apply(PlacementCandidate placement, Dictionary<string, byte[]> layers, int x0)
    {
        var cells = layers[placement.Stamp.Layer];
        foreach (var cell in placement.Stamp.Cells)
        {
            var lx = placement.X + cell.Dx - x0;
            var y = placement.Y + cell.Dy;
            if (lx is >= 0 and < ChunkLayout.Width && y is >= 0 and < ChunkLayout.Height)
            {
                cells[ChunkLayout.Index(lx, y)] = cell.Tile;
            }
        }
    }
}

/// <summary>A possible stamp placement. Fixed placements (required and hand-placed) are always kept.</summary>
public sealed record PlacementCandidate(StampRule Rule, Stamp Stamp, int X, int Y, double Priority, bool Fixed);
