using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using ApiHost = CatalogWriterChecks.ApiHost;
using RecordingS3 = CatalogWriterChecks.RecordingS3;
// #155 (#153 8137802119): rollback protection for Effects and Story Screens. An older Studio's save would silently
// drop fields it has no model for; the API refuses it (409 studio-fields) when the stored world uses them and the
// client doesn't declare them in X-Ks-Studio-Fields. Proven on every world-writing route (save, move, the raw upload
// over a save path), in catalog mode (the production composition) and legacy mode, including concurrent writes.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --studio-fields
internal static class StudioFieldsChecks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS studio-fields {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL studio-fields: " + text); }
    private const string Both = "effects-v1, story-screens-v1";

    private static JsonObject Full(string id)
    {
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["document"]!["id"] = id; doc["document"]!["name"] = id;
        return doc;
    }

    /// <summary>What an older Studio sends back: the world without the fields it has no model for.</summary>
    private static JsonObject Old(JsonObject doc, bool effects = true, bool screens = true)
    {
        var copy = doc.DeepClone().AsObject();
        var game = copy["game"]!.AsObject();
        if (effects) game.Remove("effects");
        if (screens)
        {
            game.Remove("cutaways"); game.Remove("opening");
            foreach (var scene in copy["scenes"]!.AsArray())
                if (scene!["scene"]?["generation"] is JsonObject generation)
                {
                    (generation["start"] as JsonObject)?.Remove("cutaway");
                    foreach (var list in new[] { "checkpoints", "arrivals", "exits" })
                        foreach (var marker in generation[list]?.AsArray() ?? []) (marker as JsonObject)?.Remove("cutaway");
                }
        }
        return copy;
    }

    private static async Task<(int Status, string Outcome, string Body)> Save(HttpClient client, string id, JsonObject doc, string? fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/games") { Content = JsonContent.Create(new { gameId = id, name = id, document = doc }) };
        if (fields is not null) request.Headers.Add(StudioFields.Header, fields);
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, response.Headers.TryGetValues(CatalogOutcomes.Header, out var o) ? o.Single() : "", await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonNode?> Stored(HttpClient client, string id) =>
        JsonNode.Parse(await client.GetStringAsync($"/api/games/{id}"))!["document"];

    private static bool HasEffects(JsonNode? doc) => doc?["game"]?["effects"] is not null;
    private static bool HasScreens(JsonNode? doc) => doc?["game"]?["cutaways"] is JsonArray { Count: > 0 };

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        foreach (var (mode, make) in new (string, Func<ApiHost>)[]
        {
            ("catalog", () => DeployPrepChecks.Composed(new RecordingS3(), new FakeCatalog())),
            ("legacy", () => new ApiHost(new FakePublication(), catalog: false)),
        })
        {
            var host = make();
            try
            {
                using var owner = host.Client("owner");
                await Saves(mode, owner);
                await Partial(mode, owner);
                await Uploads(mode, owner);
                if (mode == "catalog") await Moves(owner);
            }
            finally { await host.DisposeAsync(); }
        }
        await Concurrency();
        await Cors();
        Console.WriteLine($"STUDIO FIELDS ALL PASS ({passed})");
    }

    private static async Task Cors()
    {
        // Same-origin on CloudFront needs no CORS, and /api/* forwards every viewer header; a cross-origin Studio is
        // still allowed to send the header (Program.cs: AllowAnyHeader for the configured origins).
        var host = new ApiHost(new FakePublication(), catalog: false, settings: new Dictionary<string, string> { ["Cors:AllowedOrigins:0"] = "https://studio.example" });
        try
        {
            using var client = host.Client(null);
            using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/games");
            preflight.Headers.Add("Origin", "https://studio.example");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type, x-ks-studio-fields");
            using var response = await client.SendAsync(preflight);
            var allowed = response.Headers.TryGetValues("Access-Control-Allow-Headers", out var h) ? string.Join(",", h) : "";
            Require(response.IsSuccessStatusCode && allowed.Contains("x-ks-studio-fields", StringComparison.OrdinalIgnoreCase), $"the preflight allows the header ({(int)response.StatusCode}, {allowed})");
        }
        finally { await host.DisposeAsync(); }
        Pass("CORS: a preflight from a configured Studio origin allows X-Ks-Studio-Fields (the API allows any header for its configured origins; on CloudFront the request is same-origin and /api/* forwards viewer headers)");
    }

