using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Storage;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 10: Story Screens progress in a player's world memory (Patches' request on #153, assigned by Hazel): the
// strict optional `storyScreens` field ({seen, pending, completed} maps of trigger keys to true), the
// X-Memory-Story-Screens capability header, preservation by saves without the field, explicit reset, and the existing
// revision, CAS and account isolation. Also publish receipts that replay their warnings.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch10
internal static class Batch10Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch10 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch10: " + text); }
    private const string World = "story-world";
    private const string Path = "/api/worlds/" + World + "/memory";

    private static JsonObject Progress(params string[] seen) => new()
    {
        ["seen"] = new JsonObject(seen.Select(k => KeyValuePair.Create(k, (JsonNode?)true))),
        ["pending"] = new JsonObject { ["start/valley|cutaway-road"] = true },
        ["completed"] = new JsonObject(),
    };

    private static JsonObject Memory(JsonNode? storyScreens, double x = 10)
    {
        var memory = new JsonObject { ["facts"] = new JsonArray("met_guard"), ["talked"] = new JsonObject { ["npc-1"] = 2 }, ["place"] = new JsonObject { ["scene"] = "valley", ["x"] = x, ["y"] = 40 } };
        if (storyScreens != null) memory["storyScreens"] = storyScreens;
        return memory;
    }

    private static async Task<(JsonNode Body, HttpResponseMessage Response)> Get(HttpClient client)
    {
        var response = await client.GetAsync(Path);
        Require(response.IsSuccessStatusCode, $"GET memory succeeds, got {(int)response.StatusCode}");
        return (JsonNode.Parse(await response.Content.ReadAsStringAsync())!, response);
    }

    private static async Task<HttpResponseMessage> Put(HttpClient client, string path, JsonNode body, Dictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers ?? []) request.Headers.Add(name, value);
        return await client.SendAsync(request);
    }

    private static string Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var v) ? v.Single() : "";

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var host = new ApiHost(new FakePublication(), catalog: true, media: Batch7Checks.Media());
        try
        {
            using var alice = host.Client("alice");
            using var bob = host.Client("bob");
            await StoreAndRead(alice);
            await Preserved(alice);
            await Refusals(alice);
            await ResetAndCas(alice);
            await Isolation(alice, bob);
            await CorruptStored(host);
            await ReceiptWarnings(host);
        }
        finally { await host.DisposeAsync(); }
        Console.WriteLine($"BATCH10 ALL PASS ({passed})");
    }

    private static async Task StoreAndRead(HttpClient alice)
    {
        var (_, empty) = await Get(alice);
        Require(Header(empty, "X-Memory-Story-Screens") == "1", "GET says the server keeps Story Screens progress");
        var put = await Put(alice, Path, Memory(Progress("opening|cutaway-intro", "milestone/valley/id:flag-end|cutaway-intro")));
        Require((int)put.StatusCode == 204 && Header(put, "X-Memory-Story-Screens") == "1", $"an accepted PUT confirms the field, got {(int)put.StatusCode}");
        var (body, _) = await Get(alice);
        var progress = body["storyScreens"]!;
        Require(progress["seen"]!.AsObject().Count == 2 && progress["seen"]!["opening|cutaway-intro"]!.GetValue<bool>()
            && progress["pending"]!["start/valley|cutaway-road"]!.GetValue<bool>() && progress["completed"]!.AsObject().Count == 0, "the progress reads back exactly");
        Pass("Story Screens progress: GET and every accepted PUT send X-Memory-Story-Screens: 1; seen, pending and completed trigger keys are stored and read back exactly");
    }

    private static async Task Preserved(HttpClient alice)
    {
        var before = (await Get(alice)).Body["storyScreens"]!.ToJsonString();
        // An older client's full save has no storyScreens field; a position-only save carries only the place.
        var old = await Put(alice, Path, Memory(null, x: 22));
        Require((int)old.StatusCode == 204, "an older client's full save is accepted");
        Require((await Get(alice)).Body["storyScreens"]!.ToJsonString() == before, "and keeps the stored progress");
        var place = await Put(alice, Path + "/place", new JsonObject { ["scene"] = "valley", ["x"] = 30, ["y"] = 40 });
        Require((int)place.StatusCode == 204 && Header(place, "X-Memory-Story-Screens") == "1", "a position-only save is accepted and confirms the capability");
        var after = (await Get(alice)).Body;
        Require(after["storyScreens"]!.ToJsonString() == before && after["place"]!["x"]!.GetValue<double>() == 30, "and keeps the progress while moving the player");
        Pass("saves without the field keep the stored progress: an older client's full save and a position-only save both leave it exactly as it was");
    }

    private static async Task Refusals(HttpClient alice)
    {
        var before = (await Get(alice)).Body.ToJsonString();
        var bad = new (string Name, JsonNode? Value)[]
        {
            ("not an object", JsonValue.Create(5)),
            ("null", null),
            ("a map that is a list", new JsonObject { ["seen"] = new JsonArray("x") }),
            ("a value that isn't true", new JsonObject { ["seen"] = new JsonObject { ["opening|a"] = false } }),
            ("an empty key", new JsonObject { ["seen"] = new JsonObject { [""] = true } }),
            ("a key over 400 characters", new JsonObject { ["seen"] = new JsonObject { [new string('k', 401)] = true } }),
            ("a __proto__ key", new JsonObject { ["completed"] = new JsonObject { ["__proto__"] = true } }),
            ("513 entries", new JsonObject { ["seen"] = new JsonObject(Enumerable.Range(0, 513).Select(i => KeyValuePair.Create($"k{i}", (JsonNode?)true))) }),
            ("an unknown field", new JsonObject { ["skipped"] = new JsonObject() }),
        };
        foreach (var (name, value) in bad)
        {
            var memory = Memory(null);
            memory["storyScreens"] = value;
            var response = await Put(alice, Path, memory);
            var message = await response.Content.ReadAsStringAsync();
            Require((int)response.StatusCode == 400 && message.Contains("storyScreens"), $"{name}: refused with a named problem, got {(int)response.StatusCode} {message}");
        }
        // Duplicates can't be built with JsonObject, so send the raw text. TryGetProperty would otherwise use one of the
        // two copies, so a duplicate key, map field or top-level field is refused outright.
        var duplicates = new (string Name, string Json)[]
        {
            ("a duplicate key", "{\"facts\":[],\"talked\":{},\"storyScreens\":{\"seen\":{\"a\":true,\"a\":true}}}"),
            ("a duplicate map field", "{\"facts\":[],\"talked\":{},\"storyScreens\":{\"seen\":{\"a\":true},\"seen\":{\"b\":true}}}"),
            ("a duplicate storyScreens field", "{\"facts\":[],\"talked\":{},\"storyScreens\":{\"seen\":{\"a\":true}},\"storyScreens\":{\"seen\":{\"b\":true}}}"),
        };
        foreach (var (name, json) in duplicates)
        {
            var raw = new HttpRequestMessage(HttpMethod.Put, Path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            var duplicate = await alice.SendAsync(raw);
            var message = await duplicate.Content.ReadAsStringAsync();
            Require((int)duplicate.StatusCode == 400 && message.Contains("twice"), $"{name} is refused as listed twice, got {(int)duplicate.StatusCode} {message}");
        }
        Require((await Get(alice)).Body.ToJsonString() == before, "no refused write changed anything (no truncation)");
        Pass($"strict refusals: {bad.Length + duplicates.Length} malformed storyScreens fields (not an object, null, a list map, a false value, empty, over-400 and __proto__ keys, 513 entries, an unknown field, and, sent as raw JSON, a duplicate key, a duplicate map field and a duplicate storyScreens field) each answer 400 naming the problem, and nothing is stored");
    }

    private static async Task ResetAndCas(HttpClient alice)
    {
        var (_, read) = await Get(alice);
        var binding = Header(read, "X-Memory-Binding");
        var progress = Header(read, "X-Memory-Progress");
        var position = Header(read, "X-Memory-Position");
        var revision = Header(read, "X-Memory-Revision");
        Dictionary<string, string> Bound(string mode, string progressRevision) => new()
        {
            ["X-Memory-Binding"] = binding, ["X-Memory-Write"] = Guid.NewGuid().ToString("D"), ["X-Memory-Revision"] = revision,
            ["X-Memory-Progress"] = progressRevision, ["X-Memory-Position"] = position, ["X-Memory-Mode"] = mode,
        };
        // A bound progress save that omits the field keeps it; a stale precondition is still 412.
        var keep = await Put(alice, "/api/worlds/" + World + "/bound-memory", Memory(null), Bound("progress", progress));
        Require((int)keep.StatusCode == 204 && (await Get(alice)).Body["storyScreens"] is not null, $"a bound progress save without the field keeps it, got {(int)keep.StatusCode}");
        var stale = await Put(alice, "/api/worlds/" + World + "/bound-memory", Memory(Progress("x")), Bound("progress", progress));
        Require((int)stale.StatusCode == 412, $"a stale progress precondition is still 412, got {(int)stale.StatusCode}");
        var (_, fresh) = await Get(alice);
        binding = Header(fresh, "X-Memory-Binding"); position = Header(fresh, "X-Memory-Position"); revision = Header(fresh, "X-Memory-Revision");
        var reset = await Put(alice, "/api/worlds/" + World + "/bound-memory", Memory(null), Bound("reset", Header(fresh, "X-Memory-Progress")));
        Require((int)reset.StatusCode == 204 && (await Get(alice)).Body["storyScreens"] is null, $"an explicit reset clears the progress, got {(int)reset.StatusCode}");
        Pass("bound saves: a progress save without the field keeps it, a stale progress revision is still 412, and only an explicit reset clears it");
    }

    private static async Task Isolation(HttpClient alice, HttpClient bob)
    {
        await Put(alice, Path, Memory(Progress("opening|cutaway-intro")));
        Require((await Get(bob)).Body["storyScreens"] is null, "another account sees none of it");
        await Put(bob, Path, Memory(Progress("opening|cutaway-other")));
        Require((await Get(alice)).Body["storyScreens"]!["seen"]!.AsObject().ContainsKey("opening|cutaway-intro"), "and its own save never touches the first account's");
        Pass("account isolation: each account's progress is its own; one account's save never reads or changes another's");
    }

    private static async Task CorruptStored(ApiHost host)
    {
        using var carol = host.Client("carol");
        var prefs = new S3BlobStore(host.S3.Client, "fake-prefs", null);
        async Task<HashSet<string>> Keys()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var item in prefs.ListAllAsync("", includeMetadata: false))
                if (item.Name.EndsWith("world-memory/" + World + ".json", StringComparison.Ordinal)) keys.Add(item.Name);
            return keys;
        }
        var others = await Keys();
        Require((int)(await Put(carol, Path, Memory(Progress("opening|cutaway-intro")))).StatusCode == 204, "the account saves valid progress");
        var key = (await Keys()).Except(others).Single();
        // The client's bound headers from its last good read, before the damage.
        var (_, good) = await Get(carol);
        var valid = (await prefs.DownloadAsync(key, default))!;
        // Damage the stored copy directly, as a faulty writer or a hand edit would: a duplicate map field.
        var text = Encoding.UTF8.GetString(valid.Content.ToArray());
        var damaged = text.Replace("\"storyScreens\":{", "\"storyScreens\":{\"seen\":{\"x\":true},");
        Require(damaged != text, "the stored copy has a storyScreens field to damage");
        await prefs.UploadAsync(key, new MemoryStream(Encoding.UTF8.GetBytes(damaged)), new BlobWriteOptions("application/json", valid.Properties.Metadata), default);
        var read = await carol.GetAsync(Path);
        var readText = await read.Content.ReadAsStringAsync();
        Require((int)read.StatusCode == 500 && readText.Contains("Stored Story Screens progress is unreadable") && readText.Contains("listed twice"),
            $"GET reports the damaged field, got {(int)read.StatusCode} {readText}");
        var save = await Put(carol, Path, Memory(null, x: 50));
        Require((int)save.StatusCode == 500, $"a full save without the field doesn't silently drop the damaged progress, got {(int)save.StatusCode}");
        var place = await Put(carol, Path + "/place", new JsonObject { ["scene"] = "valley", ["x"] = 30, ["y"] = 40 });
        Require((int)place.StatusCode == 500, $"nor does a position-only save, got {(int)place.StatusCode}");
        Dictionary<string, string> Bound(string mode) => new()
        {
            ["X-Memory-Binding"] = Header(good, "X-Memory-Binding"), ["X-Memory-Write"] = Guid.NewGuid().ToString("D"),
            ["X-Memory-Revision"] = Header(good, "X-Memory-Revision"), ["X-Memory-Progress"] = Header(good, "X-Memory-Progress"),
            ["X-Memory-Position"] = Header(good, "X-Memory-Position"), ["X-Memory-Mode"] = mode,
        };
        var progress = await Put(carol, "/api/worlds/" + World + "/bound-memory", Memory(null), Bound("progress"));
        Require((int)progress.StatusCode == 500, $"nor does a bound progress save, got {(int)progress.StatusCode}");
        Require(Encoding.UTF8.GetString((await prefs.DownloadAsync(key, default))!.Content.ToArray()) == damaged, "the damaged copy is left exactly as found");
        // An explicit reset clears the progress on purpose, so it alone may replace the damaged copy.
        var reset = await Put(carol, "/api/worlds/" + World + "/bound-memory", Memory(null), Bound("reset"));
        Require((int)reset.StatusCode == 204, $"an explicit reset replaces the damaged copy, got {(int)reset.StatusCode}");
        var (after, _) = await Get(carol);
        Require(after["storyScreens"] is null, "and the progress then reads back as cleared");
        Pass("a damaged stored storyScreens field (a duplicate map field written straight to storage) is reported, not read as absent: GET, a full save without the field, a position-only save and a bound progress save all answer 500 naming the problem and leave the stored copy untouched; only an explicit reset replaces it");
    }

    private static async Task ReceiptWarnings(ApiHost host)
    {
        using var owner = host.Client("owner");
        var doc = Batch3Checks.StoryGame(additions: true);
        doc["game"]!["effects"]!["scenes"] = new JsonObject { ["valley"] = new JsonObject { ["enemies"] = new JsonObject { ["gone-brick"] = new JsonObject { ["attackHit"] = new JsonArray("cue-1") } } } };
        var save = await owner.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = doc });
        Require(save.IsSuccessStatusCode, "the world saves");
        var preview = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } })).Content.ReadAsStringAsync())!;
        var body = new { gameId = "story", operationId = "warn-1", placementTicket = preview["placementTicket"]!.GetValue<string>() };
        var first = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/publish", body)).Content.ReadAsStringAsync())!;
        var replay = JsonNode.Parse(await (await owner.PostAsJsonAsync("/api/worlds/publish", body)).Content.ReadAsStringAsync())!;
        Require(first["warnings"]!.AsArray().Count > 0 && first["warnings"]!.ToJsonString() == replay["warnings"]!.ToJsonString()
            && first["version"]!.GetValue<string>() == replay["version"]!.GetValue<string>(), "a replayed publish returns the same version and the same warnings");
        Pass("a publish receipt keeps its warnings: replaying the same operation returns the original version and the original warnings (including the dropped effects assignment)");
    }
}
