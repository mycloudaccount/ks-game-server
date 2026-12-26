using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
// #155 batch 5: the atomic move/copy route (POST /api/games/{fromId}/move), as proposed on #153, accepted under the #59
// review and confirmed by Patches for Studio's client rules (moveMachine.ts).
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch5
internal static class Batch5Checks
{
    private const string Gen = "placement-v1";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch5 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch5: " + text); }

    private static JsonObject Doc(string id, string name, int marker) =>
        new() { ["document"] = new JsonObject { ["schema"] = "ks.game", ["version"] = 1, ["id"] = id, ["name"] = name }, ["marker"] = marker };

    private static object Save(string id, string name, int marker) => new { gameId = id, name, document = Doc(id, name, marker) };

    private static long Seq(FakePublication storage) => long.Parse(storage.db.Read().Body($"{Gen}/seq") ?? "0");

    /// <summary>A move request as Studio sends it: key, source If-Match and If-None-Match: * for the destination.</summary>
    private static HttpRequestMessage Move(string from, object body, string? key, string? revision, bool noneMatch = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/games/{from}/move") { Content = JsonContent.Create(body) };
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        if (revision != null) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
        if (noneMatch) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        return request;
    }

    private static object Body(string to, string name, int marker, bool keepSource = false) => new { toGameId = to, name, document = Doc(to, name, marker), keepSource };

