using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 3: the published-assets canonical payload, verifier, limits and staging (C# twin of Studio's
// manifest.ts, checked against the shared golden vector and differential cases generated from manifest.ts), and the
// round trip of #166's additive document fields through /api/games and the publish parser.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch3
internal static class Batch3Checks
{
    private const string GoldenSha = "c5aebd855e02ec8894d9a533f687dfa6cc7c88b850a670afc9961dc0c47c76d9";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch3 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch3: " + text); }
    private static void Same(IReadOnlyList<string> actual, JsonNode? expected, string what)
    {
        var want = PublishedAssets.Strings(expected);
        Require(actual.SequenceEqual(want), $"{what}: expected [{string.Join(" | ", want)}], got [{string.Join(" | ", actual)}]");
    }

    internal static async Task Run()
    {
        var folder = Fixtures();
        var golden = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "golden-v1.json")))!;
        Golden(golden);
        Refusals(golden);
        Envelopes(golden);
        Malformed(golden);
        Differential(JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "differential-v1.json")))!);
        Verifier(golden);
        Staging();
        StagingRefusals();
        Pinning();
        await AdditiveFields();
        await StrictDeletes();
        Console.WriteLine($"BATCH3 ALL PASS ({passed})");
    }

    private static string Fixtures()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "published-assets")))
                    return Path.Combine(dir.FullName, "tools", "PlacementHttp", "published-assets");
        throw new InvalidDataException("FAIL batch3: tools/PlacementHttp/published-assets not found");
    }

    private static AssetsPayload Build(JsonNode set) => PublishedAssets.BuildFromJson(set["worldId"], set["images"], set["sounds"]);

    private static void Golden(JsonNode golden)
    {
        var built = Build(golden);
        Require(built.Problems.Count == 0, "the golden references are accepted: " + string.Join(" | ", built.Problems));
        Require(built.Text == golden["canonicalText"]!.GetValue<string>(), "the C# text equals the fixture's canonicalText byte for byte");
        Require(built.AssetsHash == golden["sha256"]!.GetValue<string>() && built.AssetsHash == GoldenSha, "and its SHA-256 is the pinned c5aebd85...76d9");
        Pass($"golden vector: the unordered, repeated references in golden-v1.json give exactly canonicalText ({built.Text!.Length} bytes) and sha256 {GoldenSha[..8]}...{GoldenSha[^4..]}");
    }

    private static void Refusals(JsonNode golden)
    {
        var count = 0;
        foreach (var refusal in PublishedAssets.Items(golden["refusals"]))
        {
            var built = Build(refusal!);
            Require(built.Text is null, $"{refusal!["name"]} is refused");
            Same(built.Problems, refusal!["problems"], refusal["name"]!.GetValue<string>());
            count++;
        }
        Require(count == 13, "the fixture has 13 refusal cases");
        Pass($"golden refusals: all {count} cases are refused with exactly the fixture's messages, in order");
    }

    private static void Malformed(JsonNode golden)
    {
        var count = 0;
        foreach (var c in PublishedAssets.Items(golden["malformed"]))
        {
            var built = Build(c!);
            Require(built.Text is null && built.AssetsHash is null && built.Problems.Count > 0, $"malformed case '{c!["name"]}' is refused with no text");
            count++;
        }
        Require(count == 15, $"the fixture has 15 malformed cases, got {count}");
        Pass($"golden malformed shapes: all {count} untrusted-JSON cases (lists, nulls and strings where objects or lists belong, keyless variants) are refused with no text and at least one problem, without throwing");
    }

    private static void Envelopes(JsonNode golden)
    {
        var count = 0;
        foreach (var c in PublishedAssets.Items(golden["envelopeCases"]))
        {
            var request = c!["request"]!;
            var problems = PublishedAssets.EnvelopeProblems(PublishedAssets.ReadEnvelope(c["envelope"]), PublishedAssets.Str(request, "worldId")!,
                PublishedAssets.Str(request, "revision")!, PublishedAssets.Str(c, "payloadHash")!, PublishedAssets.Str(c, "definitionAssetsHash"));
            Same(problems, c["problems"], c["name"]!.GetValue<string>());
            count++;
        }
        Require(count == 7, "the fixture has 7 envelope cases");
        Pass($"golden envelope cases: all {count} give exactly the fixture's problems (legacy S3 mode)");
    }

    private static void Differential(JsonNode file)
    {
        int accepted = 0, refused = 0, limited = 0, shuffled = 0;
        var random = new Random(155);
        foreach (var c in PublishedAssets.Items(file["cases"]))
        {
            var built = Build(c!);
            var text = PublishedAssets.Str(c, "text");
            var index = accepted + refused;
            Require(built.Text == text, $"case {index}: canonical text differs");
            Same(built.Problems, c!["problems"], $"case {index} problems");
            if (text is null) { refused++; continue; }
            accepted++;
            Require(built.AssetsHash == PublishedAssets.Str(c, "sha256"), $"case {index}: hash differs");
            var limits = PublishedAssets.CheckPublishLimits(built.Images, built.Sounds);
            Same(limits, c["limitProblems"], $"case {index} limits");
            if (limits.Count > 0) limited++;
            // Order must not matter.
            var images = PublishedAssets.ReadImages(c["images"]).Select(i => i with { Variants = i.Variants.OrderBy(_ => random.Next()).ToList() }).OrderBy(_ => random.Next());
            var sounds = PublishedAssets.ReadSounds(c["sounds"]).OrderBy(_ => random.Next());
            Require(PublishedAssets.Build(PublishedAssets.Str(c, "worldId"), images.ToList(), sounds.ToList()).Text == text, $"case {index}: text changed with order");
            shuffled++;
        }
        var commit = PublishedAssets.Str(file["source"], "commit")!;
        Require(accepted > 100 && refused > 500 && limited > 20, "the cases exercise acceptance, refusal and limits");
        Pass($"differential against manifest.ts at {commit[..7]}: {accepted + refused} reference sets give identical text, hash and problems ({accepted} accepted, {refused} refused); identical limit messages for every accepted set ({limited} over a limit); {shuffled} shuffled sets keep their text");
    }

    private static void Verifier(JsonNode golden)
    {
        var text = golden["canonicalText"]!.GetValue<string>();
        var bytes = Encoding.UTF8.GetBytes(text);
        Require(PublishedAssets.Verify(bytes, "world-1234", GoldenSha).Count == 0, "the canonical bytes verify");
        void Refuse(byte[] body, string world, string? hash, string problem, string what)
        {
            var problems = PublishedAssets.Verify(body, world, hash);
            Require(problems.SequenceEqual([problem]), $"{what}: expected [{problem}], got [{string.Join(" | ", problems)}]");
        }
        byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
        string HashOf(byte[] body) => PublishedAssets.Sha256Hex(body);
        Refuse(bytes, "world-1234", "f".PadRight(64, 'f'), "payload doesn't match the revision's assetsHash", "another hash");
        Refuse(bytes, "world-1234", null, "the revision names no valid assetsHash", "no hash");
        Refuse(bytes, "world-9999", GoldenSha, "payload is for another world", "another world");
        var pretty = Utf8(JsonNode.Parse(text)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Refuse(pretty, "world-1234", HashOf(pretty), "payload is not canonical", "whitespace, with its own matching hash");
        var reordered = JsonNode.Parse(text)!.AsObject();
        var images = reordered["images"]!.AsArray();
        var first = images[0]!.DeepClone();
        images.RemoveAt(0);
        images.Add(first);
        var reorderedBytes = Utf8(reordered.ToJsonString());
        Refuse(reorderedBytes, "world-1234", HashOf(reorderedBytes), "payload is not canonical", "images out of order");
        var extra = JsonNode.Parse(text)!.AsObject();
        extra["revision"] = "rev-7";
        var extraBytes = Utf8(extra.ToJsonString());
        Refuse(extraBytes, "world-1234", HashOf(extraBytes), "payload is not canonical", "an extra property");
        var schema2 = Utf8(text.Replace("{\"schema\":1,", "{\"schema\":2,"));
        Refuse(schema2, "world-1234", HashOf(schema2), "unknown payload schema", "another schema");
        var broken = bytes.Take(bytes.Length - 1).Concat(new byte[] { 0xff }).ToArray();
        Refuse(broken, "world-1234", HashOf(broken), "payload is not canonical", "invalid UTF-8");
        var invalid = Utf8(text.Replace("\"bytes\":3343", "\"bytes\":0"));
        Refuse(invalid, "world-1234", HashOf(invalid), "payload is not canonical", "a field its own builder refuses");
        var huge = new byte[PublishedAssets.MaxPayloadBytes + 1];
        Refuse(huge, "world-1234", HashOf(huge), "payload is too large", "an oversized body");
        var envelope = new AssetsEnvelope(1, "world-1234", "rev-7", GoldenSha);
        Require(PublishedAssets.VerifyEnvelope(bytes, envelope, "world-1234", "rev-7", GoldenSha).Count == 0, "the legacy envelope and payload verify");
        Require(PublishedAssets.VerifyEnvelope(bytes, envelope, "world-1234", "rev-8", GoldenSha).SequenceEqual(["envelope is for another revision"]), "and are refused for another revision");
        Require(PublishedAssets.VerifyEnvelope(pretty, envelope with { AssetsHash = HashOf(pretty) }, "world-1234", "rev-7", HashOf(pretty)).SequenceEqual(["payload is not canonical"]),
            "a matching legacy envelope over non-canonical bytes is still refused");
        Pass("verifier: catalog mode checks world and hash (the version row binds the revision) and refuses another hash, no hash, another world, whitespace, reordering, an extra property, another schema, invalid UTF-8, invalid fields and oversized bodies; legacy mode runs the envelope checks then the same content checks");
    }

    // --- Bodies with real signatures and headers (nothing here is decoded, only sniffed)

    internal static byte[] Png(int w, int h, bool animated = false)
    {
        var b = new List<byte> { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        void Chunk(string type, byte[] data)
        {
            b.AddRange(BigEndian(data.Length));
            b.AddRange(Encoding.ASCII.GetBytes(type));
            b.AddRange(data);
            b.AddRange(new byte[4]);
        }
        Chunk("IHDR", [.. BigEndian(w), .. BigEndian(h), 8, 6, 0, 0, 0]);
        if (animated) Chunk("acTL", [0, 0, 0, 2, 0, 0, 0, 0]);
        Chunk("IDAT", [1, 2, 3]);
        Chunk("IEND", []);
        return [.. b];
    }

    private static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    internal static byte[] Webp(int w, int h, bool animated = false)
    {
        var b = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(b, 0);
        BitConverter.GetBytes(22).CopyTo(b, 4);
        Encoding.ASCII.GetBytes("WEBPVP8X").CopyTo(b, 8);
        BitConverter.GetBytes(10).CopyTo(b, 16);
        b[20] = (byte)(animated ? 0x02 : 0);
        void U24(int at, int value) { b[at] = (byte)value; b[at + 1] = (byte)(value >> 8); b[at + 2] = (byte)(value >> 16); }
        U24(24, w - 1);
        U24(27, h - 1);
        return b;
    }

    internal static byte[] Jpeg(int w, int h)
    {
        var b = new List<byte> { 0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10 };
        b.AddRange(Encoding.ASCII.GetBytes("JFIF\0"));
        b.AddRange(new byte[9]);
        b.AddRange(new byte[] { 0xff, 0xc0, 0x00, 0x11, 0x08, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 0x03 });
        b.AddRange(new byte[9]);
        return [.. b];
    }

    private static byte[] Mp3(byte tag) => [.. Encoding.ASCII.GetBytes("ID3"), 4, 0, 0, 0, 0, 0, tag];
    private static byte[] Ogg(byte tag) => [.. Encoding.ASCII.GetBytes("OggS"), 0, 2, tag];
    private static string H(char c) => new(c, 64);

    private static StageVariant Cover(string contentHash, int x, int y, string body, int w = 1600, int h = 900) =>
        new($"v1:{contentHash}:cover:0.{x:00},0.{y:00}:{w}x{h}", "cover", new AssetFocus(x, y), w, h, body);

    private static void Staging()
    {
        var bodies = new Dictionary<string, byte[]>
        {
            ["forest-cover"] = Png(1600, 900),
            ["forest-contain"] = Webp(1600, 900),
            ["mine-cover"] = Jpeg(1600, 900),
            ["pop"] = Mp3(1),
            ["theme"] = Ogg(2),
        };
        var refs = new PublishedAssetRefs("world-1234",
            [
                new StageImage("curated", "voxel-env-03-autumn-woodland-bridge", H('a'), [Cover(H('a'), 50, 40, "forest-cover"),
                    new StageVariant($"v1:{H('a')}:contain:centred:1600x900", "contain", null, 1600, 900, "forest-contain")]),
                new StageImage("creator", "img-7f3a", H('d'), [Cover(H('d'), 50, 50, "mine-cover")]),
                new StageImage("curated", "voxel-env-03-autumn-woodland-bridge", H('a'), [Cover(H('a'), 50, 40, "forest-cover")]),
            ],
            [
                new StageSound("sounds_ui_click_pop", H('1'), 40120, 114, ["effect-cue"], "pop"),
                new StageSound("sounds_editor_startup_soft", H('3'), 2709504, 15360, ["story-screen-music"], "theme"),
                new StageSound("sounds_ui_click_pop", H('1'), 40120, 114, ["story-screen-cue"], "pop"),
            ]);
        var staged = PublishedAssetsStaging.Stage(refs, bodies);
        Require(staged.Problems.Count == 0 && staged.Text != null, "the staged references are accepted: " + string.Join(" | ", staged.Problems));
        var payload = JsonNode.Parse(staged.Text!)!;
        Require(payload["images"]!.AsArray().Count == 2 && payload["images"]![0]!["library"]!.GetValue<string>() == "creator"
            && payload["images"]![1]!["id"]!.GetValue<string>() == "voxel-env-03-autumn-woodland-bridge", "the repeated image merges and images sort by library (code units) then id");
        JsonNode? Variant(string fit) => PublishedAssets.Items(payload["images"]!.AsArray().First(i => i!["id"]!.GetValue<string>() == "voxel-env-03-autumn-woodland-bridge")!["variants"])
            .First(v => v!["fit"]!.GetValue<string>() == fit);
        var cover = Variant("cover")!;
        Require(cover["type"]!.GetValue<string>() == "image/png" && Variant("contain")!["type"]!.GetValue<string>() == "image/webp",
            "each variant's type is read from its signature");
        Require(cover["bytes"]!.GetValue<long>() == bodies["forest-cover"].Length && cover["bytesHash"]!.GetValue<string>() == PublishedAssets.Sha256Hex(bodies["forest-cover"]),
            "bytes and bytesHash are the server's own count and SHA-256 of the body");
        var pop = PublishedAssets.Items(payload["sounds"]).First(s => s!["id"]!.GetValue<string>() == "sounds_ui_click_pop")!;
        Require(pop["type"]!.GetValue<string>() == "audio/mpeg" && PublishedAssets.Strings(pop["roles"]).SequenceEqual(["effect-cue", "story-screen-cue"]), "the repeated sound merges its roles");
        Require(staged.Bodies.Count == 5 && staged.Bodies.All(b => PublishedAssets.Sha256Hex(b.Value) == b.Key), "the five bodies are staged under their own SHA-256");
        Require(PublishedAssets.Verify(Encoding.UTF8.GetBytes(staged.Text!), "world-1234", staged.AssetsHash).Count == 0, "the staged payload verifies against its hash");
        Pass($"staging: references plus rendition bodies (no client hash, size or type) give a canonical payload whose types come from signatures (PNG, WebP, JPEG, MP3, Ogg), with server-computed bytes and SHA-256; repeated references merge; 5 bodies staged by hash; assetsHash {staged.AssetsHash![..8]}... verifies");
    }

    private static void StagingRefusals()
    {
        var bodies = new Dictionary<string, byte[]>
        {
            ["ok"] = Png(1600, 900),
            ["gif"] = Encoding.ASCII.GetBytes("GIF89a....."),
            ["animated"] = Png(1600, 900, animated: true),
            ["animated-webp"] = Webp(1600, 900, animated: true),
            ["small"] = Webp(1280, 720),
            ["truncated"] = Png(1600, 900).Take(20).ToArray(),
            ["text"] = Encoding.ASCII.GetBytes("not a sound at all"),
            ["adts"] = [0xff, 0xf1, 0x50, 0x80],
            ["pop"] = Mp3(1),
            ["long"] = Mp3(2),
            ["stray"] = Mp3(3),
        };
        var sounds = new List<StageSound>
        {
            new("missing", H('1'), 10, 10, ["effect-cue"], "nowhere"),
            new("noise", H('2'), 10, 10, ["effect-cue"], "text"),
            new("aac", H('3'), 10, 10, ["effect-cue"], "adts"),
            new("long-cue", H('4'), 10, 6000, ["effect-cue"], "long"),
        };
        for (var i = 0; i < 64; i++) sounds.Add(new($"pop-{i}", H('5'), 10, 10, ["story-screen-cue"], "pop"));
        var refs = new PublishedAssetRefs("world-1234",
            [
                new StageImage("curated", "pictures", H('a'), [
                    Cover(H('a'), 50, 50, "ok"),
                    Cover(H('a'), 50, 51, "gif"),
                    Cover(H('a'), 50, 52, "animated"),
                    Cover(H('a'), 50, 53, "animated-webp"),
                    Cover(H('a'), 50, 54, "small"),
                    Cover(H('a'), 50, 55, "truncated"),
                    Cover(H('a'), 50, 56, "absent"),
                    new StageVariant($"v1:{H('a')}:cover:0.5,0.57:1600x900", "cover", new AssetFocus(50, 57), 1600, 900, "ok"),
                ]),
            ],
            sounds);
        var staged = PublishedAssetsStaging.Stage(refs, bodies);
        string V(int y) => $"image curated:pictures: variant v1:{H('a')}:cover:0.50,0.{y}:1600x900";
        string[] expected =
        [
            $"{V(51)} is not a WebP, PNG or JPEG picture",
            $"{V(52)} is animated",
            $"{V(53)} is animated",
            $"{V(54)} is 1280×720, not the framed size",
            $"{V(55)} has an unreadable header",
            $"{V(56)} has no body",
            "sound missing has no body",
            "sound noise is not an MP3, Ogg, WAV or MP4 sound",
            "sound aac is not an MP3, Ogg, WAV or MP4 sound",
            "body stray isn't used by any picture or sound",
            $"image curated:pictures: bad variant v1:{H('a')}:cover:0.5,0.57:1600x900",
            "A world can publish at most 64 sounds; this has 65.",
            "The effect sound long-cue is longer than 5 seconds.",
        ];
        Require(staged.Text is null && staged.AssetsHash is null && staged.Bodies.Count == 0, "nothing is staged when there is a problem");
        Require(staged.Problems.SequenceEqual(expected), "every problem in one refusal, in order:\n  " + string.Join("\n  ", staged.Problems));
        Pass($"staging refusals: one request with {expected.Length} problems (GIF, animated PNG and WebP, wrong header size, truncated header, missing bodies, non-audio and AAC-as-MP3 sounds, a stray body, a bad key, 65 sounds, a 6 s effect cue) answers all of them in one list and stages nothing");
    }

    private static void Pinning()
    {
        PublishedAssetRefs Refs(string body) => new("world-1234", [], [new StageSound("landing", H('7'), 100, 300, ["effect-cue"], body)]);
        var published = PublishedAssetsStaging.Stage(Refs("v1"), new Dictionary<string, byte[]> { ["v1"] = Mp3(1) });
        var text = published.Text!;
        // The creator edits the source sound afterwards; the next publish stages a new payload.
        var edited = PublishedAssetsStaging.Stage(Refs("v2"), new Dictionary<string, byte[]> { ["v2"] = Mp3(9) });
        Require(edited.AssetsHash != published.AssetsHash, "an edited source gives another assetsHash");
        Require(PublishedAssets.Verify(Encoding.UTF8.GetBytes(text), "world-1234", published.AssetsHash).Count == 0
            && PublishedAssets.Verify(Encoding.UTF8.GetBytes(edited.Text!), "world-1234", published.AssetsHash).Count == 1,
            "the old revision's hash still verifies only its own payload");
        Require(published.Bodies.Keys.Single() != edited.Bodies.Keys.Single(), "the edited body is stored under a new hash, beside the old one");
        var none = PublishedAssets.Build("world-1234", [], []);
        Require(!PublishedAssets.HasAssets(none.Images, none.Sounds), "a world with no assets has no payload");
        Pass("pinning: editing a published effect sound gives a new body hash and assetsHash; the earlier revision's hash still verifies only its own payload; a world with no assets has none");
    }

    // --- #166's additive document fields

    internal static JsonObject StoryGame(bool additions)
    {
        var cutaway = (string play) => new JsonObject { ["cutaway"] = "cutaway-intro", ["play"] = play };
        var generation = new JsonObject
        {
            ["seed"] = 81, ["placementVersion"] = "planned-v1",
            ["intendedArea"] = new JsonObject { ["startX"] = 0, ["endX"] = 128, ["fadeWidth"] = 16 },
            ["rules"] = new JsonArray(new JsonObject { ["stamp"] = "portal", ["fit"] = "FlatMain", ["required"] = true, ["guaranteedRepeatsPerSide"] = 0,
                ["repeatPastEdge"] = 16, ["continueNaturally"] = true, ["sameStampSpacing"] = 96, ["anyStampSpacing"] = 12, ["chance"] = 1 }),
            ["start"] = new JsonObject { ["x"] = 2 },
            ["checkpoints"] = new JsonArray(new JsonObject { ["x"] = 40 }, new JsonObject { ["x"] = 90 }),
            ["arrivals"] = new JsonArray(new JsonObject { ["id"] = "arrival-a", ["name"] = "Gate", ["x"] = 10 }),
            ["exits"] = new JsonArray(new JsonObject { ["id"] = "exit-a", ["x"] = 120, ["to"] = new JsonObject { ["scene"] = "valley", ["arrival"] = "arrival-a" } }),
        };
        var game = new JsonObject { ["startSceneId"] = "valley" };
        if (additions)
        {
            generation["start"]!["cutaway"] = cutaway("every");
            generation["checkpoints"]![0]!["id"] = "flag-1";
            generation["checkpoints"]![0]!["cutaway"] = cutaway("once");
            generation["checkpoints"]![1]!["id"] = "flag-end";
            generation["checkpoints"]![1]!["completes"] = true;
            // The final milestone must show a screen (Patches' rule 5, refused at publish otherwise).
            generation["checkpoints"]![1]!["cutaway"] = cutaway("once");
            generation["arrivals"]![0]!["cutaway"] = cutaway("once");
            generation["exits"]![0]!["cutaway"] = cutaway("every");
            game["cutaways"] = new JsonArray(new JsonObject
            {
                ["id"] = "cutaway-intro", ["name"] = "Intro", ["title"] = "Once upon a time", ["blurb"] = "A short story.",
                ["image"] = new JsonObject { ["library"] = "curated", ["id"] = "voxel-env-03", ["fit"] = "cover", ["focus"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.4 } },
                ["music"] = new JsonObject { ["id"] = "sounds_editor_startup_soft" }, ["cue"] = new JsonObject { ["id"] = "sounds_ui_click_pop" }, ["transition"] = "fade",
            });
            game["opening"] = cutaway("once");
            // A valid effects v1 document (Specter's shape): one cue with a sound, assigned at world level.
            game["effects"] = new JsonObject
            {
                ["cues"] = new JsonArray(new JsonObject { ["schemaVersion"] = 1, ["id"] = "cue-1", ["name"] = "Pop", ["trigger"] = "attackHit", ["sound"] = new JsonObject { ["soundId"] = "sounds_ui_click_pop", ["volume"] = 0.8 } }),
                ["world"] = new JsonObject { ["attackHit"] = new JsonArray("cue-1") },
                ["scenes"] = new JsonObject(),
            };
        }
        return new JsonObject
        {
            ["document"] = new JsonObject { ["schema"] = "ks.game", ["version"] = 1, ["id"] = "story", ["name"] = "Story" },
            ["game"] = game,
            ["scenes"] = new JsonArray(new JsonObject
            {
                ["document"] = new JsonObject { ["id"] = "valley", ["name"] = "Valley" },
                ["scene"] = new JsonObject { ["generation"] = generation },
                ["bricks"] = new JsonArray(),
            }),
        };
    }

    private static async Task AdditiveFields()
    {
        var with = StoryGame(additions: true);
        var without = StoryGame(additions: false);
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var legacy = new ApiHost(storage, catalog: false);
        // Batch 7: Story Screen media is pinned from the server's own media, so the publishing host is given some.
        var catalog = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media());
        try
        {
            foreach (var (host, mode) in new[] { (legacy, "legacy"), (catalog, "catalog") })
            {
                using var alice = host.Client("alice");
                await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = with }), 200);
                var read = await Json(alice.GetAsync("/api/games/story"));
                Require(JsonNode.DeepEquals(read["document"], with), $"{mode}: GET returns the additive fields exactly as saved");
                var listed = await Json(alice.GetAsync("/api/games"));
                Require(listed.ToJsonString().Contains("\"story\""), $"{mode}: the game is listed");
            }
            var definition = (JsonObject doc) =>
            {
                // The direct build is the unprepared path, so it reads the same document without placementVersion;
                // the HTTP publish below runs the prepared (planned-v1) path.
                var direct = doc.DeepClone().AsObject();
                var unprepared = direct["scenes"]![0]!["scene"]!["generation"]!.AsObject();
                unprepared.Remove("placementVersion");
                foreach (var rule in unprepared["rules"]!.AsArray())
                    foreach (var planned in new[] { "required", "guaranteedRepeatsPerSide", "repeatPastEdge", "continueNaturally" })
                        rule!.AsObject().Remove(planned);
                var game = GameWorldBuilder.Read(JsonSerializer.SerializeToElement(direct)) ?? throw new InvalidDataException("FAIL batch3: the canonical game reads");
                return JsonSerializer.Serialize(GameWorldBuilder.Build("world-fixed", game));
            };
            var withDefinition = definition(with);
            Require(withDefinition == definition(without), "the published world definition is identical with and without the additive fields");
            var generation = (JsonObject doc) => JsonSerializer.Serialize(SceneGenerationSettings.Parse(JsonSerializer.SerializeToElement(doc["scenes"]![0]!["scene"]!["generation"]), "Valley"));
            Require(generation(with) == generation(without), "the scene settings parse identically with and without them");
            Require(withDefinition.Contains("arrival-a") && withDefinition.Contains("exit-a"), "the markers themselves are still published");

            using var owner = catalog.Client("owner");
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = with }), 200);
            var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } }));
            var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "story", operationId = "story-1", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
            var world = await (await Expect(owner.GetAsync($"/api/worlds/{published["worldId"]!.GetValue<string>()}"), 200)).Content.ReadAsStringAsync();
            // Today's publish contract has no Story Screens or effects: they are carried by the save and dropped by publish.
            // Since batch 8 the used Story Screens and milestones are typed fields of the published world; effects wait for v1.
            Require(world.Contains("\"storyScreens\"") && world.Contains("cutaway-intro") && world.Contains("flag-end") && world.Contains("\"effects\"") && world.Contains("cue-1"), "the published world carries the typed Story Screens, milestones and effects v1");
        }
        finally
        {
            await legacy.DisposeAsync();
            await catalog.DisposeAsync();
        }
        Pass("#166 additive fields (marker cutaways, milestone id and completes, game.cutaways, game.opening, opaque game.effects) round-trip exactly through /api/games in legacy and catalog modes, leave the parsed scene settings and the published world definition unchanged, and the document previews and publishes through the catalog host; the published world carries the typed Story Screens and milestones (batch 8) and effects v1 (batch 9), with their media pinned by assetsHash (batch 7)");
    }

    // --- #59 review: strict mode enforces the expected revision and a durable key on DELETE

    private static async Task StrictDeletes()
    {
        FakePublication.UseAdapter = true;
        var strict = new ApiHost(new FakePublication(), catalog: true, registry: false, requireRevision: true);
        static object Save(int marker) => new { gameId = "doomed", name = "Doomed", document = new { document = new { schema = "ks.game", version = 1, id = "doomed", name = "Doomed" }, marker } };
        static string Key() => Guid.NewGuid().ToString("N");
        const string path = "/api/games/doomed";
        try
        {
            using var alice = strict.Client("alice");
            await Expect(alice.PostAsJsonAsync("/api/games", Save(1)), 200);
            var loaded = await Revision(alice, "doomed");
            await Outcome(alice.DeleteAsync(path), 428, CatalogOutcomes.RevisionRequired);
            await Outcome(Keyed(alice, Key(), c => c.DeleteAsync(path)), 428, CatalogOutcomes.RevisionRequired);
            await Outcome(IfMatch(alice, loaded, c => c.DeleteAsync(path)), 428, CatalogOutcomes.RevisionRequired);
            await Expect(alice.GetAsync(path), 200);
            var key = Key();
            await Expect(Keyed(alice, key, c => IfMatch(c, loaded, d => d.DeleteAsync(path))), 204);
            await Expect(alice.PostAsJsonAsync("/api/games", Save(2)), 200);
            // The same delete resent after the re-create replays its receipt and removes nothing.
            await Expect(Keyed(alice, key, c => IfMatch(c, loaded, d => d.DeleteAsync(path))), 204);
            // The old delete under a new key is stale against the re-created record.
            await Outcome(Keyed(alice, Key(), c => IfMatch(c, loaded, d => d.DeleteAsync(path))), 409, CatalogOutcomes.Stale);
            Require((await Json(alice.GetAsync(path)))["document"]!["marker"]!.GetValue<int>() == 2, "the re-created record survives both");
            var current = await Revision(alice, "doomed");
            await Expect(Keyed(alice, Key(), c => IfMatch(c, current, d => d.DeleteAsync(path))), 204);
            await Expect(alice.GetAsync(path), 404);
            await Expect(Keyed(alice, Key(), c => IfMatch(c, current, d => d.DeleteAsync(path))), 404);
        }
        finally
        {
            await strict.DisposeAsync();
        }
        Pass("strict DELETE (#59 review): no key, no If-Match, or neither answers 428 revision-required and deletes nothing; after a delete and re-create, resending the same key replays its receipt and an old delete under a new key answers 409 stale, so the re-created record survives; the current revision with a key deletes; a delete of nothing is a definite 404");
    }

    private static async Task<string> Revision(HttpClient client, string gameId)
    {
        using var response = await client.GetAsync($"/api/games/{gameId}");
        Require(response.IsSuccessStatusCode, "the game is readable");
        return response.Headers.ETag?.Tag?.Trim('"') ?? "";
    }

    private static Task<HttpResponseMessage> IfMatch(HttpClient client, string revision, Func<HttpClient, Task<HttpResponseMessage>> call)
    {
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue($"\"{revision}\""));
        return call(client).ContinueWith(t => { client.DefaultRequestHeaders.IfMatch.Clear(); return t; }).Unwrap();
    }

    private static Task<HttpResponseMessage> Keyed(HttpClient client, string key, Func<HttpClient, Task<HttpResponseMessage>> call)
    {
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", key);
        return call(client).ContinueWith(t => { client.DefaultRequestHeaders.Remove("Idempotency-Key"); return t; }).Unwrap();
    }

    private static async Task Outcome(Task<HttpResponseMessage> call, int status, string outcome)
    {
        using var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require((int)response.StatusCode == status, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} answers {status}, got {(int)response.StatusCode} {text[..Math.Min(200, text.Length)]}");
        Require(response.Headers.TryGetValues(CatalogOutcomes.Header, out var header) && header.Single() == outcome, $"the outcome header says {outcome}");
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch3: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        }
        return response;
    }

    private static async Task<JsonNode> Json(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} succeeds, got {(int)response.StatusCode} {text[..Math.Min(300, text.Length)]}");
        return JsonNode.Parse(text)!;
    }
}