    private static async Task Saves(string mode, HttpClient owner)
    {
        // A current Studio saves the world with Effects and Story Screens.
        Require((await Save(owner, "story", Full("story"), Both)).Status == 200, $"{mode}: a current Studio saves a world with Effects and Story Screens");
        // An older Studio (no header) reopens and saves it without them: refused, the stored world unchanged.
        var old = await Save(owner, "story", Old(Full("story")), null);
        Require(old.Status == 409 && old.Outcome == StudioFields.Outcome && old.Body.Contains("Effects and Story Screens"), $"{mode}: an old Studio's save that drops both is refused 409 studio-fields: {old.Status} {old.Body}");
        Require(HasEffects(await Stored(owner, "story")) && HasScreens(await Stored(owner, "story")), $"{mode}: the stored world still has both");
        // Dropping only one is refused for that one; a client declaring only Effects can't drop Story Screens.
        var screensOnly = await Save(owner, "story", Old(Full("story"), effects: false), "effects-v1");
        Require(screensOnly.Status == 409 && screensOnly.Body.Contains("Story Screens") && !screensOnly.Body.Contains("Effects and"), $"{mode}: declaring only effects-v1 can't drop Story Screens: {screensOnly.Body}");
        // Each kind of Story Screens use is protected on its own: the opening, the screens list, a marker's screen.
        var openingOnly = Full("opening"); ((JsonObject)openingOnly["game"]!).Remove("cutaways");
        foreach (var scene in openingOnly["scenes"]!.AsArray()) if (scene!["scene"]?["generation"] is JsonObject g) { (g["start"] as JsonObject)?.Remove("cutaway"); foreach (var l in new[] { "checkpoints", "arrivals", "exits" }) foreach (var m in g[l]?.AsArray() ?? []) (m as JsonObject)?.Remove("cutaway"); }
        Require((await Save(owner, "opening", openingOnly, Both)).Status == 200 && (await Save(owner, "opening", Old(openingOnly), null)).Status == 409, $"{mode}: a world whose only Story Screens use is its opening is protected");
        // An old Studio that sends the fields back unchanged (it kept them) saves.
        Require((await Save(owner, "story", Full("story"), null)).Status == 200, $"{mode}: a save without the header that keeps the fields is accepted");
        // A current Studio may remove them on purpose.
        Require((await Save(owner, "story", Old(Full("story")), "Story-Screens-v1 , EFFECTS-V1")).Status == 200 && !HasEffects(await Stored(owner, "story")) && !HasScreens(await Stored(owner, "story")),
            $"{mode}: a current Studio (tokens in any case and spacing) removes them on purpose");
        // Older worlds (without these fields) and new worlds save from any client, exactly as before.
        var plain = Batch3Checks.StoryGame(additions: false); plain["document"]!["id"] = "plain"; plain["document"]!["name"] = "plain";
        Require((await Save(owner, "plain", plain, null)).Status == 200 && (await Save(owner, "plain", plain, null)).Status == 200, $"{mode}: a world without the fields saves (create and update) without the header");
        Require((await Save(owner, "story", Old(Full("story")), null)).Status == 200, $"{mode}: once removed on purpose, an old Studio's save is accepted again");
        // The rollback story: new Studio adds them, an old Studio is refused, the new Studio is back and saves.
        Require((await Save(owner, "story", Full("story"), Both)).Status == 200 && (await Save(owner, "story", Old(Full("story")), null)).Status == 409
            && (await Save(owner, "story", Full("story"), Both)).Status == 200 && HasEffects(await Stored(owner, "story")), $"{mode}: rollback and forward again: nothing is lost");
        Pass($"{mode} saves: an old Studio's save that would drop Effects, Story Screens, or only the opening is refused 409 studio-fields and the stored world is unchanged; declaring one field doesn't cover the other; a save that keeps the fields, any save of a world without them, and a current Studio's deliberate removal are accepted; rollback and forward lose nothing");
    }

