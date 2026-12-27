using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
// #155 batch 9: C# parity with Patches' published Story Screens reference (editor `68021ea`): every case of
// schemas/published-story-screens/golden-v1.json (copied byte for byte) gives the exact canonical text, SHA-256,
// milestones text and problems in order; and the published version carries exactly that text.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch9
internal static class Batch9Checks
{
    private const string GoldenFile = "CAAF345119C6437C79FF97BCE98AFC7879681F4CE3590EFEC6DF685D99DB76FA";
    private const string EffectsFile = "7BC6C1322733F506879BC95834E5BAAECAC0434B2DFE9C29316744E2593BEF38";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch9 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch9: " + text); }

    internal static async Task Run()
    {
        var folder = Path.Combine(Fixtures(), "published-story-screens");
        // A Windows checkout may turn LF into CRLF; the fixture's identity is its LF bytes.
        var bytes = Encoding.UTF8.GetBytes(File.ReadAllText(Path.Combine(folder, "golden-v1.json"), Encoding.UTF8).Replace("\r\n", "\n"));
        Require(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) == GoldenFile, "the fixture is Patches' file at 68021ea (SHA-256 caaf3451…76fa)");
        using var golden = JsonDocument.Parse(bytes);
        var root = golden.RootElement;
        var payload = JsonNode.Parse(root.GetProperty("payload").GetRawText());
        var payloadText = PublishedAssets.BuildFromJson(payload!["worldId"], payload["images"], payload["sounds"]).Text!;
        Require(PublishedAssets.Sha256Hex(Encoding.UTF8.GetBytes(payloadText)) == root.GetProperty("payloadSource").GetProperty("sha256").GetString(), "the fixture's payload is the published-assets golden (c5aebd85…)");

        var canonical = 0;
        foreach (var c in root.GetProperty("canonical").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var built = StoryScreensBuilder.Build(c.GetProperty("world"), payload);
            Require(built.Problems.Count == 0, $"{name}: accepted, got {string.Join(" | ", built.Problems)}");
            var text = StoryScreensText.Of(built.Screens!);
            Require(text == c.GetProperty("storyScreensText").GetString(), $"{name}: canonical text\n  want {c.GetProperty("storyScreensText").GetString()}\n  got  {text}");
            Require(PublishedAssets.Sha256Hex(Encoding.UTF8.GetBytes(text)) == c.GetProperty("storyScreensSha256").GetString(), $"{name}: SHA-256");
            Milestones(name, built, c.GetProperty("milestonesText"));
            canonical++;
        }
        var absent = 0;
        foreach (var c in root.GetProperty("absent").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var built = StoryScreensBuilder.Build(c.GetProperty("world"), payload);
            Require(built.Problems.Count == 0 && built.Screens is null, $"{name}: publishes no storyScreens field");
            Milestones(name, built, c.GetProperty("milestonesText"));
            absent++;
        }
        var refusals = 0;
        foreach (var c in root.GetProperty("refusals").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var built = StoryScreensBuilder.Build(c.GetProperty("world"), payload);
            var want = c.GetProperty("problems").EnumerateArray().Select(p => p.GetString()!).ToList();
            Require(built.Screens is null && built.Problems.SequenceEqual(want), $"{name}: problems\n  want [{string.Join(" | ", want)}]\n  got  [{string.Join(" | ", built.Problems)}]");
            refusals++;
        }
        Require(canonical == 3 && absent == 2 && refusals == 19, $"the whole vector ran: {canonical} canonical, {absent} absent, {refusals} refusals");
        Pass($"parity with Patches' 68021ea golden: {canonical} canonical cases give the exact storyScreens text (UTF-8 literal, only \\\" \\\\ \\n escaped), SHA-256 and each scene's milestones text; {absent} absent cases publish no field; all {refusals} refusals give exactly her problems, in order");

