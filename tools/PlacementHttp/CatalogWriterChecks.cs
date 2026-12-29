using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.S3;
using KingdomStackServer.Api.Publishing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// #155 slice 1: catalog-aware game writers and readers through the real API over HTTP.
// Every host is the real KingdomStackServer.Api pipeline (WebApplicationFactory), in Cognito mode with a header test scheme,
// with CatalogSources and the injected registry composed by this harness only. Each host has its own asynchronous
// transport over one shared catalog table. Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-writers
internal static class CatalogWriterChecks
{
    private const string Gen = "placement-v1";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS catalog writers {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL catalog writers: " + text); }

    private static object Canonical(string id, string name, int marker) =>
        new { gameId = id, name, document = new { document = new { schema = "ks.game", version = 1, id, name }, marker } };

    private static object Legacy(string id, string name) => new { gameId = id, name, game = new { id, name, scenes = Array.Empty<object>() } };

    internal static async Task Run(LocalPlacementHost.Inputs input)
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        storage.Save("stamp", "stack-accent", input.Stamps["stack-accent"]);
        var hostA = new ApiHost(storage, catalog: true);
        var hostB = new ApiHost(storage, catalog: true);
        try
        {
            await Composition(hostA, hostB);
            await Parity(storage);
            await Unauthorized(hostA, storage);
            await OtherOwner(hostA, hostB);
            await Stale(hostA, hostB);
            await Fenced(hostA, storage);
            await DeleteAndRecreate(hostA, hostB);
            await RawUploads(hostA, hostB);
            await Concurrency(hostA, hostB, storage);
            await LostAcknowledgement(hostA, storage);
            await Replace(hostA, storage);
            await RegistryIntegration(hostA, hostB, input);
            hostA = await Restart(hostA, storage);
            await Rollback(hostA, storage);
            await Delta(storage);
        }
        finally
        {
            await hostA.DisposeAsync();
            await hostB.DisposeAsync();
        }
        Console.WriteLine($"CATALOG WRITERS ALL PASS ({passed})");
    }

    // ---- checks ----

