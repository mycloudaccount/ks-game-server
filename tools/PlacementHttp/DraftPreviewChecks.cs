using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 stage 4 (#153 8184909385, proposed): the draft contract's PREVIEW subset in the production composition, so Studio
// can preview unsaved terrain and Scene Forge scenes against the catalog-on API. Create a full world draft from the unsaved
// document, preview its chunks with the draft token, cancel it. No save, no publication, no promote / resolve / receipts.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --draft-previews
internal static class DraftPreviewChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS draft-previews {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL draft-previews: " + text); }
    private const string Drafts = "/api/worlds/placement-drafts";

    private static JsonObject World(string id, int seed)
    {
        var doc = Batch3Checks.StoryGame(additions: false);
        doc["document"]!["id"] = id; doc["document"]!["name"] = id;
        doc["scenes"]![0]!["scene"]!["generation"]!["seed"] = seed;
        return doc;
    }

    private static async Task<(int Status, string Body, string? ETag)> Post(HttpClient client, string path, object body, (string, string)? header = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (header is { } h) request.Headers.Add(h.Item1, h.Item2);
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.ETag?.Tag.Trim('"'));
    }

    private static Task<(int Status, string Body, string? ETag)> Save(HttpClient client, string id, JsonObject doc) =>
        Post(client, "/api/games", new { gameId = id, name = id, document = doc }, (StudioFields.Header, "effects-v1, story-screens-v1"));

    private static async Task<string?> Revision(HttpClient client, string id) =>
        (await client.GetAsync($"/api/games/{id}")).Headers.ETag?.Tag.Trim('"');

    private static Task<(int Status, string Body, string? ETag)> Draft(HttpClient client, string id, JsonObject doc, string? baseRevision, long epoch = 1, bool privateOnly = false) =>
        Post(client, Drafts, new { gameId = id, document = doc, baseRevision, editEpoch = epoch, privateOnly });

    private static Task<(int Status, string Body, string? ETag)> Preview(HttpClient client, string id, string? token, long epoch = 1, JsonNode? generation = null) =>
        Post(client, "/api/worlds/preview-chunks", token is null
            ? generation is null ? new { gameId = id, sceneId = "valley", cx = new[] { 0 } } : (object)new { gameId = id, sceneId = "valley", cx = new[] { 0 }, generation }
            : new { gameId = id, sceneId = "valley", cx = new[] { 0 }, draftToken = token, editEpoch = epoch });

    private static string Token(string body) => JsonNode.Parse(body)!["draftToken"]!.GetValue<string>();
    private static string Chunks(string body) => JsonNode.Parse(body)!["chunks"]!.ToJsonString();

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var host = DeployPrepChecks.Composed(new RecordingS3(), new FakeCatalog());
        try
        {
            using var owner = host.Client("owner");
            using var other = host.Client("other");
            using var anonymous = host.Client(null);

            // 1. An unsaved world (Scene Forge's new world, never saved): a draft of the document previews its terrain.
            var fresh = World("fresh", 11);
            Require((await Draft(anonymous, "fresh", fresh, null)).Status == 401, "anonymous draft creation is refused");
            var created = await Draft(owner, "fresh", fresh, null);
            Require(created.Status == 200, $"an unsaved world's draft is created: {created.Status} {created.Body}");
            var preview = await Preview(owner, "fresh", Token(created.Body));
            Require(preview.Status == 200 && JsonNode.Parse(preview.Body)!["chunks"]!.AsArray().Count == 1, $"its chunks preview through the draft token: {preview.Status} {preview.Body}");
            Require((await Preview(owner, "fresh", null, generation: fresh["scenes"]![0]!["scene"]!["generation"]!.DeepClone())).Status == 400, "unsaved settings without a draft are still refused (400), as today");
            Require((await Revision(owner, "fresh")) is null, "no save was written");
            Pass("an unsaved world's draft previews its terrain through the draft token; anonymous creation is refused; unsaved settings without a draft still answer 400; nothing is saved");

            // 2. A saved world with unsaved edits: the draft previews the EDITED terrain, the saved preview is unchanged.
            Require((await Save(owner, "edit", World("edit", 21))).Status == 200, "the saved world");
            var saved = await Revision(owner, "edit");
            var savedPreview = await Preview(owner, "edit", null);
            Require(savedPreview.Status == 200, "the saved scene previews");
            var edited = await Draft(owner, "edit", World("edit", 99), saved);
            Require(edited.Status == 200, $"the edit's draft: {edited.Status} {edited.Body}");
            var editedPreview = await Preview(owner, "edit", Token(edited.Body));
            Require(editedPreview.Status == 200 && Chunks(editedPreview.Body) != Chunks(savedPreview.Body), "the draft's terrain is the edited settings' terrain, not the saved one");
            var again = await Preview(owner, "edit", null);
            Require(Chunks(again.Body) == Chunks(savedPreview.Body) && await Revision(owner, "edit") == saved, "the saved world, its preview and its revision are unchanged by the draft");
            Pass("a saved world's unsaved edit previews its own (different) terrain through a draft; the saved scene's preview and revision are unchanged");

            // 3. Ownership and fencing: the draft contract's own.
            var token = Token(edited.Body);
            var foreign = await Preview(other, "edit", token);
            Require(foreign.Status is 404 or 409, $"another account can't use the token ({foreign.Status})");
            Require((await Preview(owner, "edit", token, epoch: 2)).Status == 409, "a different edit epoch is refused (409)");
            Require((await Draft(owner, "edit", World("edit", 50), "not-the-saved-revision")).Status == 409, "a draft against a stale base revision is refused (409)");
            Require((await Save(owner, "edit", World("edit", 22))).Status == 200, "a later save");
            Require((await Preview(owner, "edit", token)).Status == 409, "after a save, the old draft is stale (409)");
            var next = await Draft(owner, "edit", World("edit", 77), await Revision(owner, "edit"));
            Require(next.Status == 200 && (await Post(owner, Drafts + "/cancel", new { gameId = "edit", draftToken = Token(next.Body), editEpoch = 1 })).Status == 204, "a draft is cancelled (204)");
            Require((await Preview(owner, "edit", Token(next.Body))).Status == 409, "a cancelled draft no longer previews (409)");
            Pass("ownership and fencing hold: another account's use, a wrong edit epoch, a stale base revision, a draft after a save and a cancelled draft are all refused");

            // 4. The subset only: nothing that saves or publishes through drafts.
            Require((await Draft(owner, "edit", World("edit", 5), await Revision(owner, "edit"), privateOnly: true)).Status == 422, "private-only drafts (used only by promote) are refused");
            foreach (var path in new[] { Drafts + "/promote", Drafts + "/resolve", Drafts + "/edit/publication/op-1/resolve" })
            {
                var r = await Post(owner, path, new { gameId = "edit", draftToken = token, editEpoch = 1 });
                Require(r.Status is 404 or 405, $"{path} isn't mapped ({r.Status})");
            }
            foreach (var path in new[] { Drafts + "/edit", Drafts + "/edit/publication/op-1" })
            {
                var g = (int)(await owner.GetAsync(path)).StatusCode;
                Require(g is 404 or 405, $"GET {path} isn't mapped ({g})");
            }
            Pass("only create and cancel are mapped: promote, resolve, the publication-receipt routes and the draft read answer 404/405, and private-only drafts are refused (422), so saves still go only through the save path");
        }
        finally { await host.DisposeAsync(); }

        // 5. Catalog off (every deployment before the cutover): no draft route at all.
        var off = new ApiHost(new FakePublication(), catalog: false);
        try
        {
            using var owner = off.Client("owner");
            var r = await Post(owner, Drafts, new { gameId = "x", document = World("x", 1), baseRevision = (string?)null, editEpoch = 1 });
            Require(r.Status is 404 or 405, $"with the catalog off the route doesn't exist ({r.Status})");
        }
        finally { await off.DisposeAsync(); }
        Pass("with the catalog off, the draft route doesn't exist (the startup proof's forbidden list stays true)");

        // 6. The local catalog host (--serve's ApiHost, draftPreviews: true) maps the same subset, so local UI proofs run
        // against the real endpoint code; mapping it doesn't turn the registry's 4 MB request gate on before the host's
        // first world read (the inline upload transport's 8 MB refusals depend on that, as before).
        var local = new ApiHost(new FakePublication(), catalog: true, creatorLibrary: true, draftPreviews: true);
        try
        {
            using var owner = local.Client("owner");
            using (var big = new HttpRequestMessage(HttpMethod.Post, "/api/image-library/uploads") { Content = new ByteArrayContent(new byte[5 * 1024 * 1024]) { Headers = { ContentType = new("image/png") } } })
            {
                big.Headers.Add("Idempotency-Key", "big-1");
                big.Headers.Add("X-Ks-Image-Name", "Big");
                using var r = await owner.SendAsync(big);
                var body = await r.Content.ReadAsStringAsync();
                Require(body.Length > 0 && (int)r.StatusCode != 413, $"a 5 MB inline upload before any world read reaches the library, not the 4 MB gate: {(int)r.StatusCode} [{body}]");
            }
            var created = await Draft(owner, "local", World("local", 7), null);
            Require(created.Status == 200, $"the local host creates a draft: {created.Status} {created.Body}");
            var preview = await Preview(owner, "local", Token(created.Body));
            Require(preview.Status == 200, $"and previews through it: {preview.Status}");
            Require((await Post(owner, Drafts + "/cancel", new { gameId = "local", draftToken = Token(created.Body), editEpoch = 1 })).Status == 204, "and cancels it (204)");
            var promote = await Post(owner, Drafts + "/promote", new { gameId = "local", draftToken = Token(created.Body), editEpoch = 1 });
            Require(promote.Status is 404 or 405, $"promote stays unmapped on the local host ({promote.Status})");
        }
        finally { await local.DisposeAsync(); }
        // And a catalog host that didn't ask for it (every other check) maps nothing extra.
        var plain = new ApiHost(new FakePublication(), catalog: true);
        try
        {
            using var owner = plain.Client("owner");
            var r = await Draft(owner, "plain", World("plain", 3), null);
            Require(r.Status is 404 or 405, $"a catalog host without draftPreviews maps no draft route ({r.Status})");
        }
        finally { await plain.DisposeAsync(); }
        Pass("the local catalog host (--serve, --serve-async) maps the production create and cancel subset only, with CatalogComposition's endpoint class, without turning the 4 MB request gate on early; other harness hosts are unchanged");
        Console.WriteLine($"DRAFT PREVIEWS ALL PASS ({passed})");
    }
}