        // The version itself carries those bytes: WorldDefinition serializes storyScreens and milestones as the canonical text.
        var first = root.GetProperty("canonical")[0];
        var built0 = StoryScreensBuilder.Build(first.GetProperty("world"), payload);
        var definition = new WorldDefinition("w", "W", "g", "m", "valley",
            [new SceneDefinition("valley", "Valley", 1, "forest", null, [], [], Milestones: built0.Milestones["valley"])], StoryScreens: built0.Screens);
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(definition, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Require(json.Contains("\"storyScreens\":" + first.GetProperty("storyScreensText").GetString(), StringComparison.Ordinal), "the version JSON embeds the exact canonical storyScreens text");
        Require(json.Contains("\"milestones\":" + first.GetProperty("milestonesText").GetProperty("valley").GetString(), StringComparison.Ordinal), "and the exact milestones text");
        var back = JsonSerializer.Deserialize<WorldDefinition>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Require(StoryScreensText.Of(back.StoryScreens!) == first.GetProperty("storyScreensText").GetString() && back.VersionHash == definition.VersionHash, "and reads back to the same text and version hash");
        Pass("the published version's JSON embeds exactly the canonical storyScreens and milestones text (so the version hash covers those bytes), and reads back to the same text and hash");

        // The saved document goes through the server's `cutawayWorldOf` twin: Batch 3's Story Screens document.
        var save = JsonSerializer.SerializeToElement(Batch3Checks.StoryGame(additions: true));
        var world = StoryScreensBuilder.WorldOf(save);
        var media = Batch7Checks.Media();
        var assets = PublishedAssetsSources.Build("world-1", PublishedAssetsSources.StoryScreenMedia(save).References, [], media);
        var fromSave = StoryScreensBuilder.Build(world, JsonNode.Parse(assets.Text!));
        Require(fromSave.Problems.Count == 0 && fromSave.Screens!.Attachments.Count == 5 && fromSave.Milestones["valley"].Count == 2, "a saved document reads through WorldOf into the same rules");
        Pass("a saved Studio document reads through the server's cutawayWorldOf twin into the same rules (5 attachments, 2 milestones)");
        EffectsParity();
        await RetentionEdges();
        await EffectsPublish();
        Console.WriteLine($"BATCH9 ALL PASS ({passed})");
    }

