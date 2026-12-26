using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;
using StorageBodies = CatalogWriterChecks.StorageBodies;

// #155 integration-acceptance corrections, batch 2: recorded no-op receipts, client expected revisions for games, atomic
// unique names, summary-backed listing, revision-pinned sidecar reads, receipt expiry and catalog upload URLs.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch2
internal static class Batch2Checks
{
    private const string Gen = "placement-v1";
    private const string Png1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch2 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch2: " + text); }

    private static object Canonical(string id, string name, int marker) =>
        new { gameId = id, name, document = new { document = new { schema = "ks.game", version = 1, id, name }, marker } };

    private static object StampDefinition(string tile = "minecraft_stone") => new
    {
        schemaVersion = 1, origin = new { dx = 0, dy = 0 },
        entries = new[] { new { entryId = "e1", entityType = "tile", entitySubtype = (string?)null, dx = 0, dy = 0, payload = new { tileId = tile } } },
    };

    private static object CharacterDefinition() => new
    {
        selectedPackId = (string?)null,
        recipe = new { gender = "male", skinToneId = (string?)null, textureId = (string?)null, hairTextureId = (string?)null, beardTextureId = (string?)null, animationId = (string?)null, enabledAttachmentCategories = Array.Empty<string>(), selectedModelIds = new Dictionary<string, string?>() },
        attachmentPositionOffsets = new { },
        attachmentRotationOffsets = new { },
    };

