namespace KingdomStack.World;

/// <summary>
/// A creator's changes on top of a scene's generated terrain (Phase 4c), applied in pass 3 after the
/// generated stamps, in this order:
/// 1. <see cref="Suppressed"/> generated stamps are removed (the terrain under them shows again),
/// 2. <see cref="Erased"/> cells are emptied,
/// 3. <see cref="Tiles"/> placed in Studio overwrite their cells.
/// Coordinates are world tiles: x to the right, y up from the bottom of the scene (Studio's gx and -gy).
/// </summary>
public sealed record SceneEdits(
    IReadOnlyList<PlacedTile>? Tiles,
    IReadOnlyList<ErasedCell>? Erased,
    IReadOnlyList<SuppressedStamp>? Suppressed)
{
    public const int MaxTiles = 100_000;
    public const int MaxErased = 100_000;
    public const int MaxSuppressed = 5_000;

    public bool IsEmpty => (Tiles?.Count ?? 0) == 0 && (Erased?.Count ?? 0) == 0 && (Suppressed?.Count ?? 0) == 0;

    /// <summary>Studio layer IDs to world layers. Other (custom) layers aren't published yet.</summary>
    public static string? WorldLayerForStudioLayer(string? layerId) => layerId switch
    {
        "default" => "background",
        "details" => "main",
        "actors" => "foreground",
        _ => null,
    };

    public static bool IsLayer(string? layer) => layer is "background" or "main" or "foreground";

    /// <summary>Tile IDs as used by the asset library: lowercase letters, digits, underscores and hyphens.</summary>
    public static bool IsTileId(string? tile) =>
        tile is { Length: > 0 and <= 100 } && tile.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');
}

/// <summary>A tile placed in Studio. It overwrites whatever the generator put in that cell.</summary>
public sealed record PlacedTile(string Layer, int X, int Y, string Tile);

/// <summary>A generated cell the creator erased with Erase Generated.</summary>
public sealed record ErasedCell(string Layer, int X, int Y);

/// <summary>
/// A generated stamp the creator removed. Matched by stamp ID and x, so it stops applying if the
/// generation settings change and the stamp isn't there any more.
/// </summary>
public sealed record SuppressedStamp(string Stamp, int X);
