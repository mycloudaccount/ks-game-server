namespace KingdomStackServer.Api.Publishing;

// #155 batch 11: how the server derives a curated picture's one 1600x900 Story Screen variant from its source. The
// geometry is an exact port of Patches' planRenditions and variantKey (ks-game-editor
// apps/studio/src/models/imageLibrary/renditions.ts and types.ts, blobs 78b59ec and 40c1671), checked against vectors
// taken from that code. The pixels are the server's own: the source rectangle is area-averaged onto the destination
// rectangle, contain bars are black (as Patches' render proof draws them), and the result is a baseline JPEG.

internal readonly record struct Rect(int X, int Y, int W, int H);

/// <summary>planRenditions' result: the master size, and for the 16:9 picture the part of the master drawn and where.</summary>
internal sealed record RenditionPlan(int MasterW, int MasterH, bool MasterScaled, Rect Source, Rect Dest, bool Barred, bool Upscaled);

internal static class CuratedRenditions
{
    /// <summary>IMAGE_LIMITS.masterLongSide: the master keeps its shape, scaled down (never up) to this long side.</summary>
    internal const int MasterLongSide = 4096;

    /// <summary>The JPEG quality the server encodes variants at.</summary>
    internal const int Quality = 90;

    private const double R16x9 = 16.0 / 9.0;

    /// <summary>JavaScript's Math.round (half rounds up, towards +Infinity).</summary>
    internal static double JsRound(double value) => Math.Floor(value + 0.5);

    private static double Clamp01(double? value) => value is { } v && double.IsFinite(v) ? Math.Min(1, Math.Max(0, v)) : 0.5;

    /// <summary>masterSize: the source's own shape, scaled down so its longest side fits, never up.</summary>
    internal static (int W, int H, bool Scaled) MasterSize(int w, int h)
    {
        var longest = Math.Max(w, h);
        if (longest <= MasterLongSide) return (w, h, false);
        var scale = (double)MasterLongSide / longest;
        return ((int)Math.Max(1, JsRound(w * scale)), (int)Math.Max(1, JsRound(h * scale)), true);
    }

    /// <summary>planRenditions(sourceSize, { fit, focus }) exactly, for the 1600x900 output unless another is given.</summary>
    internal static RenditionPlan Plan(int sourceW, int sourceH, string? fit, double? focusX, double? focusY,
        int outW = PublishedAssetsSources.OutW, int outH = PublishedAssetsSources.OutH)
    {
        var (mw, mh, scaled) = MasterSize(sourceW, sourceH);
        var fx = Clamp01(focusX);
        var fy = Clamp01(focusY);
        var aspect = (double)mw / mh;
        var wide = aspect >= R16x9;
        Rect source, dest;
        var barred = false;
        if ((fit ?? "cover") == "cover")
        {
            var w = wide ? (int)JsRound(mh * R16x9) : mw;
            var h = wide ? mh : (int)JsRound(mw / R16x9);
            source = new Rect((int)JsRound((mw - w) * fx), (int)JsRound((mh - h) * fy), w, h);
            dest = new Rect(0, 0, outW, outH);
        }
        else
        {
            var w = wide ? outW : (int)JsRound(outH * aspect);
            var h = wide ? (int)JsRound(outW / aspect) : outH;
            source = new Rect(0, 0, mw, mh);
            dest = new Rect((int)JsRound((outW - w) / 2.0), (int)JsRound((outH - h) / 2.0), w, h);
            barred = dest.W < outW || dest.H < outH;
        }
        return new RenditionPlan(mw, mh, scaled, source, dest, barred, source.W < dest.W || source.H < dest.H);
    }

    /// <summary>
    /// The framing a variant key names, or null when the key isn't exactly one variantKey can produce for this source
    /// hash at 1600x900: "v1:{hash}:cover:x.xx,y.yy:1600x900" or "v1:{hash}:contain:centred:1600x900".
    /// </summary>
    internal static (string Fit, double? X, double? Y)? FramingOf(string key, string contentHash)
    {
        var prefix = $"v1:{contentHash}:";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = key[prefix.Length..];
        if (rest == $"contain:centred:{PublishedAssetsSources.OutW}x{PublishedAssetsSources.OutH}") return ("contain", null, null);
        var parts = rest.Split(':');
        if (parts.Length != 3 || parts[0] != "cover" || parts[2] != $"{PublishedAssetsSources.OutW}x{PublishedAssetsSources.OutH}") return null;
        var xy = parts[1].Split(',');
        if (xy.Length != 2 || Hundredths(xy[0]) is not { } x || Hundredths(xy[1]) is not { } y) return null;
        // Only the canonical spelling is accepted, so one framing has exactly one key.
        return PublishedAssetsSources.Framing("cover", x / 100.0, y / 100.0, out _, out _) == ":" + rest ? ("cover", x / 100.0, y / 100.0) : null;
    }

