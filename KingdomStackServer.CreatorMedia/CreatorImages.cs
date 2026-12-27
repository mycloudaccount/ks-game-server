using KingdomStackServer.Api.Publishing;
using SkiaSharp;

namespace KingdomStackServer.CreatorMedia;

// #155 batch 12: how an uploaded creator picture becomes a stored master, a thumbnail and per-use variants. The limits
// and messages are Patches' Image Library model (ks-game-editor apps/studio/src/models/imageLibrary: types.ts
// IMAGE_LIMITS, validate.ts checkUpload, sniff.ts). The decoder is Skia (SkiaSharp), never the curated-only parsers.
// Every limit is checked from the header before anything is decoded, the decode is into a buffer of exactly the
// checked size, and anything Skia can't decode completely is refused. The original is never kept: the master is a
// lossless WebP re-encode (orientation applied, sRGB, alpha kept, metadata gone), scaled down to a 4096 long side.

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

internal static class CreatorImages
{
    /// <summary>At most this many decodes or renders at once; a 40 MP picture needs 160 MB while it is decoded.</summary>
    internal const int MaxConcurrent = 2;

    private static readonly SemaphoreSlim Slots = new(MaxConcurrent, MaxConcurrent);
    internal static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(30);

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static readonly Dictionary<string, string> WhyNot = new(StringComparer.Ordinal)
    {
        ["gif"] = "GIF pictures aren't supported. Use PNG, JPEG or WebP.",
        ["svg"] = "SVG pictures aren't supported. Use PNG, JPEG or WebP.",
        ["avif"] = "AVIF pictures aren't supported yet. Use PNG, JPEG or WebP.",
        ["heic"] = "HEIC pictures aren't supported yet. Use PNG, JPEG or WebP.",
        ["bmp"] = "BMP pictures aren't supported. Use PNG, JPEG or WebP.",
        ["tiff"] = "TIFF pictures aren't supported. Use PNG, JPEG or WebP.",
        ["ico"] = "Icon files aren't supported. Use PNG, JPEG or WebP.",
    };

    private static string Mb(long bytes) => $"{Math.Round(bytes / (1024.0 * 1024) * 10, MidpointRounding.AwayFromZero) / 10} MB";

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

    private static UploadProblem Damaged => new("damaged", 422, "The picture couldn't be read completely, so the file looks damaged.");
    private static UploadProblem Busy => new("busy", 503, "Pictures are being processed right now. Try again in a moment.");
    private static UploadProblem Unavailable => new("unavailable", 503, "The picture couldn't be processed right now. Try again later.");

