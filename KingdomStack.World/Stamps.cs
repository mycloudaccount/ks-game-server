namespace KingdomStack.World;

/// <summary>One tile of a stamp, relative to the stamp's anchor (dx right, dy up).</summary>
public sealed record StampCell(int Dx, int Dy, byte Tile);

/// <summary>
/// A tile pattern placed by generation (architecture D16). Studio's stack stamps become these later;
/// the experiment uses simple test stamps built from the six basic tiles.
/// </summary>
public sealed record Stamp(string Id, string Layer, int Width, int Height, IReadOnlyList<StampCell> Cells);

/// <summary>What the terrain must look like where the stamp goes. Written as text in JSON (scene.v1 schema).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<StampFit>))]
public enum StampFit
{
    /// <summary>Main-layer dip: both ends at the same height and the ground between them lower.</summary>
    Gap,

    /// <summary>Flat background ground across the stamp's width.</summary>
    FlatBackground,

    /// <summary>Flat main-layer grass across the stamp's width (not beach, not under water).</summary>
    FlatMain,
}

/// <summary>
/// Placement rule for one stamp (architecture section 6.3). Distances are in tiles, anchor to anchor.
/// </summary>
/// <param name="Chance">How often a suitable slot gets the stamp.</param>
/// <param name="EdgeMin">Lowest scene edge value at the anchor where the stamp may appear.</param>
/// <param name="EdgeMax">Highest scene edge value at the anchor where the stamp may appear.</param>
/// <param name="Required">The stamp always appears once inside the intended area (portals).</param>
/// <param name="RepeatPastEdge">If above 0, the stamp reappears every this many tiles past the intended area, on both sides.</param>
public sealed record StampRule(
    string Stamp,
    IReadOnlyList<string> Biomes,
    StampFit Fit,
    int SameStampSpacing,
    int AnyStampSpacing,
    double Chance,
    double EdgeMin = 0,
    double EdgeMax = 1,
    bool Required = false,
    int RepeatPastEdge = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? GuaranteedRepeatsPerSide = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ContinueNaturally = false);

/// <summary>A stamp at a global position. Y is the anchor row (the stamp's bottom row).</summary>
public sealed record PlacedStamp(string Stamp, string Layer, int X, int Y, int Width, int Height);

/// <summary>The experiment's stamps, made from the six basic tiles.</summary>
public static class TestStamps
{
    public const string BridgeId = "stone-bridge";
    public const string TreeId = "grass-tree";
    public const string PortalId = "portal";

    /// <summary>
    /// A walkable stone deck, 18 tiles long, laid across a dip in the main layer (usually water). The
    /// forest terrain is smooth, so shorter spans almost never have a dip 2 tiles deep under them.
    /// </summary>
    public static readonly Stamp Bridge = new(
        BridgeId,
        "main",
        Width: 18,
        Height: 1,
        Enumerable.Range(0, 18).Select(dx => new StampCell(dx, 0, ForestGenerator.Stone)).ToList());

    /// <summary>A dirt trunk with a grass canopy, on the background layer so it never blocks the player.</summary>
    public static readonly Stamp Tree = new(
        TreeId,
        "background",
        Width: 5,
        Height: 7,
        [
            new StampCell(2, 0, ForestGenerator.Dirt),
            new StampCell(2, 1, ForestGenerator.Dirt),
            new StampCell(2, 2, ForestGenerator.Dirt),
            .. from dy in Enumerable.Range(3, 3) from dx in Enumerable.Range(0, 5) select new StampCell(dx, dy, ForestGenerator.Grass),
            new StampCell(1, 6, ForestGenerator.Grass),
            new StampCell(2, 6, ForestGenerator.Grass),
            new StampCell(3, 6, ForestGenerator.Grass),
        ]);

    /// <summary>
    /// A stone archway on the foreground layer (in front of the player, no collision), so the player
    /// walks through its opening. The page also draws a glow inside it.
    /// </summary>
    public static readonly Stamp Portal = new(
        PortalId,
        "foreground",
        Width: 5,
        Height: 5,
        [
            .. from dy in Enumerable.Range(0, 4) select new StampCell(0, dy, ForestGenerator.Stone),
            .. from dy in Enumerable.Range(0, 4) select new StampCell(4, dy, ForestGenerator.Stone),
            .. from dx in Enumerable.Range(0, 5) select new StampCell(dx, 4, ForestGenerator.Stone),
        ]);

    public static IReadOnlyList<Stamp> All { get; } = [Bridge, Tree, Portal];

    public static Stamp Get(string id) => All.First(stamp => stamp.Id == id);

    /// <summary>Bridges over dips, never closer than 48 tiles to another bridge (no chained bridges).</summary>
    public static readonly StampRule BridgeRule = new(BridgeId, ["forest"], StampFit.Gap, SameStampSpacing: 48, AnyStampSpacing: 20, Chance: 1);

    public static readonly StampRule TreeRule = new(TreeId, ["forest"], StampFit.FlatBackground, SameStampSpacing: 10, AnyStampSpacing: 6, Chance: 1);

    /// <summary>One portal inside the intended area, and again every 3 chunks (192 tiles) past it.</summary>
    public static readonly StampRule PortalRule = new(PortalId, ["forest"], StampFit.FlatMain, SameStampSpacing: 96, AnyStampSpacing: 12, Chance: 1, Required: true, RepeatPastEdge: 3 * ChunkLayout.Width);
}
