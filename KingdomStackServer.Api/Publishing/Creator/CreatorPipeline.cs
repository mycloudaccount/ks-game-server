using KingdomStackServer.Api.Publishing;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 14: what the creator library needs from a picture decoder, without the decoder. The API host composes
// the library with no pipeline (production-shaped: it never decodes; the worker does); the worker and the local inline
// hosts give it the Skia pipeline (KingdomStackServer.CreatorMedia). The checks here read bytes only, never decode.
/// <summary>IMAGE_LIMITS, server side.</summary>
internal static class CreatorLimits
{
    internal const int MaxInputBytes = 8 * 1024 * 1024;
    internal const int MaxSide = 8000;
    internal const long MaxPixels = 40_000_000;
    internal const int MasterLongSide = CuratedRenditions.MasterLongSide;
    internal const int ThumbW = 320, ThumbH = 180;
    internal const int MaxVariantsPerImage = 16;
    internal const int MaxImagesPerOwner = 50;
    internal const long MaxBytesPerOwner = 100L * 1024 * 1024;
    internal const int VariantQuality = 85;
    internal const int ThumbQuality = 80;
    internal const int MaxNameLength = 60;
}

/// <summary>Why an upload was refused: a contract code, the HTTP status and Patches' wording.</summary>
internal sealed record UploadProblem(string Code, int Status, string Message);

/// <summary>A normalized master: lossless WebP bytes, its size and SHA-256, and its 320x180 thumbnail.</summary>
internal sealed record NormalizedImage(byte[] Master, int Width, int Height, string ContentHash, bool Scaled, byte[] Thumbnail);

/// <summary>One rendered variant: WebP bytes for a variant key.</summary>
internal sealed record RenderedVariant(string Key, string Fit, double? FocusX, double? FocusY, byte[] Bytes, string BytesHash);

/// <summary>The decoder the library uses: normalize an upload, render a variant from a stored master.</summary>
internal interface ICreatorPipeline
{
    (NormalizedImage? Image, UploadProblem? Problem) Normalize(byte[] bytes);
    (RenderedVariant? Variant, UploadProblem? Problem) Variant(byte[] master, string contentHash, string? fit, double? focusX, double? focusY);
}

/// <summary>Patches' checkUpload and sniff.ts on the server: from the bytes alone, nothing decoded.</summary>
internal static class CreatorChecks
{    private static readonly Dictionary<string, string> WhyNot = new(StringComparer.Ordinal)
    {
        ["gif"] = "GIF pictures aren't supported. Use PNG, JPEG or WebP.",
        ["svg"] = "SVG pictures aren't supported. Use PNG, JPEG or WebP.",
        ["avif"] = "AVIF pictures aren't supported yet. Use PNG, JPEG or WebP.",
        ["heic"] = "HEIC pictures aren't supported yet. Use PNG, JPEG or WebP.",
        ["bmp"] = "BMP pictures aren't supported. Use PNG, JPEG or WebP.",
        ["tiff"] = "TIFF pictures aren't supported. Use PNG, JPEG or WebP.",
        ["ico"] = "Icon files aren't supported. Use PNG, JPEG or WebP.",
    };

    internal static string Mb(long bytes) => $"{Math.Round(bytes / (1024.0 * 1024) * 10, MidpointRounding.AwayFromZero) / 10} MB";

    /// <summary>What the bytes are, as sniff.ts names it (the server's MediaSniff for PNG, JPEG, WebP and GIF).</summary>
    internal static (string Kind, bool Animated) Sniff(byte[] b)
    {
        var sniffed = MediaSniff.Image(b);
        if (sniffed.Kind != "unknown") return (sniffed.Kind, sniffed.Animated);
        string Ascii(int at, int length) => at + length <= b.Length ? System.Text.Encoding.Latin1.GetString(b, at, length) : "";
        if (Ascii(0, 2) == "BM") return ("bmp", false);
        if (Ascii(0, 4) is "II*\0" or "MM\0*") return ("tiff", false);
        if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0) return ("ico", false);
        if (Ascii(4, 4) == "ftyp")
        {
            var brand = Ascii(8, 4);
            if (brand is "avif" or "avis") return ("avif", false);
            if (brand is "heic" or "heix" or "hevc" or "heim" or "heis" or "mif1" or "msf1") return ("heic", false);
        }
        var head = Ascii(0, Math.Min(b.Length, 256)).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
            return ("svg", false);
        return ("unknown", false);
    }

    /// <summary>checkUpload's verdict from the bytes alone: the format and size, or every problem. Nothing is decoded.</summary>
    internal static (string Kind, int W, int H, UploadProblem? Problem) Check(byte[] bytes)
    {
        if (bytes.Length == 0) return ("", 0, 0, new("empty", 422, "The file is empty."));
        if (bytes.Length > CreatorLimits.MaxInputBytes)
            return ("", 0, 0, new("too-large", 413, $"The file is {Mb(bytes.Length)}; the most allowed is {Mb(CreatorLimits.MaxInputBytes)}."));
        var (kind, animated) = Sniff(bytes);
        if (kind is not ("png" or "jpeg" or "webp"))
            return ("", 0, 0, new("unsupported", 415, WhyNot.GetValueOrDefault(kind, "This isn't a PNG, JPEG or WebP picture.")));
        if (animated) return (kind, 0, 0, new("animated", 422, "Animated pictures aren't supported. Use a still picture."));
        if (MediaSniff.Dimensions(bytes, kind) is not { } size) return (kind, 0, 0, new("damaged", 422, "The picture's size can't be read, so the file looks damaged."));
        if (size.W < 1 || size.H < 1) return (kind, 0, 0, new("damaged", 422, "The picture has no size."));
        if (size.W > CreatorLimits.MaxSide || size.H > CreatorLimits.MaxSide)
            return (kind, size.W, size.H, new("too-big", 422, $"The picture is {size.W} × {size.H}; each side can be at most {CreatorLimits.MaxSide} pixels."));
        if ((long)size.W * size.H > CreatorLimits.MaxPixels)
            return (kind, size.W, size.H, new("too-big", 422, $"The picture has {Math.Round((double)size.W * size.H / 1_000_000)} megapixels; the most allowed is {CreatorLimits.MaxPixels / 1_000_000}."));
        return (kind, size.W, size.H, null);
    }

}