    private static JsonObject Rich(string id)
    {
        // Two screens, so one can be dropped or swapped while the other stays.
        var doc = Full(id);
        var outro = doc["game"]!["cutaways"]![0]!.DeepClone().AsObject();
        outro["id"] = "cutaway-outro"; outro["name"] = "Outro"; outro["title"] = "The end";
        doc["game"]!["cutaways"]!.AsArray().Add(outro);
        return doc;
    }

    private static JsonObject Edit(JsonObject doc, Action<JsonObject> change) { var copy = doc.DeepClone().AsObject(); change(copy); return copy; }

    private static async Task Partial(string mode, HttpClient owner)
    {
        // #153 8138260466: an old Studio must keep every stored value of a field it doesn't declare, not just some.
        Require((await Save(owner, "part", Rich("part"), Both)).Status == 200, $"{mode}: the world with two screens");
        var generation = (JsonObject d) => d["scenes"]![0]!["scene"]!["generation"]!;
        var cases = new (string Name, JsonObject Doc, string What)[]
        {
            ("drops only the opening, keeping the screens and marker screens", Edit(Rich("part"), d => d["game"]!.AsObject().Remove("opening")), "Story Screens"),
            ("drops one of two screens", Edit(Rich("part"), d => d["game"]!["cutaways"]!.AsArray().RemoveAt(1)), "Story Screens"),
            ("drops one marker's screen", Edit(Rich("part"), d => generation(d)["exits"]![0]!.AsObject().Remove("cutaway")), "Story Screens"),
            ("drops the start's screen", Edit(Rich("part"), d => generation(d)["start"]!.AsObject().Remove("cutaway")), "Story Screens"),
            ("swaps a screen for a different one, same count", Edit(Rich("part"), d => d["game"]!["cutaways"]![1]!["id"] = "cutaway-other"), "Story Screens"),
            ("changes a screen under the same id", Edit(Rich("part"), d => d["game"]!["cutaways"]![1]!["title"] = "Changed"), "Story Screens"),
            ("changes the opening", Edit(Rich("part"), d => d["game"]!["opening"]!["play"] = "every"), "Story Screens"),
            ("changes a marker's screen", Edit(Rich("part"), d => generation(d)["exits"]![0]!["cutaway"]!["play"] = "once"), "Story Screens"),
            ("moves a marker's screen to another marker", Edit(Rich("part"), d => { generation(d)["arrivals"]![0]!.AsObject().Remove("cutaway"); generation(d)["checkpoints"]![0]!["cutaway"] = new JsonObject { ["cutaway"] = "cutaway-intro", ["play"] = "every" }; }), "Story Screens"),
            ("changes the Effects object, keeping the property", Edit(Rich("part"), d => d["game"]!["effects"]!["cues"]![0]!["sound"]!["volume"] = 0.2), "Effects"),
            ("replaces Effects with an empty object", Edit(Rich("part"), d => d["game"]!["effects"] = new JsonObject()), "Effects"),
            ("changes Story Screens' shape (cutaways not a list)", Edit(Rich("part"), d => d["game"]!["cutaways"] = new JsonObject()), "Story Screens"),
        };
        foreach (var (name, doc, what) in cases)
        {
            var r = await Save(owner, "part", doc, null);
            var other = what == "Effects" ? "Story Screens" : "Effects";
            Require(r.Status == 409 && r.Outcome == StudioFields.Outcome && r.Body.Contains(what) && !r.Body.Contains(other), $"{mode}: an old Studio's save that {name} is refused for {what} only: {r.Status} {r.Outcome} {r.Body}");
            // The other field's token doesn't cover it.
            var half = await Save(owner, "part", doc, what == "Effects" ? "story-screens-v1" : "effects-v1");
            Require(half.Status == 409 && half.Outcome == StudioFields.Outcome, $"{mode}: declaring only the other field doesn't cover a save that {name}");
        }
        var stored = await Stored(owner, "part");
        Require(JsonNode.DeepEquals(stored?["game"], Rich("part")["game"]) && JsonNode.DeepEquals(stored?["scenes"], Rich("part")["scenes"]), $"{mode}: the stored world is unchanged after every refusal");
        // The same values resent, with properties in another order, save.
        var reordered = Edit(Rich("part"), d =>
        {
            var game = d["game"]!.AsObject();
            var props = game.Reverse().Select(p => (p.Key, p.Value?.DeepClone())).ToList();
            game.Clear(); foreach (var (k, v) in props) game[k] = v;
        });
        Require((await Save(owner, "part", reordered, null)).Status == 200, $"{mode}: an old Studio's save with the same values in another property order is accepted");
        // An old Studio's edits elsewhere (the scene name, a checkpoint moved) keep the protected values and save.
        var unrelated = await Save(owner, "part", Edit(Rich("part"), d => { d["scenes"]![0]!["document"]!["name"] = "Renamed"; generation(d)["checkpoints"]![0]!["x"] = 44; }), null);
        Require(unrelated.Status == 200, $"{mode}: an old Studio's unrelated edit that keeps the protected values is accepted: {unrelated.Status} {unrelated.Body}");
        // A current Studio changes them on purpose.
        Require((await Save(owner, "part", Edit(Rich("part"), d => { d["game"]!.AsObject().Remove("opening"); d["game"]!["cutaways"]!.AsArray().RemoveAt(1); d["game"]!["effects"]!["cues"]![0]!["sound"]!["volume"] = 0.2; }), Both)).Status == 200,
            $"{mode}: a current Studio's deliberate partial removal and change is accepted");
        // Ambiguous identity (two screens with the same id): an unchanged resend saves, any reorder is refused.
        var twins = Edit(Rich("twins"), d => d["game"]!["cutaways"]![1]!["id"] = "cutaway-intro");
        Require((await Save(owner, "twins", twins, Both)).Status == 200 && (await Save(owner, "twins", twins, null)).Status == 200, $"{mode}: duplicate screen ids, resent unchanged, are accepted");
        var swapped = Edit(twins, d => { var list = d["game"]!["cutaways"]!.AsArray(); var first = list[0]!.DeepClone(); list.RemoveAt(0); list.Add(first); });
        Require((await Save(owner, "twins", swapped, null)).Status == 409, $"{mode}: duplicate screen ids, reordered, are refused (ambiguous identity)");
        Pass($"{mode} partial loss and substitution: an old Studio's save that drops or changes any single protected value while keeping others (the opening, one of two screens, the start's or a marker's screen, a screen swapped at the same count or changed under its id, a screen moved between markers, a changed or emptied Effects object, an unexpected cutaways shape) is refused 409 studio-fields for that field only, the other field's token doesn't cover it, and the stored world is unchanged; the same values in another order, unrelated edits (a scene renamed, a checkpoint moved) and a current Studio's deliberate change are accepted; duplicate ids are compared by position");
    }