    /// <summary>"0.00" to "1.00" as hundredths, or null.</summary>
    private static int? Hundredths(string text)
    {
        if (text.Length != 4 || text[1] != '.' || text[0] is not ('0' or '1') || !char.IsAsciiDigit(text[2]) || !char.IsAsciiDigit(text[3])) return null;
        var value = (text[0] - '0') * 100 + (text[2] - '0') * 10 + (text[3] - '0');
        return value <= 100 ? value : null;
    }

    /// <summary>
    /// The 1600x900 RGB pixels for a plan: black, with the plan's source rectangle area-averaged onto its destination.
    /// The plan's source is in master coordinates; a master that was scaled is refused by the caller.
    /// </summary>
    internal static byte[] Render(DecodedImage image, RenditionPlan plan)
    {
        const int outW = PublishedAssetsSources.OutW, outH = PublishedAssetsSources.OutH;
        var output = new byte[outW * outH * 3];
        var (s, d) = (plan.Source, plan.Dest);
        // Separable box filter with fractional coverage: each output pixel is the exact area mean of its footprint.
        var columns = Weights(s.X, s.W, d.W);
        var rows = Weights(s.Y, s.H, d.H);
        var line = new double[d.W * 3];
        var accumulated = new double[d.W * 3];
        for (var dy = 0; dy < d.H; dy++)
        {
            Array.Clear(accumulated);
            foreach (var (sy, wy) in rows[dy])
            {
                var rowAt = sy * image.Width * 3;
                for (var dx = 0; dx < d.W; dx++)
                {
                    double r = 0, g = 0, b = 0;
                    foreach (var (sx, wx) in columns[dx])
                    {
                        var at = rowAt + sx * 3;
                        r += image.Rgb[at] * wx; g += image.Rgb[at + 1] * wx; b += image.Rgb[at + 2] * wx;
                    }
                    line[dx * 3] = r; line[dx * 3 + 1] = g; line[dx * 3 + 2] = b;
                }
                for (var i = 0; i < line.Length; i++) accumulated[i] += line[i] * wy;
            }
            var outAt = ((d.Y + dy) * outW + d.X) * 3;
            for (var i = 0; i < accumulated.Length; i++)
                output[outAt + i] = (byte)Math.Clamp((int)Math.Floor(accumulated[i] + 0.5), 0, 255);
        }
        return output;
    }

    /// <summary>For each of `count` output samples, the source samples it covers and their normalized weights.</summary>
    private static (int Index, double Weight)[][] Weights(int start, int length, int count)
    {
        var result = new (int, double)[count][];
        var scale = (double)length / count;
        for (var i = 0; i < count; i++)
        {
            var from = start + i * scale;
            var to = start + (i + 1) * scale;
            var list = new List<(int, double)>();
            for (var p = (int)Math.Floor(from); p < to && p < start + length; p++)
            {
                var weight = Math.Min(to, p + 1) - Math.Max(from, p);
                if (weight > 0) list.Add((p, weight / scale));
            }
            result[i] = [.. list];
        }
        return result;
    }
}

/// <summary>A decoded picture as 8-bit RGB, row by row.</summary>
internal sealed record DecodedImage(int Width, int Height, byte[] Rgb);

/// <summary>
/// A bounded PNG decoder for curated sources: 8-bit greyscale, RGB, grey+alpha or RGBA, not interlaced, every chunk's
/// CRC checked, the image data inflated to exactly its expected size. Alpha is composited over black. Anything else
/// (palette, 16-bit, interlaced, animated, truncated, oversized or trailing data) is refused, never guessed at.
/// </summary>
internal static class PngDecoder
{
    internal const int MaxSide = 8000;
    internal const long MaxPixels = 40_000_000;

    private static readonly uint[] CrcTable = BuildCrc();