    private static void EffectsParity()
    {
        var raw = File.ReadAllText(Path.Combine(Fixtures(), "published-effects", "published-effects-v1.json"), Encoding.UTF8).Replace("\r\n", "\n");
        Require(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw))) == EffectsFile, "the effects fixture is Specter's file at 409247d");
        using var golden = JsonDocument.Parse(raw);
        var root = golden.RootElement;
        var presets = root.GetProperty("presets").EnumerateArray().Select(p => (p.GetProperty("id").GetString()!, p.GetProperty("trigger").GetString()!)).ToList();
        Require(presets.SequenceEqual(PublishedEffects.Presets), "the server's frozen preset IDs and triggers are the fixture's");
        int texts = 0, absent = 0, refused = 0;
        foreach (var c in root.GetProperty("cases").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var input = c.TryGetProperty("gameEffects", out var g) && g.ValueKind != JsonValueKind.Null ? JsonNode.Parse(g.GetRawText()) : null;
            var layout = c.GetProperty("layout").EnumerateArray().ToDictionary(s => s.GetProperty("scene").GetString()!,
                s => (IReadOnlyList<string>)s.GetProperty("placedEnemyIds").EnumerateArray().Select(e => e.GetString()!).ToList(), StringComparer.Ordinal);
            IReadOnlySet<string>? sounds = c.TryGetProperty("sounds", out var sv) && sv.ValueKind == JsonValueKind.Array ? sv.EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal) : null;
            var result = PublishedEffects.Build(input, layout, sounds);
            var expect = c.GetProperty("expect");
            if (expect.TryGetProperty("refused", out _))
            {
                Require(!result.Ok && result.Problems.Count > 0, $"{name}: refused (the reference gives {expect.GetProperty("problems").GetArrayLength()} problems), got ok");
                refused++;
                continue;
            }
            Require(result.Ok, $"{name}: accepted, got [{string.Join(" | ", result.Problems)}]");
            var warnings = expect.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
            Require(result.Warnings.SequenceEqual(warnings), $"{name}: warnings\n  want [{string.Join(" | ", warnings)}]\n  got  [{string.Join(" | ", result.Warnings)}]");
            if (expect.TryGetProperty("field", out _)) { Require(result.Text is null, $"{name}: no effects field"); absent++; continue; }
            var want = expect.GetProperty("text").GetString();
            Require(result.Text == want, $"{name}: canonical text\n  want {want}\n  got  {result.Text}");
            Require(PublishedAssets.Sha256Hex(Encoding.UTF8.GetBytes(result.Text!)) == expect.GetProperty("sha256").GetString(), $"{name}: SHA-256");
            texts++;
        }
        Require(texts == 5 && absent == 2 && refused == 14, $"the whole effects vector ran: {texts}/{absent}/{refused}");
        Pass($"parity with Specter's effects v1 fixture (409247d): {texts} canonical texts and SHA-256 exact (millionths, half away from zero, fixed key order, presets by ID), {absent} worlds publish no field, warnings for dropped assignments exact, all {refused} refusals refused; the server's frozen presets match the fixture's list");
    }

    private static async Task EffectsPublish()
    {
        FakePublication.UseAdapter = true;
        var host = new CatalogWriterChecks.ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media());
        try
        {
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            async Task<HttpResponseMessage> Publish(string gameId, JsonObject doc, string operation)
            {
                doc["document"]!["id"] = gameId;
                doc["document"]!["name"] = gameId;
                await Check(owner.PostAsJsonAsync("/api/games", new { gameId, name = gameId, document = doc }), 200);
                var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId, sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
                return await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId, operationId = operation, placementTicket = preview["placementTicket"]!.GetValue<string>() });
            }
            var doc = Batch3Checks.StoryGame(additions: true);
            // An enemy override for an enemy this revision doesn't have is dropped with a warning, not refused.
            doc["game"]!["effects"]!["scenes"] = new JsonObject { ["valley"] = new JsonObject { ["enemies"] = new JsonObject { ["gone-brick"] = new JsonObject { ["attackHit"] = new JsonArray("cue-1") } } } };
            var ok = await Check(Publish("fx", doc, "fx-1"), 200);
            var status = JsonNode.Parse(await ok.Content.ReadAsStringAsync())!;
            Require(status["warnings"]!.AsArray().Any(w => w!.GetValue<string>() == "Effects: scene \"valley\": enemy \"gone-brick\" isn't in this revision; its effects are left out"), "the dropped override is a publish warning in the reference's wording");
            var details = JsonNode.Parse(await guest.GetStringAsync($"/api/worlds/{status["worldId"]!.GetValue<string>()}"))!;
            var expected = PublishedEffects.Build(JsonNode.Parse(doc["game"]!["effects"]!.ToJsonString()),
                new Dictionary<string, IReadOnlyList<string>> { ["valley"] = [] }, new HashSet<string> { "sounds_ui_click_pop" });
            Require(expected.Text != null && details["effects"]!.ToJsonString() == expected.Text, $"the world details carry exactly the canonical effects text: {details["effects"]?.ToJsonString()}");
            var manifest = JsonNode.Parse(await guest.GetStringAsync(details["assetsUrl"]!.GetValue<string>()))!;
            Require(manifest["sounds"]!.AsArray().Any(s => s!["id"]!.GetValue<string>() == "sounds_ui_click_pop" && s["roles"]!.AsArray().Any(r => r!.GetValue<string>() == "effect-cue")), "the cue's sound is pinned with the effect-cue role in the same payload");

            var unknownSound = Batch3Checks.StoryGame(additions: true);
            unknownSound["game"]!["effects"]!["cues"]![0]!["sound"]!["soundId"] = "sounds_not_in_library";
            var refusedSound = await Publish("fx-sound", unknownSound, "fx-2");
            var soundMessage = await refusedSound.Content.ReadAsStringAsync();
            Require((int)refusedSound.StatusCode == 400 && soundMessage.Contains("sounds_not_in_library"), $"an effect sound outside the library refuses the publish: {soundMessage}");
            var unknownCue = Batch3Checks.StoryGame(additions: true);
            unknownCue["game"]!["effects"]!["world"]!["attackHit"] = new JsonArray("cue-missing");
            var refusedCue = await Publish("fx-cue", unknownCue, "fx-3");
            var cueMessage = await refusedCue.Content.ReadAsStringAsync();
            Require((int)refusedCue.StatusCode == 400 && cueMessage.Contains("Effects:") && cueMessage.Contains("cue-missing"), $"an assignment naming an unknown cue refuses the publish: {cueMessage}");
            var noEffects = Batch3Checks.StoryGame(additions: true);
            ((JsonObject)noEffects["game"]!).Remove("effects");
            var plain = JsonNode.Parse(await (await Check(Publish("fx-none", noEffects, "fx-4"), 200)).Content.ReadAsStringAsync())!;
            Require(!(await guest.GetStringAsync($"/api/worlds/{plain["worldId"]!.GetValue<string>()}")).Contains("\"effects\""), "a world without game.effects publishes no effects field");
        }
        finally { await host.DisposeAsync(); }
        Pass("effects v1 publish: the server builds Specter's canonical effects from game.effects against the revision's scenes and placed enemies, pins each named cue's sound with the effect-cue role in the same payload, and serves the exact text in the world details; a dropped enemy override is a warning in the reference's wording; an unknown cue or a sound outside the library refuses with 400; a world without effects has no field");
    }

    private static async Task RetentionEdges()
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var host = new CatalogWriterChecks.ApiHost(storage, catalog: true, media: Batch7Checks.Media());
        try
        {
            using var owner = host.Client("owner");
            using var guest = host.Client(null);
            async Task<(string World, string Version)> Publish(string gate, string operation)
            {
                var doc = Batch3Checks.StoryGame(additions: true);
                doc["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["name"] = gate;
                await Check(owner.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = doc }), 200);
                var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
                var published = JsonNode.Parse(await (await Check(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "story", operationId = operation, placementTicket = preview["placementTicket"]!.GetValue<string>() }), 200)).Content.ReadAsStringAsync())!;
                return (published["worldId"]!.GetValue<string>(), published["version"]!.GetValue<string>());
            }
            async Task<int> Status(string version) => (int)(await guest.GetAsync($"/assets/{version}/manifest.json")).StatusCode;
            var a = await Publish("A", "e-1");
            var same = await Publish("A", "e-2");
            Require(same.Version == a.Version && await Status(a.Version) == 200, "republishing unchanged content keeps the same version, served");
            var retained = storage.Read().Get<List<ConditionalRegistry.Retained>>("retained/" + a.World)!;
            Require(retained.Count == 0, "an unchanged republish retains nothing extra (the version is not its own predecessor)");
            var b = await Publish("B", "e-3");
            var back = await Publish("A", "e-4");
            Require(back.Version == a.Version && await Status(a.Version) == 200 && await Status(b.Version) == 200, "a rollback to A's content makes A current again and keeps B readable for its window");
            for (var i = 0; i < ConditionalRegistry.MaxRetained + 4; i++) await Publish($"G{i}", $"g-{i}");
            retained = storage.Read().Get<List<ConditionalRegistry.Retained>>("retained/" + a.World)!;
            Require(retained.Count == ConditionalRegistry.MaxRetained, $"retention is bounded to {ConditionalRegistry.MaxRetained} superseded versions, got {retained.Count}");
            Require(await Status(b.Version) == 404, "the oldest superseded versions drop out of retention first");
            await Check(owner.DeleteAsync($"/api/worlds/{a.World}"), 200, 204);
            var after = await Publish("Z", "z-1");
            Require(await Status(after.Version) == 200 && await Status(a.Version) == 404 && await Status(b.Version) == 404, "after an unpublish, a later republish serves only its own version: revoked versions stay unreachable");
            // A body the payload lists but the pinned row lacks is an integrity failure, not an unlisted 404.
            var details = JsonNode.Parse(await guest.GetStringAsync($"/api/worlds/{after.World}"))!;
            var hash = details["assetsHash"]!.GetValue<string>();
            var key = "assets/" + hash;
            var state = storage.Snapshot([CatalogWrite.Epoch, key]);
            var row = state.Get<AssetsRow>(key)!;
            var removed = row.Bodies.Keys.First();
            var write = state.Write();
            state.Put(write, key, row with { Bodies = row.Bodies.Where(p => p.Key != removed).ToDictionary(p => p.Key, p => p.Value) });
            Require(storage.Commit(write), "one body is dropped from the pinned row");
            using var listedMissing = await guest.GetAsync($"/assets/{after.Version}/{removed}");
            Require((int)listedMissing.StatusCode == 503 && listedMissing.Headers.GetValues(CatalogOutcomes.Header).Single() == CatalogOutcomes.Integrity, $"a listed body missing from the row is 503 integrity, got {(int)listedMissing.StatusCode}");
            Require((int)(await guest.GetAsync($"/assets/{after.Version}/{new string('0', 64)}")).StatusCode == 404, "an unlisted body is still 404");
        }
        finally { await host.DisposeAsync(); }
        Pass($"retention edges (#65 review): an unchanged republish keeps its version and retains nothing; a rollback to earlier content makes it current while the superseded version stays readable; retention is bounded to {ConditionalRegistry.MaxRetained} (oldest out first); after an unpublish a later republish serves only its own version; a listed body missing from the pinned row is 503 integrity while an unlisted one stays 404");
    }

    private static async Task<HttpResponseMessage> Check(Task<HttpResponseMessage> call, params int[] statuses)
    {
        var response = await call;
        Require(statuses.Contains((int)response.StatusCode), $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {string.Join("/", statuses)}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    private static void Milestones(string? name, BuiltStoryScreens built, JsonElement expected)
    {
        var want = expected.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var got = built.Milestones.ToDictionary(p => p.Key, p => StoryScreensText.Of(p.Value), StringComparer.Ordinal);
        Require(want.Count == got.Count && want.All(p => got.TryGetValue(p.Key, out var g) && g == p.Value), $"{name}: milestones text\n  want {string.Join("; ", want)}\n  got  {string.Join("; ", got)}");
    }

    private static string Fixtures()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "tools", "PlacementHttp", "published-story-screens")))
                    return Path.Combine(dir.FullName, "tools", "PlacementHttp");
        throw new InvalidDataException("FAIL batch9: fixtures not found");
    }
}
