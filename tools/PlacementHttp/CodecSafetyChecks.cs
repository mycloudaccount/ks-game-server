using System.Text;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.CreatorMedia;
// #155 (#71 review, codec security): SkiaSharp 4.159.0 (the newest on NuGet) links libexpat bbdb35e8 with six open
// advisories, and upstream Skia's own expat pin is older still. Uploads therefore reach Skia only after CreatorMetadata
// has rebuilt their container from an allowlist that keeps nothing able to carry XML, and refuses any XML marker in
// what it keeps. These checks prove it on hostile files, prove decoding is unchanged for every fixture, and fuzz the
// framing walker. Offline. Run: dotnet run -c Release --project tools/PlacementHttp -- --codec-safety
internal static class CodecSafetyChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS codec {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL codec: " + text); }
    private static byte[] A(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] JpegSegment(byte marker, byte[] payload)
    {
        var length = payload.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)length, .. payload];
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        var typeBytes = A(type);
        var crc = Crc32([.. typeBytes, .. data]);
        return [(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, .. typeBytes, .. data, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1; }
        return ~crc;
    }

    private static byte[] WebpChunk(string type, byte[] data) =>
        [.. A(type), .. BitConverter.GetBytes((uint)data.Length), .. data, .. (data.Length % 2 == 1 ? new byte[] { 0 } : [])];

    /// <summary>XMP whose DTD is the shape of the advisories: duplicate ATTLISTs, many #IMPLIED attributes, entities.</summary>
    private static byte[] HostileXmp(int bytes)
    {
        var text = new StringBuilder("http://ns.adobe.com/xap/1.0/\0<?xpacket begin='' id='W5M0MpCehiHzreSzNTczkc9d'?><!DOCTYPE x:xmpmeta [<!ENTITY e 'eeee'>");
        for (var i = 0; text.Length < bytes - 200; i++) text.Append($"<!ATTLIST e a{i} CDATA #IMPLIED><!ATTLIST e a{i} CDATA #IMPLIED>");
        text.Append("]><x:xmpmeta xmlns:x='adobe:ns:meta/'><e/>&e;</x:xmpmeta><?xpacket end='w'?>");
        return Encoding.Latin1.GetBytes(text.ToString());
    }

    private static List<byte> JpegMarkers(byte[] b)
    {
        // The markers of a stripped file, in order (entropy data skipped), for the allowlist assertion.
        var markers = new List<byte>();
        var at = 2;
        while (at + 1 < b.Length)
        {
            while (b[at] == 0xFF && b[at + 1] == 0xFF) at++;
            var m = b[at + 1];
            markers.Add(m);
            if (m == 0xD9) break;
            var length = (b[at + 2] << 8) | b[at + 3];
            at += 2 + length;
            if (m != 0xDA) continue;
            while (!(b[at] == 0xFF && b[at + 1] != 0x00 && b[at + 1] is not (>= 0xD0 and <= 0xD7))) at++;
        }
        return markers;
    }

    internal static void Run()
    {
        var pipeline = new SkiaCreatorPipeline();
        string Hash(byte[] bytes) => pipeline.Normalize(bytes) is { Image: { } image } ? image.ContentHash : "refused: " + pipeline.Normalize(bytes).Problem!.Code;
        var seen = new List<byte[]>();
        CreatorImages.BeforeDecode = bytes => { lock (seen) seen.Add(bytes); };
        try
        {
            Jpeg(Hash, seen);
            Png(Hash, seen);
            Webp(Hash, seen);
            Fixtures(Hash, seen);
        }
        finally { CreatorImages.BeforeDecode = null; }
        Bounds();
        Fuzz();
        Console.WriteLine($"CODEC SAFETY ALL PASS ({passed})");
    }

    private static void Jpeg(Func<byte[], string> hash, List<byte[]> seen)
    {
        foreach (var name in new[] { "baseline.jpg", "progressive.jpg", "orientation-6.jpg", "metadata.jpg" })
        {
            var clean = Batch14Checks.Fixture(name);
            // XMP (with a hostile DTD), extended XMP, MPF, Photoshop and a comment, all XML-bearing; then, after EOI,
            // a gain-map-like second JPEG with its own XMP and a motion-photo video box.
            byte[] hostile =
            [
                0xFF, 0xD8,
                .. JpegSegment(0xE1, HostileXmp(60_000)),
                .. JpegSegment(0xE1, [.. A("http://ns.adobe.com/xmp/extension/\0"), .. A("0123456789ABCDEF0123456789ABCDEF"), 0, 0, 0, 64, 0, 0, 0, 0, .. A("<x:xmpmeta xmlns:x='adobe:ns:meta/'><!DOCTYPE a>")]),
                .. JpegSegment(0xE2, [.. A("MPF\0"), .. A("<?xml version='1.0'?>")]),
                .. JpegSegment(0xED, [.. A("Photoshop 3.0\0"), .. A("<?xpacket begin=''?>")]),
                .. JpegSegment(0xFE, A("<!ENTITY lol 'lol'>")),
                .. clean[2..],
                0xFF, 0xD8, .. JpegSegment(0xE1, HostileXmp(2000)), 0xFF, 0xD9,
                .. A("\0\0\0\u0018ftypmp42<?xml?>"),
            ];
            var (stripped, problem) = CreatorMetadata.Strip(hostile, "jpeg");
            Require(stripped is not null && problem is null, $"{name}: the hostile copy is accepted after stripping ({problem?.Code})");
            Require(!CreatorMetadata.HasXml(stripped), $"{name}: no XML marker anywhere in what is kept");
            var markers = JpegMarkers(stripped);
            Require(markers.All(m => m is 0xE0 or 0xE1 or 0xE2 or 0xEE or 0xDB or 0xC4 or 0xCC or 0xDD or 0xDA or 0xD9 or (>= 0xC0 and <= 0xCF)) && markers[^1] == 0xD9 && markers.Count(m => m == 0xD9) == 1,
                $"{name}: only allowlisted markers remain, one EOI, nothing after it ({string.Join(" ", markers.Select(m => m.ToString("X2")))})");
            Require(stripped.AsSpan().SequenceEqual(CreatorMetadata.Strip(clean, "jpeg").Bytes!), $"{name}: the stripped hostile copy is byte-identical to the stripped clean file");
            lock (seen) seen.Clear();
            var expected = hash(clean);
            Require(!expected.StartsWith("refused", StringComparison.Ordinal) && hash(hostile) == expected, $"{name}: the hostile copy normalizes to exactly the clean file's master ({expected[..12]})");
            lock (seen) Require(seen.Count == 2 && seen.All(s => !CreatorMetadata.HasXml(s)), $"{name}: Skia was handed no XML in either decode");
        }
        var o6 = CreatorMetadata.Strip(Batch14Checks.Fixture("orientation-6.jpg"), "jpeg").Bytes!;
        Require(o6.AsSpan().IndexOf(A("Exif\0\0")) > 0, "the Exif segment (orientation) is kept");
        // XML inside a kept part refuses the picture.
        var baseline = Batch14Checks.Fixture("baseline.jpg");
        byte[] exifXml = [0xFF, 0xD8, .. JpegSegment(0xE1, [.. A("Exif\0\0II*\0"), .. A("<x:xmpmeta>")]), .. baseline[2..]];
        byte[] iccXml = [0xFF, 0xD8, .. JpegSegment(0xE2, [.. A("ICC_PROFILE\0"), 1, 1, .. A("<!DOCTYPE p>")]), .. baseline[2..]];
        Require(CreatorMetadata.Strip(exifXml, "jpeg").Problem is { Code: "unsupported" } && CreatorMetadata.Strip(iccXml, "jpeg").Problem is { Code: "unsupported" }, "XML inside a kept Exif or ICC segment refuses the picture (fail closed)");
        Pass("JPEG: hostile XMP (a DTD shaped like the libexpat advisories), extended XMP, MPF, Photoshop and comment segments, and a gain-map JPEG and video appended after EOI, are all dropped: for baseline, progressive, EXIF-6 and metadata fixtures the stripped hostile copy is byte-identical to the stripped clean file, normalizes to the same master, and Skia is handed no XML; Exif is kept; XML inside a kept Exif or ICC segment refuses the picture");
    }

    private static void Png(Func<byte[], string> hash, List<byte[]> seen)
    {
        foreach (var name in new[] { "rgb.png", "rgba.png", "grey.png", "palette.png", "tall.png" })
        {
            var clean = Batch14Checks.Fixture(name);
            var iend = clean.AsSpan().LastIndexOf(A("IEND")) - 4;
            byte[] hostile =
            [
                .. clean[..iend],
                .. PngChunk("iTXt", [.. A("XML:com.adobe.xmp\0\0\0\0\0"), .. HostileXmp(30_000)]),
                .. PngChunk("tEXt", A("Comment\0<?xml version='1.0'?>")),
                .. PngChunk("zTXt", A("Raw profile\0\0xxxx")),
                .. PngChunk("caBX", A("jumb<?xml?>")),
                .. PngChunk("gmAP", A("<x:xmpmeta/>")),
                .. clean[iend..],
                .. A("<?xml trailing?>"),
            ];
            var (stripped, problem) = CreatorMetadata.Strip(hostile, "png");
            Require(stripped is not null && !CreatorMetadata.HasXml(stripped) && stripped.AsSpan().SequenceEqual(CreatorMetadata.Strip(clean, "png").Bytes!), $"{name}: text, XMP, C2PA and gain-map chunks and trailing data are dropped ({problem?.Code})");
            lock (seen) seen.Clear();
            Require(hash(hostile) == hash(clean), $"{name}: the hostile copy normalizes to the clean file's master");
            lock (seen) Require(seen.All(s => !CreatorMetadata.HasXml(s)), $"{name}: Skia was handed no XML");
        }
        var rgb = Batch14Checks.Fixture("rgb.png");
        var at = rgb.AsSpan().LastIndexOf(A("IEND")) - 4;
        Require(CreatorMetadata.Strip([.. rgb[..at], .. PngChunk("eXIf", A("II*\0<rdf:RDF>")), .. rgb[at..]], "png").Problem is { Code: "unsupported" }, "XML inside a kept eXIf chunk refuses the picture");
        Require(CreatorMetadata.Strip([.. rgb[..at], .. PngChunk("ABCD", [1, 2, 3]), .. rgb[at..]], "png").Problem is { Code: "unsupported" }, "an unknown critical chunk refuses the picture");
        Pass("PNG: iTXt XMP (hostile DTD), tEXt, zTXt, caBX, gain-map chunks and data after IEND are dropped; for 5 fixtures the stripped hostile copy is byte-identical to the stripped clean file and normalizes to the same master, and Skia is handed no XML; XML in a kept eXIf chunk, or an unknown critical chunk, refuses the picture");
    }

    private static void Webp(Func<byte[], string> hash, List<byte[]> seen)
    {
        foreach (var name in new[] { "lossless-alpha.webp", "lossy.webp" })
        {
            var simple = Batch14Checks.Fixture(name);
            var image = simple[12..];
            var (w, h) = MediaSniff.Dimensions(simple, "webp")!.Value;
            // An extended file claiming EXIF and XMP: VP8X, the image, an EXIF chunk and a hostile XMP chunk.
            byte[] vp8x = [(byte)(name.Contains("alpha") ? 0x1C : 0x0C), 0, 0, 0, (byte)(w - 1), (byte)((w - 1) >> 8), (byte)((w - 1) >> 16), (byte)(h - 1), (byte)((h - 1) >> 8), (byte)((h - 1) >> 16)];
            byte[] body = [.. A("WEBP"), .. WebpChunk("VP8X", vp8x), .. image, .. WebpChunk("EXIF", A("II*\0\u0008\0\0\0\0\0")), .. WebpChunk("XMP ", HostileXmp(20_000)), .. WebpChunk("JUNK", A("<?xml?>"))];
            byte[] extended = [.. A("RIFF"), .. BitConverter.GetBytes((uint)body.Length), .. body];
            Require(!hash(extended).StartsWith("refused", StringComparison.Ordinal), $"{name}: the extended copy is a picture Skia decodes");
            var (stripped, problem) = CreatorMetadata.Strip(extended, "webp");
            Require(stripped is not null && !CreatorMetadata.HasXml(stripped) && stripped.AsSpan().IndexOf(A("XMP ")) < 0 && (stripped[20] & 0x04) == 0 && BitConverter.ToUInt32(stripped, 4) == stripped.Length - 8,
                $"{name}: the XMP and unknown chunks are dropped, the XMP flag cleared and the RIFF size rewritten ({problem?.Code})");
            lock (seen) seen.Clear();
            Require(hash(extended) == hash(simple), $"{name}: it normalizes to the simple file's master");
            lock (seen) Require(seen.All(s => !CreatorMetadata.HasXml(s)), $"{name}: Skia was handed no XML");
            byte[] xmlExif = [.. A("RIFF"), 0, 0, 0, 0, .. A("WEBP"), .. WebpChunk("VP8X", vp8x), .. image, .. WebpChunk("EXIF", A("II*\0<x:xmpmeta>"))];
            BitConverter.GetBytes((uint)(xmlExif.Length - 8)).CopyTo(xmlExif, 4);
            Require(CreatorMetadata.Strip(xmlExif, "webp").Problem is { Code: "unsupported" }, $"{name}: XML inside a kept EXIF chunk refuses the picture");
        }
        Pass("WebP: in extended copies of the lossless and lossy fixtures, the hostile XMP chunk and an unknown chunk are dropped, the VP8X XMP flag is cleared and the RIFF size rewritten; each normalizes to the simple file's master and Skia is handed no XML; XML inside a kept EXIF chunk refuses the picture");
    }

    private static void Fixtures(Func<byte[], string> hash, List<byte[]> seen)
    {
        // Every fixture: the strip changes no accepted picture's master, and refusals keep their code.
        var cases = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Batch14Checks.FixtureDir, "manifest.json")))!["cases"]!.AsArray();
        var checkedCount = 0;
        foreach (var c in cases)
        {
            var file = c!["file"]!.GetValue<string>();
            var bytes = Batch14Checks.Fixture(file);
            var (kind, _) = CreatorChecks.Sniff(bytes);
            if (kind is not ("png" or "jpeg" or "webp")) continue;
            var expect = c["expect"]!.GetValue<string>();
            var result = hash(bytes);
            if (expect == "ready") Require(!result.StartsWith("refused", StringComparison.Ordinal), $"{file} is still accepted ({result})");
            else Require(result.StartsWith("refused", StringComparison.Ordinal), $"{file} is still refused ({result})");
            checkedCount++;
        }
        lock (seen) Require(seen.All(s => !CreatorMetadata.HasXml(s)), "no fixture handed Skia any XML");
        Pass($"every PNG, JPEG and WebP fixture in the creator manifest ({checkedCount}) keeps its verdict; the pixel-exact fixture matrix is batch 12 (unchanged, 10/10)");
    }

    private static void Bounds()
    {
        var baseline = Batch14Checks.Fixture("baseline.jpg");
        var many = new List<byte> { 0xFF, 0xD8 };
        for (var i = 0; i < CreatorMetadata.MaxParts + 1; i++) many.AddRange(JpegSegment(0xFE, [1]));
        many.AddRange(baseline[2..]);
        Require(CreatorMetadata.Strip([.. many], "jpeg").Problem is { Code: "unsupported" }, "more than 4096 parts refuses the picture");
        var icc = new List<byte> { 0xFF, 0xD8 };
        for (var i = 0; i < 40; i++) icc.AddRange(JpegSegment(0xE2, [.. A("ICC_PROFILE\0"), (byte)(i + 1), 40, .. new byte[60_000]]));
        icc.AddRange(baseline[2..]);
        Require(CreatorMetadata.Strip([.. icc], "jpeg").Problem is { Code: "unsupported" }, "more than 2 MB of kept metadata refuses the picture");
        byte[] overrun = [0xFF, 0xD8, 0xFF, 0xE1, 0xFF, 0xF0, .. A("Exif")];
        Require(CreatorMetadata.Strip(overrun, "jpeg").Problem is { Code: "damaged" }, "a segment length past the end is damaged");
        Require(CreatorMetadata.Strip(baseline[..^2], "jpeg").Problem is { Code: "damaged" }, "a JPEG without EOI is damaged");
        var png = Batch14Checks.Fixture("rgb.png");
        Require(CreatorMetadata.Strip(png[..^12], "png").Problem is { Code: "damaged" }, "a PNG without IEND is damaged");
        var webp = Batch14Checks.Fixture("lossy.webp");
        var lying = (byte[])webp.Clone();
        BitConverter.GetBytes((uint)(webp.Length + 100)).CopyTo(lying, 4);
        Require(CreatorMetadata.Strip(lying, "webp").Problem is { Code: "damaged" } && CreatorMetadata.Strip(Batch14Checks.Fixture("anim.webp"), "webp").Problem is { Code: "animated" }, "a RIFF size past the end is damaged, and an animated WebP is refused");
        Pass("bounds: more than 4096 parts, more than 2 MB of kept metadata, a length past the end, a JPEG without EOI, a PNG without IEND and a RIFF size past the end are refused; an animated WebP stays refused");
    }

    private static void Fuzz()
    {
        var random = new Random(155);
        var runs = 0;
        var outcomes = new Dictionary<string, int>();
        foreach (var (name, kind) in new[] { ("baseline.jpg", "jpeg"), ("progressive.jpg", "jpeg"), ("orientation-6.jpg", "jpeg"), ("rgba.png", "png"), ("palette.png", "png"), ("lossy.webp", "webp"), ("lossless-alpha.webp", "webp") })
        {
            var source = Batch14Checks.Fixture(name);
            for (var i = 0; i < 2000; i++)
            {
                var bytes = (byte[])source.Clone();
                switch (random.Next(4))
                {
                    case 0: for (var k = random.Next(1, 9); k > 0; k--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256); break;
                    case 1: bytes = bytes[..random.Next(1, bytes.Length)]; break;
                    case 2: { var at = random.Next(bytes.Length); var junk = new byte[random.Next(1, 64)]; random.NextBytes(junk); bytes = [.. bytes[..at], .. junk, .. bytes[at..]]; break; }
                    default: { var at = random.Next(bytes.Length); bytes[at] = 0xFF; if (at + 1 < bytes.Length) bytes[at + 1] = (byte)random.Next(0xC0, 0x100); break; }
                }
                byte[]? output;
                UploadProblem? problem;
                try { (output, problem) = CreatorMetadata.Strip(bytes, kind); }
                catch (Exception e) { throw new InvalidDataException($"FAIL codec: the walker threw {e.GetType().Name} on a mutated {name} (seed 155, run {runs})"); }
                Require((output is null) != (problem is null), "every input is either stripped or refused");
                Require(output is null || (output.Length <= bytes.Length && !CreatorMetadata.HasXml(output)), "a stripped output is never longer than its input and holds no XML");
                var key = problem?.Code ?? "stripped";
                outcomes[key] = outcomes.GetValueOrDefault(key) + 1;
                runs++;
            }
        }
        Pass($"fuzz: {runs} mutated copies of 7 fixtures (byte changes, truncations, insertions, forged markers): the walker never throws, every input is stripped or refused ({string.Join(", ", outcomes.OrderBy(o => o.Key).Select(o => $"{o.Key} {o.Value}"))}), and no output is longer than its input or holds XML");
    }
}