    private static uint[] BuildCrc()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static uint U32(byte[] b, int at) => ((uint)b[at] << 24) | ((uint)b[at + 1] << 16) | ((uint)b[at + 2] << 8) | b[at + 3];

    /// <summary>The decoded picture, or a problem naming why it was refused.</summary>
    internal static (DecodedImage? Image, string? Problem) Decode(byte[] png)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(signature)) return (null, "not a PNG");
        int width = 0, height = 0, channels = 0;
        var data = new MemoryStream();
        var at = 8;
        var sawHeader = false;
        while (true)
        {
            if (at + 12 > png.Length) return (null, "truncated before IEND");
            var length = U32(png, at);
            if (length > int.MaxValue || at + 12 + (long)length > png.Length) return (null, "a chunk runs past the end");
            var type = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            if (Crc(png.AsSpan(at + 4, 4 + (int)length)) != U32(png, at + 8 + (int)length)) return (null, $"the {type} chunk's CRC is wrong");
            var body = png.AsSpan(at + 8, (int)length);
            if (!sawHeader && type != "IHDR") return (null, "IHDR is not first");
            switch (type)
            {
                case "IHDR":
                    if (sawHeader || length != 13) return (null, "bad IHDR");
                    sawHeader = true;
                    width = (int)Math.Min(U32(png, at + 8), int.MaxValue);
                    height = (int)Math.Min(U32(png, at + 12), int.MaxValue);
                    if (width < 1 || height < 1 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels) return (null, $"{width}x{height} is outside the size limits");
                    if (body[8] != 8) return (null, $"bit depth {body[8]} is not supported (8 only)");
                    channels = body[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                    if (channels == 0) return (null, $"colour type {body[9]} is not supported");
                    if (body[10] != 0 || body[11] != 0) return (null, "unknown compression or filter method");
                    if (body[12] != 0) return (null, "interlaced PNGs are not supported");
                    break;
                case "acTL": case "fcTL": case "fdAT":
                    return (null, "animated PNGs are not allowed");
                case "IDAT":
                    if (data.Length + length > 64L * 1024 * 1024) return (null, "too much image data");
                    data.Write(body);
                    break;
                case "IEND":
                    if (at + 12 + (int)length != png.Length) return (null, "data after IEND");
                    return Unfilter(width, height, channels, data.ToArray());
                default:
                    // Unknown critical chunks can't be skipped safely; ancillary ones (lower-case first letter) can.
                    if (char.IsAsciiLetterUpper(type[0]) && type is not ("PLTE")) return (null, $"unknown critical chunk {type}");
                    break;
            }
            at += 12 + (int)length;
        }
    }

    private static (DecodedImage?, string?) Unfilter(int width, int height, int channels, byte[] compressed)
    {
        var stride = width * channels;
        var expected = (long)(stride + 1) * height;
        var raw = new byte[expected];
        try
        {
            using var inflate = new System.IO.Compression.ZLibStream(new MemoryStream(compressed), System.IO.Compression.CompressionMode.Decompress);
            var read = 0;
            while (read < raw.Length)
            {
                var n = inflate.Read(raw, read, raw.Length - read);
                if (n == 0) return (null, "the image data is shorter than the picture");
                read += n;
            }
            if (inflate.Read(new byte[1], 0, 1) != 0) return (null, "the image data is longer than the picture");
        }
        catch (InvalidDataException) { return (null, "the image data is not valid zlib"); }
        var rgb = new byte[(long)width * height * 3];
        var previous = new byte[stride];
        var current = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var rowAt = y * (stride + 1);
            var filter = raw[rowAt];
            if (filter > 4) return (null, $"unknown row filter {filter}");
            for (var i = 0; i < stride; i++)
            {
                int x = raw[rowAt + 1 + i];
                int a = i >= channels ? current[i - channels] : 0, b = previous[i], c = i >= channels ? previous[i - channels] : 0;
                current[i] = filter switch
                {
                    0 => (byte)x,
                    1 => (byte)(x + a),
                    2 => (byte)(x + b),
                    3 => (byte)(x + ((a + b) >> 1)),
                    _ => (byte)(x + Paeth(a, b, c)),
                };
            }
            for (var px = 0; px < width; px++)
            {
                var o = (y * width + px) * 3;
                var s = px * channels;
                if (channels <= 2)
                {
                    var grey = channels == 2 ? current[s] * (current[s + 1] / 255.0) : current[s];
                    rgb[o] = rgb[o + 1] = rgb[o + 2] = (byte)Math.Floor(grey + 0.5);
                }
                else if (channels == 3) { rgb[o] = current[s]; rgb[o + 1] = current[s + 1]; rgb[o + 2] = current[s + 2]; }
                else
                {
                    var alpha = current[s + 3] / 255.0;
                    rgb[o] = (byte)Math.Floor(current[s] * alpha + 0.5);
                    rgb[o + 1] = (byte)Math.Floor(current[s + 1] * alpha + 0.5);
                    rgb[o + 2] = (byte)Math.Floor(current[s + 2] * alpha + 0.5);
                }
            }
            (previous, current) = (current, previous);
        }
        return (new DecodedImage(width, height, rgb), null);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var (pa, pb, pc) = (Math.Abs(p - a), Math.Abs(p - b), Math.Abs(p - c));
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}

