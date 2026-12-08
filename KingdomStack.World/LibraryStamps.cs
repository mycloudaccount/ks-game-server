namespace KingdomStack.World;

/// <summary>One tile of a library stamp, relative to its bottom-left corner (dx right, dy up).</summary>
public sealed record LibraryStampCell(int Dx, int Dy, string Tile);

/// <summary>
/// A Studio stack stamp the generator places by rule (Phase 4d). It's copied into the scene definition
/// when the world is published, so chunks never depend on the creator's library changing later, and
/// any change to the stamp gives the world a new version hash.
/// </summary>
public sealed record LibraryStamp(string Id, string Layer, int Width, int Height, IReadOnlyList<LibraryStampCell> Cells);

/// <summary>A stack stamp as stored by Studio: its entries on Studio's grid (dy grows downward).</summary>
public sealed record StackStampSource(string Id, string Name, IReadOnlyList<StackStampTile> Tiles);

/// <summary>A tile entry of a stack stamp. Other entries (characters, triggers) aren't published yet.</summary>
public sealed record StackStampTile(int Dx, int Dy, string? TileId);

public static class LibraryStamps
{
    public const int MaxWidth = 64;
    public const int MaxHeight = 64;
    public const int MaxIdLength = 100;

    /// <summary>Stack stamp IDs as Studio writes them (stack-{guid}): lowercase letters, digits and hyphens.</summary>
    public static bool IsStackStampId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && !TestStamps.All.Any(stamp => stamp.Id == id);

    /// <summary>The layer a library stamp goes on when its rule doesn't say: the layer its fit looks at.</summary>
    public static string DefaultLayer(StampFit fit) => fit == StampFit.FlatBackground ? "background" : "main";

    /// <summary>
    /// Turns a stack stamp into a library stamp on one world layer. Studio rows grow downward, so the
    /// stamp's lowest row becomes dy = 0. A later entry in the same cell wins, as in the Scene Editor.
    /// </summary>
    public static LibraryStamp FromStackStamp(StackStampSource source, string layer, string sceneName)
    {
        var tiles = source.Tiles.Where(tile => SceneEdits.IsTileId(tile.TileId)).ToList();
        if (tiles.Count == 0)
        {
            throw new PublishException($"Scene \"{sceneName}\": the stack stamp \"{source.Name}\" has no tiles to generate.");
        }
        var minDx = tiles.Min(tile => tile.Dx);
        var maxDx = tiles.Max(tile => tile.Dx);
        var minDy = tiles.Min(tile => tile.Dy);
        var maxDy = tiles.Max(tile => tile.Dy);
        var width = maxDx - minDx + 1;
        var height = maxDy - minDy + 1;
        if (width > MaxWidth || height > MaxHeight)
        {
            throw new PublishException(
                $"Scene \"{sceneName}\": the stack stamp \"{source.Name}\" is {width} x {height} tiles; generated stamps can be at most {MaxWidth} x {MaxHeight}.");
        }
        var byCell = new Dictionary<(int Dx, int Dy), LibraryStampCell>();
        foreach (var tile in tiles)
        {
            var dx = tile.Dx - minDx;
            var dy = maxDy - tile.Dy;
            byCell[(dx, dy)] = new LibraryStampCell(dx, dy, tile.TileId!);
        }
        var cells = byCell.Values.OrderBy(cell => cell.Dy).ThenBy(cell => cell.Dx).ToList();
        return new LibraryStamp(source.Id, layer, width, height, cells);
    }
}

/// <summary>
/// A scene's stamps and palette, worked out once per scene definition: the built-in stamps plus the
/// scene's library stamps, whose tiles are appended to the forest palette in a fixed order.
/// </summary>
public sealed class SceneStamps
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneDefinition, SceneStamps> Cache = new();

    private readonly Dictionary<string, Stamp> _stamps;

    private SceneStamps(SceneDefinition scene)
    {
        var palette = ForestGenerator.Palette.ToList();
        foreach (var tile in (scene.Stamps ?? []).SelectMany(stamp => stamp.Cells).Select(cell => cell.Tile)
                     .Distinct().Where(tile => !palette.Contains(tile)).Order(StringComparer.Ordinal))
        {
            if (palette.Count >= 255)
            {
                break;
            }
            palette.Add(tile);
        }
        Palette = palette;
        _stamps = TestStamps.All.ToDictionary(stamp => stamp.Id, StringComparer.Ordinal);
        foreach (var stamp in scene.Stamps ?? [])
        {
            var cells = stamp.Cells
                .Select(cell => (cell, index: palette.IndexOf(cell.Tile)))
                .Where(pair => pair.index >= 0)
                .Select(pair => new StampCell(pair.cell.Dx, pair.cell.Dy, (byte)(pair.index + 1)))
                .ToList();
            _stamps[stamp.Id] = new Stamp(stamp.Id, stamp.Layer, stamp.Width, stamp.Height, cells);
        }
        MaxWidth = _stamps.Values.Max(stamp => stamp.Width);
    }

    /// <summary>The forest palette, plus library stamp tiles when the scene has any.</summary>
    public IReadOnlyList<string> Palette { get; }

    /// <summary>The widest stamp the scene can place, so placement looks far enough left of a chunk.</summary>
    public int MaxWidth { get; }

    public Stamp Get(string id) => _stamps[id];

    public static SceneStamps For(SceneDefinition scene) => Cache.GetValue(scene, s => new SceneStamps(s));
}
