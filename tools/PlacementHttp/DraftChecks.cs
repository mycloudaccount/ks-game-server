using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
using KingdomStackServer.Api;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

internal static partial class RegistryChecks
{
    private static async Task CheckWriters(IServiceProvider services)
    {
        var proxy = new AzureBlobProxyService(Options.Create(new AzureBlobProxyOptions { StorageBaseUrl = "s3://fake" }),
            NullLogger<AzureBlobProxyService>.Instance,
            new BlobStoreFactory(services, NullLogger<BlobStoreFactory>.Instance),
            services.GetRequiredService<IUserContextProvider>(), services.GetRequiredService<WorldRegistry>());
        string[] names = ["UploadUserGameAsync", "SaveUserGameJsonAsync", "DeleteUserGameAsync",
            "SaveUserStackStampAsync", "DeleteUserStackStampAsync", "SaveUserEditorCharacterAsync",
            "DeleteUserEditorCharacterAsync", "SaveUserEditorCharacterSpritesAsync"];
        foreach (var name in names)
        {
            var method = typeof(AzureBlobProxyService).GetMethod(name)!;
            try
            {
                await (Task)method.Invoke(proxy, new object?[method.GetParameters().Length])!;
                throw new InvalidDataException($"Legacy writer escaped fence {name}");
            }
            catch (PublicationConflict) { }
        }
        Console.WriteLine("PASS eight legacy source writers fenced under explicit registry injection");
    }

