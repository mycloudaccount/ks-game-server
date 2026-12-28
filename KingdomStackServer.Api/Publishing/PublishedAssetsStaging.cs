namespace KingdomStackServer.Api.Publishing;

// Staging the published copies of a world's pictures and sounds (#155, interface agreed with #166 on #153).
// Studio sends references, framings and rendition bodies; the client never sends a hash, a byte count or a type.
// The server reads each body's real type from its signature (never the claimed type or name), reads picture sizes
// from the header alone (nothing is decoded), hashes the bytes itself, then builds the canonical payload and checks
// the publish limits. Every problem comes back in one list; nothing is staged unless there are none.
//
// Sound duration and decoded size are the client's measurements (the server does not decode audio); they are bounded
// by the payload checks and the publish limits. Pure and unwired: no route, storage or publish change uses this yet.

public sealed record StageVariant(string? Key, string? Fit, AssetFocus? Focus, double W, double H, string? Body);

public sealed record StageImage(string? Library, string? Id, string? ContentHash, IReadOnlyList<StageVariant> Variants);

public sealed record StageSound(string? Id, string? ContentHash, double DecodedBytes, double DurationMs, IReadOnlyList<string?> Roles, string? Body);

/// <summary>What Studio sends to publish a world's assets: references and framings; bodies travel beside them by name.</summary>
public sealed record PublishedAssetRefs(string? WorldId, IReadOnlyList<StageImage> Images, IReadOnlyList<StageSound> Sounds);

/// <summary>The canonical text and hash with the bodies to store (keyed by their SHA-256), or every problem.</summary>
public sealed record StagedAssets(string? Text, string? AssetsHash, IReadOnlyList<string> Problems, IReadOnlyDictionary<string, byte[]> Bodies);

public static class PublishedAssetsStaging
{
    public static StagedAssets Stage(PublishedAssetRefs refs, IReadOnlyDictionary<string, byte[]> bodies)
    {
        var problems = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var staged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string Store(string name, byte[] body)
        {
            used.Add(name);
            var hash = PublishedAssets.Sha256Hex(body);
            staged[hash] = body;
            return hash;
        }

        var images = new List<AssetImage>();
        foreach (var image in refs.Images)
        {
            var label = $"image {image.Library ?? "undefined"}:{image.Id ?? "undefined"}";
            var variants = new List<AssetVariant>();
            foreach (var v in image.Variants)
            {
                var name = $"{label}: variant {Clip(v.Key ?? "undefined")}";
                if (v.Body is null || !bodies.TryGetValue(v.Body, out var body))
                {
                    problems.Add($"{name} has no body");
                    continue;
                }
                used.Add(v.Body);
                var sniffed = MediaSniff.Image(body);
                if (sniffed.Kind is not ("webp" or "png" or "jpeg"))
                {
                    problems.Add($"{name} is not a WebP, PNG or JPEG picture");
                    continue;
                }
                if (sniffed.Animated)
                {
                    problems.Add($"{name} is animated");
                    continue;
                }
                if (MediaSniff.Dimensions(body, sniffed.Kind) is not { } size)
                {
                    problems.Add($"{name} has an unreadable header");
                    continue;
                }
                if (size.W != v.W || size.H != v.H)
                {
                    problems.Add($"{name} is {size.W}×{size.H}, not the framed size");
                    continue;
                }
                variants.Add(new AssetVariant(v.Key, v.Fit, v.Focus, v.W, v.H, "image/" + sniffed.Kind, body.Length, Store(v.Body, body)));
            }
            images.Add(new AssetImage(image.Library, image.Id, image.ContentHash, variants));
        }

        var sounds = new List<AssetSound>();
        foreach (var s in refs.Sounds)
        {
            var name = $"sound {s.Id ?? "undefined"}";
            if (s.Body is null || !bodies.TryGetValue(s.Body, out var body))
            {
                problems.Add($"{name} has no body");
                continue;
            }
            used.Add(s.Body);
            if (MediaSniff.Sound(body) is not { } type)
            {
                problems.Add($"{name} is not an MP3, Ogg, WAV or MP4 sound");
                continue;
            }
            sounds.Add(new AssetSound(s.Id, s.ContentHash, type, body.Length, Store(s.Body, body), s.DecodedBytes, s.DurationMs, s.Roles));
        }

        foreach (var name in bodies.Keys.Where(name => !used.Contains(name)).OrderBy(name => name, StringComparer.Ordinal))
            problems.Add($"body {Clip(name)} isn't used by any picture or sound");

        var payload = PublishedAssets.Build(refs.WorldId, images, sounds);
        problems.AddRange(payload.Problems);
        problems.AddRange(PublishedAssets.CheckPublishLimits(payload.Images, payload.Sounds));
        return problems.Count > 0
            ? new StagedAssets(null, null, problems, new Dictionary<string, byte[]>())
            : new StagedAssets(payload.Text, payload.AssetsHash, problems, staged);
    }

    private static string Clip(string text) => text.Length > 120 ? text[..120] : text;
}

/// <summary>
/// What a body really is, from its bytes. Pictures follow Studio's imageLibrary/sniff.ts (signature, animation, header
/// size); malformed chunk walks count as animated so they are refused, never looped on.
/// </summary>
public static class MediaSniff
{
    public readonly record struct Sniffed(string Kind, bool Animated);

