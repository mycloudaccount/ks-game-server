using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 7: the single catalog asset pin and read path. A publish builds the published-assets payload on the server
// from the save's Story Screen references and the server's own media, pins it in the world definition (assetsHash) and
// stores the payload and its bodies in the same transaction as the version; /assets/{version}/... serves them verified
// against the pin on every read. Also the version-hash regression for worlds that publish no assets.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch7
internal static class Batch7Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch7 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch7: " + text); }

    /// <summary>The server's curated media for these checks: one picture (one cover rendition) and two sounds.</summary>
    internal sealed class FakeMedia : IAuthoritativeMedia
    {
        internal readonly Dictionary<string, CuratedImage> Images = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, CuratedSound> Sounds = new(StringComparer.Ordinal);
        public CuratedImage? Image(string library, string id) => library == "curated" && Images.TryGetValue(id, out var image) ? image : null;
        public CuratedSound? Sound(string id) => Sounds.TryGetValue(id, out var sound) ? sound : null;
    }

    private static string H(char c) => new(c, 64);

    internal static byte[] Wav(int frames, int rate, int channels, byte fill = 0)
    {
        var data = new byte[frames * channels * 2];
        Array.Fill(data, fill);
        var b = new List<byte>();
        void Ascii(string s) => b.AddRange(Encoding.ASCII.GetBytes(s));
        void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
        void U16(ushort v) => b.AddRange(BitConverter.GetBytes(v));
        Ascii("RIFF"); U32((uint)(36 + data.Length)); Ascii("WAVE");
        Ascii("fmt "); U32(16); U16(1); U16((ushort)channels); U32((uint)rate); U32((uint)(rate * channels * 2)); U16((ushort)(channels * 2)); U16(16);
        Ascii("data"); U32((uint)data.Length); b.AddRange(data);
        return [.. b];
    }

    private static readonly byte[] Theme = [.. Encoding.ASCII.GetBytes("ID3"), 4, 0, 0, 0, 0, 0, 9, 9, 9];

    internal static FakeMedia Media()
    {
        var media = new FakeMedia();
        var cover = $"v1:{H('a')}:cover:0.50,0.40:1600x900";
        media.Images["voxel-env-03"] = new CuratedImage("curated", "voxel-env-03", H('a'), new Dictionary<string, byte[]> { [cover] = Batch3Checks.Png(1600, 900) });
        media.Sounds["sounds_ui_click_pop"] = new CuratedSound("sounds_ui_click_pop", H('1'), Wav(4410, 44100, 1), 4410, 44100, 1);
        media.Sounds["sounds_editor_startup_soft"] = new CuratedSound("sounds_editor_startup_soft", H('3'), Theme, 735000, 44100, 2);
        return media;
    }

    internal static async Task Run()
    {
        Hashes();
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var media = Media();
        var host = new ApiHost(storage, catalog: true, media: media);
        try
        {
            var first = await PinAndRead(host);
            await Republish(host, media, first);
            await Refusals(host, media);
            await Plain(host);
            await Corruption(host, storage, first);
        }
        finally { await host.DisposeAsync(); }
        await Ordinary();
        Console.WriteLine($"BATCH7 ALL PASS ({passed})");
    }

    private static void Hashes()
    {
        var current = Batch7Hashes.Current();
        foreach (var (name, hash) in Batch7Hashes.Pinned)
            Require(current.TryGetValue(name, out var now) && now == hash, $"{name} keeps its version hash {hash} (now {(current.TryGetValue(name, out var n) ? n : "missing")})");
        Require(current.Count == Batch7Hashes.Pinned.Count, "every fixture is pinned");
        Pass($"version-hash regression: {current.Count} fixtures (built-in worlds, Studio worlds with and without #166's fields) keep exactly the hashes they had at acdc807, before WorldDefinition gained the optional assetsHash");
    }

    private sealed record Published(string WorldId, string Version, string AssetsHash, JsonNode Payload);

    private static async Task<Published> Publish(HttpClient owner, string gameId, JsonObject doc, string operation)
    {
        await Expect(owner.PostAsJsonAsync("/api/games", new { gameId, name = doc["document"]!["name"]!.GetValue<string>(), document = doc }), 200);
        var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId, sceneId = "valley", cx = new[] { 0 } }));
        var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId, operationId = operation, placementTicket = preview["placementTicket"]!.GetValue<string>() }));
        var worldId = published["worldId"]!.GetValue<string>();
        var version = published["version"]!.GetValue<string>();
        var world = await Json(owner.GetAsync($"/api/worlds/{worldId}"));
        var text = world.ToJsonString();
        var assetsHash = FindAssetsHash(world);
        if (assetsHash is null) return new Published(worldId, version, "", new JsonObject());
        using var manifest = await owner.GetAsync($"/assets/{version}/manifest.json");
        Require(manifest.IsSuccessStatusCode, $"the manifest of {version} is served, got {(int)manifest.StatusCode}");
        var bytes = await manifest.Content.ReadAsByteArrayAsync();
        Require(PublishedAssets.Verify(bytes, worldId, assetsHash).Count == 0, "the served manifest is canonical for the world and hashes to the pinned assetsHash");
        Require(manifest.Headers.CacheControl?.ToString() == "no-store", "and is never cached (no-store) until a CDN revocation policy is approved");
        return new Published(worldId, version, assetsHash, JsonNode.Parse(bytes)!);
    }

    private static string? FindAssetsHash(JsonNode node) => node switch
    {
        JsonObject o => o.FirstOrDefault(p => p.Key.Equals("assetsHash", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>()
            ?? o.Select(p => p.Value is null ? null : FindAssetsHash(p.Value)).FirstOrDefault(v => v != null),
        JsonArray a => a.Select(i => i is null ? null : FindAssetsHash(i)).FirstOrDefault(v => v != null),
        _ => null,
    };

    private static async Task<Published> PinAndRead(ApiHost host)
    {
        using var owner = host.Client("owner");
        using var guest = host.Client(null);
        var published = await Publish(owner, "story", Batch3Checks.StoryGame(additions: true), "a-1");
        Require(published.AssetsHash.Length == 64, "the published world pins an assetsHash");
        var details = await Json(owner.GetAsync($"/api/worlds/{published.WorldId}"));
        Require(details["assetsUrl"]!.GetValue<string>() == $"/assets/{published.Version}/manifest.json", "the world details point at the version's manifest");
        var payload = published.Payload;
        var image = payload["images"]![0]!;
        var variant = image["variants"]![0]!;
        Require(image["library"]!.GetValue<string>() == "curated" && image["contentHash"]!.GetValue<string>() == H('a')
            && variant["key"]!.GetValue<string>() == $"v1:{H('a')}:cover:0.50,0.40:1600x900" && variant["type"]!.GetValue<string>() == "image/png",
            "the picture is the curated source's exact cover rendition at the screen's framing, typed from its bytes");
        var sounds = payload["sounds"]!.AsArray().ToDictionary(s => s!["id"]!.GetValue<string>(), s => s!);
        var pop = sounds["sounds_ui_click_pop"];
        Require(pop["type"]!.GetValue<string>() == "audio/wav" && pop["durationMs"]!.GetValue<long>() == 100 && pop["decodedBytes"]!.GetValue<long>() == 4800 * 4
            && PublishedAssets.Strings(pop["roles"]).SequenceEqual(["effect-cue", "story-screen-cue"]),
            "the cue's duration (100 ms) and decoded size (4800 frames at 48 kHz × 1 channel × 4 bytes) are derived on the server from the source's sample counts, checked against its WAV header, and the sound is pinned for both the screen cue and the effect cue that use it");
        var theme = sounds["sounds_editor_startup_soft"];
        Require(theme["durationMs"]!.GetValue<long>() == 16666 && theme["decodedBytes"]!.GetValue<long>() == 800000 * 2 * 4, "the music's duration and decoded size are derived the same way");
        var listed = new[] { variant["bytesHash"]!.GetValue<string>(), pop["bytesHash"]!.GetValue<string>(), theme["bytesHash"]!.GetValue<string>() };
        var media = Media();
        var sources = new Dictionary<string, byte[]>
        {
            [listed[0]] = media.Images["voxel-env-03"].Renditions.Values.Single(),
            [listed[1]] = media.Sounds["sounds_ui_click_pop"].Bytes,
            [listed[2]] = Theme,
        };
        foreach (var hash in listed)
        {
            using var body = await guest.GetAsync($"/assets/{published.Version}/{hash}");
            Require(body.IsSuccessStatusCode && (await body.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(sources[hash]), $"the body {hash[..8]} is served byte-for-byte from the pin");
            Require(body.Content.Headers.ContentType?.MediaType is "image/png" or "audio/wav" or "audio/mpeg", "with its sniffed type");
        }
        await Expect(guest.GetAsync($"/assets/{published.Version}/{H('9')}"), 404);
        await Expect(guest.GetAsync($"/assets/{published.Version}/not-a-hash"), 404);
        await Expect(guest.GetAsync($"/assets/0000000000000000/manifest.json"), 404);
        Pass($"pin and read: publishing a world whose opening Story Screen uses a curated picture, music and a cue pins assetsHash {published.AssetsHash[..8]}…; the payload's bytes, types, sizes, durations and decoded sizes are the server's own; /assets/{{version}}/manifest.json verifies against the pin, is served no-store, and each listed body is served byte-for-byte with its type; unlisted, malformed and unknown addresses answer 404");
        return published;
    }

    private static async Task Republish(ApiHost host, FakeMedia media, Published first)
    {
        using var owner = host.Client("owner");
        using var guest = host.Client(null);
        var oldBody = first.Payload["sounds"]!.AsArray().First(s => s!["id"]!.GetValue<string>() == "sounds_ui_click_pop")!["bytesHash"]!.GetValue<string>();
        // The curated cue is replaced (a content update); a later publish pins the new bytes, the old revision keeps its own.
        media.Sounds["sounds_ui_click_pop"] = new CuratedSound("sounds_ui_click_pop", H('2'), Wav(4410, 44100, 1, fill: 7), 4410, 44100, 1);
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["name"] = "North gate";
        var second = await Publish(owner, "story", doc, "a-2");
        Require(second.WorldId == first.WorldId && second.Version != first.Version && second.AssetsHash != first.AssetsHash, "the republish is a new version with a new assetsHash");
        Require((await guest.GetByteArrayAsync($"/assets/{first.Version}/manifest.json")).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(first.Payload.ToJsonString())),
            "the earlier version still serves exactly its own manifest");
        using (var old = await guest.GetAsync($"/assets/{first.Version}/{oldBody}"))
            Require(old.IsSuccessStatusCode && (await old.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(Wav(4410, 44100, 1)), "and its own cue bytes");
        await Expect(guest.GetAsync($"/assets/{second.Version}/{oldBody}"), 404);
        Pass("pinning: after the curated cue changes, a republish pins the new bytes under a new assetsHash, while the earlier version keeps serving its own manifest and cue byte-for-byte; the old cue is not readable through the new version");
    }

    private static async Task Refusals(ApiHost host, FakeMedia media)
    {
        using var owner = host.Client("owner");
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["document"]!["id"] = "refused";
        doc["document"]!["name"] = "Refused";
        var screen = doc["game"]!["cutaways"]![0]!.AsObject();
        screen["image"] = new JsonObject { ["library"] = "creator", ["id"] = "img-7f3a" };
        screen["music"] = new JsonObject { ["id"] = "not-in-library" };
        doc["game"]!["cutaways"]!.AsArray().Add(new JsonObject { ["id"] = "cutaway-second", ["name"] = "Second", ["image"] = new JsonObject { ["library"] = "curated", ["id"] = "voxel-env-03", ["fit"] = "contain" } });
        doc["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-second" };
        doc["scenes"]![0]!["scene"]!["generation"]!["exits"]![0]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-missing" };
        media.Sounds["sounds_ui_click_pop"] = new CuratedSound("sounds_ui_click_pop", H('1'), Wav(4410, 44100, 1), 4000, 44100, 1);
        await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "refused", name = "Refused", document = doc }), 200);
        var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "refused", sceneId = "valley", cx = new[] { 0 } }));
        var rows = host.Transport.Db.Rows().Count;
        using var refused = await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "refused", operationId = "r-1", placementTicket = preview["placementTicket"]!.GetValue<string>() });
        var message = (await refused.Content.ReadAsStringAsync());
        Require((int)refused.StatusCode == 400, $"the publish is refused (400), got {(int)refused.StatusCode} {message}");
        foreach (var part in new[] { "creator pictures can't be published yet", "not-in-library is not in the sound library", "no contain rendition of voxel-env-03",
                     "screen cutaway-missing doesn't exist", "does not match its WAV header" })
            Require(message.Contains(part), $"the refusal names '{part}': {message}");
        Require(host.Transport.Db.Rows().Count == rows, "nothing was committed");
        media.Sounds["sounds_ui_click_pop"] = new CuratedSound("sounds_ui_click_pop", H('2'), Wav(4410, 44100, 1, fill: 7), 4410, 44100, 1);
        Pass("refusals: a creator picture (no server-side creator library: fails closed), a sound outside the library, a framing the curated library has no rendition for, an attachment to a missing screen and a recorded measurement that contradicts the WAV header are all named in one 400, and nothing is committed");
    }

    private static async Task Plain(ApiHost host)
    {
        using var owner = host.Client("owner");
        var doc = Batch3Checks.StoryGame(additions: false);
        doc["document"]!["id"] = "plain";
        doc["document"]!["name"] = "Plain";
        var published = await Publish(owner, "plain", doc, "p-1");
        Require(published.AssetsHash == "", "a world without Story Screens pins no assets");
        var world = (await Json(owner.GetAsync($"/api/worlds/{published.WorldId}"))).ToJsonString();
        Require(!world.Contains("assetsHash", StringComparison.OrdinalIgnoreCase), "and its world document has no assetsHash field");
        await Expect(owner.GetAsync($"/assets/{published.Version}/manifest.json"), 404);
        Pass("a world with no Story Screens publishes exactly as before: no assetsHash field, no manifest (404)");
    }

    private static async Task Corruption(ApiHost host, FakePublication storage, Published first)
    {
        using var guest = host.Client(null);
        storage.Corrupt = true;
        try
        {
            using var response = await guest.GetAsync($"/assets/{first.Version}/manifest.json");
            Require((int)response.StatusCode == 503 && response.Headers.CacheControl?.ToString() == "no-store", $"a stored payload that fails verification answers 503 no-store, got {(int)response.StatusCode}");
        }
        finally { storage.Corrupt = false; }
        await Expect(guest.GetAsync($"/assets/{first.Version}/manifest.json"), 200);
        Pass("a stored object that fails verification on read answers 503 with no-store (never cached), and reads recover when the store does");
    }

    private static async Task Ordinary()
    {
        var host = new ApiHost(new FakePublication(), catalog: false);
        try { await Expect(host.Client(null).GetAsync("/assets/0123456789abcdef/manifest.json"), 404); }
        finally { await host.DisposeAsync(); }
        Pass("ordinary (legacy) mode pins no assets: the asset routes answer 404");
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch7: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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