/// <summary>
/// A baseline JPEG encoder (JFIF, 4:2:0, the standard Annex K quantization and Huffman tables scaled to a quality).
/// Pure arithmetic with fixed rounding, so the same pixels always give the same bytes.
/// </summary>
internal static class JpegEncoder
{
    private static readonly int[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];
    private static readonly int[] LumaQ =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];
    private static readonly int[] ChromaQ =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];
    private static readonly byte[] DcLumaBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcLumaValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] DcChromaBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] DcChromaValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] AcLumaBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    private static readonly byte[] AcLumaValues =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];
    private static readonly byte[] AcChromaBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] AcChromaValues =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];

    private static readonly double[,] Cos = BuildCos();

    private static double[,] BuildCos()
    {
        var c = new double[8, 8];
        for (var u = 0; u < 8; u++)
            for (var x = 0; x < 8; x++)
                c[u, x] = (u == 0 ? Math.Sqrt(0.5) : 1.0) * Math.Cos((2 * x + 1) * u * Math.PI / 16) / 2;
        return c;
    }

    private static (ushort Code, byte Length)[] Codes(byte[] bits, byte[] values)
    {
        var table = new (ushort, byte)[256];
        int code = 0, k = 0;
        for (var length = 1; length <= 16; length++)
        {
            for (var i = 0; i < bits[length - 1]; i++) table[values[k++]] = ((ushort)code++, (byte)length);
            code <<= 1;
        }
        return table;
    }

    private static int[] Scaled(int[] table, int quality)
    {
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        return [.. table.Select(q => Math.Clamp((q * scale + 50) / 100, 1, 255))];
    }

    private sealed class Bits(Stream output)
    {
        private int buffer, count;
        internal void Write(int code, int length)
        {
            for (var i = length - 1; i >= 0; i--)
            {
                buffer = (buffer << 1) | ((code >> i) & 1);
                if (++count == 8)
                {
                    output.WriteByte((byte)buffer);
                    if (buffer == 0xff) output.WriteByte(0);
                    buffer = 0; count = 0;
                }
            }
        }
        internal void Flush() { while (count != 0) Write(1, 1); }
    }

    /// <summary>The picture's RGB pixels as a baseline JPEG at the given quality (1–100).</summary>
    internal static byte[] Encode(int width, int height, byte[] rgb, int quality)
    {
        var lq = Scaled(LumaQ, quality);
        var cq = Scaled(ChromaQ, quality);
        var output = new MemoryStream();
        void Bytes(params byte[] b) => output.Write(b);
        void Marker(byte marker, byte[] body) { Bytes(0xff, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)); Bytes(body); }
        Bytes(0xff, 0xd8);
        Marker(0xe0, [(byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        Marker(0xdb, [0, .. ZigZag.Select(i => (byte)lq[i]), 1, .. ZigZag.Select(i => (byte)cq[i])]);
        Marker(0xc0, [8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        Marker(0xc4, [0x00, .. DcLumaBits, .. DcLumaValues, 0x10, .. AcLumaBits, .. AcLumaValues, 0x01, .. DcChromaBits, .. DcChromaValues, 0x11, .. AcChromaBits, .. AcChromaValues]);
        Marker(0xda, [3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0]);
        var dcL = Codes(DcLumaBits, DcLumaValues);
        var acL = Codes(AcLumaBits, AcLumaValues);
        var dcC = Codes(DcChromaBits, DcChromaValues);
        var acC = Codes(AcChromaBits, AcChromaValues);
        var bits = new Bits(output);
        int prevY = 0, prevCb = 0, prevCr = 0;
        var y = new double[64]; var cb = new double[64]; var cr = new double[64];
        var cbFull = new double[256]; var crFull = new double[256];
        for (var my = 0; my < height; my += 16)
            for (var mx = 0; mx < width; mx += 16)
            {
                // Edges repeat the last row and column.
                for (var i = 0; i < 256; i++)
                {
                    var px = Math.Min(mx + (i & 15), width - 1);
                    var py = Math.Min(my + (i >> 4), height - 1);
                    var at = (py * width + px) * 3;
                    double r = rgb[at], g = rgb[at + 1], b = rgb[at + 2];
                    cbFull[i] = -0.168736 * r - 0.331264 * g + 0.5 * b;
                    crFull[i] = 0.5 * r - 0.418688 * g - 0.081312 * b;
                }
                for (var block = 0; block < 4; block++)
                {
                    var (bx, by) = ((block & 1) * 8, (block >> 1) * 8);
                    for (var i = 0; i < 64; i++)
                    {
                        var px = Math.Min(mx + bx + (i & 7), width - 1);
                        var py = Math.Min(my + by + (i >> 3), height - 1);
                        var at = (py * width + px) * 3;
                        y[i] = 0.299 * rgb[at] + 0.587 * rgb[at + 1] + 0.114 * rgb[at + 2] - 128;
                    }
                    prevY = Block(y, lq, prevY, dcL, acL, bits);
                }
                for (var i = 0; i < 64; i++)
                {
                    var (sx, sy) = ((i & 7) * 2, (i >> 3) * 2);
                    int a = sy * 16 + sx;
                    cb[i] = (cbFull[a] + cbFull[a + 1] + cbFull[a + 16] + cbFull[a + 17]) / 4;
                    cr[i] = (crFull[a] + crFull[a + 1] + crFull[a + 16] + crFull[a + 17]) / 4;
                }
                prevCb = Block(cb, cq, prevCb, dcC, acC, bits);
                prevCr = Block(cr, cq, prevCr, dcC, acC, bits);
            }
        bits.Flush();
        Bytes(0xff, 0xd9);
        return output.ToArray();
    }

    private static int Category(int value)
    {
        var magnitude = Math.Abs(value);
        var n = 0;
        while (magnitude > 0) { n++; magnitude >>= 1; }
        return n;
    }

    private static void Value(Bits bits, int value, int category)
    {
        if (category == 0) return;
        bits.Write(value < 0 ? value + (1 << category) - 1 : value, category);
    }

    private static int Block(double[] samples, int[] quant, int previousDc, (ushort Code, byte Length)[] dc, (ushort Code, byte Length)[] ac, Bits bits)
    {
        var temp = new double[64];
        for (var v = 0; v < 8; v++)
            for (var x = 0; x < 8; x++)
            {
                double sum = 0;
                for (var yy = 0; yy < 8; yy++) sum += Cos[v, yy] * samples[yy * 8 + x];
                temp[v * 8 + x] = sum;
            }
        var coefficients = new int[64];
        for (var v = 0; v < 8; v++)
            for (var u = 0; u < 8; u++)
            {
                double sum = 0;
                for (var x = 0; x < 8; x++) sum += Cos[u, x] * temp[v * 8 + x];
                coefficients[v * 8 + u] = (int)Math.Round(sum / quant[v * 8 + u], MidpointRounding.AwayFromZero);
            }
        var diff = coefficients[0] - previousDc;
        var category = Category(diff);
        bits.Write(dc[category].Code, dc[category].Length);
        Value(bits, diff, category);
        var run = 0;
        for (var k = 1; k < 64; k++)
        {
            var c = coefficients[ZigZag[k]];
            if (c == 0) { run++; continue; }
            while (run > 15) { bits.Write(ac[0xf0].Code, ac[0xf0].Length); run -= 16; }
            var size = Category(c);
            var symbol = (run << 4) | size;
            bits.Write(ac[symbol].Code, ac[symbol].Length);
            Value(bits, c, size);
            run = 0;
        }
        if (run > 0) bits.Write(ac[0].Code, ac[0].Length);
        return coefficients[0];
    }
}