    private static string Key() => "mv_" + Guid.NewGuid().ToString("N");

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var a = new ApiHost(storage, catalog: true, registry: false);
        var b = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            await MoveAndReplay(a, b, storage);
            await Copy(a, storage);
            await Refusals(a, storage);
            await MissingAndPrivacy(a, storage);
            await Race(a, b, storage);
            await ReviewEdges(a, b, storage);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
        await PublishedLink();
        await Legacy();
        Console.WriteLine($"BATCH5 ALL PASS ({passed})");
    }

    private static async Task<string> Revision(HttpClient client, string id)
    {
        using var response = await client.GetAsync($"/api/games/{id}");
        Require(response.IsSuccessStatusCode, $"{id} is readable");
        return response.Headers.ETag!.Tag.Trim('"');
    }

    private static async Task MoveAndReplay(ApiHost a, ApiHost b, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("draft", "Draft", 1)), 200);
        var loaded = await Revision(alice, "draft");
        var key = Key();
        var before = Seq(storage);
        using var moved = await Expect(alice.SendAsync(Move("draft", Body("story", "Story", 2), key, loaded)), 200);
        var etag = moved.Headers.ETag?.Tag.Trim('"');
        var first = await moved.Content.ReadAsStringAsync();
        Require(Seq(storage) == before + 1, "the move is one catalog transaction");
        await Expect(alice.GetAsync("/api/games/draft"), 404);
        Require((await Json(alice.GetAsync("/api/games/story")))["document"]!["marker"]!.GetValue<int>() == 2, "the destination holds the sent document");
        Require(etag != null && etag == await Revision(alice, "story"), "the response carries the destination's ETag");
        var listed = (await Json(alice.GetAsync("/api/games"))).ToJsonString();
        Require(listed.Contains("\"story\"") && !listed.Contains("\"draft\""), "the listing shows only the destination");
        // The response was lost: Studio resends the same request with the same key, through another host.
        using var replay = await Expect(aliceB.SendAsync(Move("draft", Body("story", "Story", 2), key, loaded)), 200);
        Require(replay.Headers.ETag?.Tag.Trim('"') == etag && await replay.Content.ReadAsStringAsync() == first, "a resend with the same key returns the original result and ETag");
        Require(Seq(storage) == before + 1, "and writes nothing");
        await Outcome(alice.SendAsync(Move("draft", Body("story", "Story", 2, keepSource: true), key, loaded)), 422, CatalogOutcomes.KeyReused);
        await Outcome(alice.SendAsync(Move("draft", Body("story", "Story", 3), key, loaded)), 422, CatalogOutcomes.KeyReused);
        Pass("move: one transaction writes the destination and removes the source; the response carries the destination ETag; a resend with the same key (on another host) returns the identical result and ETag and writes nothing; the same key with keepSource or the payload changed answers 422 key-reused");
    }

    private static async Task Copy(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var source = await Revision(alice, "story");
        using var copied = await Expect(alice.SendAsync(Move("story", Body("story-copy", "Story copy", 2, keepSource: true), Key(), source)), 200);
        Require(await Revision(alice, "story") == source, "a copy leaves the source at its revision");
        Require(copied.Headers.ETag?.Tag.Trim('"') == await Revision(alice, "story-copy"), "and returns the copy's ETag");
        Pass("copy (keepSource): the destination is written, the source keeps its revision");
    }

    private static async Task Refusals(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("src", "Src", 1)), 200);
        var old = await Revision(alice, "src");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("src", "Src", 2)), 200);
        var rows = storage.db.Rows().Count;
        await Outcome(alice.SendAsync(Move("src", Body("dst", "Dst", 1), Key(), old)), 409, CatalogOutcomes.Stale);
        var current = await Revision(alice, "src");
        await Outcome(alice.SendAsync(Move("src", Body("story", "Story", 1), Key(), current)), 409, CatalogOutcomes.Stale);
        Require((await Json(alice.GetAsync("/api/games/story")))["document"]!["marker"]!.GetValue<int>() == 2, "an existing destination is never overwritten");
        await Outcome(alice.SendAsync(Move("src", Body("dst", "Dst", 1), null, current)), 428, CatalogOutcomes.RevisionRequired);
        await Outcome(alice.SendAsync(Move("src", Body("dst", "Dst", 1), Key(), null)), 428, CatalogOutcomes.RevisionRequired);
        // The embedded id must be the destination's, and the name must match it.
        await Expect(alice.SendAsync(Move("src", new { toGameId = "dst", name = "Dst", document = Doc("src", "Dst", 1) }, Key(), current)), 400);
        await Expect(alice.SendAsync(Move("src", new { toGameId = "dst", name = "Other", document = Doc("dst", "Dst", 1) }, Key(), current)), 400);
        await Expect(alice.SendAsync(Move("src", Body("src", "Src", 3), Key(), current)), 400);
        Require(storage.db.Rows().Count == rows, "no refused move stored anything");
        Require((await Json(alice.GetAsync("/api/games/src")))["document"]!["marker"]!.GetValue<int>() == 2, "the source is untouched");
        Pass("refusals: a stale source revision and an existing destination answer 409 stale; no key or no If-Match answers 428; a document whose embedded id or name is not the destination's, or a move onto itself, answers 400; none of them stores anything");
    }

    private static async Task MissingAndPrivacy(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var bob = a.Client("bob");
        var key = Key();
        using var missing = await alice.SendAsync(Move("ghost", Body("haunt", "Haunt", 1), key, "r1"));
        var missingBody = await missing.Content.ReadAsStringAsync();
        Require((int)missing.StatusCode == 404 && missing.Headers.GetValues(CatalogOutcomes.Header).Single() == CatalogOutcomes.SourceMissing, "a missing source answers 404 source-missing");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("ghost", "Ghost", 1)), 200);
        await Outcome(alice.SendAsync(Move("ghost", Body("haunt", "Haunt", 1), key, "r1")), 404, CatalogOutcomes.SourceMissing);
        await Expect(alice.GetAsync("/api/games/haunt"), 404);
        // Bob addresses Alice's game: the answer is the same as for a game that does not exist.
        using var other = await bob.SendAsync(Move("ghost", Body("haunt", "Haunt", 1), Key(), await Revision(alice, "ghost")));
        Require((int)other.StatusCode == 404 && other.Headers.GetValues(CatalogOutcomes.Header).Single() == CatalogOutcomes.SourceMissing
            && await other.Content.ReadAsStringAsync() == missingBody, "another owner's game answers exactly like a missing one (status, outcome and body)");
        await Expect(alice.GetAsync("/api/games/ghost"), 200);
        await Expect(bob.GetAsync("/api/games/haunt"), 404);
        Pass("a missing source is a definite no-op receipt: 404 source-missing, and the same key still answers 404 after the id is created, moving nothing; another owner's game answers byte-for-byte like a missing one and is untouched");
    }

    private static async Task Race(ApiHost a, ApiHost b, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("fork", "Fork", 1)), 200);
        var loaded = await Revision(alice, "fork");
        // Host B commits a move of the same source between host A's snapshot and its transaction.
        HttpResponseMessage? competing = null;
        a.Transport.BeforeWrite = async () =>
        {
            a.Transport.BeforeWrite = null;
            competing = await aliceB.SendAsync(Move("fork", Body("left", "Left", 1), Key(), loaded));
        };
        using var lost = await alice.SendAsync(Move("fork", Body("right", "Right", 1), Key(), loaded));
        Require(competing is { StatusCode: System.Net.HttpStatusCode.OK }, "the competing move commits");
        Require((int)lost.StatusCode == 409, $"the move that lost the race answers 409, got {(int)lost.StatusCode}");
        await Expect(alice.GetAsync("/api/games/left"), 200);
        await Expect(alice.GetAsync("/api/games/right"), 404);
        await Expect(alice.GetAsync("/api/games/fork"), 404);
        competing.Dispose();
        Pass("two moves of one source race across hosts: exactly one commits; the other answers 409 and leaves no second copy");
    }

    private static async Task ReviewEdges(ApiHost a, ApiHost b, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Save("base", "Base", 1)), 200);
        var loaded = await Revision(alice, "base");
        var rows = storage.db.Rows().Count;
        // Exactly one payload.
        await Expect(alice.SendAsync(Move("base", new { toGameId = "both", name = "Both", document = Doc("both", "Both", 1), game = new { gameId = "both", name = "Both" } }, Key(), loaded)), 400);
        // A legacy payload must embed the destination id and name.
        await Expect(alice.SendAsync(Move("base", new { toGameId = "plain", name = "Plain", game = new { scenes = Array.Empty<object>() } }, Key(), loaded)), 400);
        await Expect(alice.SendAsync(Move("base", new { toGameId = "plain", name = "Plain", game = new { gameId = "plain", scenes = Array.Empty<object>() } }, Key(), loaded)), 400);
        await Expect(alice.SendAsync(Move("base", new { toGameId = "plain", name = "Plain", game = new { gameId = "base", name = "Plain" } }, Key(), loaded)), 400);
        Require(storage.db.Rows().Count == rows, "the refused payloads stored nothing");
        await Expect(alice.SendAsync(Move("base", new { toGameId = "plain", name = "Plain", game = new { gameId = "plain", name = "Plain", scenes = Array.Empty<object>() }, keepSource = true }, Key(), loaded)), 200);
        // A copy whose source is edited between the copy's read and its commit must not commit.
        var source = await Revision(alice, "base");
        a.Transport.BeforeWrite = async () =>
        {
            a.Transport.BeforeWrite = null;
            await Expect(aliceB.PostAsJsonAsync("/api/games", Save("base", "Base", 7)), 200);
        };
        using var raced = await alice.SendAsync(Move("base", Body("base-copy", "Base copy", 1, keepSource: true), Key(), source));
        Require((int)raced.StatusCode == 409, $"a copy whose source changed before commit answers 409, got {(int)raced.StatusCode}");
        await Expect(alice.GetAsync("/api/games/base-copy"), 404);
        Require((await Json(alice.GetAsync("/api/games/base")))["document"]!["marker"]!.GetValue<int>() == 7, "the concurrent edit stands");
        Pass("#62 review edges: a body with both document and game answers 400; a moved legacy payload must embed the destination id and name (400 otherwise, while an ordinary save keeps its looser rule); a valid legacy copy succeeds; a copy whose source is edited between read and commit answers 409 and writes no copy, because the source rows are condition-checked in the copy's transaction");
    }

    private static async Task PublishedLink()
    {
        var storage = new FakePublication();
        var host = new ApiHost(storage, catalog: true);
        try
        {
            using var owner = host.Client("owner");
            var game = Batch3Checks.StoryGame(additions: false);
            await Expect(owner.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = game }), 200);
            var preview = await Json(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "story", sceneId = "valley", cx = new[] { 0 } }));
            var published = await Json(owner.PostAsJsonAsync("/api/worlds/publish", new { gameId = "story", operationId = "p-1", placementTicket = preview["placementTicket"]!.GetValue<string>() }));
            var worldId = published["worldId"]!.GetValue<string>();
            var chunk = $"/chunks/{published["version"]!.GetValue<string>()}/valley/0.json";
            using var guest = host.Client(null);
            var world = await guest.GetByteArrayAsync($"/api/worlds/{worldId}");
            var bytes = await guest.GetByteArrayAsync(chunk);
            var moved = game.DeepClone().AsObject();
            moved["document"]!["id"] = "saga";
            moved["document"]!["name"] = "Saga";
            await Expect(owner.SendAsync(Move("story", new { toGameId = "saga", name = "Saga", document = moved }, Key(), await Revision(owner, "story"))), 200);
            var worldAfter = await guest.GetByteArrayAsync($"/api/worlds/{worldId}");
            var bytesAfter = await guest.GetByteArrayAsync(chunk);
            Require(worldAfter.AsSpan().SequenceEqual(world) && bytesAfter.AsSpan().SequenceEqual(bytes), "the published world and its chunks are served unchanged after the move");
        }
        finally { await host.DisposeAsync(); }
        Pass("a world published from the moved game keeps serving the same world document and chunk bytes under its existing link");
    }

    private static async Task Legacy()
    {
        var host = new ApiHost(new FakePublication(), catalog: false);
        try
        {
            using var alice = host.Client("alice");
            await Expect(alice.PostAsJsonAsync("/api/games", Save("draft", "Draft", 1)), 200);
            var writes = host.S3.Writes.Count;
            await Expect(alice.SendAsync(Move("draft", Body("story", "Story", 2), Key(), "x")), 501);
            Require(host.S3.Writes.Count == writes, "the legacy store refuses without writing");
            await Expect(alice.GetAsync("/api/games/draft"), 200);
        }
        finally { await host.DisposeAsync(); }
        Pass("in the legacy (S3) composition the move route answers 501 and touches nothing");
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
            throw new InvalidDataException($"FAIL batch5: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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
