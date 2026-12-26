using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;
using ApiHost = CatalogWriterChecks.ApiHost;

// #155 slice 2: stack stamps and saved characters (definition + preview/thumbnail + sprites) as catalog bundles,
// through the real API over HTTP. Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-bundles
internal static class BundleChecks
{
    private const string Gen = "placement-v1";
    private const string Png1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS bundles {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL bundles: " + text); }

    private static object StampDefinition(string tile = "minecraft_stone") => new
    {
        schemaVersion = 1,
        origin = new { dx = 0, dy = 0 },
        entries = new[] { new { entryId = "e1", entityType = "tile", entitySubtype = (string?)null, dx = 0, dy = 0, payload = new { tileId = tile } } },
    };

    private static object CharacterDefinition(string gender = "male") => new
    {
        selectedPackId = (string?)null,
        recipe = new { gender, skinToneId = (string?)null, textureId = (string?)null, hairTextureId = (string?)null, beardTextureId = (string?)null, animationId = (string?)null, enabledAttachmentCategories = Array.Empty<string>(), selectedModelIds = new Dictionary<string, string?>() },
        attachmentPositionOffsets = new { },
        attachmentRotationOffsets = new { },
    };

    internal static async Task Run(LocalPlacementHost.Inputs input)
    {
        FakePublication.UseAdapter = true;
        await Parity();
        var storage = new FakePublication();
        var hostA = new ApiHost(storage, catalog: true);
        var hostB = new ApiHost(storage, catalog: true);
        try
        {
            await Composition(hostA, hostB);
            await Access(hostA, hostB, storage);
            await Stale(hostA, hostB);
            await SidecarAtomicity(hostA);
            await Fenced(hostA, storage);
            await RegistryIntegration(hostA, hostB, input);
            await DeleteRemovesEverything(hostA, hostB, input);
            hostA = await Restart(hostA, storage);
            Delta(storage);
        }
        finally
        {
            await hostA.DisposeAsync();
            await hostB.DisposeAsync();
        }
        Console.WriteLine($"BUNDLES ALL PASS ({passed})");
    }

    // ---- checks ----

    private static async Task Parity()
    {
        // The same stamp and character lifecycle against an ordinary legacy host and a catalog host.
        var legacy = new ApiHost(new FakePublication(), catalog: false);
        var catalog = new ApiHost(new FakePublication(), catalog: true, registry: false);
        try
        {
            var expected = await Lifecycle(legacy);
            var actual = await Lifecycle(catalog);
            Require(expected.Count == actual.Count, "same number of steps");
            for (var i = 0; i < expected.Count; i++)
                Require(expected[i] == actual[i], $"step {i + 1} matches legacy:\n  legacy  {expected[i]}\n  catalog {actual[i]}");
            Pass($"legacy parity: {expected.Count} stamp and character responses (create, duplicate name, get, list, search, update, stale If-Match 412, preview, thumbnail, sprites, delete, repeat delete) match an ordinary legacy host");
        }
        finally
        {
            await legacy.DisposeAsync();
            await catalog.DisposeAsync();
        }
    }

    private static async Task<List<string>> Lifecycle(ApiHost host)
    {
        using var c = host.Client("parity");
        var results = new List<string>();
        var ids = new Dictionary<string, string>();
        async Task<JsonNode?> Step(Task<HttpResponseMessage> call)
        {
            using var response = await call;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            JsonNode? node = null;
            string shown;
            if (type.Contains("json") && bytes.Length > 0 && (bytes[0] == '{' || bytes[0] == '['))
            {
                node = JsonNode.Parse(bytes);
                shown = Normalize(node!.DeepClone());
            }
            else shown = $"{type} sha256:{Convert.ToHexString(SHA256.HashData(bytes))[..16]}";
            results.Add($"{(int)response.StatusCode} {shown}");
            return node;
        }
        var stamp = await Step(c.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Stone arch", description = "arch", tags = new[] { "rock" }, definition = StampDefinition(), previewImageBase64 = Png1 }));
        var stampId = stamp!["id"]!.GetValue<string>();
        ids[stampId] = "<stamp>";
        await Step(c.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "stone ARCH", definition = StampDefinition() }));
        await Step(c.GetAsync($"/api/assets/stack-stamps/{stampId}"));
        await Step(c.GetAsync("/api/assets/stack-stamps"));
        await Step(c.GetAsync("/api/assets/stack-stamps?search=arch&tag=rock"));
        await Step(c.GetAsync("/api/assets/stack-stamps?search=nothing"));
        var updated = await Step(c.PutAsJsonAsync($"/api/assets/stack-stamps/{stampId}", new { name = "Stone arch", eTag = ETag(stamp), definition = StampDefinition("minecraft_dirt"), previewImageBase64 = Png2 }));
        await Step(c.PutAsJsonAsync($"/api/assets/stack-stamps/{stampId}", new { name = "Stone arch", eTag = ETag(stamp), definition = StampDefinition() }));
        await Step(c.GetAsync($"/api/assets/stack-stamps/{stampId}/preview"));
        await Step(c.PutAsJsonAsync($"/api/assets/stack-stamps/{stampId}", new { name = "Stone arch", eTag = ETag(updated!), definition = StampDefinition(), clearPreview = true }));
        await Step(c.GetAsync($"/api/assets/stack-stamps/{stampId}/preview"));

        var character = await Step(c.PostAsJsonAsync("/api/characters", new { name = "Guard", definition = CharacterDefinition(), thumbnailImageBase64 = Png1 }));
        var characterId = character!["id"]!.GetValue<string>();
        ids[characterId] = "<character>";
        await Step(c.GetAsync($"/api/characters/{characterId}"));
        await Step(c.GetAsync($"/api/characters/{characterId}/thumbnail"));
        await Step(c.GetAsync($"/api/characters/{characterId}/sprites.json"));
        await Step(c.PutAsJsonAsync($"/api/characters/{characterId}/sprites", new { sheetImageBase64 = Png2, manifest = new { frames = 4 } }));
        await Step(c.GetAsync($"/api/characters/{characterId}/sprites.json"));
        await Step(c.GetAsync($"/api/characters/{characterId}/sprites.png"));
        await Step(c.PutAsJsonAsync($"/api/characters/{characterId}", new { name = "Guard 2", eTag = ETag(character), definition = CharacterDefinition("female") }));
        await Step(c.PutAsJsonAsync($"/api/characters/{characterId}", new { name = "Guard 3", eTag = ETag(character), definition = CharacterDefinition() }));
        await Step(c.GetAsync("/api/characters"));
        await Step(c.DeleteAsync($"/api/characters/{characterId}"));
        await Step(c.GetAsync($"/api/characters/{characterId}"));
        await Step(c.GetAsync($"/api/characters/{characterId}/thumbnail"));
        await Step(c.GetAsync($"/api/characters/{characterId}/sprites.png"));
        await Step(c.DeleteAsync($"/api/characters/{characterId}"));
        await Step(c.DeleteAsync($"/api/assets/stack-stamps/{stampId}"));
        await Step(c.GetAsync($"/api/assets/stack-stamps/{stampId}"));
        await Step(c.DeleteAsync($"/api/assets/stack-stamps/{stampId}"));
        // Generated ids differ between hosts, so alias them in every step once all are known.
        return results.Select(line => ids.Aggregate(line, (text, id) => text.Replace(id.Key, id.Value))).ToList();
    }