    private static async Task CheckDrafts(FakePublication storage, LocalPlacementHost.Inputs input,
        HttpClient a, HttpClient b, HttpClient other, HttpClient guest, ConditionalRegistry[] workers)
    {
        const string route = Root + "/placement-drafts";
        const string game = "unsaved";
        const string stamp = "stack-accent";
        var key = RevisionSources.Key("owner", "save", game);
        SourceRef? Current() => storage.Read().Get<SourceRef>(key);
        var doc = JsonNode.Parse(input.Document.GetRawText())!;
        doc["document"]!["id"] = game;
        doc["document"]!["schema"] = "ks.game";
        doc["document"]!["version"] = 1;
        doc["scenes"]!.AsArray().Add(new { document = new { id = "old", name = "Old" }, scene = new { }, bricks = Array.Empty<object>() });
        Task<JsonElement> Create(long epoch, int expected = 200) => Reply(a.PostAsJsonAsync(route,
            new { gameId = game, document = doc, baseRevision = Current()?.Revision, editEpoch = epoch }), expected);
        object Action(JsonElement d) => new { gameId = game, draftToken = d.GetProperty("draftToken"),
            editEpoch = d.GetProperty("editEpoch"), document = doc };
        Task<JsonElement> Promote(JsonElement d, int expected) => Reply(b.PostAsJsonAsync(route + "/promote", Action(d)), expected);
        Task<JsonElement> Pan(HttpClient client, JsonElement d, long epoch, int expected, string scene = "valley") =>
            Reply(client.PostAsJsonAsync(Root + "/preview-chunks", new { gameId = game, sceneId = scene, cx = new[] { 0 },
                draftToken = d.GetProperty("draftToken"), editEpoch = epoch }), expected);
        await Reply(guest.PostAsJsonAsync(route, new { gameId = game, document = doc }), 401);
        await Reply(a.PostAsJsonAsync(route, new { gameId = game, document = doc, libraryOverlays = new { stamps = new[] { stamp } } }), 422);
        await Reply(a.PostAsJsonAsync(route, new { gameId = "wrong", document = doc }), 400);
        foreach (var (field, value) in new[] { ("schema", "other"), ("name", " "), ("version", "1") })
        {
            var invalid = doc.DeepClone();
            invalid["document"]![field] = value;
            var count = storage.Stages;
            await Reply(a.PostAsJsonAsync(route, new { gameId = game, document = invalid }), 400);
            if (count != storage.Stages) throw new InvalidDataException("Invalid save staged");
        }
        var overflow = doc.DeepClone();
        var scenes = overflow["scenes"]!.AsArray();
        scenes.Clear();
        for (int i = 0; i < 5; i++)
        {
            var rules = Enumerable.Range(i * 19, 19).Select(n => new { stamp = $"stack-item{n}" }).ToArray();
            scenes.Add(new { document = new { id = i == 0 ? "valley" : $"other{i}", name = "Valley" },
                scene = new { generation = new { placementVersion = "planned-v1", rules } } });
        }
        using var over = await a.PostAsJsonAsync(route, new { gameId = game, document = overflow });
        if ((int)over.StatusCode != 422 || !(await over.Content.ReadAsStringAsync()).Contains("101 actions"))
            throw new InvalidDataException($"Dependency preflight failed {over.StatusCode}");
        int stages = storage.Stages;
        using var oversized = new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]);
        oversized.Headers.ContentType = new("application/json");
        await Reply(a.PostAsync(route, oversized), 413);
        if (storage.Stages != stages) throw new InvalidDataException("Staged oversized request");
        var first = await Create(1);
        await Pan(other, first, 1, 404);
        await Pan(a, first, 2, 409);
        await Reply(a.PostAsJsonAsync(route + "/cancel", Action(first)), 204);
        await Pan(b, first, 1, 409);
        await Promote(first, 409);
        var interrupted = await Create(2);
        var unresolved = await Reply(b.PostAsJsonAsync(route + "/resolve", Action(interrupted)));
        if (unresolved.GetProperty("revision").ValueKind != JsonValueKind.Null) throw new InvalidDataException();
        await Promote(interrupted, 409);
        var expired = await Create(2);
        storage.Now = storage.Now.AddMinutes(11);
        await Promote(expired, 409);
        var stale = await Create(3);
        storage.Save("stamp", stamp, input.Stamps[stamp]);
        await Pan(a, stale, 3, 409);
        await Promote(stale, 409);

        var racing = await Create(3);
        storage.BeforeCommit = () => storage.Save("stamp", stamp, input.Stamps[stamp]);
        await Promote(racing, 409);
        if (Current() != null) throw new InvalidDataException("Stale promotion wrote a save");
        var original = await Create(4);
        doc["document"]!["name"] = "Edited";
        var edited = await Create(5);
        await Promote(original, 409);
        doc["document"]!["name"] = "Game";
        var undo = await Create(6);
        await Pan(b, edited, 6, 409);
        await MeasureAlternating(storage, workers, a, b, edited, undo, Pan);
        var before = await Pan(b, undo, 6, 200);
        var legacy = await Pan(a, undo, 6, 200, "old");
        var chunk = before.GetProperty("chunks")[0].Deserialize<ChunkDocument>(JsonSerializerOptions.Web)!;
        if (before.TryGetProperty("placementTicket", out _) || Current() != null ||
            before.GetProperty("editEpoch").GetInt32() != 6) throw new InvalidDataException("Draft leaked");
        var url = $"/chunks/{chunk.WorldVersion}/valley/0.json";
        await Reply(guest.GetAsync(url), 404);
        await Reply(a.PostAsJsonAsync(Root + "/publish", new { gameId = game, operationId = "invalid", placementTicket = undo.GetProperty("draftToken") }), 404);
        var saved = await Promote(undo, 200);
        if (Current()?.Revision != saved.GetProperty("revision").GetString()) throw new InvalidDataException();
        await Reply(other.PostAsJsonAsync(route + "/resolve", Action(undo)), 404);
        await Reply(guest.PostAsJsonAsync(route + "/resolve", Action(undo)), 401);
        foreach (var client in new[] { a, b })
        {
            var recovered = await Reply(client.PostAsJsonAsync(route + "/resolve", Action(undo)));
            if (recovered.GetProperty("revision").GetString() != saved.GetProperty("revision").GetString() ||
                recovered.TryGetProperty("placementTicket", out _)) throw new InvalidDataException("Lost acknowledgement");
        }
        await Reply(other.GetAsync(route + "/" + game), 404);
        await Reply(guest.GetAsync(route + "/" + game), 401);
        var persisted = await Reply(a.GetAsync(route + "/" + game));
        if (!JsonNode.DeepEquals(doc, JsonNode.Parse(persisted.GetProperty("document").GetRawText())) ||
            persisted.GetProperty("revision").GetString() != Current()?.Revision) throw new InvalidDataException("Reopen");
        await Promote(undo, 409);
        await Promote(original, 409);
        await Pan(a, edited, 5, 409);
        await Reply(guest.GetAsync(url), 404);
        doc["document"]!["name"] = "Edited";
        var redo = await Create(7);
        await Pan(a, redo, 7, 200);
        await Reply(b.PostAsJsonAsync(route + "/cancel", Action(redo)), 204);

        var beforePublish = await Create(70);
        await Pan(a, beforePublish, 70, 200);
        // Mutate unrelated rows between validation and commit, including the same ID in another scope.
        storage.BeforeCommit = () =>
        {
            RevisionSources.Write(storage, "another", "save", game, null, [1]);
            RevisionSources.Write(storage, "owner", "stamp", "unused", null, [2]);
        };
        var request = new { gameId = game, placementTicket = saved.GetProperty("placementTicket"), operationId = "once" };
        var status = await Reply(a.PostAsJsonAsync(Root + "/publish", request));
        var receiptUrl = route + "/" + game + "/publication/once";
        await Reply(other.GetAsync(receiptUrl), 404);
        await Reply(guest.GetAsync(receiptUrl), 401);
        await Reply(b.GetAsync(route + "/different/publication/once"), 404);
        await Reply(b.GetAsync(receiptUrl + "-unknown"), 404);
        var closeUrl = route + "/" + game + "/publication/absent/resolve";
        await Reply(guest.PostAsync(closeUrl, null), 401);
        foreach (var client in new[] { a, b })
            if (!(await Reply(client.PostAsync(closeUrl, null))).GetProperty("closed").GetBoolean())
                throw new InvalidDataException("Missing closure");
        await Reply(b.PostAsJsonAsync(Root + "/publish", new { gameId = game,
            operationId = "absent", placementTicket = saved.GetProperty("placementTicket") }), 409);
        var confirmed = await Reply(b.PostAsync(receiptUrl + "/resolve", null));
        await Reply(b.GetAsync(receiptUrl));
        if (!JsonNode.DeepEquals(JsonNode.Parse(status.GetRawText()), JsonNode.Parse(confirmed.GetRawText())))
            throw new InvalidDataException("Publication receipt");
        await Pan(a, beforePublish, 70, 409);
        if (status.GetProperty("version").GetString() != chunk.WorldVersion ||
            ChunkJson.Deserialize(await guest.GetByteArrayAsync(url))!.Hash != chunk.Hash ||
            ChunkJson.Deserialize(await guest.GetByteArrayAsync(url.Replace("/valley/", "/old/")))!.Hash !=
                legacy.GetProperty("chunks")[0].Deserialize<ChunkDocument>(JsonSerializerOptions.Web)!.Hash)
            throw new InvalidDataException("Mixed scene parity");
        await Reply(b.PostAsJsonAsync(Root + "/publish", new { gameId = game, operationId = "once", placementTicket = "different" }), 409);
        var rule = doc["scenes"]![0]!["scene"]!["generation"]!["rules"]![0]!;
        var originalRule = rule.DeepClone();
        rule["repeatPastEdge"] = 640000;
        rule["guaranteedRepeatsPerSide"] = 2;
        var blocked = await Create(80);
        if (blocked.GetProperty("issues").GetArrayLength() == 0) throw new InvalidDataException();
        await Promote(blocked, 422);
        Task<JsonElement> Private(long epoch) => Reply(a.PostAsJsonAsync(route,
            new { gameId = game, document = doc, baseRevision = Current()?.Revision, editEpoch = epoch, privateOnly = true }));
        var privateDraft = await Private(81);
        var stalePrivate = await Private(82);
        await Pan(a, privateDraft, 81, 409);
        await Reply(other.PostAsJsonAsync(route + "/promote", Action(privateDraft)), 404);
        var privateSave = await Promote(privateDraft, 200);
        if (privateSave.TryGetProperty("placementTicket", out _) || !privateSave.GetProperty("privateOnly").GetBoolean())
            throw new InvalidDataException("Private save granted publication");
        await Promote(stalePrivate, 409);
        var reopened = await Reply(b.GetAsync(route + "/" + game));
        if (!reopened.GetProperty("privateOnly").GetBoolean() ||
            !JsonNode.DeepEquals(doc, JsonNode.Parse(reopened.GetProperty("document").GetRawText())))
            throw new InvalidDataException("Blocked settings lost");
        await Reply(other.GetAsync(route + "/" + game), 404);
        await Reply(b.PostAsJsonAsync(Root + "/publish", new { gameId = game, operationId = "private",
            placementTicket = saved.GetProperty("placementTicket") }), 409);
        rule["guaranteedRepeatsPerSide"] = -1;
        await Create(83, 400);
        await Promote(await Private(84), 200);
        if (ChunkJson.Deserialize(await guest.GetByteArrayAsync(url))!.Hash != chunk.Hash)
            throw new InvalidDataException("Private draft changed the published URL");
        doc["scenes"]![0]!["scene"]!["generation"]!["rules"]![0] = originalRule;
        var currentTicket = await Create(8);
        var newSave = await Promote(currentTicket, 200);
        RevisionSources.Write(storage, "owner", "save", game, Current()!.Revision, JsonSerializer.SerializeToUtf8Bytes(doc));
        await Reply(b.PostAsJsonAsync(Root + "/publish", new { gameId = game, operationId = "stale",
            placementTicket = newSave.GetProperty("placementTicket") }), 409);
        var deleted = RevisionSources.Write(storage, "owner", "save", game, Current()!.Revision, null);
        try { RevisionSources.Write(storage, "owner", "save", game, null, [1]); throw new InvalidDataException(); }
        catch (PublicationConflict) { }
        var recreated = RevisionSources.Write(storage, "owner", "save", game, deleted.Revision, JsonSerializer.SerializeToUtf8Bytes(doc));
        if (recreated.Revision == deleted.Revision) throw new InvalidDataException();
        storage.Now = storage.Now.AddHours(25);
        await Reply(b.GetAsync(receiptUrl), 404);
        await Reply(b.PostAsync(receiptUrl + "/resolve", null), 404);
        await Reply(b.PostAsJsonAsync(route + "/resolve", Action(privateDraft)), 404);
        await Reply(a.PostAsJsonAsync(Root + "/publish", request), 409);
        if (ChunkJson.Deserialize(await guest.GetByteArrayAsync(url))!.Hash != chunk.Hash)
            throw new InvalidDataException("Receipt expiry changed the published URL");
        Console.WriteLine("PASS blocked and invalid private saves, stale/owner fences, correction, expiry and old URL");
        CheckFutureOverlayContract();
        Console.WriteLine("PASS full private draft, cancel/expiry/epochs, saved refs, promotion, mixed parity, unrelated edits, tombstone");
    }

    // Executable acceptance cases for a future overlay feature. No HTTP path
    // accepts these receipts. Production must resolve them from trusted storage.
    private sealed record LibraryReceipt(string SourceKey, string? Base, SourceRef Written);

    private static void CheckFutureOverlayContract()
    {
        var key = RevisionSources.Key("owner", "stamp", "stack-accent");
        var expected = new BlobRef("content", 7);
        var written = new SourceRef("new", expected);
        var receipt = new LibraryReceipt(key, "old", written);
        bool Exact(LibraryReceipt proof, SourceRef current) =>
            proof.SourceKey == key && proof.Base == "old" && proof.Written == current &&
            current.Revision != proof.Base && current.Blob == expected;
        if (!Exact(receipt, written) || Exact(receipt, written with { Revision = "later" }) ||
            Exact(receipt with { SourceKey = RevisionSources.Key("other", "stamp", "stack-accent") }, written) ||
            Exact(receipt with { Base = "other" }, written) || Exact(receipt, written with { Blob = null }) ||
            Exact(receipt, written with { Blob = new BlobRef("changed", 7) }))
            throw new InvalidDataException("Future overlay contract");
    }
}
