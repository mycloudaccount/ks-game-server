using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KingdomStack.World;

/// <summary>Chunk size and layers, shared by every scene for now (fixed height, endless horizontally).</summary>
public static class ChunkLayout
{
    public const int Width = 64;
    public const int Height = 128;

    /// <summary>Architecture D10: one depth per layer, in tile units. Main is the only collision layer.</summary>
    public static readonly IReadOnlyList<LayerInfo> Layers =
    [
        new("background", -6),
        new("main", 0),
        new("foreground", 2),
    ];

    public static int Index(int x, int y) => y * Width + x;
}

public sealed record LayerInfo(string Name, int Depth);

/// <summary>
/// One generated chunk of a scene. Each layer holds Width × Height cells, row by row from the bottom
/// (y = 0), left to right. A cell is 0 for empty, or 1 + an index into <see cref="Palette"/>.
/// <see cref="Stamps"/> lists every stamp with a tile in this chunk, including ones that cross into a
/// neighbour. <see cref="Edge"/> holds the scene edge value per column, 0–255 for 0–1.
/// </summary>
public sealed class Chunk
{
    public Chunk(
        int cx,
        string scene,
        IReadOnlyList<string> palette,
        IReadOnlyDictionary<string, byte[]> layers,
        IReadOnlyList<PlacedStamp> stamps,
        byte[] edge,
        IReadOnlyList<PlacedDecoration>? decorations = null)
    {
        Decorations = decorations ?? [];
        Cx = cx;
        Scene = scene;
        Palette = palette;
        Layers = layers;
        Stamps = stamps;
        Edge = edge;
        Hash = ComputeHash(palette, layers, stamps, edge, Decorations);
    }

    public int Cx { get; }
    public string Scene { get; }
    public IReadOnlyList<string> Palette { get; }
    public IReadOnlyDictionary<string, byte[]> Layers { get; }
    public IReadOnlyList<PlacedStamp> Stamps { get; }
    public byte[] Edge { get; }
    /// <summary>Decorations standing in this chunk (their X falls inside it).</summary>
    public IReadOnlyList<PlacedDecoration> Decorations { get; }

    /// <summary>SHA-256 over the palette, cells, stamps and edge values. Golden-chunk tests pin these.</summary>
    public string Hash { get; }

    public string? TileAt(string layer, int x, int y)
    {
        var cell = Layers[layer][ChunkLayout.Index(x, y)];
        return cell == 0 ? null : Palette[cell - 1];
    }

    /// <summary>
    /// The terrain-only hash used by Experiment 3 (format 1): palette and cells only. Lets the
    /// forest-1 golden values keep proving the terrain pass hasn't changed.
    /// </summary>
    public static string TerrainHash(IReadOnlyList<string> palette, IReadOnlyDictionary<string, byte[]> layers)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendTerrain(sha, palette, layers);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static string ComputeHash(
        IReadOnlyList<string> palette,
        IReadOnlyDictionary<string, byte[]> layers,
        IReadOnlyList<PlacedStamp> stamps,
        byte[] edge,
        IReadOnlyList<PlacedDecoration> decorations)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendTerrain(sha, palette, layers);
        sha.AppendData(Encoding.UTF8.GetBytes("\nstamps\n" + string.Join('\n', stamps.Select(s => $"{s.Stamp},{s.Layer},{s.X},{s.Y}"))));
        sha.AppendData(Encoding.UTF8.GetBytes("\nedge\n"));
        sha.AppendData(edge);
        // Only when there are some, so chunks without decorations keep their hashes.
        if (decorations.Count > 0)
        {
            sha.AppendData(Encoding.UTF8.GetBytes("\ndecorations\n" + string.Join('\n', decorations.Select(d =>
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{d.Decoration},{d.X:R},{d.Y:R},{d.Z:R},{d.Scale:R},{(d.Flip ? 1 : 0)}{(d.OnGround ? ",g" : "")}")))));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static void AppendTerrain(IncrementalHash sha, IReadOnlyList<string> palette, IReadOnlyDictionary<string, byte[]> layers)
    {
        sha.AppendData(Encoding.UTF8.GetBytes(string.Join('\n', palette)));
        foreach (var layer in ChunkLayout.Layers)
        {
            sha.AppendData(Encoding.UTF8.GetBytes("\n" + layer.Name + "\n"));
            sha.AppendData(layers[layer.Name]);
        }
    }
}

/// <summary>Chunk wire format, version 2 (schemas/chunk.v2.schema.json).</summary>
public static class ChunkJson
{
    public const int FormatVersion = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize(Chunk chunk, WorldDefinition world) =>
        JsonSerializer.SerializeToUtf8Bytes(ToDocument(chunk, world), Options);

    internal static byte[] Serialize(Chunk chunk, WorldDefinition world, string version) =>
        JsonSerializer.SerializeToUtf8Bytes(ToDocument(chunk, world, version), Options);

    public static ChunkDocument ToDocument(Chunk chunk, WorldDefinition world) =>
        ToDocument(chunk, world, world.VersionHash);

    internal static ChunkDocument ToDocument(Chunk chunk, WorldDefinition world, string revisionHash) =>
        new ChunkDocument(
            Format: FormatVersion,
            World: world.Id,
            WorldVersion: revisionHash,
            Generator: world.GeneratorVersion,
            Scene: chunk.Scene,
            Cx: chunk.Cx,
            Width: ChunkLayout.Width,
            Height: ChunkLayout.Height,
            Palette: chunk.Palette,
            Layers: ChunkLayout.Layers
                .Select(layer => new ChunkLayerDocument(layer.Name, layer.Depth, Convert.ToBase64String(chunk.Layers[layer.Name])))
                .ToList(),
            Stamps: chunk.Stamps
                .Select(s => new ChunkStampDocument(s.Stamp, s.Layer, s.X, s.Y, s.Width, s.Height))
                .ToList(),
            Edge: Convert.ToBase64String(chunk.Edge),
            Hash: chunk.Hash,
            Decorations: chunk.Decorations.Count == 0
                ? null
                : chunk.Decorations.Select(d => new ChunkDecorationDocument(d.Decoration, d.X, d.Y, d.Z, d.Scale, d.Flip, d.OnGround ? true : null)).ToList());

    public static ChunkDocument? Deserialize(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<ChunkDocument>(json, Options);
}

public sealed record ChunkDocument(
    int Format,
    string World,
    string WorldVersion,
    string Generator,
    string Scene,
    int Cx,
    int Width,
    int Height,
    IReadOnlyList<string> Palette,
    IReadOnlyList<ChunkLayerDocument> Layers,
    IReadOnlyList<ChunkStampDocument> Stamps,
    string Edge,
    string Hash,
    IReadOnlyList<ChunkDecorationDocument>? Decorations = null);
/// <summary>
/// A decoration: where it stands (x, ground row y), how far in front of the player's layer (z), its size
/// and mirroring. Ground: true when it stands on y in the player's layer (absent otherwise).
/// </summary>
public sealed record ChunkDecorationDocument(string Id, double X, double Y, double Z, double Scale, bool Flip, bool? Ground = null);

/// <summary>Tiles: base64 of Width × Height bytes (0 = empty, n = palette[n - 1]).</summary>
public sealed record ChunkLayerDocument(string Name, int Depth, string Tiles);

/// <summary>A placed stamp in global tile coordinates. Y is the stamp's bottom row.</summary>
public sealed record ChunkStampDocument(string Id, string Layer, int X, int Y, int Width, int Height);
