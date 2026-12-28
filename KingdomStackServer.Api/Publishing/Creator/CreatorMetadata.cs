namespace KingdomStackServer.Api.Publishing.Creator;

// #155 (#71 review, codec security): the bundled SkiaSharp 4.159.0 links libexpat bbdb35e8, which has six open
// advisories (CVE-2026-137951, -137992, -139881, -141595, -141596, -154165), and there is no newer SkiaSharp. Skia
// feeds XML to expat only from XML it finds in its input: SVG (refused by the sniff) and XMP metadata in a picture
// (JPEG APP1 XMP and extended XMP, used for gain maps; PNG iTXt; WebP XMP chunks). So before Skia sees an upload, its
// container is rebuilt from an allowlist of the parts a still decode needs, and nothing that can carry XML is kept:
//   JPEG: SOI, the first JFIF APP0, the first Exif APP1 (orientation), ICC_PROFILE APP2, Adobe APP14, DQT, DHT, DAC,
//         DRI, SOF0-3/5-7/9-11/13-15, SOS with its entropy-coded data, EOI. Everything else (XMP, extended XMP, MPF,
//         other APPn, COM) and anything after EOI (appended gain-map images, motion-photo video) is dropped.
//   PNG:  IHDR, PLTE, tRNS, IDAT, IEND, gAMA, cHRM, sRGB, iCCP, sBIT, cICP, eXIf. Every other ancillary chunk (tEXt,
//         zTXt, iTXt, caBX, gain maps...) is dropped; an unknown critical chunk refuses the picture.
//   WebP: a simple VP8/VP8L file keeps its one image chunk; an extended file keeps VP8X (its XMP flag cleared), ICCP,
//         ALPH, VP8, VP8L and EXIF; XMP and unknown chunks are dropped.
// What is kept is then scanned: any XML marker in a kept metadata part refuses the picture (fail closed), as do more
// than 4096 parts, more than 2 MB of kept metadata, or framing that runs past the file. This walks container framing
// only: it never decodes pixels, and every length is checked against the bytes actually there.
internal static class CreatorMetadata
{
    internal const int MaxParts = 4096;
    internal const int MaxMetadataBytes = 2 * 1024 * 1024;

    private static UploadProblem Damaged => new("damaged", 422, "The picture couldn't be read completely, so the file looks damaged.");
    private static UploadProblem Unsupported(string what) => new("unsupported", 415, $"This picture carries {what} that can't be processed safely. Save it again without metadata and upload that.");

    /// <summary>The byte sequences that start XML (or a DTD). None may appear in any kept metadata part.</summary>
    private static readonly byte[][] XmlMarkers = [.. new[] { "<?xml", "<?xpacket", "<x:xmpmeta", "<rdf:", "<!DOCTYPE", "<!ENTITY", "<!ATTLIST", "<!ELEMENT", "xmlns" }.Select(System.Text.Encoding.ASCII.GetBytes)];

    internal static bool HasXml(ReadOnlySpan<byte> part)
    {
        foreach (var marker in XmlMarkers)
            if (part.IndexOf(marker) >= 0) return true;
        return false;
    }

    /// <summary>The upload with only allowlisted container parts, or why it is refused. Kind is the sniffed format.</summary>
    internal static (byte[]? Bytes, UploadProblem? Problem) Strip(byte[] bytes, string kind) => kind switch
    {
        "jpeg" => Jpeg(bytes),
        "png" => Png(bytes),
        "webp" => Webp(bytes),
        _ => (null, Unsupported("a format")),
    };

    private static bool StartsWith(ReadOnlySpan<byte> data, string ascii) =>
        data.Length >= ascii.Length && data[..ascii.Length].SequenceEqual(System.Text.Encoding.ASCII.GetBytes(ascii));

    // ---- JPEG ----

    private static bool IsSof(byte m) => m is >= 0xC0 and <= 0xCF && m is not (0xC4 or 0xC8 or 0xCC);

    private static (byte[]? Bytes, UploadProblem? Problem) Jpeg(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return (null, Damaged);
        var output = new MemoryStream(b.Length);
        output.Write([0xFF, 0xD8]);
        var at = 2;
        int parts = 0, metadata = 0;
        bool jfif = false, exif = false;
        while (true)
        {
            if (++parts > MaxParts) return (null, Unsupported("too many parts"));
            // A marker: 0xFF, any fill bytes, then the code.
            if (at >= b.Length || b[at] != 0xFF) return (null, Damaged);
            while (at < b.Length && b[at] == 0xFF) at++;
            if (at >= b.Length) return (null, Damaged);
            var m = b[at++];
            if (m == 0xD9) { output.Write([0xFF, 0xD9]); return (output.ToArray(), null); }
            if (m is 0x00 or 0x01 or (>= 0xD0 and <= 0xD8)) return (null, Damaged);
            if (at + 2 > b.Length) return (null, Damaged);
            var length = (b[at] << 8) | b[at + 1];
            if (length < 2 || at + length > b.Length) return (null, Damaged);
            var segment = b.AsSpan(at - 2, length + 2);
            var payload = b.AsSpan(at + 2, length - 2);
            at += length;
            var keep = m switch
            {
                0xE0 when !jfif && StartsWith(payload, "JFIF\0") => jfif = true,
                0xE1 when !exif && StartsWith(payload, "Exif\0\0") => exif = true,
                0xE2 => StartsWith(payload, "ICC_PROFILE\0"),
                0xEE => StartsWith(payload, "Adobe"),
                0xDB or 0xC4 or 0xCC or 0xDD or 0xDA => true,
                _ when IsSof(m) => true,
                >= 0xE0 and <= 0xEF or 0xFE => false,
                // Anything else (DNL, DHP, EXP, JPG extensions) isn't used by a still picture.
                _ => (bool?)null,
            };
            if (keep is null) return (null, Unsupported("an unusual structure"));
            if (keep == false) continue;
            if (m is >= 0xE0 and <= 0xEF)
            {
                if ((metadata += payload.Length) > MaxMetadataBytes) return (null, Unsupported("too much metadata"));
                if (HasXml(payload)) return (null, Unsupported("XML metadata"));
            }
            output.Write(segment);
            if (m != 0xDA) continue;
            // Entropy-coded data runs to the next marker that isn't a stuffed 0x00, a restart or fill.
            var start = at;
            while (true)
            {
                var ff = b.AsSpan(at).IndexOf((byte)0xFF);
                if (ff < 0) return (null, Damaged);
                at += ff;
                var next = at + 1;
                while (next < b.Length && b[next] == 0xFF) next++;
                if (next >= b.Length) return (null, Damaged);
                if (b[next] == 0x00 || b[next] is >= 0xD0 and <= 0xD7) { at = next + 1; continue; }
                break;
            }
            output.Write(b.AsSpan(start, at - start));
        }
    }

