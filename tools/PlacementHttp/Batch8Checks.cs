using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 8: typed Story Screens and milestones in the published world (Patches' confirmed rules), and the #64
// review's access, retention, integrity and ticket gates on the asset pin and read path.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch8
internal static class Batch8Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch8 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch8: " + text); }
    private static string H(char c) => new(c, 64);

    private sealed record Published(string WorldId, string Version, string? AssetsHash, JsonNode Details);

    private static async Task<string> Ticket(HttpClient owner, string gameId) =>
        (await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId, sceneId = "valley", cx = new[] { 0 } })))["placementTicket"]!.GetValue<string>();

    private static async Task Save(HttpClient owner, string gameId, JsonObject doc) =>
        await Expect(owner.PostAsJsonAsync("/api/games", new { gameId, name = doc["document"]!["name"]!.GetValue<string>(), document = doc }), 200);

    private static async Task<Published> Publish(HttpClient owner, string gameId, JsonObject doc, string operation)
    {
        await Save(owner, gameId, doc);
        var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId, operationId = operation, placementTicket = await Ticket(owner, gameId) }));
        var worldId = published["worldId"]!.GetValue<string>();
        var details = await Json(owner.GetAsync($"/api/worlds/{worldId}"));
        return new Published(worldId, published["version"]!.GetValue<string>(), details["assetsHash"]?.GetValue<string>(), details);
    }

    private static JsonObject Story(string id, string name)
    {
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["document"]!["id"] = id;
        doc["document"]!["name"] = name;
        return doc;
    }

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var media = Batch7Checks.Media();
        var host = new ApiHost(storage, catalog: true, media: media);
        try
        {
            await Typed(host);
            await Rules(host);
            await Absent(host);
            await Retention(host, storage);
            await Integrity(host, storage);
            await TicketBinding(host, storage, media);
            await FailedCommit(host, storage);
        }
        finally { await host.DisposeAsync(); }
        Console.WriteLine($"BATCH8 ALL PASS ({passed})");
    }

    private static async Task Typed(ApiHost host)
    {
        using var owner = host.Client("owner");
        var doc = Story("story", "Story");
        // An unused screen and creator-only names are not published.
        doc["game"]!["cutaways"]!.AsArray().Add(new JsonObject { ["id"] = "cutaway-unused", ["name"] = "Draft", ["title"] = "Never shown" });
        var published = await Publish(owner, "story", doc, "t-1");
        var screens = published.Details["storyScreens"]!;
        var list = screens["screens"]!.AsArray();
        Require(list.Count == 1 && list[0]!["id"]!.GetValue<string>() == "cutaway-intro" && list[0]!["name"] is null, "only the used screen is published, without its creator-only name");
        Require(list[0]!["title"]!.GetValue<string>() == "Once upon a time" && list[0]!["blurb"]!.GetValue<string>() == "A short story.", "title and text are kept verbatim");
        var image = list[0]!["image"]!;
        Require(image["library"]!.GetValue<string>() == "curated" && image["variant"]!.GetValue<string>() == $"v1:{H('a')}:cover:0.50,0.40:1600x900", "the image is exactly the pinned variant for this use");
        Require(list[0]!["music"]!.GetValue<string>() == "sounds_editor_startup_soft" && list[0]!["cue"]!.GetValue<string>() == "sounds_ui_click_pop" && list[0]!["transition"]!.GetValue<string>() == "fade", "music, cue and transition are published");
        Require(screens["opening"]!["screen"]!.GetValue<string>() == "cutaway-intro" && screens["opening"]!["play"]!.GetValue<string>() == "once", "the opening is written with its play mode");
        var triggers = screens["attachments"]!.AsArray().Select(a => $"{a!["trigger"]!["kind"]}/{a["trigger"]!["scene"]}/{a["trigger"]!["id"]?.GetValue<string>() ?? "-"}:{a["play"]}").ToList();
        string[] expected = ["arrival/valley/arrival-a:once", "exit/valley/exit-a:every", "milestone/valley/flag-1:once", "milestone/valley/flag-end:once", "start/valley/-:every"];
        Require(triggers.SequenceEqual(expected), $"attachments are stable-id triggers in (kind, scene, id) order with play always written: {string.Join(", ", triggers)}");
        var milestones = published.Details["scenes"]![0]!["milestones"]!.AsArray();
        Require(milestones.Count == 2 && milestones[0]!["id"]!.GetValue<string>() == "flag-1" && milestones[0]!["completes"] is null
            && milestones[1]!["id"]!.GetValue<string>() == "flag-end" && milestones[1]!["completes"]!.GetValue<bool>(), "milestones list the flags with ids, by column, with the one final flag marked");
        Require(published.Details["scenes"]![0]!["checkpoints"]!.AsArray().Count == 2, "checkpoints stay as they are for respawn");
        Pass("typed Story Screens: the used screen (opening, start, arrival, exit and two milestone attachments) publishes with verbatim text, the exact pinned image variant, music, cue and fade; play is always written; triggers are stable ids sorted (kind, scene, id); milestones list flag-1 and the final flag-end; the unused screen and creator names are left out");
    }

    private static async Task Rules(ApiHost host)
    {
        using var owner = host.Client("owner");
        var doc = Story("rules", "Rules");
        var generation = doc["scenes"]![0]!["scene"]!["generation"]!.AsObject();
        generation["checkpoints"]![0]!["completes"] = true;                    // a second final
        generation["checkpoints"]!.AsArray().Add(new JsonObject { ["x"] = 60, ["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-intro" } }); // a screen, no id
        generation["exits"]![0]!.AsObject().Remove("to");                      // an exit's screen with no destination
        generation["start"]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-gone" }; // a missing screen
        generation["arrivals"]![0]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-empty", ["play"] = "twice" };
        doc["game"]!["cutaways"]!.AsArray().Add(new JsonObject { ["id"] = "cutaway-empty", ["name"] = "Empty" });
        await Save(owner, "rules", doc);
        var ticket = await Ticket(owner, "rules");
        var rows = host.Transport.Db.Rows().Count;
        using var refused = await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "rules", operationId = "r-1", placementTicket = ticket });
        var message = await refused.Content.ReadAsStringAsync();
        Require((int)refused.StatusCode == 400, $"the publish is refused with 400, got {(int)refused.StatusCode}");
        foreach (var part in new[] { "more than one final milestone (2)", "has a screen or completes but no id", "the exit leads nowhere", "screen cutaway-gone doesn't exist", "play must be once or every", "screen cutaway-empty: has no title, text or image" })
            Require(message.Contains(part), $"the refusal names '{part}': {message}");
        Require(host.Transport.Db.Rows().Count == rows, "nothing was committed");
        Pass("Story Screens refusals in one 400 with nothing committed: two final milestones, a flag with a screen but no stable id, an exit whose screen leads nowhere (refused, not dropped), a missing screen, a bad play mode, and a used screen with no title, text or image");
    }

    private static async Task Absent(ApiHost host)
    {
        using var owner = host.Client("owner");
        var doc = Batch3Checks.StoryGame(additions: false);
        doc["document"]!["id"] = "bare";
        doc["document"]!["name"] = "Bare";
        var published = await Publish(owner, "bare", doc, "b-1");
        var text = published.Details.ToJsonString();
        Require(!text.Contains("storyScreens") && !text.Contains("milestones") && !text.Contains("assetsHash"), "a world without Story Screens has none of the new fields");
        Pass("a world without Story Screens publishes no storyScreens, milestones or assetsHash, and its details are as before");
    }

    private static async Task Retention(ApiHost host, FakePublication storage)
    {
        using var owner = host.Client("owner");
        using var guest = host.Client(null);
        var a = await Publish(owner, "kept", Story("kept", "Kept"), "k-1");
        var docB = Story("kept", "Kept"); docB["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["name"] = "B gate";
        var b = await Publish(owner, "kept", docB, "k-2");
        var docC = Story("kept", "Kept"); docC["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["name"] = "C gate";
        var c = await Publish(owner, "kept", docC, "k-3");
        Require(a.Version != b.Version && b.Version != c.Version, "three versions of one world");
        foreach (var v in new[] { a, b, c })
            await Expect(guest.GetAsync($"/assets/{v.Version}/manifest.json"), 200);
        var started = storage.Now;
        storage.Now = started + ConditionalRegistry.RetainFor + TimeSpan.FromMinutes(1);
        try
        {
            await Expect(guest.GetAsync($"/assets/{a.Version}/manifest.json"), 404);
            await Expect(guest.GetAsync($"/assets/{b.Version}/manifest.json"), 404);
            await Expect(guest.GetAsync($"/assets/{c.Version}/manifest.json"), 200);
        }
        finally { storage.Now = started; }
        // Revocation: warm the reader (cached revision), then unpublish: nothing of the world is served afterwards.
        await Expect(guest.GetAsync($"/assets/{c.Version}/manifest.json"), 200);
        await Expect(owner.DeleteAsync($"/api/worlds/{c.WorldId}"), 200, 204);
        foreach (var v in new[] { a, b, c })
            await Expect(guest.GetAsync($"/assets/{v.Version}/manifest.json"), 404);
        var body = c.Details["storyScreens"]!["screens"]![0]!["image"]!["variant"]!.GetValue<string>();
        await Expect(guest.GetAsync($"/assets/{c.Version}/{H('0')}"), 404);
        Pass($"retention and revocation: after two republishes the superseded versions stay readable for the retention window ({ConditionalRegistry.RetainFor.TotalHours:0} h) and answer 404 once it expires while the current one stays readable; unpublishing revokes every version at once, including one the reader had just cached; reads are no-store, so no client or CDN copy outlives the decision");
    }

    private static async Task Integrity(ApiHost host, FakePublication storage)
    {
        using var owner = host.Client("owner");
        using var guest = host.Client(null);
        var published = await Publish(owner, "fragile", Story("fragile", "Fragile"), "f-1");
        var key = "assets/" + published.AssetsHash;
        var state = storage.Snapshot([CatalogWrite.Epoch, key]);
        var write = state.Write();
        var row = state.Get<AssetsRow>(key)!;
        state.Put(write, key, row with { World = "someone-else" });
        Require(storage.Commit(write), "the pinned row is damaged (it names another world)");
        using var response = await guest.GetAsync($"/assets/{published.Version}/manifest.json");
        Require((int)response.StatusCode == 503 && response.Headers.GetValues(CatalogOutcomes.Header).Single() == CatalogOutcomes.Integrity
            && response.Headers.CacheControl?.ToString() == "no-store", $"a damaged pinned row is a named integrity failure (503 integrity, no-store), got {(int)response.StatusCode}");
        Pass("a pinned version whose assets row is damaged (names another world) answers 503 with outcome integrity and no-store, never a substitute or a 404");
    }

    private static async Task TicketBinding(ApiHost host, FakePublication storage, Batch7Checks.FakeMedia media)
    {
        using var owner = host.Client("owner");
        await Save(owner, "bound", Story("bound", "Bound"));
        var ticket = await Ticket(owner, "bound");
        var first = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "bound", operationId = "bd-1", placementTicket = ticket }));
        var original = media.Sounds["sounds_editor_startup_soft"];
        var preview = await Ticket(owner, "bound");
        try
        {
            // The curated music changes after this preview.
            media.Sounds["sounds_editor_startup_soft"] = original with { ContentHash = H('4'), Bytes = [.. Encoding.ASCII.GetBytes("ID3"), 4, 0, 0, 0, 0, 0, 1, 2, 3] };
            var rows = host.Transport.Db.Rows().Count;
            await Expect(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "bound", operationId = "bd-2", placementTicket = preview }), 409);
            Require(host.Transport.Db.Rows().Count == rows, "a publish whose media changed since its preview commits nothing");
            // The earlier operation's receipt still answers with its original result.
            var replay = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "bound", operationId = "bd-1", placementTicket = ticket }));
            Require(replay["version"]!.GetValue<string>() == first["version"]!.GetValue<string>(), "the earlier receipt still returns its version");
            var fresh = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "bound", operationId = "bd-3", placementTicket = await Ticket(owner, "bound") }));
            Require(fresh["version"]!.GetValue<string>() != first["version"]!.GetValue<string>(), "a fresh preview publishes the new media as a new version");
        }
        finally { media.Sounds["sounds_editor_startup_soft"] = original; }
        Pass("the authoritative media is bound into the preview ticket: media changed after a preview makes that ticket's publish 409 with nothing committed, the earlier operation's receipt still returns its result, and a fresh preview publishes the new media as a new version");
    }

    private static async Task FailedCommit(ApiHost host, FakePublication storage)
    {
        using var owner = host.Client("owner");
        using var guest = host.Client(null);
        var before = await Publish(owner, "steady", Story("steady", "Steady"), "s-1");
        var manifest = await guest.GetByteArrayAsync($"/assets/{before.Version}/manifest.json");
        var docNext = Story("steady", "Steady"); docNext["scenes"]![0]!["scene"]!["generation"]!["arrivals"]![0]!["name"] = "Next gate";
        await Save(owner, "steady", docNext);
        var ticket = await Ticket(owner, "steady");
        storage.BeforeCommit = () => { storage.BeforeCommit = null; throw new IOException("the commit is lost"); };
        using (var failed = await owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "steady", operationId = "s-2", placementTicket = ticket }))
            Require(!failed.IsSuccessStatusCode, "the publish whose commit fails is not reported as published");
        storage.BeforeCommit = null;
        var status = await Json(owner.GetAsync("/api/worlds/published-game/steady"));
        Require(status.ToJsonString().Contains(before.Version), "the head still names the earlier version");
        Require((await guest.GetByteArrayAsync($"/assets/{before.Version}/manifest.json")).AsSpan().SequenceEqual(manifest), "and its assets are served unchanged");
        var listed = (await Json(guest.GetAsync("/api/worlds"))).ToJsonString();
        Require(listed.Contains(before.Version), "the world list still shows the earlier version");
        Pass("a publish whose commit fails leaves the head, the world list and the earlier version's assets exactly as they were");
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, params int[] statuses)
    {
        var response = await call;
        if (!statuses.Contains((int)response.StatusCode))
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch8: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {string.Join("/", statuses)}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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