    private static bool StartsWith(byte[] b, ReadOnlySpan<byte> signature, int at = 0) =>
        b.Length >= at + signature.Length && b.AsSpan(at, signature.Length).SequenceEqual(signature);

    private static string Ascii(byte[] b, int at, int length) =>
        at < 0 || at >= b.Length ? "" : System.Text.Encoding.Latin1.GetString(b, at, Math.Min(length, b.Length - at));

    private static int U16Be(byte[] b, int at) => (b[at] << 8) | b[at + 1];
    private static long U32Be(byte[] b, int at) => ((long)b[at] << 24) | ((long)b[at + 1] << 16) | ((long)b[at + 2] << 8) | b[at + 3];
    private static int U24Le(byte[] b, int at) => b[at] | (b[at + 1] << 8) | (b[at + 2] << 16);
    private static long U32Le(byte[] b, int at) => b[at] | ((long)b[at + 1] << 8) | ((long)b[at + 2] << 16) | ((long)b[at + 3] << 24);

    public static Sniffed Image(byte[] b)
    {
        if (StartsWith(b, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return new("png", PngAnimated(b));
        if (StartsWith(b, [0xff, 0xd8, 0xff])) return new("jpeg", false);
        if (Ascii(b, 0, 4) == "RIFF" && Ascii(b, 8, 4) == "WEBP") return new("webp", WebpAnimated(b));
        if (Ascii(b, 0, 3) == "GIF") return new("gif", false);
        return new("unknown", false);
    }

    private static bool PngAnimated(byte[] b)
    {
        long at = 8;
        while (at + 8 <= b.Length)
        {
            var type = Ascii(b, (int)at + 4, 4);
            if (type == "acTL") return true;
            if (type is "IDAT" or "IEND") return false;
            at += 12 + U32Be(b, (int)at);
        }
        return false;
    }

    private static bool WebpAnimated(byte[] b)
    {
        if (Ascii(b, 12, 4) == "VP8X" && b.Length > 20 && (b[20] & 0x02) != 0) return true;
        long at = 12;
        while (at + 8 <= b.Length)
        {
            var type = Ascii(b, (int)at, 4);
            if (type is "ANIM" or "ANMF") return true;
            var size = U32Le(b, (int)at + 4);
            if (size > int.MaxValue) return true;
            at += 8 + size + (size & 1);
        }
        return false;
    }

    /// <summary>Pixel size from the header; null when it is truncated or malformed.</summary>
    public static (int W, int H)? Dimensions(byte[] b, string kind)
    {
        if (kind == "png")
        {
            if (b.Length < 24 || Ascii(b, 12, 4) != "IHDR") return null;
            var (w, h) = (U32Be(b, 16), U32Be(b, 20));
            return w > int.MaxValue || h > int.MaxValue ? null : ((int)w, (int)h);
        }
        if (kind == "jpeg")
        {
            var at = 2;
            while (at + 4 <= b.Length)
            {
                if (b[at] != 0xff) return null;
                var marker = b[at + 1];
                if (marker == 0xff) { at += 1; continue; }
                if (marker is 0xd8 or 0x01 || marker is >= 0xd0 and <= 0xd7) { at += 2; continue; }
                var length = U16Be(b, at + 2);
                if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xc8 or 0xcc))
                    return at + 9 > b.Length ? null : (U16Be(b, at + 7), U16Be(b, at + 5));
                if (length < 2) return null;
                at += 2 + length;
            }
            return null;
        }
        if (kind != "webp") return null;
        var chunk = Ascii(b, 12, 4);
        if (chunk == "VP8X" && b.Length >= 30) return (U24Le(b, 24) + 1, U24Le(b, 27) + 1);
        if (chunk == "VP8L" && b.Length >= 25 && b[20] == 0x2f)
        {
            var bits = U32Le(b, 21);
            return ((int)(bits & 0x3fff) + 1, (int)((bits >> 14) & 0x3fff) + 1);
        }
        if (chunk == "VP8 " && b.Length >= 30 && b[23] == 0x9d && b[24] == 0x01 && b[25] == 0x2a)
            return ((b[26] | (b[27] << 8)) & 0x3fff, (b[28] | (b[29] << 8)) & 0x3fff);
        return null;
    }

    /// <summary>The sound's real type from its signature: MP3 (ID3 tag or an MPEG audio frame, not AAC ADTS), Ogg, WAV or MP4 audio.</summary>
    public static string? Sound(byte[] b)
    {
        if (Ascii(b, 0, 3) == "ID3") return "audio/mpeg";
        if (b.Length >= 2 && b[0] == 0xff && (b[1] & 0xe0) == 0xe0 && (b[1] & 0x06) != 0) return "audio/mpeg";
        if (Ascii(b, 0, 4) == "OggS") return "audio/ogg";
        if (Ascii(b, 0, 4) == "RIFF" && Ascii(b, 8, 4) == "WAVE") return "audio/wav";
        if (Ascii(b, 4, 4) == "ftyp" && Ascii(b, 8, 4) is "M4A " or "M4B " or "mp42" or "mp41" or "isom") return "audio/mp4";
        return null;
    }
}