    // ---- PNG ----

    private static readonly HashSet<string> PngKept = new(StringComparer.Ordinal) { "IHDR", "PLTE", "tRNS", "IDAT", "IEND", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "cICP", "eXIf" };
    private static readonly HashSet<string> PngMetadata = new(StringComparer.Ordinal) { "iCCP", "eXIf" };

    private static (byte[]? Bytes, UploadProblem? Problem) Png(byte[] b)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (b.Length < 8 || !b.AsSpan(0, 8).SequenceEqual(signature)) return (null, Damaged);
        var output = new MemoryStream(b.Length);
        output.Write(signature);
        var at = 8;
        int parts = 0, metadata = 0;
        while (true)
        {
            if (++parts > MaxParts * 16) return (null, Unsupported("too many parts"));
            if (at + 12 > b.Length) return (null, Damaged);
            var length = (long)((uint)b[at] << 24 | (uint)b[at + 1] << 16 | (uint)b[at + 2] << 8 | b[at + 3]);
            if (length > int.MaxValue || at + 12 + length > b.Length) return (null, Damaged);
            var type = System.Text.Encoding.Latin1.GetString(b, at + 4, 4);
            if (!type.All(char.IsAsciiLetter)) return (null, Damaged);
            var chunk = b.AsSpan(at, (int)(12 + length));
            var data = b.AsSpan(at + 8, (int)length);
            at += (int)(12 + length);
            if (!PngKept.Contains(type))
            {
                // Uppercase first letter: a critical chunk the decoder would need; not one a still picture uses.
                if (char.IsAsciiLetterUpper(type[0])) return (null, Unsupported("an unusual structure"));
                continue;
            }
            if (PngMetadata.Contains(type))
            {
                if ((metadata += data.Length) > MaxMetadataBytes) return (null, Unsupported("too much metadata"));
                if (HasXml(data)) return (null, Unsupported("XML metadata"));
            }
            output.Write(chunk);
            if (type == "IEND") return (output.ToArray(), null);
        }
    }

    // ---- WebP ----

    private static readonly HashSet<string> WebpKept = new(StringComparer.Ordinal) { "VP8X", "ICCP", "ALPH", "VP8 ", "VP8L", "EXIF" };

    private static (byte[]? Bytes, UploadProblem? Problem) Webp(byte[] b)
    {
        if (b.Length < 20 || !StartsWith(b, "RIFF") || !StartsWith(b.AsSpan(8), "WEBP")) return (null, Damaged);
        var riff = (long)BitConverter.ToUInt32(b, 4);
        if (riff < 12 || riff + 8 > b.Length) return (null, Damaged);
        var end = (int)(riff + 8);
        var kept = new List<(string Type, int At, int Length)>();
        var at = 12;
        int parts = 0, metadata = 0;
        while (at < end)
        {
            if (++parts > MaxParts) return (null, Unsupported("too many parts"));
            if (at + 8 > end) return (null, Damaged);
            var type = System.Text.Encoding.Latin1.GetString(b, at, 4);
            var size = (long)BitConverter.ToUInt32(b, at + 4);
            var padded = size + (size & 1);
            if (at + 8 + size > end) return (null, Damaged);
            if (type is "ANIM" or "ANMF") return (null, new("animated", 422, "Animated pictures aren't supported. Use a still picture."));
            if (WebpKept.Contains(type))
            {
                if (type is "ICCP" or "EXIF")
                {
                    if ((metadata += (int)size) > MaxMetadataBytes) return (null, Unsupported("too much metadata"));
                    if (HasXml(b.AsSpan(at + 8, (int)size))) return (null, Unsupported("XML metadata"));
                }
                kept.Add((type, at, (int)Math.Min(8 + padded, end - at)));
            }
            at += (int)Math.Min(8 + padded, end - at);
        }
        if (kept.Count == 0 || kept.Count(k => k.Type is "VP8 " or "VP8L") != 1) return (null, Damaged);
        var extended = kept[0].Type == "VP8X";
        if (!extended && kept.Count != 1) return (null, Damaged);
        var output = new MemoryStream(b.Length);
        output.Write("RIFF"u8);
        output.Write(new byte[4]);
        output.Write("WEBP"u8);
        foreach (var (type, chunkAt, length) in kept)
        {
            var chunk = b.AsSpan(chunkAt, length).ToArray();
            // The extended header must no longer claim XMP (bit 2 of its flags byte).
            if (type == "VP8X" && chunk.Length > 8) chunk[8] &= 0xFB;
            output.Write(chunk);
        }
        var result = output.ToArray();
        BitConverter.GetBytes((uint)(result.Length - 8)).CopyTo(result, 4);
        return (result, null);
    }
}