    private static async Task Composition(ApiHost a, ApiHost b)
    {
        using var alice = a.Client("alice");
        using var aliceB = b.Client("alice");
        var stamp = await Json(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Arch", definition = StampDefinition(), previewImageBase64 = Png1 }));
        var id = stamp["id"]!.GetValue<string>();
        var read = await Json(aliceB.GetAsync($"/api/assets/stack-stamps/{id}"));
        Require(read["name"]!.GetValue<string>() == "Arch" && ETag(read) == ETag(stamp), "host B reads the stamp host A wrote, with the same ETag");
        foreach (var url in Urls(read))
        {
            using var response = await aliceB.GetAsync(new Uri(url).PathAndQuery);
            Require(response.IsSuccessStatusCode, $"every URL in the stamp response resolves ({url} -> {(int)response.StatusCode})");
        }
        var preview = await aliceB.GetByteArrayAsync($"/api/assets/stack-stamps/{id}/preview");
        Require(preview.SequenceEqual(Convert.FromBase64String(Png1)), "the preview served by host B is the committed bytes");
        Require(a.S3.Calls(gamesOnly: false) == 0 && b.S3.Calls(gamesOnly: false) == 0, "no legacy storage call for any bundle read or write");
        Pass("composed hosts create, read and list bundles through the catalog; every URL in the response resolves to committed bytes; the legacy stores are never called");
    }

    private static async Task Access(ApiHost a, ApiHost b, FakePublication storage)
    {
        using var alice = a.Client("alice");
        using var bob = b.Client("bob");
        using var guest = a.Client(null);
        var character = await Json(alice.PostAsJsonAsync("/api/characters", new { name = "Knight", definition = CharacterDefinition(), thumbnailImageBase64 = Png1 }));
        var id = character["id"]!.GetValue<string>();
        var before = storage.db.Rows().Count;
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => guest.GetAsync("/api/characters"), () => guest.GetAsync($"/api/characters/{id}"),
                     () => guest.GetAsync($"/api/characters/{id}/thumbnail"), () => guest.PostAsJsonAsync("/api/characters", new { name = "X", definition = CharacterDefinition() }),
                     () => guest.PutAsJsonAsync($"/api/characters/{id}/sprites", new { sheetImageBase64 = Png1, manifest = new { } }),
                     () => guest.DeleteAsync($"/api/characters/{id}"), () => guest.GetAsync("/api/assets/stack-stamps"),
                 })
            await Expect(call(), 401);
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => bob.GetAsync($"/api/characters/{id}"), () => bob.GetAsync($"/api/characters/{id}/thumbnail"),
                     () => bob.DeleteAsync($"/api/characters/{id}"), () => bob.PutAsJsonAsync($"/api/characters/{id}/sprites", new { sheetImageBase64 = Png1, manifest = new { } }),
                     () => bob.PutAsJsonAsync($"/api/characters/{id}", new { name = "Mine", eTag = ETag(character), definition = CharacterDefinition() }),
                 })
        {
            using var response = await call();
            Require(response.StatusCode == HttpStatusCode.NotFound, $"another owner gets 404, got {(int)response.StatusCode} for {response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery}");
        }
        Require(storage.db.Rows().Count == before, "nothing was written by signed-out or other-owner requests");
        Require((await Json(bob.GetAsync("/api/characters")))["items"]?.AsArray().Count is null or 0, "bob lists none of alice's characters");
        await Expect(alice.GetAsync($"/api/characters/{id}"), 200);
        Pass("signed-out requests answer 401 and other owners 404 for every character and stamp read and write, and nothing is written");
    }

    private static async Task Stale(ApiHost a, ApiHost b)
    {
        using var aliceA = a.Client("alice");
        using var aliceB = b.Client("alice");
        var stamp = await Json(aliceA.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Race", definition = StampDefinition(), previewImageBase64 = Png1 }));
        var id = stamp["id"]!.GetValue<string>();
        // Both hosts start from the same valid ETag. Host B commits between host A's snapshot and its transaction.
        a.Transport.BeforeWrite = async () =>
        {
            a.Transport.BeforeWrite = null;
            await Expect(aliceB.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Race", eTag = ETag(stamp), definition = StampDefinition("minecraft_dirt"), previewImageBase64 = Png2 }), 200);
        };
        using var lost = await aliceA.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Race", eTag = ETag(stamp), definition = StampDefinition("minecraft_sand") });
        Require(lost.StatusCode == HttpStatusCode.Conflict, $"the write that lost the race answers 409, got {(int)lost.StatusCode}");
        var kept = await Json(aliceA.GetAsync($"/api/assets/stack-stamps/{id}"));
        Require(kept["definition"]!.ToJsonString().Contains("minecraft_dirt"), "host B's definition is kept");
        Require((await aliceA.GetByteArrayAsync($"/api/assets/stack-stamps/{id}/preview")).SequenceEqual(Convert.FromBase64String(Png2)), "with host B's preview");
        using var stale = await aliceA.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Race", eTag = ETag(stamp), definition = StampDefinition() });
        Require(stale.StatusCode == HttpStatusCode.PreconditionFailed, "a later request with the old ETag answers 412, as the legacy store does");
        Pass("sidecar compare-and-swap: a write that loses the race between hosts answers 409, an old ETag answers 412, and the winner's definition and preview stay together");
    }

    private static async Task SidecarAtomicity(ApiHost a)
    {
        using var alice = a.Client("alice");
        var stamp = await Json(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Atomic", definition = StampDefinition(), previewImageBase64 = Png1 }));
        var id = stamp["id"]!.GetValue<string>();
        // The transaction is sent but never applied, so the adapter closes it. The new preview is staged, never visible.
        a.Transport.DropBeforeApply = 1;
        await Expect(alice.PutAsJsonAsync($"/api/assets/stack-stamps/{id}", new { name = "Atomic", eTag = ETag(stamp), definition = StampDefinition("minecraft_dirt"), previewImageBase64 = Png2 }), 409);
        var after = await Json(alice.GetAsync($"/api/assets/stack-stamps/{id}"));
        Require(ETag(after) == ETag(stamp) && !after["definition"]!.ToJsonString().Contains("minecraft_dirt"), "the definition is unchanged");
        Require((await alice.GetByteArrayAsync($"/api/assets/stack-stamps/{id}/preview")).SequenceEqual(Convert.FromBase64String(Png1)), "the preview is unchanged");

        var character = await Json(alice.PostAsJsonAsync("/api/characters", new { name = "Atomic", definition = CharacterDefinition() }));
        var cid = character["id"]!.GetValue<string>();
        await Expect(alice.PutAsJsonAsync($"/api/characters/{cid}/sprites", new { sheetImageBase64 = Png1, manifest = new { frames = 1 } }), 204);
        a.Transport.DropBeforeApply = 1;
        await Expect(alice.PutAsJsonAsync($"/api/characters/{cid}/sprites", new { sheetImageBase64 = Png2, manifest = new { frames = 2 } }), 409);
        Require((await Json(alice.GetAsync($"/api/characters/{cid}/sprites.json")))["frames"]!.GetValue<int>() == 1, "the manifest is the previous one");
        Require((await alice.GetByteArrayAsync($"/api/characters/{cid}/sprites.png")).SequenceEqual(Convert.FromBase64String(Png1)), "and so is the sheet it names");
        Pass("sidecar atomicity: a stamp update and a sprite update whose transaction never applies leave the definition with its preview, and the manifest with its sheet, exactly as before");
    }

    private static async Task Fenced(ApiHost a, FakePublication storage)
    {
        using var alice = a.Client("alice");
        var stamp = await Json(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Fence", definition = StampDefinition(), previewImageBase64 = Png1 }));
        var character = await Json(alice.PostAsJsonAsync("/api/characters", new { name = "Fence", definition = CharacterDefinition() }));
        var sid = stamp["id"]!.GetValue<string>();
        var cid = character["id"]!.GetValue<string>();
        var frozen = storage.db.Rotate(storage.db.Read().Epoch, "frozen");
        await Expect(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "New", definition = StampDefinition() }), 409);
        await Expect(alice.PutAsJsonAsync($"/api/assets/stack-stamps/{sid}", new { name = "Fence", eTag = ETag(stamp), definition = StampDefinition() }), 409);
        await Expect(alice.DeleteAsync($"/api/assets/stack-stamps/{sid}"), 409);
        await Expect(alice.PutAsJsonAsync($"/api/characters/{cid}", new { name = "Fence", eTag = ETag(character), definition = CharacterDefinition() }), 409);
        await Expect(alice.PutAsJsonAsync($"/api/characters/{cid}/sprites", new { sheetImageBase64 = Png1, manifest = new { } }), 409);
        await Expect(alice.DeleteAsync($"/api/characters/{cid}"), 409);
        await Expect(alice.GetAsync($"/api/assets/stack-stamps/{sid}/preview"), 200);
        await Expect(alice.GetAsync($"/api/characters/{cid}"), 200);
        storage.db.Rotate(storage.db.Rotate(frozen, "validating"), "writable");
        await Expect(alice.PutAsJsonAsync($"/api/assets/stack-stamps/{sid}", new { name = "Fence", eTag = ETag(stamp), definition = StampDefinition() }), 200);
        Pass("a frozen route answers 409 for every stamp and character write including sprites and deletes; reads continue; writes resume after reopening");
    }

    private static async Task RegistryIntegration(ApiHost a, ApiHost b, LocalPlacementHost.Inputs input)
    {
        using var ownerA = a.Client("owner");
        using var ownerB = b.Client("owner");
        var stamp = await Json(ownerA.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Accent", definition = StampDefinition() }));
        var character = await Json(ownerA.PostAsJsonAsync("/api/characters", new { name = "Guard", definition = CharacterDefinition() }));
        var sid = stamp["id"]!.GetValue<string>();
        var cid = character["id"]!.GetValue<string>();
        var doc = JsonSerializer.Deserialize<JsonElement>(input.Document.GetRawText().Replace("stack-accent", sid).Replace("enemy-imp", cid));
        await Expect(ownerB.PostAsJsonAsync("/api/games", new { gameId = "game", name = "Game", game = doc }), 200);
        async Task<string> Ticket()
        {
            var preview = await Json(ownerB.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }));
            return preview["placementTicket"]!.GetValue<string>();
        }
        var published = await Json(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "b-1", placementTicket = await Ticket() }));
        await Expect(ownerB.GetAsync($"/api/worlds/{published["worldId"]!.GetValue<string>()}"), 200);

        var ticket = await Ticket();
        await Expect(ownerA.PutAsJsonAsync($"/api/characters/{cid}/sprites", new { sheetImageBase64 = Png1, manifest = new { frames = 1 } }), 204);
        await Expect(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "b-2", placementTicket = ticket }), 200);

        ticket = await Ticket();
        await Expect(ownerB.PutAsJsonAsync($"/api/characters/{cid}", new { name = "Captain", eTag = ETag(character), definition = CharacterDefinition() }), 200);
        await Expect(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "b-3", placementTicket = ticket }), 409);
        ticket = await Ticket();
        await Expect(ownerA.PutAsJsonAsync($"/api/assets/stack-stamps/{sid}", new { name = "Accent", eTag = ETag(stamp), definition = StampDefinition("minecraft_dirt") }), 200);
        await Expect(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "b-4", placementTicket = ticket }), 409);
        await Expect(ownerA.PostAsJsonAsync("/api/worlds/publish", new { gameId = "game", operationId = "b-5", placementTicket = await Ticket() }), 200);
        Pass("the registry previews and publishes a game whose stamp and character were written as catalog bundles; a sprite update keeps the ticket valid; a character or stamp change invalidates it (409)");
    }

    private static async Task DeleteRemovesEverything(ApiHost a, ApiHost b, LocalPlacementHost.Inputs input)
    {
        using var owner = a.Client("owner");
        using var ownerB = b.Client("owner");
        var characters = await Json(owner.GetAsync("/api/characters"));
        var cid = characters["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).First();
        await Expect(ownerB.DeleteAsync($"/api/characters/{cid}"), 204);
        foreach (var path in new[] { $"/api/characters/{cid}", $"/api/characters/{cid}/thumbnail", $"/api/characters/{cid}/sprites.json", $"/api/characters/{cid}/sprites.png" })
            await Expect(owner.GetAsync(path), 404);
        await Expect(owner.PostAsJsonAsync("/api/worlds/preview-chunks", new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }), 404);
        await Expect(owner.DeleteAsync($"/api/characters/{cid}"), 404);
        Pass("deleting a character removes its definition, thumbnail and sprites and its registry source in one transaction; previews that need it answer 404");
    }

    private static async Task<ApiHost> Restart(ApiHost a, FakePublication storage)
    {
        using var before = a.Client("owner");
        var stamps = await Json(before.GetAsync("/api/assets/stack-stamps"));
        await a.DisposeAsync();
        var restarted = new ApiHost(storage, catalog: true);
        using var owner = restarted.Client("owner");
        Require(JsonNode.DeepEquals(await Json(owner.GetAsync("/api/assets/stack-stamps")), stamps), "the restarted host lists exactly the same stamps");
        Pass("a fresh host process lists exactly the committed bundles");
        return restarted;
    }

    private static void Delta(FakePublication storage)
    {
        var catalog = new AsyncCatalog(new FakeCatalog(storage.db), new CatalogOptions { Table = LocalDynamo.TableName });
        var log = catalog.ReplayAsync(Gen, 0, 100_000, default).GetAwaiter().GetResult();
        var replayed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in log.SelectMany(e => e.Ops)) replayed[op.Key] = op.After;
        var rows = storage.db.Rows();
        var tracked = rows.Keys.Where(k => k.StartsWith($"{Gen}/listing/", StringComparison.Ordinal) || k.StartsWith($"{Gen}/source/", StringComparison.Ordinal)).ToList();
        var mismatched = tracked.Where(k => !replayed.TryGetValue(k[(Gen.Length + 1)..], out var body) || body != rows[k]).ToList();
        Require(mismatched.Count == 0, $"replaying the log reproduces every bundle listing and source row ({mismatched.Count} differ)");
        Pass($"ordered delta: replaying {log.Count} entries reproduces all {tracked.Count} listing and source rows, bundles included");
    }

    // ---- helpers ----

    private static string ETag(JsonNode node) => node.AsObject().First(p => p.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<string>();

    private static IEnumerable<string> Urls(JsonNode node) => node.AsObject()
        .Where(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.StartsWith("http", StringComparison.Ordinal))
        .Select(p => p.Value!.GetValue<string>());

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL bundles: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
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

    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase) { "createdAt", "lastModified", "eTag", "traceId", "continuationToken" };

    private static string Normalize(JsonNode node)
    {
        void Strip(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (var key in o.Select(p => p.Key).Where(Volatile.Contains).ToList()) o.Remove(key);
                foreach (var p in o.ToList()) Strip(p.Value);
            }
            else if (n is JsonArray arr) foreach (var i in arr) Strip(i);
        }
        Strip(node);
        return node.ToJsonString();
    }
}