    private static async Task Uploads(string mode, HttpClient owner)
    {
        Require((await Save(owner, "raw", Full("raw"), Both)).Status == 200, $"{mode}: the world to overwrite");
        Task<int> Upload(string path, JsonObject doc, string? fields) => UploadBytes(path, Encoding.UTF8.GetBytes(doc.ToJsonString()), fields);
        async Task<int> UploadBytes(string path, byte[] bytes, string? fields)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } }, "file", path);
            form.Add(new StringContent(path), "blobPath");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/assets/games") { Content = form };
            if (fields is not null) request.Headers.Add(StudioFields.Header, fields);
            using var response = await owner.SendAsync(request);
            return (int)response.StatusCode;
        }
        Require(await Upload("raw.json", Old(Full("raw")), null) == 409 && HasEffects(await Stored(owner, "raw")), $"{mode}: a raw upload over the save that drops the fields is refused");
        Require(await Upload("raw.json", Edit(Full("raw"), d => d["game"]!["cutaways"]![0]!["title"] = "Changed"), null) == 409 && HasEffects(await Stored(owner, "raw")), $"{mode}: a raw upload over the save that changes one screen is refused");
        var broken = await UploadBytes("raw.json", Encoding.UTF8.GetBytes("{ not json"), null);
        Require(broken is 400 or 409 && HasEffects(await Stored(owner, "raw")), $"{mode}: a raw upload over the save that isn't JSON is refused ({broken}: catalog rejects it as a world, legacy as keeping nothing) and the world stays");
        Require(await Upload("raw.json", Old(Full("raw")), Both) == 200, $"{mode}: and accepted from a current Studio");
        Require(await Upload("notes/readme.json", Old(Full("raw")), null) == 200, $"{mode}: an upload that isn't a save path is untouched");
        Pass($"{mode} raw uploads (/api/assets/games): an upload over a save path that would drop or change the fields (one screen changed), or isn't JSON, is refused like a save; from a current Studio it is accepted; other upload paths are untouched");
    }

    private static async Task Moves(HttpClient owner)
    {
        Require((await Save(owner, "mover", Full("mover"), Both)).Status == 200, "the world to move");
        async Task<(int Status, string Body)> Move(string to, JsonObject doc, bool keepSource, string? fields)
        {
            var revision = (await owner.GetAsync("/api/games/mover")).Headers.ETag?.Tag.Trim('"');
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/games/mover/move") { Content = JsonContent.Create(new { toGameId = to, name = to, document = doc, keepSource }) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
            if (fields is not null) request.Headers.Add(StudioFields.Header, fields);
            using var response = await owner.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        var Renamed = (string id) => { var d = Old(Full("mover")); d["document"]!["id"] = id; d["document"]!["name"] = id; return d; };
        var refused = await Move("moved", Renamed("moved"), keepSource: false, null);
        Require(refused.Status == 409 && refused.Body.Contains("Effects") && HasEffects(await Stored(owner, "mover")), $"an old Studio's move that would drop the fields is refused and the source stays: {refused.Status} {refused.Body}");
        var partial = Edit(Full("mover"), d => { d["document"]!["id"] = "moved"; d["document"]!["name"] = "moved"; d["game"]!.AsObject().Remove("opening"); });
        Require((await Move("moved", partial, keepSource: false, null)).Status == 409 && (await Stored(owner, "mover"))?["game"]?["opening"] is not null, "an old Studio's move that keeps the screens but drops the opening is refused and the source stays");
        Require((await Move("copied", Renamed("copied"), keepSource: true, null)).Status == 200 && HasEffects(await Stored(owner, "mover")), "a copy (the source kept whole) is accepted");
        Require((await Move("moved", Renamed("moved"), keepSource: false, Both)).Status == 200, "a current Studio's move is accepted");
        Pass("catalog moves: an old Studio's move that removes the source and would drop its fields, or only the opening, is refused with the source unchanged; a copy keeps the source and is accepted; a current Studio's move is accepted");
    }

    /// <summary>A store that lets a second writer in between the guard's read and its write.</summary>
    private sealed class Racing(IBlobStore inner) : IBlobStore
    {
        internal Func<Task>? AfterRead;
        public string Location => inner.Location;
        public string GetUri(string blobName) => inner.GetUri(blobName);
        public async Task<StoredBlob?> DownloadAsync(string blobName, CancellationToken ct) { var b = await inner.DownloadAsync(blobName, ct); if (Interlocked.Exchange(ref AfterRead, null) is { } race) await race(); return b; }
        public Task<StoredBlobStream?> OpenReadAsync(string blobName, CancellationToken ct) => inner.OpenReadAsync(blobName, ct);
        public Task<StoredBlobProperties?> GetPropertiesAsync(string blobName, CancellationToken ct) => inner.GetPropertiesAsync(blobName, ct);
        public Task<string?> GetReadUrlAsync(string blobName, TimeSpan lifetime, CancellationToken ct) => inner.GetReadUrlAsync(blobName, lifetime, ct);
        public Task<StoredBlobProperties> UploadAsync(string blobName, Stream content, BlobWriteOptions options, CancellationToken ct) => inner.UploadAsync(blobName, content, options, ct);
        public Task<bool> DeleteIfExistsAsync(string blobName, CancellationToken ct) => inner.DeleteIfExistsAsync(blobName, ct);
        public Task<StoredBlobPage> ListPageAsync(string prefix, bool includeMetadata, int? pageSize, string? continuationToken, CancellationToken ct) => inner.ListPageAsync(prefix, includeMetadata, pageSize, continuationToken, ct);
    }

    private static async Task Concurrency()
    {
        // Legacy: an old Studio's save of a plain world races a current Studio adding Effects. The old save's write is
        // conditional on the object it checked, so it fails instead of overwriting; resent, it is refused.
        var s3 = new RecordingS3();
        var store = new Racing(new S3BlobStore(s3.Client, "games", null));
        var plain = Encoding.UTF8.GetBytes(Old(Full("race")).ToJsonString());
        var rich = Encoding.UTF8.GetBytes(Full("race").ToJsonString());
        await store.UploadAsync("race.json", new MemoryStream(plain), new BlobWriteOptions("application/json"), default);
        store.AfterRead = () => store.UploadAsync("race.json", new MemoryStream(rich), new BlobWriteOptions("application/json"), default);
        string? first = null;
        try { await StudioFields.GuardedUploadAsync(store, "race.json", plain, new BlobWriteOptions("application/json"), null, default); }
        catch (CatalogRefused refused) { first = refused.Outcome; }
        var stored = JsonNode.Parse((await store.DownloadAsync("race.json", default))!.Content.ToString());
        string? second = null;
        try { await StudioFields.GuardedUploadAsync(store, "race.json", plain, new BlobWriteOptions("application/json"), null, default); }
        catch (CatalogRefused refused) { second = refused.Outcome; }
        Require(first == CatalogOutcomes.Stale && HasEffects(stored) && second == StudioFields.Outcome, $"legacy race: the old write fails as stale ({first}), the new Effects stay, and the resend is refused ({second})");

        // Catalog: the same race through the composition; the commit is conditioned on the checked revision.
        var table = new FakeCatalog();
        var host = DeployPrepChecks.Composed(new RecordingS3(), table);
        try
        {
            using var owner = host.Client("owner");
            Require((await Save(owner, "race", Old(Full("race")), null)).Status == 200, "catalog race: the plain world");
            var raced = false;
            table.BeforeWrite = async () =>
            {
                if (raced) return;
                raced = true;
                using var current = host.Client("owner");
                Require((await Save(current, "race", Full("race"), Both)).Status == 200, "catalog race: a current Studio adds Effects in between");
            };
            var old = await Save(owner, "race", Old(Full("race")), null);
            table.BeforeWrite = null;
            Require(old.Status == 409 && old.Outcome is CatalogOutcomes.Stale or StudioFields.Outcome && HasEffects(await Stored(owner, "race")), $"catalog race: the old save isn't applied ({old.Status} {old.Outcome}) and the Effects stay");
            var resent = await Save(owner, "race", Old(Full("race")), null);
            Require(resent.Status == 409 && resent.Outcome == StudioFields.Outcome, $"catalog race: the resend is refused for the fields ({resent.Outcome})");
        }
        finally { await host.DisposeAsync(); }
        Pass("concurrent writes: an old Studio's save checked against a plain world, racing a current Studio adding Effects, isn't applied (legacy: its conditional write fails as stale; catalog: the compare-and-swap on the checked revision fails), the Effects stay, and the resend is refused for the fields");
    }
}
