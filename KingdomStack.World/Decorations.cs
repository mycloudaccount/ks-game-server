namespace KingdomStack.World;

/// <summary>
/// A rule that scatters a decoration (grass, a shrub, a tree) along a scene's ground. Decorations are flat
/// images with no collision. They stand on the Main layer's ground line but are drawn closer to the
/// camera (Z tiles in front of the player's layer), so they pass in front of the player near the bottom
/// of the view and scroll faster than the world (parallax).
/// </summary>
/// <param name="Decoration">The decoration's ID (built-in placeholders today, Studio's library later).</param>
/// <param name="Chance">How often a slot gets one, 0 to 1.</param>
/// <param name="Spacing">Slot width in tiles: at most one per slot.</param>
/// <param name="ZMin">Nearest to the player's layer, in tiles toward the camera.</param>
/// <param name="ZMax">Nearest to the camera.</param>
/// <param name="ScaleMin">Smallest size, as a multiple of the decoration's own size.</param>
/// <param name="ScaleMax">Largest size.</param>
/// <param name="OnGround">
/// True: stands on its ground row in the player's layer (Z is a small offset around it), like grass on
/// a block. Absent: drawn near the camera at the bottom of the view.
/// </param>
/// <param name="ClusterMax">On-ground decorations come in clusters of 1 to this many neighbouring tiles.</param>
public sealed record DecorationRule(
    string Decoration,
    double Chance,
    int Spacing,
    double ZMin,
    double ZMax,
    double ScaleMin,
    double ScaleMax,
    // Left out of the JSON when unset, so world definitions published before these existed keep their
    // version hashes (versions are recomputed from the stored definition).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? OnGround = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? ClusterMax = null);

/// <summary>
/// A decoration in a chunk. X is where it stands (global tiles, fractional), Y the ground row it stands
/// on (the top of the ground), Z its distance in front of the player's layer. OnGround: drawn standing
/// on Y in the player's layer, rather than near the camera at the bottom of the view.
/// </summary>
public sealed record PlacedDecoration(string Decoration, double X, double Y, double Z, double Scale, bool Flip, bool OnGround = false);

public static class BuiltInDecorations
{
    public const string GrassId = "grass-tuft";
    public const string ShrubId = "shrub";
    public const string TreeId = "tree";
    /// <summary>A one-tile tuft of grass standing on a block in the player's layer.</summary>
    public const string SprigId = "grass-sprig";

    public static IReadOnlyList<string> Ids { get; } = [GrassId, ShrubId, TreeId, SprigId];

    /// <summary>
    /// What every generated scene gets unless its settings say otherwise. The Z ranges put the bases near
    /// the bottom edge of Explorer's view (camera 24 tiles away, tilted 20 degrees down).
    /// </summary>
    public static IReadOnlyList<DecorationRule> Defaults { get; } =
    [
        new(GrassId, Chance: 0.55, Spacing: 2, ZMin: 9, ZMax: 12, ScaleMin: 0.8, ScaleMax: 1.4),
        new(ShrubId, Chance: 0.25, Spacing: 10, ZMin: 8, ZMax: 11, ScaleMin: 0.8, ScaleMax: 1.3),
        new(TreeId, Chance: 0.3, Spacing: 40, ZMin: 10, ZMax: 13, ScaleMin: 0.9, ScaleMax: 1.3),
        // Now and then, 1 to 3 tufts on neighbouring grass blocks where the player walks.
        new(SprigId, Chance: 0.35, Spacing: 7, ZMin: -0.3, ZMax: 0.3, ScaleMin: 0.85, ScaleMax: 1.1, OnGround: true, ClusterMax: 3),
    ];
}

/// <summary>
/// Places decorations in a finished chunk (after stamps and edits), so they follow the terrain the player
/// actually sees. Only columns whose top Main tile is grass, with open air above, get one. Each
/// decoration belongs to the chunk its X falls in, and every choice comes from the seed and the slot,
/// so chunks agree no matter which is generated first.
/// </summary>
public static class DecorationPlacer
{
    private const string GrassTile = "minecraft_dirt_grass";

    public static IReadOnlyList<PlacedDecoration> Place(
        SceneDefinition scene,
        IReadOnlyList<string> palette,
        IReadOnlyDictionary<string, byte[]> layers,
        int x0)
    {
        var rules = scene.Decorations;
        if (rules is not { Count: > 0 })
        {
            return [];
        }
        var grass = palette.ToList().IndexOf(GrassTile) + 1;
        var main = layers["main"];
        var result = new List<PlacedDecoration>();
        for (var r = 0; r < rules.Count; r++)
        {
            var rule = rules[r];
            var spacing = Math.Max(1, rule.Spacing);
            if (rule.OnGround == true)
            {
                PlaceClusters(scene, rule, r, spacing, main, grass, x0, result);
                continue;
            }
            for (var slot = ForestGenerator.FloorDiv(x0, spacing); slot * spacing < x0 + ChunkLayout.Width; slot++)
            {
                if (ForestGenerator.Hash(scene.Seed + 900 + r, slot) >= rule.Chance)
                {
                    continue;
                }
                var x = slot * spacing + Quantize(ForestGenerator.Hash(scene.Seed + 910 + r, slot) * spacing, 16);
                var column = (int)Math.Floor(x);
                if (column < x0 || column >= x0 + ChunkLayout.Width)
                {
                    continue;
                }
                var ground = GroundRow(main, column - x0, grass);
                if (ground is not { } y)
                {
                    continue;
                }
                var z = rule.ZMin + Quantize(ForestGenerator.Hash(scene.Seed + 920 + r, slot) * (rule.ZMax - rule.ZMin), 8);
                var scale = rule.ScaleMin + Quantize(ForestGenerator.Hash(scene.Seed + 930 + r, slot) * (rule.ScaleMax - rule.ScaleMin), 16);
                var flip = ForestGenerator.Hash(scene.Seed + 940 + r, slot) < 0.5;
                result.Add(new PlacedDecoration(rule.Decoration, x, y, z, scale, flip));
            }
        }
        return result.OrderBy(d => d.X).ThenBy(d => d.Decoration, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// On-ground decorations: per slot, a cluster of 1 to ClusterMax on neighbouring columns, each centred
    /// on its tile and standing on its own ground row. Members can fall in the next chunk, so slots that
    /// start just left of this chunk are checked too.
    /// </summary>
    private static void PlaceClusters(SceneDefinition scene, DecorationRule rule, int r, int spacing, byte[] main, int grass, int x0, List<PlacedDecoration> result)
    {
        var clusterMax = Math.Clamp(rule.ClusterMax ?? 1, 1, 8);
        for (var slot = ForestGenerator.FloorDiv(x0 - clusterMax, spacing); slot * spacing < x0 + ChunkLayout.Width; slot++)
        {
            if (ForestGenerator.Hash(scene.Seed + 900 + r, slot) >= rule.Chance)
            {
                continue;
            }
            var first = slot * spacing + (int)Math.Floor(ForestGenerator.Hash(scene.Seed + 910 + r, slot) * spacing);
            var count = 1 + (int)Math.Floor(ForestGenerator.Hash(scene.Seed + 950 + r, slot) * clusterMax);
            for (var i = 0; i < count; i++)
            {
                var column = first + i;
                if (column < x0 || column >= x0 + ChunkLayout.Width || GroundRow(main, column - x0, grass) is not { } y)
                {
                    continue;
                }
                var member = slot * 8 + i;
                var z = rule.ZMin + Quantize(ForestGenerator.Hash(scene.Seed + 920 + r, member) * (rule.ZMax - rule.ZMin), 8);
                var scale = rule.ScaleMin + Quantize(ForestGenerator.Hash(scene.Seed + 930 + r, member) * (rule.ScaleMax - rule.ScaleMin), 16);
                var flip = ForestGenerator.Hash(scene.Seed + 940 + r, member) < 0.5;
                result.Add(new PlacedDecoration(rule.Decoration, column + 0.5, y, z, scale, flip, OnGround: true));
            }
        }
    }

    /// <summary>The row just above the column's top Main tile, if that tile is grass with nothing above it.</summary>
    private static int? GroundRow(byte[] main, int lx, int grass)
    {
        for (var y = ChunkLayout.Height - 1; y >= 0; y--)
        {
            var cell = main[ChunkLayout.Index(lx, y)];
            if (cell != 0)
            {
                return cell == grass ? y + 1 : null;
            }
        }
        return null;
    }

    private static double Quantize(double value, int steps) => Math.Floor(value * steps) / steps;
}