    private static async Task Composition(ApiHost a, ApiHost b)
    {
        using var alice = a.Client("alice");
        using var aliceOnB = b.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 1)), 200);
        var game = await Json(aliceOnB.GetAsync("/api/games/g1"));
        Require(game["document"]?["marker"]?.GetValue<int>() == 1 && game["storedFormat"]?.GetValue<string>() == "canonical", "host B reads the save host A wrote");
        var list = await Json(aliceOnB.GetAsync("/api/games"));
        Require(list["games"]!.AsArray().Any(i => i!["gameId"]!.GetValue<string>() == "g1" && i["name"]!.GetValue<string>() == "First"), "host B lists it with its name");
        Require(a.S3.Writes.Count == 0 && b.S3.Writes.Count == 0 && a.S3.Calls(gamesOnly: true) == 0 && b.S3.Calls(gamesOnly: true) == 0,
            "no legacy storage call for any game read or write");
        Pass("composed API hosts save, read and list games through the catalog; the legacy user-games store is never called");
    }

    private static async Task Parity(FakePublication storage)
    {
        // The same request sequence against an ordinary legacy host and a catalog host must give the same statuses and bodies,
        // apart from timestamps, storage URLs and ETag values.
        var legacy = new ApiHost(storage, catalog: false);
        var catalog = new ApiHost(new FakePublication(), catalog: true, registry: false);
        try
        {
            async Task<List<string>> Sequence(ApiHost host)
            {
                using var c = host.Client("parity");
                var results = new List<string>();
                async Task Step(Task<HttpResponseMessage> call)
                {
                    using var response = await call;
                    var text = await response.Content.ReadAsStringAsync();
                    results.Add($"{(int)response.StatusCode} {Normalize(text)}");
                }
                await Step(c.PostAsJsonAsync("/api/games", Canonical("p1", "Canonical", 7)));
                await Step(c.PostAsJsonAsync("/api/games", Legacy("p2", "Legacy")));
                await Step(c.PostAsync("/api/assets/games", Upload("notes/readme.txt", "hello", "text/plain")));
                await Step(c.GetAsync("/api/games/p1"));
                await Step(c.GetAsync("/api/games/p2"));
                await Step(c.GetAsync("/api/games"));
                await Step(c.GetAsync("/api/games?prefix=notes"));
                await Step(c.DeleteAsync("/api/games/p1"));
                await Step(c.GetAsync("/api/games/p1"));
                await Step(c.DeleteAsync("/api/games/p1"));
                await Step(c.GetAsync("/api/games/missing"));
                return results;
            }
            var expected = await Sequence(legacy);
            var actual = await Sequence(catalog);
            for (var i = 0; i < expected.Count; i++)
                Require(expected[i] == actual[i], $"step {i + 1} matches legacy:\n  legacy  {expected[i]}\n  catalog {actual[i]}");
            Pass($"legacy parity: {expected.Count} save, raw upload, read, list, prefix list, delete and missing-game responses match an ordinary legacy host");
        }
        finally
        {
            await legacy.DisposeAsync();
            await catalog.DisposeAsync();
        }
    }

    private static async Task Unauthorized(ApiHost a, FakePublication storage)
    {
        using var guest = a.Client(null);
        var before = storage.db.Rows().Count;
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => guest.PostAsJsonAsync("/api/games", Canonical("g9", "Nope", 0)),
                     () => guest.PostAsync("/api/assets/games", Upload("x.txt", "x", "text/plain")),
                     () => guest.GetAsync("/api/games"),
                     () => guest.GetAsync("/api/games/g1"),
                     () => guest.DeleteAsync("/api/games/g1"),
                 })
            await Expect(call(), 401);
        Require(storage.db.Rows().Count == before, "no catalog row was written");
        Pass("signed-out requests to every game read and write answer 401 and write nothing");
    }

    private static async Task OtherOwner(ApiHost a, ApiHost b)
    {
        using var bob = b.Client("bob");
        using var alice = a.Client("alice");
        await Expect(bob.GetAsync("/api/games/g1"), 404);
        await Expect(bob.DeleteAsync("/api/games/g1"), 404);
        Require((await Json(bob.GetAsync("/api/games")))["games"]!.AsArray().Count == 0, "bob lists nothing of alice's");
        await Expect(bob.PostAsJsonAsync("/api/games", Canonical("g1", "Bob's", 99)), 200);
        Require((await Json(alice.GetAsync("/api/games/g1")))["document"]?["marker"]?.GetValue<int>() == 1, "alice's g1 is untouched by bob's g1");
        Require((await Json(bob.GetAsync("/api/games/g1")))["document"]?["marker"]?.GetValue<int>() == 99, "bob has his own g1");
        Pass("other owners cannot read, list or delete a save, and the same game id is isolated per owner");
    }

    private static async Task Stale(ApiHost a, ApiHost b)
    {
        using var aliceA = a.Client("alice");
        using var aliceB = b.Client("alice");
        // Host A reads its snapshot, then host B commits before A's transaction is sent.
        a.Transport.BeforeWrite = async () =>
        {
            a.Transport.BeforeWrite = null;
            await Expect(aliceB.PostAsJsonAsync("/api/games", Canonical("g1", "First", 2)), 200);
        };
        var stale = await aliceA.PostAsJsonAsync("/api/games", Canonical("g1", "First", 3));
        Require(stale.StatusCode == HttpStatusCode.Conflict, $"the stale write answers 409, got {(int)stale.StatusCode}");
        Require((await Json(aliceA.GetAsync("/api/games/g1")))["document"]?["marker"]?.GetValue<int>() == 2, "the newer write from host B is kept");
        Pass("source compare-and-swap: a write whose snapshot went stale on another host answers 409 and does not overwrite");
    }

    private static async Task Fenced(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        a.Transport.BeforeWrite = () => { a.Transport.BeforeWrite = null; storage.db.Rotate(storage.db.Read().Epoch, "writable"); return Task.CompletedTask; };
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 4)), 409);
        var frozen = storage.db.Rotate(storage.db.Read().Epoch, "frozen");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 5)), 409);
        await Expect(alice.DeleteAsync("/api/games/g1"), 409);
        await Expect(alice.PostAsync("/api/assets/games", Upload("frozen.txt", "x", "text/plain")), 409);
        Require((await Json(alice.GetAsync("/api/games/g1")))["document"]?["marker"]?.GetValue<int>() == 2, "reads keep working while frozen");
        storage.db.Rotate(storage.db.Rotate(frozen, "validating"), "writable");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 6)), 200);
        Pass("a rotated route mid-request and a frozen route answer 409 (not 500) for save, upload and delete; reads continue; writes resume after reopening");
    }

    private static async Task DeleteAndRecreate(ApiHost a, ApiHost b)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("gone", "Gone", 1)), 200);
        var created = (await Json(alice.GetAsync("/api/games/gone")))["createdAt"]!.GetValue<DateTimeOffset>();
        await Expect(aliceB.DeleteAsync("/api/games/gone"), 204);
        await Expect(alice.GetAsync("/api/games/gone"), 404);
        Require(!(await Json(alice.GetAsync("/api/games")))["games"]!.AsArray().Any(i => i!["gameId"]!.GetValue<string>() == "gone"), "a deleted save leaves the list");
        await Expect(alice.DeleteAsync("/api/games/gone"), 404);
        await Task.Delay(5);
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("gone", "Back", 2)), 200);
        var again = await Json(alice.GetAsync("/api/games/gone"));
        Require(again["name"]!.GetValue<string>() == "Back" && again["createdAt"]!.GetValue<DateTimeOffset>() > created, "re-creating after a delete starts a new object");
        Pass("delete is a tombstone: 204 then 404 on read, list and repeat delete; re-creating starts fresh");
    }

    private static async Task RawUploads(ApiHost a, ApiHost b)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        var first = await Json(alice.PostAsync("/api/assets/games", Upload("notes/readme.txt", "one", "text/plain")));
        var second = await Json(aliceB.PostAsync("/api/assets/games", Upload("notes/readme.txt", "two", "text/plain")));
        var e1 = first["eTag"]!.GetValue<string>();
        var e2 = second["eTag"]!.GetValue<string>();
        Require(e1.StartsWith('"') && e1 != e2, "uploads return a quoted, revision-backed ETag that changes on rewrite");
        var listed = (await Json(alice.GetAsync("/api/games?prefix=notes")))["games"]!.AsArray();
        Require(listed.Count == 1 && listed[0]!["contentLength"]!.GetValue<long>() == 3, "the upload is listed once with its latest size");

        await Expect(alice.PostAsync("/api/assets/games", Upload("g2.json", JsonSerializer.Serialize(new { document = new { schema = "ks.game", version = 1, id = "g2", name = "Uploaded" } }), "application/json")), 200);
        Require((await Json(alice.GetAsync("/api/games/g2")))["storedFormat"]!.GetValue<string>() == "canonical", "a valid top-level save upload becomes the save");
        await Expect(alice.PostAsync("/api/assets/games", Upload("bad.json", "{not json", "application/json")), 400);
        await Expect(alice.PostAsync("/api/assets/games", Upload("g3.json", JsonSerializer.Serialize(new { id = "other" }), "application/json")), 400);
        await Expect(alice.PostAsync("/api/assets/games", Upload("g4.json", JsonSerializer.Serialize(new { document = new { schema = "ks.game", version = 0, id = "g4", name = "Bad" } }), "application/json")), 400);
        await Expect(alice.PostAsync("/api/assets/games", Upload("../escape.txt", "x", "text/plain")), 400);
        var names = (await Json(alice.GetAsync("/api/games")))["games"]!.AsArray().Select(i => i!["blobPath"]!.GetValue<string>()).ToList();
        Require(!names.Contains("bad.json") && !names.Contains("g3.json") && !names.Contains("g4.json"), "refused uploads are not stored");

        var content = await a.Services.GetRequiredService<KingdomStackServer.Api.AzureBlobProxyService>().GetUserGameAssetAsync("alice", "notes/readme.txt", default);
        using var reader = new StreamReader(content!.Content);
        Require(await reader.ReadToEndAsync() == "two" && content.ETag == e2 && content.ContentType == "text/plain", "the raw read returns the latest bytes, type and ETag");
        Pass("raw uploads: revision ETags, latest-write listing and download; a top-level .json must be a valid save with a matching id; malformed and escaping paths answer 400 and store nothing");
    }

    private static async Task Concurrency(ApiHost a, ApiHost b, FakePublication storage)
    {
        // Independent hosts, real async requests at the same time. One global sequence row orders every write in a
        // generation, so contention can exhaust the adapter's rounds and answer 409; a client retry of a 409 must succeed
        // and nothing may be lost or duplicated.
        using var ca = a.Client("load");
        using var cb = b.Client("load");
        int conflicts = 0, refused = 0;
        async Task<int> SaveWithRetry(HttpClient client, string id, int marker)
        {
            for (var attempt = 1; attempt <= 60; attempt++)
            {
                using var response = await client.PostAsJsonAsync("/api/games", Canonical(id, id, marker));
                if (response.StatusCode == HttpStatusCode.OK) return attempt;
                // 409: lost the sequence or source race. 503: the per-worker admission gate (8 in flight) refused it before any work.
                Require(response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable, $"only 409 and 503 are retried, got {(int)response.StatusCode}");
                if (response.StatusCode == HttpStatusCode.Conflict) Interlocked.Increment(ref conflicts);
                else { Interlocked.Increment(ref refused); await Task.Delay(5); }
            }
            throw new InvalidDataException("FAIL catalog writers: a save never succeeded after 60 attempts");
        }
        var seqBefore = long.Parse(storage.db.Read().Body($"{Gen}/seq") ?? "0");
        var distinct = Enumerable.Range(0, 40).Select(i => SaveWithRetry(i % 2 == 0 ? ca : cb, $"c{i:00}", i)).ToList();
        await Task.WhenAll(distinct);
        var listed = (await Json(ca.GetAsync("/api/games")))["games"]!.AsArray().Select(i => i!["gameId"]!.GetValue<string>()).ToHashSet();
        Require(Enumerable.Range(0, 40).All(i => listed.Contains($"c{i:00}")), "every distinct save is listed");
        foreach (var i in new[] { 0, 17, 39 })
            Require((await Json(cb.GetAsync($"/api/games/c{i:00}")))["document"]!["marker"]!.GetValue<int>() == i, "each save holds its own bytes");

        var hot = new List<(Task<HttpResponseMessage> Call, int Marker)>();
        for (var i = 0; i < 20; i++) hot.Add(((i % 2 == 0 ? ca : cb).PostAsJsonAsync("/api/games", Canonical("hot", "hot", 1000 + i)), 1000 + i));
        await Task.WhenAll(hot.Select(h => h.Call));
        var winners = hot.Where(h => h.Call.Result.StatusCode == HttpStatusCode.OK).Select(h => h.Marker).ToList();
        Require(hot.All(h => h.Call.Result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable), "concurrent writes to one game answer 200, 409 or 503 only");
        var final = (await Json(ca.GetAsync("/api/games/hot")))["document"]!["marker"]!.GetValue<int>();
        Require(winners.Count >= 1 && winners.Contains(final), "the stored game is one of the acknowledged writes");
        var seqAfter = long.Parse(storage.db.Read().Body($"{Gen}/seq")!);
        Require(seqAfter - seqBefore == 40 + winners.Count, $"exactly one log entry per acknowledged write ({seqAfter - seqBefore} vs {40 + winners.Count})");
        var hotRefused = hot.Count(h => h.Call.Result.StatusCode == HttpStatusCode.ServiceUnavailable);
        Pass($"two independent async hosts: 40 concurrent saves all land after {conflicts} retried 409s and {refused} admission 503s; 20 racing saves to one game gave {winners.Count} acknowledged, {hotRefused} refused at admission, the rest 409; the stored one is acknowledged; one log entry per acknowledged write");
    }

    private static async Task LostAcknowledgement(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var before = long.Parse(storage.db.Read().Body($"{Gen}/seq")!);
        a.Transport.LoseAck = 1;
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("ack", "Ack", 1)), 200);
        Require(long.Parse(storage.db.Read().Body($"{Gen}/seq")!) == before + 1, "a lost acknowledgement resolves to one committed write");
        Require((await Json(alice.GetAsync("/api/games/ack")))["document"]!["marker"]!.GetValue<int>() == 1, "and it is readable");
        Pass("a lost commit acknowledgement is resolved by the adapter: the client gets 200 and exactly one write exists");
    }

    private static async Task Replace(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var sources = a.Services.GetRequiredService<CatalogSources>();
        var before = long.Parse(storage.db.Read().Body($"{Gen}/seq")!);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { document = new { schema = "ks.game", version = 1, id = "renamed", name = "Renamed" } }));
        await sources.ReplaceAsync("alice", "ack.json", new GameWrite("renamed.json", bytes, "application/json", "renamed", "Renamed", "canonical", "ks.game", 1), default);
        Require(long.Parse(storage.db.Read().Body($"{Gen}/seq")!) == before + 1, "a rename is one transaction");
        await Expect(alice.GetAsync("/api/games/ack"), 404);
        Require((await Json(alice.GetAsync("/api/games/renamed")))["name"]!.GetValue<string>() == "Renamed", "the new key is readable");
        try { await sources.ReplaceAsync("alice", "ack.json", new GameWrite("again.json", bytes, "application/json"), default); throw new InvalidDataException("FAIL catalog writers: moving a missing key must fail"); }
        catch (KeyNotFoundException) { }
        await Expect(alice.GetAsync("/api/games/again"), 404);
        Pass("rename/move writes the new key and tombstones the old one in a single transaction; moving a missing key changes nothing");
    }

    private static async Task RegistryIntegration(ApiHost a, ApiHost b, LocalPlacementHost.Inputs input)
    {
        // The existing registry reads the save the catalog writer stored, in the same API host: preview, publish, read.
        using var ownerA = a.Client("owner");
        using var ownerB = b.Client("owner");
        await Expect(ownerA.PostAsJsonAsync("/api/games", new { gameId = "game", name = "Game", game = input.Document }), 200);
        var preview = await Json(ownerB.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }));
        var ticket = preview["placementTicket"]!.GetValue<string>();
        var published = await Json(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "op-1", placementTicket = ticket }));
        var worldId = published["worldId"]!.GetValue<string>();
        await Expect(ownerB.GetAsync($"/api/worlds/{worldId}"), 200);
        var changed = JsonSerializer.Deserialize<JsonElement>(input.Document.GetRawText().Replace("\"Game\"", "\"Game 2\""));
        await Expect(ownerB.PostAsJsonAsync("/api/games", new { gameId = "game", name = "Game 2", game = changed }), 200);
        await Expect(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "op-2", placementTicket = ticket }), 409);
        Pass("the registry previews and publishes the catalog-written save in the same API host; a later save invalidates the old ticket (409)");
    }

    private static async Task<ApiHost> Restart(ApiHost a, FakePublication storage)
    {
        using (var before = a.Client("alice")) await Expect(before.GetAsync("/api/games/g1"), 200);
        var list = await Json(a.Client("alice").GetAsync("/api/games"));
        await a.DisposeAsync();
        var restarted = new ApiHost(storage, catalog: true);
        using var alice = restarted.Client("alice");
        Require((await Json(alice.GetAsync("/api/games/g1")))["document"]!["marker"]!.GetValue<int>() == 6, "the restarted host reads the last committed save");
        Require(JsonNode.DeepEquals(await Json(alice.GetAsync("/api/games")), list), "and lists exactly the same objects");
        Pass("a fresh host process over the same catalog reads and lists exactly what the old one committed");
        return restarted;
    }

    private static async Task Rollback(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var image = storage.Capture();
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 7)), 200);
        await Expect(alice.DeleteAsync("/api/games/g2"), 204);
        var frozen = storage.db.Rotate(storage.db.Read().Epoch, "frozen");
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 8)), 409);
        storage.db.Restore(image, frozen);
        storage.db.Rotate(storage.db.Rotate(frozen, "validating"), "writable");
        Require((await Json(alice.GetAsync("/api/games/g1")))["document"]!["marker"]!.GetValue<int>() == 6, "the restored image's save is served");
        await Expect(alice.GetAsync("/api/games/g2"), 200);
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("g1", "First", 9)), 200);
        Pass("rollback: freeze, restore the verified image under a new epoch and reopen; reads return the image's saves and deletes, writes continue");
    }

    private static async Task Delta(FakePublication storage)
    {
        var catalog = new AsyncCatalog(new FakeCatalog(storage.db), new CatalogOptions { Table = LocalDynamo.TableName });
        var log = await catalog.ReplayAsync(Gen, 0, 10_000, default);
        Require(log.Select(e => e.Seq).SequenceEqual(Enumerable.Range(1, log.Count).Select(i => (long)i)), "the log is gapless and ordered");
        // Replaying the ordered log from empty must reproduce every current listing and source row exactly.
        var replayed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in log.SelectMany(e => e.Ops)) replayed[op.Key] = op.After;
        var rows = storage.db.Rows();
        var tracked = rows.Keys.Where(k => k.StartsWith($"{Gen}/listing/", StringComparison.Ordinal) || k.StartsWith($"{Gen}/source/", StringComparison.Ordinal)).ToList();
        var mismatched = tracked.Where(k => !replayed.TryGetValue(k[(Gen.Length + 1)..], out var body) || body != rows[k]).ToList();
        Require(mismatched.Count == 0, $"replaying the log reproduces every listing and source row ({mismatched.Count} differ, e.g. {mismatched.FirstOrDefault()})");
        var tombstones = tracked.Count(k => k.Contains("/listing/") && rows[k].Contains("\"Deleted\":true"));
        Require(tombstones >= 1 && log.Any(e => e.Ops.Count == 4), $"a live tombstone ({tombstones}) and the four-row rename are in the log");
        Pass($"ordered delta: {log.Count} gapless entries; replaying them reproduces all {tracked.Count} listing and source rows exactly, including {tombstones} tombstones and the single-transaction rename");
    }

    // ---- helpers ----

    private static MultipartFormDataContent Upload(string path, string text, string type)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new(type);
        form.Add(file, "file", Path.GetFileName(path));
        form.Add(new StringContent(path), "blobPath");
        return form;
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL catalog writers: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        }
        return response;
    }

    private static async Task<JsonNode> Json(Task<HttpResponseMessage> call)
    {
        using var response = await Expect(call, 200);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase) { "createdAt", "lastModified", "blobUrl", "downloadUrl", "loadUrl", "eTag", "traceId" };

    private static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        JsonNode? node;
        try { node = JsonNode.Parse(text); } catch (JsonException) { return text; }
        void Strip(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (var key in o.Select(p => p.Key).Where(Volatile.Contains).ToList()) o.Remove(key);
                foreach (var p in o) Strip(p.Value);
                if (o["games"] is JsonArray items)
                {
                    var sorted = items.Select(i => i!.DeepClone()).OrderBy(i => i!["blobPath"]?.ToJsonString(), StringComparer.Ordinal).ToList();
                    items.Clear();
                    foreach (var i in sorted) items.Add(i);
                }
            }
            else if (n is JsonArray a) foreach (var i in a) Strip(i);
        }
        Strip(node);
        return node!.ToJsonString();
    }

    // ---- host ----

    internal sealed class ApiHost : WebApplicationFactory<KingdomStackServer.Api.AzureBlobProxyService>
    {
        private readonly FakePublication storage;
        private readonly bool catalog, withRegistry;
        private ConditionalRegistry? registry;
        internal readonly FakeCatalog Transport;
        internal readonly RecordingS3 S3;
        private readonly CatalogOptions? catalogOptions;
        private readonly string? worldsBucket;
        private readonly bool requireRevision;

        // The registry reserves a share of the process-wide worker budget, so only hosts that publish create one.
        private readonly IAuthoritativeMedia? media;
        // #155 batch 12: the private creator image library, composed only when asked for.
        private readonly KingdomStackServer.Api.Publishing.Creator.CreatorLibraryOptions? creatorOptions;
        private readonly bool creatorLibrary;
        // #155 batch 13: the production-shaped transport's storage origin and whether its worker runs in the background.
        private readonly string storageOrigin;
        private readonly bool creatorWorker;
        // #155 batch 14: extra configuration, e.g. the production creator composition (CreatorLibrary:Enabled).
        private readonly IReadOnlyDictionary<string, string>? settings;
        internal ConditionalRegistry? Registry => registry;
        private readonly Action<IServiceCollection>? extraServices;
        private readonly bool composed, draftPreviews;
        // The registry's request gate (DispatchFilter) turns on when the host first resolves its WorldRegistry, as before
        // the draft-preview registration existed; mapping the draft routes at startup must not turn it on earlier (it bounds
        // every POST body to 4 MB, which the inline upload transport's own 8 MB refusals rely on not happening).
        private volatile bool gateOn;
        private readonly object building = new();
        private ConditionalRegistry? Shared(IServiceProvider sp)
        {
            lock (building)
            {
                if (registry is null && withRegistry)
                {
                    registry = new ConditionalRegistry(storage) { Media = media };
                    if (creatorLibrary) registry.Creator = sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorLibrary>();
                }
                return registry;
            }
        }
        internal ApiHost(FakePublication storage, bool catalog, bool registry = true, CatalogOptions? options = null, RecordingS3? s3 = null, string? worldsBucket = null, bool requireRevision = false, IAuthoritativeMedia? media = null, bool deferStart = false,
            bool creatorLibrary = false, KingdomStackServer.Api.Publishing.Creator.CreatorLibraryOptions? creatorOptions = null,
            string storageOrigin = "http://storage.local", bool creatorWorker = true, IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? extraServices = null, bool composed = false,
            bool draftPreviews = false)
        {
            this.extraServices = extraServices;
            this.composed = composed;
            this.draftPreviews = draftPreviews;
            this.storageOrigin = storageOrigin;
            this.settings = settings;
            this.creatorWorker = creatorWorker;
            this.media = media;
            this.creatorLibrary = creatorLibrary;
            this.creatorOptions = creatorOptions;
            this.storage = storage;
            this.catalog = catalog;
            withRegistry = catalog && registry;
            catalogOptions = options;
            S3 = s3 ?? new RecordingS3();
            this.worldsBucket = worldsBucket;
            this.requireRevision = requireRevision;
            Transport = new FakeCatalog(storage.db, () => storage.Now);
            // A loopback (Kestrel) host configures its server before starting; every other host starts in memory now.
            if (!deferStart) _ = Server;
        }

        internal HttpClient Client(string? user)
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            if (user != null) client.DefaultRequestHeaders.Add(HeaderAuth.Header, user);
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            foreach (var (key, value) in new Dictionary<string, string>
                     {
                         ["Identity:Mode"] = "Cognito",
                         ["Cognito:Authority"] = "https://cognito.invalid/pool",
                         ["Cognito:ClientId"] = "test", ["Cognito:ClientSecret"] = "test", ["Cognito:Domain"] = "https://auth.invalid",
                         ["AzureBlobProxy:StorageBaseUrl"] = "s3://fake-assets", ["AzureBlobProxy:UserGamesStorageBaseUrl"] = "s3://fake-games",
                         ["AzureBlobProxy:UserPreferencesStorageBaseUrl"] = "s3://fake-prefs", ["AzureBlobProxy:ClientMessagesStorageBaseUrl"] = "s3://fake-messages",
                         ["AzureBlobProxy:StackStampsStorageBaseUrl"] = "s3://fake-stamps", ["AzureBlobProxy:ParticleEffectsStorageBaseUrl"] = "s3://fake-effects",
                         ["Chunks:BucketName"] = "fake-chunks",
                     })
                builder.UseSetting(key, value);
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
                builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAmazonS3) || (!composed && d.ServiceType == typeof(WorldRegistry))).ToList()) services.Remove(d);
                services.AddSingleton(S3.Client);
                if (creatorLibrary)
                {
                    var production = creatorOptions?.Transport == KingdomStackServer.Api.Publishing.Creator.CreatorTransport.Async;
                    if (production)
                    {
                        services.AddSingleton(_ => new KingdomStackServer.Api.Publishing.Creator.CreatorStorage(storageOrigin));
                        services.AddSingleton<IOptionalEndpoints>(sp => new KingdomStackServer.Api.Publishing.Creator.CreatorStorageEndpoints(
                            sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorStorage>(), new KingdomStackServer.Api.Storage.S3BlobStore(S3.Client, "fake-image-library", null)));
                        if (creatorWorker)
                        {
                            services.AddSingleton<KingdomStackServer.Api.Publishing.Creator.CreatorWorker>();
                            services.AddHostedService(sp => sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorWorker>());
                        }
                    }
                    services.AddSingleton(sp => new KingdomStackServer.Api.Publishing.Creator.CreatorLibrary(
                        new KingdomStackServer.Api.Storage.S3BlobStore(S3.Client, "fake-image-library", null),
                        async (owner, ct) =>
                        {
                            var games = sp.GetRequiredService<KingdomStackServer.Api.AzureBlobProxyService>();
                            var list = new List<KingdomStackServer.Api.Publishing.Creator.SavedWorld>();
                            foreach (var game in await games.ListUserGameAssetsAsync(owner, null, ct))
                                if (await games.GetUserGameJsonAsync(owner, game.GameId, ct) is { } content && (content.Document ?? content.Game) is { } save)
                                    list.Add(new(game.GameId, game.Name, save));
                            return list;
                        },
                        (owner, gameIds, id) => registry?.VersionsHoldingCreatorImage(owner, gameIds, id) ?? [],
                        creatorOptions)
                    {
                        Storage = production ? sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorStorage>() : null, Pipeline = new KingdomStackServer.CreatorMedia.SkiaCreatorPipeline(),
                    });
                    services.AddSingleton<ICreatorReferenceFence>(sp => sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorLibrary>());
                    services.AddSingleton<IOptionalEndpoints>(sp => new KingdomStackServer.Api.Publishing.Creator.CreatorLibraryEndpoints(sp.GetRequiredService<KingdomStackServer.Api.Publishing.Creator.CreatorLibrary>()));
                }
                // A production composition under test (composed: true) keeps its own registry.
                if (!composed) services.AddSingleton(sp =>
                {
                    var verified = Shared(sp);
                    gateOn = true;
                    return new WorldRegistry(S3.Client, Options.Create(new WorldRegistryOptions { BucketName = worldsBucket ?? string.Empty }), NullLogger<WorldRegistry>.Instance) { Verified = verified };
                });
                // The local hosts (--serve, --serve-async; draftPreviews: true) map the production draft-preview subset (create
                // and cancel) over the same registry, with the same endpoint class CatalogComposition registers.
                if (draftPreviews && withRegistry && !composed) services.AddSingleton<IOptionalEndpoints>(sp => new CatalogComposition.DraftPreviewEndpoints(Shared(sp)!));
                if (catalog)
                    services.AddSingleton(sp => new CatalogSources(new AsyncCatalog(Transport, catalogOptions ?? new CatalogOptions
                    {
                        Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Contention = 4,
                    }), new StorageBodies(storage))
                    {
                        // The composition supplies the caller's Idempotency-Key from the request headers.
                        RequestKey = () => sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers["Idempotency-Key"].ToString(),
                        // Expected revision from If-Match / If-None-Match: *, the revision back as the ETag header, and ?rev= as a read pin.
                        RequestRevision = () =>
                        {
                            var request = sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request;
                            return (request?.Headers.IfMatch.ToString(), request?.Headers.IfNoneMatch.ToString() == "*");
                        },
                        ReportRevision = revision =>
                        {
                            if (sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Response is { HasStarted: false } response)
                                response.Headers.ETag = $"\"{revision}\"";
                        },
                        RequestPin = () => sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Query["rev"].ToString(),
                        RequestStudioFields = () => sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers[StudioFields.Header].ToString(),
                        RequireRevision = requireRevision,
                    });
                // The registry's own request gate and error mapping, as the separately reviewed composition would add it.
                services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter>(_ => new DispatchFilter(() => gateOn ? registry : null));
                // A composition under test may replace services (for example the cloud clients) after the test host's own.
                extraServices?.Invoke(services);
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, HeaderAuth>(HeaderAuth.Scheme, _ => { });
                services.PostConfigure<AuthenticationOptions>(o => o.DefaultAuthenticateScheme = HeaderAuth.Scheme);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            registry?.Dispose();
        }
    }

    private sealed class DispatchFilter(Func<ConditionalRegistry?> registry) : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate inner) => registry() is { } r ? r.Dispatch(context, inner) : inner(context));
            next(app);
        };
    }

    // Private bodies stored where the registry reads them, named by digest.
    internal sealed class StorageBodies(FakePublication storage) : IPrivateBodies
    {
        /// <summary>Body reads across all hosts, so checks can prove a listing reads no documents.</summary>
        internal static int Reads;
        public Task PutAsync(string digest, byte[] data, CancellationToken ct)
        {
            if (storage.Stage(data).Digest != digest) throw new InvalidDataException("Body does not match its digest.");
            return Task.CompletedTask;
        }

        public Task<byte[]?> GetAsync(string digest, int maxBytes, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            try { return Task.FromResult<byte[]?>(storage.Fetch(new BlobRef(digest, 0), maxBytes)); }
            catch (KeyNotFoundException) { return Task.FromResult<byte[]?>(null); }
        }
    }

    internal sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, Microsoft.Extensions.Logging.ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        internal const string Scheme = "test-header";
        internal const string Header = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(Header, out var user) || string.IsNullOrWhiteSpace(user)) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim("sub", user.ToString()), new Claim("name", user.ToString())], Scheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme)));
        }
    }

    // In-memory S3 that also counts calls against the user-games bucket, so catalog mode can prove it never touches it.
    internal sealed class RecordingS3
    {
        internal readonly IAmazonS3 Client = MemoryS3.Create();
        private MemoryS3 State => (MemoryS3)(object)Client;
        internal List<(string Op, string Bucket, string Key)> Writes => State.Writes.Where(w => w.Bucket == "fake-games").ToList();
        internal int Calls(bool gamesOnly) => State.Reads.Count(r => !gamesOnly || r == "fake-games") + Writes.Count;
        internal int WritesIn(string bucket) => State.Writes.Count(w => w.Bucket == bucket);
        internal int ReadsIn(string bucket) => State.Reads.Count(r => r == bucket);
        internal int Deletes => State.Writes.Count(w => w.Op == "delete");
    }
}