    private static object Effect(string id) => new
    {
        id, type = "landingImpact",
        config = new { shape = "square", primaryColor = "#0000ff", secondaryColor = "#ffffff", sizeMin = 1, sizeMax = 3, lifeMinMs = 100, lifeMaxMs = 300, burstCount = 3, spreadAngleDeg = 90, forceMin = 1, forceMax = 2, originOffset = new { x = 0, y = 0 } },
    };

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        var storage = new FakePublication();
        var a = new ApiHost(storage, catalog: true);
        var b = new ApiHost(storage, catalog: true);
        var strict = new ApiHost(storage, catalog: true, registry: false, requireRevision: true);
        try
        {
            await NoOpReceipts(a);
            await ExpectedRevisions(a, b, strict);
            await UniqueNames(a, b);
            await BoundedListing(a);
            await PinnedSidecars(a, b);
            await ReceiptExpiry(a, storage);
            await UploadUrl(a);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
            await strict.DisposeAsync();
        }
        Console.WriteLine($"BATCH2 ALL PASS ({passed})");
    }

    private static async Task NoOpReceipts(ApiHost a)
    {
        using var alice = a.Client("alice");
        var key = Guid.NewGuid().ToString("N");
        await Expect(Keyed(alice, key, c => c.DeleteAsync("/api/games/later")), 404);
        await Expect(alice.PostAsJsonAsync("/api/games", Canonical("later", "Later", 1)), 200);
        await Expect(Keyed(alice, key, c => c.DeleteAsync("/api/games/later")), 404);
        await Expect(alice.GetAsync("/api/games/later"), 200);

        var effectKey = Guid.NewGuid().ToString("N");
        const string path = "/api/assets/particle-effects/landing-impacts/fx-later";
        await Expect(Keyed(alice, effectKey, c => c.DeleteAsync(path)), 404);
        await Expect(alice.PostAsJsonAsync("/api/assets/particle-effects/landing-impacts", new { name = "Later", effect = Effect("fx-later") }), 201);
        await Expect(Keyed(alice, effectKey, c => c.DeleteAsync(path)), 404);
        await Expect(alice.GetAsync(path), 200);
        Pass("a delete that found nothing records its no-op receipt: replaying its key after the id is re-created answers 404 again and deletes nothing (games and bundles)");
    }

    private static async Task ExpectedRevisions(ApiHost a, ApiHost b, ApiHost strict)
    {
        using var clientA = a.Client("alice");
        using var clientB = b.Client("alice");
        using var strictClient = strict.Client("alice");
        await Expect(clientA.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 1)), 200);
        var loadedA = await Revision(clientA, "draft");
        var loadedB = await Revision(clientB, "draft");
        Require(loadedA == loadedB && loadedA.Length > 0, "both clients loaded the same revision, returned as the ETag header");

        await Expect(IfMatch(clientB, loadedB, c => c.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 2))), 200);
        // Client A's draft was loaded before B's save and is submitted after it has committed.
        var keyA = Guid.NewGuid().ToString("N");
        await Outcome(Keyed(clientA, keyA, c => IfMatch(c, loadedA, d => d.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 3)))), 409, CatalogOutcomes.Stale);
        await Outcome(Keyed(clientA, keyA, c => IfMatch(c, loadedA, d => d.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 3)))), 409, CatalogOutcomes.Stale);
        Require((await Json(clientA.GetAsync("/api/games/draft")))["document"]!["marker"]!.GetValue<int>() == 2, "the later-submitted stale draft never overwrites the competing save");
        var reloaded = await Revision(clientA, "draft");
        await Expect(Keyed(clientA, Guid.NewGuid().ToString("N"), c => IfMatch(c, reloaded, d => d.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 3)))), 200);
        await Outcome(IfMatch(clientA, loadedA, c => c.DeleteAsync("/api/games/draft")), 409, CatalogOutcomes.Stale);

        await Outcome(strictClient.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 4)), 428, CatalogOutcomes.RevisionRequired);
        await Expect(strictClient.PostAsJsonAsync("/api/games", Canonical("fresh", "Fresh", 1)), 200);
        using (var createOnly = new HttpRequestMessage(HttpMethod.Post, "/api/games") { Content = JsonContent.Create(Canonical("fresh", "Fresh", 2)) })
        {
            createOnly.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            await Outcome(strictClient.SendAsync(createOnly), 409, CatalogOutcomes.Stale);
        }
        await Expect(IfMatch(strictClient, await Revision(strictClient, "draft"), c => c.PostAsJsonAsync("/api/games", Canonical("draft", "Draft", 5))), 200);
        Pass("expected revisions: a draft loaded before a competing save and submitted after it answers 409 stale (also on resend with the same key) and never overwrites; after reload it saves; a strict composition answers 428 revision-required for an unconditional overwrite, accepts creates, and refuses If-None-Match: * on an existing game");
    }

    private static async Task UniqueNames(ApiHost a, ApiHost b)
    {
        using var clientA = a.Client("alice");
        using var clientB = b.Client("alice");
        // Both pass the controller's name check; host B commits between host A's check and its transaction.
        a.Transport.BeforeWrite = async () =>
        {
            a.Transport.BeforeWrite = null;
            await Expect(clientB.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "TWIN", definition = StampDefinition() }), 201);
        };
        using var lost = await clientA.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "twin", definition = StampDefinition() });
        Require(lost.StatusCode == HttpStatusCode.Conflict, $"the second request for the same name answers 409, got {(int)lost.StatusCode}");
        var named = (await Json(clientA.GetAsync("/api/assets/stack-stamps?search=twin")))["items"]!.AsArray();
        Require(named.Count == 1, $"exactly one stamp holds the name ({named.Count})");
        await Expect(clientA.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Twin", definition = StampDefinition() }), 409);

        var twin = named[0]!;
        await Expect(clientA.PutAsJsonAsync($"/api/assets/stack-stamps/{twin["id"]!.GetValue<string>()}", new { name = "Renamed", eTag = ETag(twin), definition = StampDefinition() }), 200);
        await Expect(clientA.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "twin", definition = StampDefinition() }), 201);
        var character = await Json(clientA.PostAsJsonAsync("/api/characters", new { name = "Guard", definition = CharacterDefinition() }));
        await Expect(clientA.DeleteAsync($"/api/characters/{character["id"]!.GetValue<string>()}"), 204);
        await Expect(clientA.PostAsJsonAsync("/api/characters", new { name = "GUARD", definition = CharacterDefinition() }), 201);
        Pass("unique names are claimed in the same transaction: two hosts racing for one name give one 201 and one 409; renaming or deleting releases the name for reuse");
    }

    private static async Task BoundedListing(ApiHost a)
    {
        using var owner = a.Client("lister");
        for (var i = 0; i < 250; i++)
            await Expect(owner.PostAsJsonAsync("/api/assets/stack-stamps", new { name = $"Stamp {i:000}", tags = new[] { i % 2 == 0 ? "even" : "odd" }, definition = StampDefinition() }), 201);
        var reads = StorageBodies.Reads;
        var first = await Json(owner.GetAsync("/api/assets/stack-stamps?limit=200"));
        var token = first["continuationToken"]!.GetValue<string>();
        var second = await Json(owner.GetAsync($"/api/assets/stack-stamps?limit=200&continuationToken={token}"));
        var even = await Json(owner.GetAsync("/api/assets/stack-stamps?tag=even&limit=200"));
        var search = await Json(owner.GetAsync("/api/assets/stack-stamps?search=Stamp%2024"));
        Require(first["items"]!.AsArray().Count == 200 && second["items"]!.AsArray().Count == 50 && second["continuationToken"] is null, "250 stamps page as 200 + 50 with a continuation token");
        var ids = first["items"]!.AsArray().Concat(second["items"]!.AsArray()).Select(i => i!["id"]!.GetValue<string>()).ToList();
        Require(ids.Distinct().Count() == 250, "pages neither repeat nor skip");
        var expectedSearch = Enumerable.Range(0, 250).Count(i => $"Stamp {i:000}".Contains("Stamp 24", StringComparison.OrdinalIgnoreCase));
        Require(even["items"]!.AsArray().Count == 125 && search["items"]!.AsArray().Count == expectedSearch, $"tag and search filters see every stamp ({even["items"]!.AsArray().Count} even, {search["items"]!.AsArray().Count} of {expectedSearch} searched)");
        Require(StorageBodies.Reads == reads, $"listing read no documents ({StorageBodies.Reads - reads} body reads)");
        var nameCheck = StorageBodies.Reads;
        await Expect(owner.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Stamp 007", definition = StampDefinition() }), 409);
        Require(StorageBodies.Reads == nameCheck, "the name check is a point read, not a listing");
        Pass("bounded listing: 250 stamps page as 200 + 50 without repeats, tag and search filters work, and neither listing nor the name check reads a single document");
    }

    private static async Task PinnedSidecars(ApiHost a, ApiHost b)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        var character = await Json(alice.PostAsJsonAsync("/api/characters", new { name = "Pinned", definition = CharacterDefinition() }));
        var id = character["id"]!.GetValue<string>();
        await Expect(alice.PutAsJsonAsync($"/api/characters/{id}/sprites", new { sheetImageBase64 = Png1, manifest = new { frames = 1 } }), 204);
        using var manifest = await alice.GetAsync($"/api/characters/{id}/sprites.json");
        var revision = manifest.Headers.ETag?.Tag?.Trim('"');
        Require(manifest.IsSuccessStatusCode && !string.IsNullOrEmpty(revision), "the manifest carries its bundle revision as the ETag header");
        using (var before = await alice.GetAsync($"/api/characters/{id}/sprites.png?rev={revision}"))
            Require(before.IsSuccessStatusCode, "a read pinned to the ETag the consumer holds succeeds while that revision is current");
        // Another host replaces the sprites between the consumer's two reads.
        await Expect(aliceB.PutAsJsonAsync($"/api/characters/{id}/sprites", new { sheetImageBase64 = Png2, manifest = new { frames = 2 } }), 204);
        await Outcome(alice.GetAsync($"/api/characters/{id}/sprites.png?rev={revision}"), 409, CatalogOutcomes.Stale);
        using var unpinned = await alice.GetAsync($"/api/characters/{id}/sprites.png");
        Require(unpinned.Headers.ETag?.Tag?.Trim('"') != revision, "an unpinned read shows the new revision in its ETag, so a consumer can tell the files apart");
        var current = unpinned.Headers.ETag!.Tag!.Trim('"');
        using var sheet = await alice.GetAsync($"/api/characters/{id}/sprites.png?rev={current}");
        var pinnedManifest = await Json(alice.GetAsync($"/api/characters/{id}/sprites.json?rev={current}"));
        Require(sheet.IsSuccessStatusCode && (await sheet.Content.ReadAsByteArrayAsync()).SequenceEqual(Convert.FromBase64String(Png2))
            && pinnedManifest["frames"]!.GetValue<int>() == 2, "reads pinned to one revision return that revision's sheet and manifest together");
        Pass("revision-pinned sidecar reads: files carry the bundle revision as ETag; a read pinned to a superseded revision answers 409 stale instead of mixing revisions; pinned reads of the current revision return a matching sheet and manifest");
    }

    private static async Task ReceiptExpiry(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var key = Guid.NewGuid().ToString("N");
        await Expect(Keyed(alice, key, c => c.PostAsJsonAsync("/api/games", Canonical("expiring", "Expiring", 1))), 200);
        storage.db.Expire(storage.Now.AddHours(25));
        var seq = long.Parse(storage.db.Read().Body($"{Gen}/seq")!);
        await Outcome(Keyed(alice, key, c => c.PostAsJsonAsync("/api/games", Canonical("expiring", "Expiring", 1))), 409, CatalogOutcomes.KeyExpired);
        Require(long.Parse(storage.db.Read().Body($"{Gen}/seq")!) == seq, "an expired key is refused and nothing is written, never a second save");
        Require((await Json(alice.GetAsync("/api/games/expiring")))["document"]!["marker"]!.GetValue<int>() == 1, "the committed write and its body are still served after its receipt expired");
        Pass("receipt expiry: after the 24-hour receipt window, resending a key answers 409 key-expired and writes nothing; the committed object stays readable");
    }

    private static async Task UploadUrl(ApiHost a)
    {
        using var alice = a.Client("alice");
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("notes"));
        file.Headers.ContentType = new("text/plain");
        form.Add(file, "file", "n.txt");
        form.Add(new StringContent("notes/n.txt"), "blobPath");
        var uploaded = await Json(alice.PostAsync("/api/assets/games", form));
        Require(uploaded["blobUrl"]!.GetValue<string>() == "", "catalog uploads return no storage URL that cannot resolve the committed bytes");
        Pass("catalog-mode raw uploads return an empty blobUrl instead of a legacy store URL that would not resolve the committed bytes (Studio does not read it)");
    }

    // ---- helpers ----

    private static async Task<string> Revision(HttpClient client, string gameId)
    {
        using var response = await client.GetAsync($"/api/games/{gameId}");
        Require(response.IsSuccessStatusCode, "the game is readable");
        return response.Headers.ETag?.Tag?.Trim('"') ?? "";
    }

    private static Task<HttpResponseMessage> IfMatch(HttpClient client, string revision, Func<HttpClient, Task<HttpResponseMessage>> call)
    {
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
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

    private static string ETag(JsonNode node) => node.AsObject().First(p => p.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<string>();

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch2: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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
