using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KingdomStack.World;

/// <summary>Chunk size and layers, shared by every world for now (fixed height, endless horizontally).</summary>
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
/// One generated chunk. Each layer holds Width × Height cells, row by row from the bottom (y = 0),
/// left to right. A cell is 0 for empty, or 1 + an index into <see cref="Palette"/>.
/// </summary>
public sealed class Chunk
{
    public Chunk(int cx, IReadOnlyList<string> palette, IReadOnlyDictionary<string, byte[]> layers)
    {
        Cx = cx;
        Palette = palette;
        Layers = layers;
        Hash = ComputeHash(palette, layers);
    }

    public int Cx { get; }
    public IReadOnlyList<string> Palette { get; }
    public IReadOnlyDictionary<string, byte[]> Layers { get; }

    /// <summary>SHA-256 over the palette and the layer cells. Golden-chunk tests pin these values.</summary>
    public string Hash { get; }

    public string? TileAt(string layer, int x, int y)
    {
        var cell = Layers[layer][ChunkLayout.Index(x, y)];
        return cell == 0 ? null : Palette[cell - 1];
    }

    private static string ComputeHash(IReadOnlyList<string> palette, IReadOnlyDictionary<string, byte[]> layers)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(string.Join('\n', palette)));
        foreach (var layer in ChunkLayout.Layers)
        {
            sha.AppendData(Encoding.UTF8.GetBytes("\n" + layer.Name + "\n"));
            sha.AppendData(layers[layer.Name]);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}

/// <summary>Chunk wire format, version 1 (schemas/chunk.v1.schema.json).</summary>
public static class ChunkJson
{
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize(Chunk chunk, WorldDefinition world)
    {
        var document = new ChunkDocument(
            Format: FormatVersion,
            World: world.Id,
            WorldVersion: world.VersionHash,
            Generator: world.GeneratorVersion,
            Cx: chunk.Cx,
            Width: ChunkLayout.Width,
            Height: ChunkLayout.Height,
            Palette: chunk.Palette,
            Layers: ChunkLayout.Layers
                .Select(layer => new ChunkLayerDocument(layer.Name, layer.Depth, Convert.ToBase64String(chunk.Layers[layer.Name])))
                .ToList(),
            Hash: chunk.Hash);
        return JsonSerializer.SerializeToUtf8Bytes(document, Options);
    }

    public static ChunkDocument? Deserialize(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<ChunkDocument>(json, Options);
}

public sealed record ChunkDocument(
    int Format,
    string World,
    string WorldVersion,
    string Generator,
    int Cx,
    int Width,
    int Height,
    IReadOnlyList<string> Palette,
    IReadOnlyList<ChunkLayerDocument> Layers,
    string Hash);

/// <summary>Tiles: base64 of Width × Height bytes (0 = empty, n = palette[n - 1]).</summary>
public sealed record ChunkLayerDocument(string Name, int Depth, string Tiles);
