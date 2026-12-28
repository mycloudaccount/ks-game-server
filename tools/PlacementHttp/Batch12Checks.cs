using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Publishing.Creator;
using KingdomStackServer.CreatorMedia;
using SkiaSharp;
// #155 batch 12 (part 1): the creator image pipeline, before any route or store. Synthetic uploads made by
// creator-fixtures/make-fixtures.py (Pillow) go through the server's normalizer (SkiaSharp; the curated-only parsers
// never see an upload). Accepted pictures must equal Pillow's own decode with EXIF orientation applied, the master must
// be a lossless re-encode, and variants and thumbnails must match a Pillow render of the same planRenditions
// rectangles. Every refused case must be refused with the contract's code before anything is stored.
// Needs Python 3 with Pillow on PATH.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch12
internal static partial class Batch12Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch12 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch12: " + text); }

    private static string Dir
    {
        get
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                    if (File.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures", "manifest.json")))
                        return Path.Combine(dir.FullName, "tools", "PlacementHttp", "creator-fixtures");
            throw new InvalidDataException("FAIL batch12: tools/PlacementHttp/creator-fixtures not found");
        }
    }

    internal static async Task Run()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "manifest.json")));
        var cases = manifest.RootElement.GetProperty("cases").EnumerateArray().ToList();
        Refusals(cases);
        var masters = Accepted(cases);
        Scaling();
        await Variants(masters);
        await Memory();
        await Library();
        await Leases();
        Console.WriteLine($"BATCH12 ALL PASS ({passed})");
    }

    private static void Refusals(List<JsonElement> cases)
    {
        var codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in cases.Where(c => c.GetProperty("expect").GetString() != "ready"))
        {
            var file = c.GetProperty("file").GetString()!;
            var expect = c.GetProperty("expect").GetString()!;
            var (image, problem) = CreatorImages.Normalize(File.ReadAllBytes(Path.Combine(Dir, file)));
            Require(image is null && problem?.Code == expect, $"{file} is refused as {expect}, got {problem?.Code ?? "accepted"}: {problem?.Message}");
            codes[expect] = codes.GetValueOrDefault(expect) + 1;
        }
        // Over the byte limit, built here rather than committed.
        var big = new byte[CreatorLimits.MaxInputBytes + 1];
        File.ReadAllBytes(Path.Combine(Dir, "rgb.png")).CopyTo(big, 0);
        var (_, tooLarge) = CreatorImages.Normalize(big);
        Require(tooLarge is { Code: "too-large", Status: 413 } && tooLarge.Message == "The file is 8 MB; the most allowed is 8 MB.", $"one byte over 8 MB is refused as too-large (413): {tooLarge?.Message}");
        codes["too-large"] = codes.GetValueOrDefault("too-large") + 1;
        // Patches' wording for a format, read from the bytes, not a name.
        Require(CreatorImages.Normalize(File.ReadAllBytes(Path.Combine(Dir, "pic.heic"))).Problem!.Message == "HEIC pictures aren't supported yet. Use PNG, JPEG or WebP.", "a HEIC file gets checkUpload's message");
        Require(CreatorImages.Normalize(File.ReadAllBytes(Path.Combine(Dir, "side-8001.png"))).Problem!.Message == "The picture is 8001 × 10; each side can be at most 8000 pixels.", "an over-wide header gets checkUpload's message");
        Pass($"refusals before anything is stored: {codes.Values.Sum()} synthetic uploads, refused with the contract's codes ({string.Join(", ", codes.Select(c => $"{c.Key} {c.Value}"))}): GIF, BMP, TIFF, ICO, SVG, AVIF, HEIC and unknown bytes as unsupported (415); animated WebP and APNG; truncated PNG, JPEG and WebP, a corrupt PNG, a header-only PNG and a truncated 40 MP inflation bomb as damaged; an 8001-pixel side and 41.6 MP from the header alone as too-big; empty; over 8 MB as too-large (413); messages in checkUpload's wording");
    }

    /// <summary>The chunk ids inside a WebP's RIFF container.</summary>
    private static List<string> RiffChunks(byte[] b)
    {
        var ids = new List<string>();
        for (var at = 12; at + 8 <= b.Length;)
        {
            ids.Add(System.Text.Encoding.ASCII.GetString(b, at, 4));
            var size = BitConverter.ToInt32(b, at + 4);
            at += 8 + size + (size & 1);
        }
        return ids;
    }

    private static double Psnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double total = 0;
        for (var i = 0; i < a.Length; i++) total += (a[i] - b[i]) * (a[i] - b[i]);
        return total == 0 ? double.PositiveInfinity : 10 * Math.Log10(255.0 * 255 * a.Length / total);
    }

    private static Dictionary<string, NormalizedImage> Accepted(List<JsonElement> cases)
    {
        var masters = new Dictionary<string, NormalizedImage>(StringComparer.Ordinal);
        var lossyPsnr = new List<double>();
        var thin = 0;
        foreach (var c in cases.Where(c => c.GetProperty("expect").GetString() == "ready"))
        {
            var file = c.GetProperty("file").GetString()!;
            var bytes = File.ReadAllBytes(Path.Combine(Dir, file));
            var (image, problem) = CreatorImages.Normalize(bytes);
            Require(image is not null, $"{file} is accepted: {problem?.Message}");
            var (w, h) = (c.GetProperty("w").GetInt32(), c.GetProperty("h").GetInt32());
            if (c.TryGetProperty("thin", out _))
            {
                // Extremely thin: scaled to the 4096 master like any other, cover still shows something, contain has nothing to show.
                var (mw, mh, _) = CuratedRenditions.MasterSize(w, h);
                Require(image!.Width == mw && image.Height == mh && image.Scaled && MediaSniff.Dimensions(image.Thumbnail, "webp") == (320, 180), $"{file} becomes a {mw}x{mh} master with a thumbnail, got {image.Width}x{image.Height}");
                Require(CreatorImages.Variant(image.Master, image.ContentHash, "cover", 0.5, 0.5).Variant is not null, $"{file} can still be shown with cover");
                Require(CreatorImages.Variant(image.Master, image.ContentHash, "contain", null, null).Problem?.Code == "bad-framing", $"{file} with contain has an empty picture, so it is refused as bad-framing");
                thin++;
                masters[file] = image;
                continue;
            }
            Require(image!.Width == w && image.Height == h && !image.Scaled, $"{file}'s master is {w}x{h} (its shown size), got {image.Width}x{image.Height}");
            Require(RiffChunks(image.Master).All(k => k is "VP8L" or "VP8X" or "ALPH" or "VP8 "), $"{file}'s master holds only image data ({string.Join(",", RiffChunks(image.Master))})");
            if (c.TryGetProperty("secrets", out var secrets))
                foreach (var secret in secrets.EnumerateArray())
                    Require(System.Text.Encoding.Latin1.GetString(image.Master).IndexOf(secret.GetString()!, StringComparison.Ordinal) < 0
                        && System.Text.Encoding.Latin1.GetString(image.Thumbnail).IndexOf(secret.GetString()!, StringComparison.Ordinal) < 0, $"{file}: {secret} is gone from the master and thumbnail");
            Require(image.ContentHash == PublishedAssets.Sha256Hex(image.Master) && MediaSniff.Image(image.Master).Kind == "webp", $"{file}'s master is a WebP hashed by its bytes");
            var again = CreatorImages.Normalize(bytes).Image!;
            Require(again.Master.AsSpan().SequenceEqual(image.Master) && again.Thumbnail.AsSpan().SequenceEqual(image.Thumbnail), $"{file} normalizes to identical bytes twice");
            Require(MediaSniff.Dimensions(image.Thumbnail, "webp") == (320, 180), $"{file}'s thumbnail is 320x180");
            var decoded = CreatorImages.DecodeMaster(image.Master)!.Value;
            var expected = File.ReadAllBytes(Path.Combine(Dir, c.GetProperty("rgba").GetString()!));
            if (c.GetProperty("lossy").GetBoolean())
            {
                var psnr = Psnr(decoded.Rgba, expected);
                Require(psnr >= 40, $"{file} decodes to Pillow's pixels (PSNR {psnr:0.0} dB ≥ 40)");
                lossyPsnr.Add(psnr);
            }
            else
                for (var i = 0; i < expected.Length; i += 4)
                    // A fully transparent pixel's colour is invisible and a lossless encoder may drop it.
                    Require(expected[i + 3] == 0 ? decoded.Rgba[i + 3] == 0 : decoded.Rgba.AsSpan(i, 4).SequenceEqual(expected.AsSpan(i, 4)),
                        $"{file}'s master is exactly Pillow's decode at pixel {i / 4 % w},{i / 4 / w}");
            if (file.StartsWith("orientation-"))
                Require(decoded.Rgba[0] > 200 && decoded.Rgba[1] < 60 && decoded.Rgba[2] < 60, $"{file}: the red marker is top-left after orientation");
            masters[file] = image;
        }
        Pass($"accepted uploads: {masters.Count} synthetic pictures (RGB, RGBA, grey and palette PNG; baseline and progressive JPEG; lossy and lossless-alpha WebP; very wide and very tall; JPEG with every EXIF orientation 2–8; a JPEG carrying EXIF and XMP text; {thin} extremely thin 8000x1 and 1x8000 pictures, scaled to the master like any other, shown with cover and refused as bad-framing with contain) normalize to a lossless WebP master hashed by its bytes, identically twice, with a 320x180 thumbnail; lossless sources equal Pillow's decode exactly (alpha kept), lossy ones {(lossyPsnr.All(double.IsPositiveInfinity) ? "exactly too (Skia and Pillow share libjpeg-turbo and libwebp)" : $"at {lossyPsnr.Min():0.0}–{lossyPsnr.Max():0.0} dB")}, and every orientation is applied as Pillow's exif_transpose applies it");
        return masters;
    }

    private static void Scaling()
    {
        // A 6000x3000 upload (within the limits) keeps its shape and is scaled down to the 4096 master long side.
        var info = new SKImageInfo(6000, 3000, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        using (var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(6000, 3000), [SKColors.Navy, SKColors.Gold], SKShaderTileMode.Clamp) })
            surface.Canvas.DrawRect(0, 0, 6000, 3000, paint);
        using var snapshot = surface.Snapshot();
        using var jpeg = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
        var (image, problem) = CreatorImages.Normalize(jpeg.ToArray());
        Require(image is { Width: 4096, Height: 2048, Scaled: true }, $"a 6000x3000 upload becomes a 4096x2048 master: {image?.Width}x{image?.Height} {problem?.Message}");
        var (mw, mh, scaled) = CuratedRenditions.MasterSize(6000, 3000);
        Require((mw, mh, scaled) == (4096, 2048, true), "which is masterSize's answer");
        Pass($"master scaling: a 6000x3000 JPEG ({jpeg.Size} bytes) keeps its shape and becomes a 4096x2048 lossless master, exactly masterSize's size; never scaled up");
    }

    private static async Task Variants(Dictionary<string, NormalizedImage> masters)
    {
        var work = Directory.CreateTempSubdirectory("ks155-b12-");
        try
        {
            var cases = new List<object>();
            var count = 0;
            foreach (var file in new[] { "rgb.png", "rgba.png", "wide.png", "tall.png", "orientation-6.jpg" })
            {
                var master = masters[file];
                var masterPath = Path.Combine(work.FullName, $"{count}-master.webp");
                File.WriteAllBytes(masterPath, master.Master);
                foreach (var (fit, x, y) in new (string, double?, double?)[] { ("cover", 0.5, 0.4), ("contain", null, null), ("cover", 0.0, 1.0) })
                {
                    var (variant, problem) = CreatorImages.Variant(master.Master, master.ContentHash, fit, x, y);
                    Require(variant is not null, $"{file} {fit} renders: {problem?.Message}");
                    var framing = PublishedAssetsSources.Framing(fit, x, y, out _, out _)!;
                    Require(variant!.Key == $"v1:{master.ContentHash}{framing}" && variant.BytesHash == PublishedAssets.Sha256Hex(variant.Bytes), $"{file} {fit}: the key is variantKey(contentHash, framing)");
                    Require(MediaSniff.Image(variant.Bytes).Kind == "webp" && MediaSniff.Dimensions(variant.Bytes, "webp") == (1600, 900) && variant.Bytes.Length <= 2 * 1024 * 1024, $"{file} {fit} is a 1600x900 WebP within 2 MB");
                    Require(CreatorImages.Variant(master.Master, master.ContentHash, fit, x, y).Variant!.Bytes.AsSpan().SequenceEqual(variant.Bytes), $"{file} {fit} renders identically twice");
                    var plan = CuratedRenditions.Plan(master.Width, master.Height, fit, x, y);
                    var path = Path.Combine(work.FullName, $"{count}-{fit}-{x}.webp");
                    File.WriteAllBytes(path, variant.Bytes);
                    cases.Add(new { name = $"{file} {variant.Key[68..]}", file = path, master = masterPath, @out = new[] { 1600, 900 },
                        sourceRect = new[] { plan.Source.X, plan.Source.Y, plan.Source.W, plan.Source.H }, destRect = new[] { plan.Dest.X, plan.Dest.Y, plan.Dest.W, plan.Dest.H } });
                }
                var thumbPlan = CuratedRenditions.Plan(master.Width, master.Height, "contain", null, null, 320, 180);
                var thumbPath = Path.Combine(work.FullName, $"{count}-thumb.webp");
                File.WriteAllBytes(thumbPath, master.Thumbnail);
                cases.Add(new { name = $"{file} thumbnail", file = thumbPath, master = masterPath, @out = new[] { 320, 180 },
                    sourceRect = new[] { thumbPlan.Source.X, thumbPlan.Source.Y, thumbPlan.Source.W, thumbPlan.Source.H }, destRect = new[] { thumbPlan.Dest.X, thumbPlan.Dest.Y, thumbPlan.Dest.W, thumbPlan.Dest.H } });
                count++;
            }
            var any = masters["rgb.png"];
            Require(CreatorImages.Variant(any.Master, any.ContentHash, "cover", 1.5, 0.5).Problem?.Code == "bad-framing" && CreatorImages.Variant(any.Master, any.ContentHash, "stretch", null, null).Problem?.Code == "bad-framing",
                "a focus outside 0–1 and an unknown fit are refused as bad-framing");
            Require(CreatorImages.Variant([1, 2, 3], any.ContentHash, "contain", null, null).Problem?.Code == "damaged", "a damaged stored master renders nothing");
            var casesFile = Path.Combine(work.FullName, "cases.json");
            await File.WriteAllTextAsync(casesFile, JsonSerializer.Serialize(cases));
            var start = new ProcessStartInfo("python", [Path.Combine(Dir, "verify-creator.py"), casesFile]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Require(process.ExitCode == 0, $"verify-creator.py ran: {error}");
            var results = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
            Require(results.Count == cases.Count, $"Pillow checked every variant and thumbnail ({results.Count}/{cases.Count})");
            var psnrs = new List<double>();
            foreach (var r in results)
            {
                Console.WriteLine($"  pillow: {r.ToJsonString()}");
                Require(r["format"]!.GetValue<string>() == "WEBP" && r["masterFormat"]!.GetValue<string>() == "WEBP", $"{r["name"]} and its master decode in Pillow as WebP");
                // Two resamplers differ on fine detail; a misplaced or mis-sized rectangle scores 10–15 dB, so 25 dB checks the geometry.
                Require(r["psnr"]!.GetValue<double>() >= 25, $"{r["name"]} matches Pillow's own render of the same rectangles (PSNR {r["psnr"]} dB ≥ 25)");
                Require(r["maxInBars"]!.GetValue<int>() <= 4, $"{r["name"]}'s bars are black (max {r["maxInBars"]})");
                psnrs.Add(r["psnr"]!.GetValue<double>());
            }
            Pass($"variants and thumbnails: {cases.Count} renders from 5 masters (RGB, RGBA, very wide, very tall, rotated) at cover 0.50,0.40, contain and cover 0.00,1.00 plus each thumbnail are WebP at 1600x900 or 320x180 under their variantKey, identical when rendered twice, decode in Pillow, match Pillow's own render of the same planRenditions rectangles at {psnrs.Min():0.0}–{psnrs.Max():0.0} dB, with black bars (8+ pixels from the picture, past the lossy deblocking filter); bad framings and a damaged master are refused");
        }
        finally { work.Delete(recursive: true); }
    }
}
