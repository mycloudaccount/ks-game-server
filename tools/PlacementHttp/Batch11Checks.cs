using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 11: the curated library as a real authoritative media source (Hazel's #67 review: real repository
// art and the existing sound library, exact bounded renditions, measured audio, no cloud). The nine #156
// environments and the 24 MP3s tracked in ks-content are pinned by SHA-256 in curated/curated-media-v1.json; the
// server decodes, frames and encodes each picture's 1600x900 variant itself and measures each sound from its own
// frame headers. Checked against references taken outside this code: Patches' planRenditions/variantKey (vectors),
// Pillow's decode of every source and its own area average, Pillow's decode of every JPEG, and Chromium's
// decodeAudioData length of every sound.
// Needs: KS_CURATED_IMAGES = a folder holding the nine #156 PNGs (ks-game-editor art/voxel-scene-environments
// 51af7f9 docs/concept-art/scene-environments), KS_CONTENT_DIR = a ks-content checkout at 22ce432, and Python 3
// with Pillow on PATH.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch11
internal static class Batch11Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch11 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch11: " + text); }

    /// <summary>Patches' CURATED_CUTAWAY_IMAGES ids (apps/studio/src/components/cutaways/cutawayImageLibrary.ts at c977166).</summary>
    private static readonly string[] PatchesIds =
    [
        "voxel-env-01-sunlit-green-forest", "voxel-env-02-deep-emerald-forest", "voxel-env-03-autumn-woodland-bridge",
        "voxel-env-04-snowy-evergreen-day", "voxel-env-05-moonlit-winter-forest", "voxel-env-06-purple-enchanted-forest",
        "voxel-env-07-lavender-lantern-forest", "voxel-env-08-infernal-portal", "voxel-env-09-teal-arch-waterfall",
    ];

    /// <summary>tools/PlacementHttp/curated in the source tree (found from the working or the build directory).</summary>
    internal static string Dir
    {
        get
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                    if (File.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "curated", "curated-media-v1.json")))
                        return Path.Combine(dir.FullName, "tools", "PlacementHttp", "curated");
            throw new InvalidDataException("FAIL batch11: tools/PlacementHttp/curated not found");
        }
    }

    internal static string Root(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value && Directory.Exists(value) ? value
            : throw new InvalidDataException($"FAIL batch11: set {variable} (see the header of Batch11Checks.cs)");

    internal static LocalCuratedMedia Library(string? images = null, string? sounds = null) =>
        new(CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Dir, "curated-media-v1.json"))),
            images ?? Root("KS_CURATED_IMAGES"), sounds ?? Path.Combine(Root("KS_CONTENT_DIR"), "sounds"));

    internal static async Task Run()
    {
        var media = Library();
        Catalog(media);
        Plans();
        Decoder();
        Render(media);
        Sounds(media);
        Adapter();
        await Hardening();
        await Http(media);
        Console.WriteLine($"BATCH11 ALL PASS ({passed})");
    }

    private static void Catalog(LocalCuratedMedia media)
    {
        var catalog = CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Dir, "curated-media-v1.json")));
        Require(catalog.Images.Select(i => i.Id).SequenceEqual(PatchesIds), "the catalog's pictures are exactly Patches' nine curated ids, in order");
        Require(catalog.Sounds.Count == 24 && new[] { "sounds_ui_click_pop", "sounds_ui_click_heavy", "sounds_editor_startup_soft" }.All(id => catalog.Sounds.Any(s => s.Id == id)),
            "the catalog's sounds are the 24 tracked library MP3s, including the ids Studio, the effects fixture and Story Screens use");
        foreach (var image in catalog.Images) Require(media.Image("curated", image.Id) is { } i && i.ContentHash == image.Sha256, $"{image.Id} is present and matches its pin: {media.LastProblem}");
        foreach (var sound in catalog.Sounds) Require(media.Sound(sound.Id) is { } s && s.ContentHash == sound.Sha256, $"{sound.Id} is present, matches its pin and measures: {media.LastProblem}");
        string Bad(string images) => $"{{\"schema\":1,\"images\":[{images}],\"sounds\":[]}}";
        var good = $"{{\"id\":\"voxel-env-01-a\",\"file\":\"a.png\",\"sha256\":\"{new string('a', 64)}\"}}";
        foreach (var (name, json) in new[]
                 {
                     ("a path outside the root", Bad(good.Replace("a.png", "../a.png"))),
                     ("an absolute path", Bad(good.Replace("a.png", "/etc/a.png"))),
                     ("a repeated id", Bad(good + "," + good)),
                     ("a bad hash", Bad(good.Replace(new string('a', 64), "xyz"))),
                     ("a sound file listed as a picture", Bad(good.Replace("a.png", "a.mp3"))),
                     ("an id the payload can't carry", Bad(good.Replace("voxel-env-01-a", "Voxel Env"))),
                 })
        {
            var refused = false;
            try { CuratedCatalog.Parse(json); } catch (InvalidDataException) { refused = true; }
            Require(refused, $"the catalog refuses {name}");
        }
        Pass($"pinned catalog: the nine #156 pictures under Patches' exact ids and the 24 tracked ks-content MP3s, every file present and matching its SHA-256 pin; the catalog refuses paths outside its root, absolute paths, repeated ids, bad hashes, wrong file kinds and ids the payload can't carry");
    }

    private static void Plans()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "rendition-vectors-v1.json")));
        var hash = new string('a', 64);
        int count = 0, keys = 0, refusedOutOfRange = 0;
        double? Num(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetDouble();
        foreach (var row in doc.RootElement.GetProperty("vectors").EnumerateArray())
        {
            var v = row.EnumerateArray().ToArray();
            var (w, h, fit, fx, fy) = (v[0].GetInt32(), v[1].GetInt32(), v[2].ValueKind == JsonValueKind.Null ? null : v[2].GetString(), Num(v[3]), Num(v[4]));
            var plan = CuratedRenditions.Plan(w, h, fit, fx, fy);
            var expected = new RenditionPlan(v[5].GetInt32(), v[6].GetInt32(), v[7].GetBoolean(), new Rect(v[8].GetInt32(), v[9].GetInt32(), v[10].GetInt32(), v[11].GetInt32()),
                new Rect(v[12].GetInt32(), v[13].GetInt32(), v[14].GetInt32(), v[15].GetInt32()), v[16].GetBoolean(), v[17].GetBoolean());
            Require(plan == expected, $"plan {w}x{h} {fit} {fx},{fy}: server {plan} vs planRenditions {expected}");
            var suffix = v[18].GetString()!;
            var inRange = (fx is null or >= 0 and <= 1) && (fy is null or >= 0 and <= 1);
            var framing = PublishedAssetsSources.Framing(fit, fx, fy, out _, out _);
            if (inRange || fit == "contain")
            {
                Require(framing is not null && $"v1:{hash}{framing}" == $"v1:{hash}:{suffix}", $"variant key {fit} {fx},{fy}: server {framing} vs variantKey :{suffix}");
                var back = CuratedRenditions.FramingOf($"v1:{hash}:{suffix}", hash);
                Require(back is { } b && b.Fit == (fit ?? "cover") && PublishedAssetsSources.Framing(b.Fit, b.X, b.Y, out _, out _) == framing, $"the key {suffix} reads back as its framing");
                keys++;
            }
            else
            {
                // Studio clamps an out-of-range focus; a publish refuses it (batch 9 parity), so no key is made.
                Require(framing is null, $"an out-of-range focus {fx},{fy} makes no key");
                refusedOutOfRange++;
            }
            count++;
        }
        foreach (var key in new[] { "cover:0.5,0.40:1600x900", "cover:1.01,0.00:1600x900", "cover:0.50,0.40:1600x901", "contain:centred:1600x900:x", "cover:0.50,0.40", "contain:0.50,0.50:1600x900", "cover:-0.1,0.40:1600x900" })
            Require(CuratedRenditions.FramingOf($"v1:{hash}:{key}", hash) is null, $"a non-canonical key {key} names no framing");
        Require(CuratedRenditions.FramingOf($"v1:{new string('b', 64)}:cover:0.50,0.40:1600x900", hash) is null, "a key for another source names no framing");
        Pass($"exact geometry: all {count} planRenditions vectors (18 source sizes up to 8000x8000 including scaled masters, cover/contain/default fit, focus edges and rounding points) give the same master, source and destination rectangles, bars and upscale flags; {keys} variant keys equal variantKey and read back; {refusedOutOfRange} out-of-range focuses Studio clamps are refused at publish; non-canonical keys name no framing");
    }

    // A test PNG writer: chosen filter per row, so the decoder's unfiltering is checked for every filter type.
    private static byte[] Png(int w, int h, int colorType, Func<int, int, byte[]> pixel, Func<int, int> filterOf, bool interlace = false, int depth = 8, Action<List<(string, byte[])>>? edit = null)
    {
        var channels = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        var stride = w * channels;
        var raw = new MemoryStream();
        var previous = new byte[stride];
        for (var y = 0; y < h; y++)
        {
            var row = new byte[stride];
            for (var x = 0; x < w; x++) pixel(x, y).CopyTo(row, x * channels);
            var filter = filterOf(y);
            raw.WriteByte((byte)filter);
            for (var i = 0; i < stride; i++)
            {
                int a = i >= channels ? row[i - channels] : 0, b = previous[i], c = i >= channels ? previous[i - channels] : 0;
                var p = a + b - c;
                var paeth = Math.Abs(p - a) <= Math.Abs(p - b) && Math.Abs(p - a) <= Math.Abs(p - c) ? a : Math.Abs(p - b) <= Math.Abs(p - c) ? b : c;
                raw.WriteByte((byte)(row[i] - filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) >> 1, _ => paeth }));
            }
            previous = row;
        }
        var zipped = new MemoryStream();
        using (var z = new ZLibStream(zipped, CompressionLevel.Optimal, leaveOpen: true)) raw.WriteTo(z);
        var ihdr = new byte[13];
        BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(w)).CopyTo(ihdr, 0);
        BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(h)).CopyTo(ihdr, 4);
        (ihdr[8], ihdr[9], ihdr[12]) = ((byte)depth, (byte)colorType, (byte)(interlace ? 1 : 0));
        var chunks = new List<(string, byte[])> { ("IHDR", ihdr), ("IDAT", zipped.ToArray()), ("IEND", []) };
        edit?.Invoke(chunks);
        return Chunks(chunks);
    }

    private static byte[] Chunks(List<(string Type, byte[] Body)> chunks)
    {
        var o = new MemoryStream();
        o.Write([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
        foreach (var (type, body) in chunks)
        {
            var typed = Encoding.ASCII.GetBytes(type).Concat(body).ToArray();
            o.Write(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(body.Length)));
            o.Write(typed);
            o.Write(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(Crc(typed))));
        }
        return o.ToArray();
    }

    private static uint Crc(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; }
        return c ^ 0xFFFFFFFFu;
    }

    private static void Decoder()
    {
        byte V(int x, int y, int k) => (byte)((x * 37 + y * 101 + k * 59 + x * y) & 0xff);
        foreach (var colorType in new[] { 0, 2, 4, 6 })
        {
            var channels = colorType switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
            const int w = 23, h = 15;
            var png = Png(w, h, colorType, (x, y) => [.. Enumerable.Range(0, channels).Select(k => V(x, y, k))], y => y % 5);
            var (image, problem) = PngDecoder.Decode(png);
            Require(image is { Width: w, Height: h }, $"colour type {colorType} decodes: {problem}");
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var at = (y * w + x) * 3;
                    byte[] expected = colorType switch
                    {
                        0 => [V(x, y, 0), V(x, y, 0), V(x, y, 0)],
                        2 => [V(x, y, 0), V(x, y, 1), V(x, y, 2)],
                        4 => Enumerable.Repeat((byte)Math.Floor(V(x, y, 0) * (V(x, y, 1) / 255.0) + 0.5), 3).ToArray(),
                        _ => [.. Enumerable.Range(0, 3).Select(k => (byte)Math.Floor(V(x, y, k) * (V(x, y, 3) / 255.0) + 0.5))],
                    };
                    Require(image!.Rgb.AsSpan(at, 3).SequenceEqual(expected), $"colour type {colorType} pixel {x},{y} is exact after filters 0–4");
                }
        }
        var rgb = (int x, int y) => new[] { V(x, y, 0), V(x, y, 1), V(x, y, 2) };
        var good = Png(8, 8, 2, rgb, _ => 0);
        var flipped = good.ToArray(); flipped[40] ^= 1;
        var refusals = new (string Name, byte[] Png, string Expect)[]
        {
            ("a wrong CRC", flipped, "CRC"),
            ("an interlaced PNG", Png(8, 8, 2, rgb, _ => 0, interlace: true), "interlaced"),
            ("16-bit samples", Png(8, 8, 2, rgb, _ => 0, depth: 16), "bit depth"),
            ("a palette PNG", Png(8, 8, 3, (x, y) => [0], _ => 0), "colour type"),
            ("too wide", Png(8, 8, 2, rgb, _ => 0, edit: c => { var b = c[0].Item2; b[0] = 0; b[1] = 0; b[2] = 0x1f; b[3] = 0x41; }), "size limits"),
            ("an animated PNG", Png(8, 8, 2, rgb, _ => 0, edit: c => c.Insert(1, ("acTL", new byte[8]))), "animated"),
            ("an unknown critical chunk", Png(8, 8, 2, rgb, _ => 0, edit: c => c.Insert(1, ("ZZZZ", new byte[2]))), "critical"),
            ("data after IEND", [.. good, 0], "after IEND"),
            ("a truncated chunk", good[..(good.Length - 20)], "past the end"),
            ("a file without IEND", good[..(good.Length - 12)], "before IEND"),
            ("short image data", Png(8, 8, 2, rgb, _ => 0, edit: c => c[0].Item2[7] = 9), "shorter"),
            ("long image data", Png(8, 8, 2, rgb, _ => 0, edit: c => c[0].Item2[7] = 7), "longer"),
            ("a bad row filter", Png(8, 8, 2, rgb, y => y == 3 ? 7 : 0), "row filter"),
            ("not zlib", Png(8, 8, 2, rgb, _ => 0, edit: c => c[1] = ("IDAT", new byte[] { 1, 2, 3, 4 })), "zlib"),
            ("not a PNG", Encoding.ASCII.GetBytes("GIF89a"), "not a PNG"),
        };
        foreach (var (name, png, expect) in refusals)
        {
            var (image, problem) = PngDecoder.Decode(png);
            Require(image is null && problem is not null && problem.Contains(expect), $"{name} is refused naming '{expect}', got {problem}");
        }
        // Every real source decodes to exactly Pillow's pixels.
        using var pillow = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "pillow-sources-v1.json")));
        var root = Root("KS_CURATED_IMAGES");
        var sources = 0;
        foreach (var source in pillow.RootElement.GetProperty("sources").EnumerateArray())
        {
            var (image, problem) = PngDecoder.Decode(File.ReadAllBytes(Path.Combine(root, source.GetProperty("file").GetString()!)));
            Require(image is not null && image.Width == source.GetProperty("w").GetInt32() && image.Height == source.GetProperty("h").GetInt32()
                && PublishedAssets.Sha256Hex(image.Rgb) == source.GetProperty("rgbSha256").GetString(), $"{source.GetProperty("file")} decodes to Pillow's exact pixels: {problem}");
            sources++;
        }
        Pass($"bounded PNG decoder: greyscale, RGB, grey+alpha and RGBA with every row filter decode exactly; {refusals.Length} damaged or unsupported files (CRC, interlaced, 16-bit, palette, oversized, animated, unknown critical chunk, trailing data, a truncated chunk, no IEND, short/long data, bad filter, not zlib, not PNG) are refused with a named reason; all {sources} #156 sources decode to exactly Pillow 12.1.0's pixels");
    }

    private static void Render(LocalCuratedMedia media)
    {
        // Exact area averaging: 2x2 blocks of one colour halve to that colour exactly.
        var blocks = new byte[3200 * 1800 * 3];
        for (var y = 0; y < 1800; y++)
            for (var x = 0; x < 3200; x++)
            {
                var at = (y * 3200 + x) * 3;
                (blocks[at], blocks[at + 1], blocks[at + 2]) = ((byte)(x / 2 % 256), (byte)(y / 2 % 256), (byte)((x / 2 + y / 2) % 256));
            }
        var halved = CuratedRenditions.Render(new DecodedImage(3200, 1800, blocks), CuratedRenditions.Plan(3200, 1800, "cover", null, null));
        for (var y = 0; y < 900; y += 7)
            for (var x = 0; x < 1600; x += 7)
            {
                var at = (y * 1600 + x) * 3;
                Require(halved[at] == x % 256 && halved[at + 1] == y % 256 && halved[at + 2] == (x + y) % 256, $"a 2:1 area average is exact at {x},{y}");
            }
        // Contain at 1:1 copies the source into its centred rectangle with black bars.
        var square = new byte[900 * 900 * 3];
        for (var i = 0; i < square.Length; i++) square[i] = (byte)(i * 7 % 251 + 1);
        var plan = CuratedRenditions.Plan(900, 900, "contain", null, null);
        Require(plan.Dest == new Rect(350, 0, 900, 900) && plan.Barred, $"a square source is contained at 350,0 900x900, got {plan.Dest}");
        var contained = CuratedRenditions.Render(new DecodedImage(900, 900, square), plan);
        for (var y = 0; y < 900; y++)
        {
            Require(contained.AsSpan(y * 1600 * 3, 350 * 3).IndexOfAnyExcept((byte)0) < 0 && contained.AsSpan((y * 1600 + 1250) * 3, 350 * 3).IndexOfAnyExcept((byte)0) < 0, $"row {y}'s bars are black");
            Require(contained.AsSpan((y * 1600 + 350) * 3, 900 * 3).SequenceEqual(square.AsSpan(y * 900 * 3, 900 * 3)), $"row {y} inside is the source exactly");
        }
        // Real sources: an independent decode of each JPEG and Pillow's own area average of the same rectangles.
        var work = Directory.CreateTempSubdirectory("ks155-b11-");
        try
        {
            var root = Root("KS_CURATED_IMAGES");
            var cases = new List<object>();
            var sizes = new List<int>();
            foreach (var (id, file, fit, fx, fy) in new (string, string, string, double?, double?)[]
                     {
                         ("voxel-env-03-autumn-woodland-bridge", "03-autumn-woodland-bridge.png", "cover", 0.5, 0.4),
                         ("voxel-env-03-autumn-woodland-bridge", "03-autumn-woodland-bridge.png", "contain", null, null),
                         ("voxel-env-01-sunlit-green-forest", "01-sunlit-green-forest.png", "cover", 0.0, 1.0),
                         ("voxel-env-09-teal-arch-waterfall", "09-teal-arch-waterfall.png", "cover", 1.0, 0.0),
                     })
            {
                var image = media.Image("curated", id)!;
                var key = $"v1:{image.ContentHash}{PublishedAssetsSources.Framing(fit, fx, fy, out _, out _)}";
                var jpeg = media.Rendition(image, key)!;
                Require(jpeg is not null && jpeg.AsSpan().SequenceEqual(media.Rendition(image, key)), $"{id} {fit} renders, and identically twice: {media.LastProblem}");
                Require(MediaSniff.Image(jpeg!).Kind == "jpeg" && MediaSniff.Dimensions(jpeg!, "jpeg") == (1600, 900) && jpeg!.Length <= 2 * 1024 * 1024, $"{id} {fit} is a 1600x900 JPEG within the 2 MB variant limit ({jpeg!.Length} bytes)");
                var (decoded, _) = PngDecoder.Decode(File.ReadAllBytes(Path.Combine(root, file)));
                var p = CuratedRenditions.Plan(decoded!.Width, decoded.Height, fit, fx, fy);
                var name = $"{cases.Count}-{fit}";
                File.WriteAllBytes(Path.Combine(work.FullName, name + ".jpg"), jpeg);
                File.WriteAllBytes(Path.Combine(work.FullName, name + ".rgb"), CuratedRenditions.Render(decoded, p));
                cases.Add(new { name = $"{id} {key[68..]}", quality = CuratedRenditions.Quality, jpeg = Path.Combine(work.FullName, name + ".jpg"), rgb = Path.Combine(work.FullName, name + ".rgb"), source = Path.Combine(root, file),
                    sourceRect = new[] { p.Source.X, p.Source.Y, p.Source.W, p.Source.H }, destRect = new[] { p.Dest.X, p.Dest.Y, p.Dest.W, p.Dest.H } });
                sizes.Add(jpeg.Length);
            }
            var casesFile = Path.Combine(work.FullName, "cases.json");
            File.WriteAllText(casesFile, JsonSerializer.Serialize(cases));
            var results = Python(Path.Combine(Dir, "verify-renditions.py"), casesFile);
            var psnrs = new List<(double Server, double Pillow)>();
            Require(results.Count == cases.Count, $"Pillow checked every rendition ({results.Count})");
            foreach (var r in results)
            {
                Console.WriteLine($"  pillow: {r.ToJsonString()}");
                Require(r["format"]!.GetValue<string>() == "JPEG" && r["mode"]!.GetValue<string>() == "RGB" && r["size"]![0]!.GetValue<int>() == 1600 && r["size"]![1]!.GetValue<int>() == 900
                    && !r["progressive"]!.GetValue<bool>(), $"{r["name"]} decodes in Pillow as a baseline 1600x900 RGB JPEG");
                Require(r["subsampling"]!.GetValue<int>() == 2, $"{r["name"]} is 4:2:0");
                Require(r["psnr"]!.GetValue<double>() >= r["pillowPsnr"]!.GetValue<double>() - 1.0,
                    $"{r["name"]} decodes to the server's pixels about as faithfully as Pillow's own encoder at the same quality (PSNR {r["psnr"]} dB vs Pillow {r["pillowPsnr"]} dB, at most 1 dB lower)");
                Require(r["maxDiffFromAreaAverage"]!.GetValue<int>() <= 1, $"{r["name"]}'s pixels are the independent exact area average of the same rectangle to within one level (max {r["maxDiffFromAreaAverage"]})");
                psnrs.Add((r["psnr"]!.GetValue<double>(), r["pillowPsnr"]!.GetValue<double>()));
            }
            Pass($"renditions: a 2:1 area average and a 1:1 contain are exact (black bars, source copied); four real #156 variants (cover 0.50,0.40, contain, and both extreme focuses) render identically twice, are 1600x900 baseline JPEGs of {sizes.Min()}–{sizes.Max()} bytes (limit 2 MB), decode in Pillow to the server's pixels at {psnrs.Min(p => p.Server):0.0}–{psnrs.Max(p => p.Server):0.0} dB PSNR (Pillow's own quality-90 4:2:0 encoder: {psnrs.Min(p => p.Pillow):0.0}–{psnrs.Max(p => p.Pillow):0.0} dB), and equal an independent exact area average of the same rectangles to within one level");
        }
        finally { work.Delete(recursive: true); }
    }

    private static List<JsonNode> Python(string script, string argument)
    {
        var start = new ProcessStartInfo("python", [script, argument]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, $"python {Path.GetFileName(script)} ran: {error}");
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)];
    }

    private static byte[] Frame(byte b1 = 0xfb, byte b2 = 0x90, byte b3 = 0x00, int? length = null, string? tag = null)
    {
        var header = Mp3Measure.ReadHeader([0xff, b1, b2, b3], 0)!;
        var frame = new byte[length ?? header.Length];
        (frame[0], frame[1], frame[2], frame[3]) = (0xff, b1, b2, b3);
        if (tag != null) Encoding.ASCII.GetBytes(tag).CopyTo(frame, 4 + (header.Version == 1 ? (header.Channels == 1 ? 17 : 32) : (header.Channels == 1 ? 9 : 17)));
        return frame;
    }

    private static void Sounds(LocalCuratedMedia media)
    {
        using var chromium = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "chromium-sounds-v1.json")));
        var catalog = CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Dir, "curated-media-v1.json")));
        var rates = new SortedDictionary<int, int>();
        foreach (var reference in chromium.RootElement.GetProperty("sounds").EnumerateArray())
        {
            var entry = catalog.Sounds.Single(s => s.File == reference.GetProperty("file").GetString());
            var sound = media.Sound(entry.Id)!;
            var lengths = reference.GetProperty("lengthAtRate");
            Require(lengths.TryGetProperty(sound.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), out var nativeLength), $"{entry.Id} is at a rate Chromium was asked to decode at ({sound.SampleRate})");
            var native = nativeLength.GetInt64();
            var at48 = lengths.GetProperty("48000").GetInt64();
            Require(sound.Frames == native && sound.Channels == reference.GetProperty("channels").GetInt32(),
                $"{entry.Id}: the server measures {sound.Frames} frames x {sound.Channels} at {sound.SampleRate} Hz; Chromium decodes {native} x {reference.GetProperty("channels").GetInt32()}");
            var decoded = Math.Max(sound.Frames, (sound.Frames * 48000 + sound.SampleRate - 1) / sound.SampleRate) * sound.Channels * 4;
            Require(decoded >= at48 * sound.Channels * 4, $"{entry.Id}: decodedBytes {decoded} bounds Chromium's decode at 48 kHz ({at48 * sound.Channels * 4})");
            rates[sound.SampleRate] = rates.GetValueOrDefault(sound.SampleRate) + 1;
        }
        // Synthetic streams: what is counted, skipped and refused.
        var frame = Frame();
        var three = frame.Concat(frame).Concat(frame).ToArray();
        Require(Mp3Measure.Measure(three).Measured == (3 * 1152, 44100, 2), "three MPEG-1 Layer III frames are 3456 frames at 44.1 kHz stereo");
        Require(Mp3Measure.Measure([.. Frame(tag: "Info"), .. three]).Measured == (3 * 1152, 44100, 2), "a leading Info tag frame carries no audio");
        Require(Mp3Measure.Measure([.. Frame(tag: "Xing"), .. three]).Measured == (3 * 1152, 44100, 2), "nor does a Xing tag frame");
        byte[] id3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 5, 1, 2, 3, 4, 5];
        var id3v1 = Enumerable.Repeat((byte)0, 128).ToArray(); (id3v1[0], id3v1[1], id3v1[2]) = ((byte)'T', (byte)'A', (byte)'G');
        Require(Mp3Measure.Measure([.. id3, .. three, .. id3v1]).Measured == (3 * 1152, 44100, 2), "ID3v2 and ID3v1 tags are skipped");
        Require(Mp3Measure.Measure([.. Frame(0xf3, 0x80, 0xc0), .. Frame(0xf3, 0x80, 0xc0)]).Measured == (2 * 576, 22050, 1), "MPEG-2 frames are 576 samples each (22.05 kHz mono)");
        foreach (var (name, bytes, expect) in new (string, byte[], string)[]
                 {
                     ("a truncated last frame", three[..^10], "truncated"),
                     ("garbage between frames", [.. frame, 0, 0, 0, .. frame], "no valid Layer III frame"),
                     ("a change of rate", [.. frame, .. Frame(0xfb, 0x94, 0x00)], "changes"),
                     ("a change of channels", [.. frame, .. Frame(0xfb, 0x90, 0xc0)], "changes"),
                     ("free-format bitrate", [0xff, 0xfb, 0x00, 0x00, .. new byte[400]], "no valid Layer III frame"),
                     ("Layer II", [0xff, 0xfd, 0x90, 0x00, .. new byte[400]], "no valid Layer III frame"),
                     ("only a tag frame", Frame(tag: "Info"), "no audio frames"),
                     ("a non-syncsafe ID3 size", [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0x80, 0, 0, 0, .. three], "syncsafe"),
                 })
            Require(Mp3Measure.Measure(bytes) is { Measured: null, Problem: { } p } && p.Contains(expect), $"{name} is refused naming '{expect}'");
        Pass($"measured sounds: all 24 library MP3s ({string.Join(", ", rates.Select(r => $"{r.Value} at {r.Key} Hz"))}) measure on the server to exactly Chromium {chromium.RootElement.GetProperty("note").GetString()!.Split(' ')[1]}'s decoded frames and channels at their own rate, and decodedBytes bounds Chromium's 48 kHz decode; tag frames, ID3v2 and ID3v1 are skipped, MPEG-2 counts 576; truncated frames, garbage, rate or channel changes, free format, Layer II, tag-only files and bad ID3 sizes are refused");
    }

    private static void Adapter()
    {
        var images = Root("KS_CURATED_IMAGES");
        var sounds = Path.Combine(Root("KS_CONTENT_DIR"), "sounds");
        var copy = Directory.CreateTempSubdirectory("ks155-b11-tamper-");
        try
        {
            Directory.CreateDirectory(Path.Combine(copy.FullName, "images"));
            Directory.CreateDirectory(Path.Combine(copy.FullName, "sounds", "ui"));
            var picture = File.ReadAllBytes(Path.Combine(images, "03-autumn-woodland-bridge.png"));
            picture[picture.Length / 2] ^= 1;
            File.WriteAllBytes(Path.Combine(copy.FullName, "images", "03-autumn-woodland-bridge.png"), picture);
            var pop = File.ReadAllBytes(Path.Combine(sounds, "ui", "click_pop.mp3"));
            pop[^5] ^= 1;
            File.WriteAllBytes(Path.Combine(copy.FullName, "sounds", "ui", "click_pop.mp3"), pop);
            var tampered = Library(Path.Combine(copy.FullName, "images"), Path.Combine(copy.FullName, "sounds"));
            Require(tampered.Image("curated", "voxel-env-03-autumn-woodland-bridge") is null && tampered.LastProblem!.Contains("SHA-256"), "a changed picture file is not in the library");
            Require(tampered.Sound("sounds_ui_click_pop") is null && tampered.LastProblem!.Contains("SHA-256"), "nor is a changed sound file");
            Require(tampered.Image("curated", "voxel-env-01-sunlit-green-forest") is null && tampered.LastProblem!.Contains("missing"), "a missing file is not in the library");
            // A file swapped after the picture was resolved is refused when the variant is rendered.
            var real = Library();
            var image = real.Image("curated", "voxel-env-03-autumn-woodland-bridge")!;
            var swapped = Library(Path.Combine(copy.FullName, "images"), sounds);
            Require(swapped.Rendition(image, $"v1:{image.ContentHash}:cover:0.50,0.40:1600x900") is null && swapped.LastProblem!.Contains("SHA-256"), "a file changed between resolving and rendering renders nothing");
            Require(real.Image("creator", "img-7f3a") is null && real.Image("curated", "voxel-env-10-missing") is null && real.Sound("sounds_ui_nope") is null, "creator pictures and unknown ids are not in the curated library");
            Require(real.Rendition(image, $"v1:{image.ContentHash}:cover:0.5,0.40:1600x900") is null && real.Rendition(image, $"v1:{new string('b', 64)}:contain:centred:1600x900") is null,
                "a non-canonical key or another source's key renders nothing");
        }
        finally { copy.Delete(recursive: true); }
        Pass("fail closed: a changed picture or sound file, a missing file, a file swapped between resolving and rendering, a creator picture, unknown ids, non-canonical keys and another source's keys are all not in the library");
    }

    /// <summary>A stream that never says how long it is, so only what is actually read counts.</summary>
    private sealed class Unsized(long length) : Stream
    {
        private long left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var n = (int)Math.Min(count, left); left -= n; return n; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task Hardening()
    {
        // #68 review: the read is bounded by what is read, not by the file's reported length.
        Require(LocalCuratedMedia.ReadBounded(new Unsized(LocalCuratedMedia.MaxFileBytes + 1), LocalCuratedMedia.MaxFileBytes) is null, "a stream one byte over the limit is refused while reading");
        Require(LocalCuratedMedia.ReadBounded(new Unsized(LocalCuratedMedia.MaxFileBytes), LocalCuratedMedia.MaxFileBytes)?.Length == LocalCuratedMedia.MaxFileBytes, "and one at the limit is read whole");
        var images = Root("KS_CURATED_IMAGES");
        var copy = Directory.CreateTempSubdirectory("ks155-b11-io-");
        try
        {
            foreach (var file in Directory.GetFiles(images, "*.png")) File.Copy(file, Path.Combine(copy.FullName, Path.GetFileName(file)));
            var sounds = Path.Combine(Root("KS_CONTENT_DIR"), "sounds");
            var media = Library(copy.FullName, sounds);
            // A file another process holds exclusively is a controlled refusal, not an exception.
            var locked = Path.Combine(copy.FullName, "02-deep-emerald-forest.png");
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                Require(media.Image("curated", "voxel-env-02-deep-emerald-forest") is null && media.LastProblem!.Contains("can't be read"), $"a locked file is refused: {media.LastProblem}");
            // A file that disappears between resolving and rendering renders nothing.
            var falls = media.Image("curated", "voxel-env-09-teal-arch-waterfall")!;
            File.Delete(Path.Combine(copy.FullName, "09-teal-arch-waterfall.png"));
            Require(media.Rendition(falls, $"v1:{falls.ContentHash}:contain:centred:1600x900") is null && media.LastProblem!.Contains("missing"), $"a file deleted after resolving renders nothing: {media.LastProblem}");
            // Sixteen concurrent publishes of one framing render it once and share the bytes.
            var bridge = media.Image("curated", "voxel-env-03-autumn-woodland-bridge")!;
            var key = $"v1:{bridge.ContentHash}:cover:0.50,0.40:1600x900";
            var same = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => media.Rendition(bridge, key))));
            Require(same.All(b => b is not null && b.AsSpan().SequenceEqual(same[0])) && media.Stats.Renders == 1, $"16 concurrent requests for one variant render it once ({media.Stats.Renders})");
            // Many framings at once never render more than the slot limit at a time, and the cache stays bounded.
            var keys = Enumerable.Range(0, 24).Select(i => $"v1:{bridge.ContentHash}:cover:{i / 100}.{i % 100:00},0.50:1600x900").ToArray();
            var many = await Task.WhenAll(keys.Select(k => Task.Run(() => media.Rendition(bridge, k))));
            var stats = media.Stats;
            Require(many.All(b => b is not null) && stats.PeakConcurrent <= LocalCuratedMedia.MaxConcurrentRenders && stats.CachedBytes <= LocalCuratedMedia.MaxCachedBytes,
                $"24 framings at once render at most {LocalCuratedMedia.MaxConcurrentRenders} at a time (peak {stats.PeakConcurrent}) and the cache stays within {LocalCuratedMedia.MaxCachedBytes} bytes ({stats.CachedBytes} in {stats.CachedVariants} variants)");
            Require(media.Rendition(bridge, key)!.AsSpan().SequenceEqual(same[0]), "a cached variant is the same bytes");
            Pass($"#68 hardening: the file read is bounded by the bytes actually read (one over the 16 MB limit is refused, exactly at it is read); a locked file and a file deleted between resolving and rendering are controlled refusals; 16 concurrent requests for one framing render once and share the bytes; 24 framings at once render at most {LocalCuratedMedia.MaxConcurrentRenders} at a time (peak {stats.PeakConcurrent}) with the cache bounded at 64 MB ({stats.CachedVariants} variants, {stats.CachedBytes} bytes)");
        }
        finally { copy.Delete(recursive: true); }
    }

    private static async Task<JsonNode> Json(Task<HttpResponseMessage> call)
    {
        using var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} succeeds, got {(int)response.StatusCode} {text[..Math.Min(400, text.Length)]}");
        return JsonNode.Parse(text)!;
    }

    /// <summary>Batch 3's Story Screens world on real curated media: two screens (cover with focus, contain) and the library sounds.</summary>
    internal static JsonObject RealStoryGame(string gameId, string coverId = "voxel-env-03-autumn-woodland-bridge")
    {
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["document"]!["id"] = gameId;
        doc["document"]!["name"] = gameId;
        doc["game"]!["cutaways"]![0]!["image"]!["id"] = coverId;
        doc["game"]!["cutaways"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "cutaway-falls", ["name"] = "Falls", ["title"] = "The falls",
            ["image"] = new JsonObject { ["library"] = "curated", ["id"] = "voxel-env-09-teal-arch-waterfall", ["fit"] = "contain" },
            ["cue"] = new JsonObject { ["id"] = "sounds_ui_click_heavy" }, ["transition"] = "fade",
        });
        doc["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-falls", ["play"] = "once" };
        return doc;
    }

    private static async Task<(string WorldId, string Version, JsonNode Payload, HttpResponseMessage Refused)> Publish(HttpClient owner, string gameId, JsonObject doc, string operation)
    {
        using var save = await owner.PostAsJsonAsync("/api/games", new { gameId, name = gameId, document = doc });
        Require(save.IsSuccessStatusCode, $"the world {gameId} saves, got {(int)save.StatusCode}");
        var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId, sceneId = "valley", cx = new[] { 0 } }));
        var response = await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId, operationId = operation, placementTicket = preview["placementTicket"]!.GetValue<string>() });
        if (!response.IsSuccessStatusCode) return ("", "", new JsonObject(), response);
        var published = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var version = published["version"]!.GetValue<string>();
        using var manifest = await owner.GetAsync($"/assets/{version}/manifest.json");
        Require(manifest.IsSuccessStatusCode, $"the manifest of {version} is served, got {(int)manifest.StatusCode}");
        return (published["worldId"]!.GetValue<string>(), version, JsonNode.Parse(await manifest.Content.ReadAsByteArrayAsync())!, response);
    }

    private static async Task Http(LocalCuratedMedia media)
    {
        FakePublication.UseAdapter = true;
        var host = new ApiHost(new FakePublication(), catalog: true, media: media);
        try
        {
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            var a = await Publish(owner, "real", RealStoryGame("real"), "r-1");
            Require(a.Version.Length > 0, $"the world on real curated media publishes: {(a.Refused.IsSuccessStatusCode ? "" : await a.Refused.Content.ReadAsStringAsync())}");
            var catalog = CuratedCatalog.Parse(File.ReadAllText(Path.Combine(Dir, "curated-media-v1.json")));
            var images = a.Payload["images"]!.AsArray().ToDictionary(i => i!["id"]!.GetValue<string>(), i => i!);
            var bridge = images["voxel-env-03-autumn-woodland-bridge"];
            var falls = images["voxel-env-09-teal-arch-waterfall"];
            var bridgeHash = catalog.Images.Single(i => i.Id == "voxel-env-03-autumn-woodland-bridge").Sha256;
            var fallsHash = catalog.Images.Single(i => i.Id == "voxel-env-09-teal-arch-waterfall").Sha256;
            Require(bridge["contentHash"]!.GetValue<string>() == bridgeHash && bridge["variants"]![0]!["key"]!.GetValue<string>() == $"v1:{bridgeHash}:cover:0.50,0.40:1600x900"
                && falls["contentHash"]!.GetValue<string>() == fallsHash && falls["variants"]![0]!["key"]!.GetValue<string>() == $"v1:{fallsHash}:contain:centred:1600x900",
                "each picture is pinned by its source file's SHA-256, with the variant key of its screen's own framing");
            var bodies = new Dictionary<string, (byte[] Bytes, string Type)>();
            foreach (var (image, key) in new[] { (bridge, $"v1:{bridgeHash}:cover:0.50,0.40:1600x900"), (falls, $"v1:{fallsHash}:contain:centred:1600x900") })
            {
                var variant = image["variants"]![0]!;
                var expected = media.Rendition(media.Image("curated", image["id"]!.GetValue<string>())!, key)!;
                Require(variant["type"]!.GetValue<string>() == "image/jpeg" && variant["w"]!.GetValue<int>() == 1600 && variant["h"]!.GetValue<int>() == 900
                    && variant["bytes"]!.GetValue<long>() == expected.Length && variant["bytesHash"]!.GetValue<string>() == PublishedAssets.Sha256Hex(expected), $"{key[68..]} is the server's own rendition, typed and sized from its bytes");
                bodies[variant["bytesHash"]!.GetValue<string>()] = (expected, "image/jpeg");
            }
            var sounds = a.Payload["sounds"]!.AsArray().ToDictionary(s => s!["id"]!.GetValue<string>(), s => s!);
            Require(sounds.Keys.Order(StringComparer.Ordinal).SequenceEqual(["sounds_editor_startup_soft", "sounds_ui_click_heavy", "sounds_ui_click_pop"]), $"the three library sounds the world uses are pinned: {string.Join(",", sounds.Keys)}");
            foreach (var (id, roles) in new[] { ("sounds_ui_click_pop", new[] { "effect-cue", "story-screen-cue" }), ("sounds_editor_startup_soft", new[] { "story-screen-music" }), ("sounds_ui_click_heavy", new[] { "story-screen-cue" }) })
            {
                var s = sounds[id];
                var sound = media.Sound(id)!;
                var duration = Math.Max(1, sound.Frames * 1000 / sound.SampleRate);
                var decoded = Math.Max(sound.Frames, (sound.Frames * 48000 + sound.SampleRate - 1) / sound.SampleRate) * sound.Channels * 4;
                Require(s["type"]!.GetValue<string>() == "audio/mpeg" && s["contentHash"]!.GetValue<string>() == catalog.Sounds.Single(e => e.Id == id).Sha256
                    && s["bytes"]!.GetValue<long>() == sound.Bytes.Length && s["durationMs"]!.GetValue<long>() == duration && s["decodedBytes"]!.GetValue<long>() == decoded
                    && PublishedAssets.Strings(s["roles"]).SequenceEqual(roles), $"{id} is pinned as the library file with its measured duration ({duration} ms) and decoded size ({decoded}) and roles {string.Join(",", roles)}");
                bodies[s["bytesHash"]!.GetValue<string>()] = (sound.Bytes, "audio/mpeg");
            }
            foreach (var (hash, (bytes, type)) in bodies)
            {
                using var body = await guest.GetAsync($"/assets/{a.Version}/{hash}");
                Require(body.IsSuccessStatusCode && (await body.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(bytes) && body.Content.Headers.ContentType?.MediaType == type,
                    $"the body {hash[..8]} ({type}) is served to a player byte-for-byte");
            }
            // The same content published again pins exactly the same payload: rendering is deterministic.
            var again = await Publish(owner, "real", RealStoryGame("real"), "r-2");
            Require(again.Payload.ToJsonString() == a.Payload.ToJsonString(), "republishing the same content pins the identical payload (same renditions, same hashes)");
            // A curated id outside the library and a creator picture are refused by name; nothing is published.
            var doc = RealStoryGame("refused", coverId: "voxel-env-10-not-in-library");
            doc["game"]!["cutaways"]![1]!["image"] = new JsonObject { ["library"] = "creator", ["id"] = "img-7f3a" };
            var refused = await Publish(owner, "refused", doc, "x-1");
            var message = await refused.Refused.Content.ReadAsStringAsync();
            Require((int)refused.Refused.StatusCode == 400 && message.Contains("voxel-env-10-not-in-library is not in the curated library") && message.Contains("creator pictures can't be published yet"),
                $"an unknown curated id and a creator picture are refused by name, got {(int)refused.Refused.StatusCode} {message}");
            Pass($"real HTTP publish on the curated library: two #156 pictures (cover 0.50,0.40 and contain) pinned by their source SHA-256 with the server's own JPEG renditions, and three library MP3s with server-measured durations and decoded sizes, each served to a signed-out player byte-for-byte; republishing pins the identical payload; an unknown curated id and a creator picture are refused by name");
        }
        finally { await host.DisposeAsync(); }
    }
}