    /// <summary>
    /// The normalized master and thumbnail for an upload, or why it is refused. Deterministic: the same bytes always
    /// give the same master, hash and thumbnail.
    /// </summary>
    internal static (NormalizedImage? Image, UploadProblem? Problem) Normalize(byte[] bytes)
    {
        var (kind, w, h, problem) = Check(bytes);
        if (problem is not null) return (null, problem);
        if (!Slots.Wait(SlotWait)) return (null, Busy);
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(bytes, writable: false), out var created);
            if (codec is null || created != SKCodecResult.Success) return (null, Damaged);
            var format = codec.EncodedFormat switch { SKEncodedImageFormat.Png => "png", SKEncodedImageFormat.Jpeg => "jpeg", SKEncodedImageFormat.Webp => "webp", _ => "other" };
            // Skia must agree with the header the limits were checked on, or the limits mean nothing.
            if (format != kind || codec.Info.Width != w || codec.Info.Height != h) return (null, Damaged);
            if (codec.FrameCount > 1) return (null, new("animated", 422, "Animated pictures aren't supported. Use a still picture."));
            var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
            var pixels = new byte[(long)w * h * 4];
            unsafe
            {
                fixed (byte* p = pixels)
                    if (codec.GetPixels(info, (IntPtr)p) != SKCodecResult.Success) return (null, Damaged);
            }
            var (ow, oh, oriented) = Orient(pixels, w, h, codec.EncodedOrigin);
            pixels = oriented;
            var (mw, mh, scaled) = CuratedRenditions.MasterSize(ow, oh);
            var master = scaled ? Scale(oriented, ow, oh, mw, mh) : oriented;
            oriented = pixels = null!;
            var masterBytes = EncodeLossless(master, mw, mh);
            var thumbnail = Render(master, mw, mh, "contain", null, null, CreatorLimits.ThumbW, CreatorLimits.ThumbH, CreatorLimits.ThumbQuality, atLeastOne: true);
            return (new NormalizedImage(masterBytes, mw, mh, PublishedAssets.Sha256Hex(masterBytes), scaled, thumbnail), null);
        }
        catch (SkiaFailed) { return (null, Unavailable); }
        finally { Slots.Release(); }
    }

    /// <summary>The master's pixels (RGBA, unpremultiplied), decoded from its stored lossless WebP.</summary>
    internal static (byte[] Rgba, int W, int H)? DecodeMaster(byte[] master)
    {
        using var codec = SKCodec.Create(new MemoryStream(master, writable: false), out var created);
        if (codec is null || created != SKCodecResult.Success || codec.EncodedFormat != SKEncodedImageFormat.Webp) return null;
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if (w > CreatorLimits.MasterLongSide || h > CreatorLimits.MasterLongSide) return null;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
        var pixels = new byte[(long)w * h * 4];
        unsafe
        {
            fixed (byte* p = pixels)
                if (codec.GetPixels(info, (IntPtr)p) != SKCodecResult.Success) return null;
        }
        return (pixels, w, h);
    }

    /// <summary>
    /// The variant for one framing of a master: planRenditions geometry (the same port the curated library uses),
    /// drawn over black at 1600x900, as WebP. Null when the framing isn't one a publish accepts.
    /// </summary>
    internal static (RenderedVariant? Variant, UploadProblem? Problem) Variant(byte[] master, string contentHash, string? fit, double? focusX, double? focusY)
    {
        if (PublishedAssetsSources.Framing(fit, focusX, focusY, out _, out _) is not { } framing)
            return (null, new("bad-framing", 422, "The framing isn't valid: cover with a focus between 0 and 1, or contain."));
        var key = $"v1:{contentHash}{framing}";
        var (canonicalFit, x, y) = CuratedRenditions.FramingOf(key, contentHash)!.Value;
        if (!Slots.Wait(SlotWait)) return (null, Busy);
        try
        {
            if (DecodeMaster(master) is not { } decoded) return (null, Damaged);
            var bytes = Render(decoded.Rgba, decoded.W, decoded.H, canonicalFit, x, y, PublishedAssetsSources.OutW, PublishedAssetsSources.OutH, CreatorLimits.VariantQuality);
            return (new RenderedVariant(key, canonicalFit, x, y, bytes, PublishedAssets.Sha256Hex(bytes)), null);
        }
        catch (EmptyFraming) { return (null, new("bad-framing", 422, "This picture is too thin to show with this framing. Try cover instead.")); }
        catch (SkiaFailed) { return (null, Unavailable); }
        finally { Slots.Release(); }
    }

    /// <summary>EXIF orientation applied by exact pixel moves (no resampling).</summary>
    internal static (int W, int H, byte[] Rgba) Orient(byte[] src, int w, int h, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or (SKEncodedOrigin)0) return (w, h, src);
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (ow, oh) = swap ? (h, w) : (w, h);
        var dst = new byte[src.Length];
        for (var y = 0; y < oh; y++)
            for (var x = 0; x < ow; x++)
            {
                var (sx, sy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (w - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, h - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (y, h - 1 - x),
                    SKEncodedOrigin.RightBottom => (w - 1 - y, h - 1 - x),
                    SKEncodedOrigin.LeftBottom => (w - 1 - y, x),
                    _ => (x, y),
                };
                Buffer.BlockCopy(src, (sy * w + sx) * 4, dst, (y * ow + x) * 4, 4);
            }
        return (ow, oh, dst);
    }

    /// <summary>A Skia call that returned nothing (no surface, no encoder output, no pixels): refused, never a partial record.</summary>
    internal sealed class SkiaFailed(string what) : Exception($"Skia could not {what}.");

    // Pixels are converted to sRGB once, when decoded. After that they are untagged (which browsers read as sRGB), so
    // drawing doesn't convert again and encoding writes no colour profile: the output holds image data only.
    private static SKImageInfo Unpremul(int w, int h) => new(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);

    /// <summary>Runs `use` with an image over the pixels in place (no copy); the pixels stay pinned only while it runs.</summary>
    private static T WithImage<T>(byte[] rgba, int w, int h, Func<SKImage, T> use)
    {
        unsafe
        {
            fixed (byte* p = rgba)
            {
                using var pixmap = new SKPixmap(Unpremul(w, h), (IntPtr)p, w * 4);
                using var image = SKImage.FromPixels(pixmap) ?? throw new SkiaFailed("wrap the pixels");
                return use(image);
            }
        }
    }

    private static byte[] Scale(byte[] rgba, int w, int h, int tw, int th) => WithImage(rgba, w, h, source =>
    {
        var info = new SKImageInfo(tw, th, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info) ?? throw new SkiaFailed($"make a {tw}x{th} surface");
        surface.Canvas.Clear(SKColors.Transparent);
        using (var paint = new SKPaint { BlendMode = SKBlendMode.Src })
            surface.Canvas.DrawImage(source, new SKRect(0, 0, w, h), new SKRect(0, 0, tw, th), Sampling, paint);
        var result = new byte[(long)tw * th * 4];
        unsafe
        {
            fixed (byte* p = result)
                if (!surface.ReadPixels(Unpremul(tw, th), (IntPtr)p, tw * 4, 0, 0)) throw new SkiaFailed("read the scaled pixels");
        }
        return result;
    });

    private static byte[] EncodeLossless(byte[] rgba, int w, int h)
    {
        unsafe
        {
            fixed (byte* p = rgba)
            {
                using var pixmap = new SKPixmap(Unpremul(w, h), (IntPtr)p, w * 4);
                using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100)) ?? throw new SkiaFailed("encode the master");
                return data.ToArray();
            }
        }
    }

    /// <summary>
    /// planRenditions for an output size, drawn over opaque black, encoded as lossy WebP. `atLeastOne` keeps a
    /// destination of at least one pixel (the thumbnail of an extremely thin picture); a variant never gets it, because
    /// its geometry must be exactly planRenditions'.
    /// </summary>
    private static byte[] Render(byte[] rgba, int w, int h, string fit, double? x, double? y, int outW, int outH, int quality, bool atLeastOne = false)
    {
        var plan = CuratedRenditions.Plan(w, h, fit, x, y, outW, outH);
        var (s, d) = (plan.Source, plan.Dest);
        if (atLeastOne) d = d with { W = Math.Max(1, d.W), H = Math.Max(1, d.H) };
        if (s.W < 1 || s.H < 1 || d.W < 1 || d.H < 1) throw new EmptyFraming();
        return WithImage(rgba, w, h, source =>
        {
            var info = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info) ?? throw new SkiaFailed($"make a {outW}x{outH} surface");
            surface.Canvas.Clear(SKColors.Black);
            surface.Canvas.DrawImage(source, new SKRect(s.X, s.Y, s.X + s.W, s.Y + s.H), new SKRect(d.X, d.Y, d.X + d.W, d.Y + d.H), Sampling);
            using var snapshot = surface.Snapshot() ?? throw new SkiaFailed("snapshot the render");
            using var pixmap = snapshot.PeekPixels() ?? throw new SkiaFailed("read the render");
            using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality)) ?? throw new SkiaFailed("encode the render");
            return data.ToArray();
        });
    }

    /// <summary>A framing whose source or destination rectangle would be empty (an extremely thin picture).</summary>
    internal sealed class EmptyFraming : Exception;
}