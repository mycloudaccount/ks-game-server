using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Publishing;

internal static partial class RegistryChecks
{
    private const string Drafts = Root + "/placement-drafts";
    private const string Status = Root + "/published-game/game";
    private const string ReceiptUrl = Drafts + "/game/publication/offline";
    private static readonly string SaveKey = RevisionSources.Key("owner", "save", "game");

    private static void Require(bool condition, string step)
    {
        if (!condition) throw new InvalidDataException(step);
    }

    private static JsonNode Edited(LocalPlacementHost.Inputs input)
    {
        var doc = JsonNode.Parse(input.Document.GetRawText())!;
        doc["document"]!["schema"] = "ks.game";
        doc["document"]!["version"] = 1;
        doc["document"]!["name"] = "Post-switch edit";
        return doc;
    }

    private static async Task<JsonElement> Prepare(HttpClient api) =>
        await Reply(api.PostAsJsonAsync(Root + "/preview-chunks", new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }));

    private static object PublishBody(JsonElement draft, string operationId) =>
        new { gameId = "game", operationId, placementTicket = draft.GetProperty("placementTicket") };

    private static async Task<JsonElement> Draft(FakePublication store, HttpClient api, JsonNode doc, bool privateOnly = false)
    {
        var revision = store.Read().Get<SourceRef>(SaveKey)!.Revision;
        return await Reply(api.PostAsJsonAsync(Drafts, new { gameId = "game", document = doc,
            baseRevision = revision, editEpoch = 3, privateOnly }));
    }

    private static object PromoteBody(JsonElement draft, JsonNode doc) =>
        new { gameId = "game", document = doc, draftToken = draft.GetProperty("draftToken"), editEpoch = 3 };

    // The parent retains only client-side handles. No in-process service or cache survives.
    internal static async Task Child(Guid id, LocalPlacementHost.Inputs input)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cutover-" + id.ToString("N"));
        var store = FakePublication.Open(Path.Combine(dir, "root"));
        await using var host = await Fixture.Start("", store);
        var doc = Edited(input);
        var draft = await Draft(store, host.Api, doc);
        var save = PromoteBody(draft, doc);
        var saved = await Reply(host.Api.PostAsJsonAsync(Drafts + "/promote", save));
        var publish = PublishBody(saved, "offline");
        await Reply(host.Api.PostAsync(Drafts + "/game/publication/negative/resolve", null));
        File.WriteAllText(Path.Combine(dir, "client"), JsonSerializer.Serialize(new
        {
            handle = new { gameId = "game", draftToken = draft.GetProperty("draftToken"), editEpoch = 3 },
            publish, revision = saved.GetProperty("revision")
        }));
        store.LoseAck = true;
        await Reply(host.Api.PostAsJsonAsync(Root + "/publish", publish), 503);
    }

    private static async Task Restart(Guid id)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(RegistryChecks).Assembly.Location);
        start.ArgumentList.Add("--offline-child");
        start.ArgumentList.Add(id.ToString("N"));
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        Require(process.ExitCode == 0, "Child process failed");
    }

    private static async Task Confirm(FakePublication store, JsonElement client,
        Dictionary<string,byte[]> urls, bool rememberNew)
    {
        var before = store.Capture().Digest();
        await using var host = await Fixture.Start("", store);
        using var other = host.Client("other");
        using var guest = host.Client(null);
        var api = host.Api;
        var handle = client.GetProperty("handle");
        await Reply(other.PostAsJsonAsync(Drafts + "/resolve", handle), 404);
        await Reply(other.GetAsync(ReceiptUrl), 404);
        var result = await Reply(api.PostAsJsonAsync(Drafts + "/resolve", handle));
        var revision = client.GetProperty("revision").GetString();
        Require(result.GetProperty("revision").GetString() == revision &&
            store.Read().Get<SourceRef>(SaveKey)!.Revision == revision, "Wrong recovered save");
        var receipt = await Reply(api.GetAsync(ReceiptUrl));
        var version = receipt.GetProperty("version").GetString();
        foreach (var status in new[] { await Reply(api.PostAsJsonAsync(Root + "/publish", client.GetProperty("publish"))),
            await Reply(api.GetAsync(Status)), await Reply(api.PostAsync(ReceiptUrl + "/resolve", null)) })
            Require(status.GetProperty("version").GetString() == version, "Publication divergence");
        var negative = await Reply(api.PostAsync(Drafts + "/game/publication/negative/resolve", null));
        Require(negative.GetProperty("closed").GetBoolean(), "Lost negative receipt");
        var url = $"/chunks/{version}/valley/0.json";
        if (rememberNew) urls.Add(url, await guest.GetByteArrayAsync(url));
        foreach (var pair in urls)
            Require(Enumerable.SequenceEqual(pair.Value, await guest.GetByteArrayAsync(pair.Key)), "Historical URL drift");
        Require(before == store.Capture().Digest(), "Retry mutated storage");
    }

    private static async Task FenceWriters(FakePublication store, Fixture host, LocalPlacementHost.Inputs input, string world)
    {
        var api = host.Api;
        var doc = Edited(input);
        void Delay() => store.BeforeCommit = () =>
        {
            var db = store.db;
            var frozen = db.Rotate(store.Read().Epoch, "frozen");
            var validating = db.Rotate(frozen, "validating");
            db.Rotate(validating, "writable");
        };
        foreach (var kind in new[] { "save", "stamp", "character" })
        {
            var row = RevisionSources.Write(store, "owner", kind, "probe", null, [1]);
            foreach (var body in new byte[]?[] { [2], null })
            {
                Delay();
                try { RevisionSources.Write(store, "owner", kind, "probe", row.Revision, body); throw new InvalidDataException(); }
                catch (PublicationConflict) { }
            }
        }
        await CheckWriters(host.Services);
        var preview = await Prepare(api);
        Delay();
        await Reply(api.PostAsJsonAsync(Root + "/publish", PublishBody(preview, "stale")), 409);
        await Reply(api.PostAsJsonAsync(Root + "/publish", PublishBody(preview, "retry")), 409);
        Delay();
        await Reply(api.DeleteAsync(Root + "/" + world), 409);
        Delay();
        await Reply(api.PostAsync(ReceiptUrl + "/resolve", null), 409);
        foreach (var priv in new[] { false, true })
        {
            Delay();
            await Reply(api.PostAsJsonAsync(Drafts, new { gameId = "game", document = doc,
                baseRevision = store.Read().Get<SourceRef>(SaveKey)!.Revision, editEpoch = 3, privateOnly = priv }), 409);
            var draft = await Draft(store, api, doc, priv);
            var save = PromoteBody(draft, doc);
            Delay();
            await Reply(api.PostAsJsonAsync(Drafts + "/promote", save), 409);
            await Reply(api.PostAsJsonAsync(Drafts + "/promote", save), 409);
            foreach (var path in new[] { "/cancel", "/resolve" })
            {
                Delay();
                await Reply(api.PostAsJsonAsync(Drafts + path, save), 409);
            }
            await Reply(api.PostAsJsonAsync(Drafts + "/resolve", save));
        }
        Require(store.BeforeCommit == null, "Missed delay");
        Console.WriteLine("PASS epoch rotation rejects delayed source mutations, publish, unpublish, drafts and resolutions");
    }

    // The two durable snapshots bound the net delta for this single maintenance window.
    // Keep every changed historical row and immutable object, including closed operations.
    private static Image Replay(Image baseline, string expected, Image after)
    {
        if (baseline.Digest() != expected) throw new InvalidDataException("Rollback base drift");
        var result = FakePublication.Import(baseline, expected);
        foreach (var key in baseline.Rows.Keys.Except(after.Rows.Keys))
        {
            if (!key.StartsWith("draft/") && !key.StartsWith("receipt/")) throw new InvalidDataException("Missing tombstone");
            result.Rows.Remove(key);
        }
        foreach (var (key, body) in after.Rows)
        {
            if (result.Rows.GetValueOrDefault(key) == body) continue;
            if (key.StartsWith("version/") && result.Rows.ContainsKey(key)) throw new InvalidDataException("Version overwritten");
            result.Rows[key] = body;
        }
        foreach (var (key, body) in after.Objects) result.Objects.TryAdd(key, body);
        result = result with { Deadlines = new(after.Deadlines, StringComparer.Ordinal) };
        return FakePublication.Import(result, after.Digest());
    }

    internal static async Task Rehearse(LocalPlacementHost.Inputs input)
    {
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "cutover-" + id.ToString("N")));
        try
        {
            string FileAt(string name) => Path.Combine(folder.FullName, name);
            var store = new FakePublication();
            store.Save("save", "game", input.Document);
            store.Save("stamp", "stack-accent", input.Stamps["stack-accent"]);
            RevisionSources.Write(store, "other", "save", "game", null, [42]);
            RevisionSources.Write(store, "other", "stamp", "deleted", null, null);
            var urls = new Dictionary<string,byte[]>();
            string version;
            await using (var host = await Fixture.Start("", store))
            {
                using var guest = host.Client(null);
                await CheckLegacy(store, guest);
                var legacy = store.Capture().Rows.Keys.Single(k => k.StartsWith("version/"))[8..];
                var head = await Reply(host.Api.PostAsJsonAsync(Root + "/publish", PublishBody(await Prepare(host.Api), "baseline")));
                version = head.GetProperty("version").GetString()!;
                foreach (var url in new[] { $"/chunks/{legacy}/valley/-1.json", $"/chunks/{version}/valley/0.json" })
                    urls.Add(url, await guest.GetByteArrayAsync(url));
                await FenceWriters(store, host, input, head.GetProperty("worldId").GetString()!);
            }
            var initial = store.Read();
            var delayed = initial.Write();
            delayed.Add("source/late", null, "{}");
            var target = initial.Get<SourceRef>(SaveKey)!.Blob!;
            Require(store.LegacyPut(target, store.Fetch(target, target.Length))(), "Expected direct write before freeze");
            var pending = store.LegacyPut(target, [42]);
            store.RevokeDirect();
            var frozen = store.Rotate(initial.Epoch, "frozen");
            try { store.Save("save", "game", "bad"); throw new InvalidDataException(); }
            catch (PublicationConflict) { }
            var original = store.Capture();
            original.Persist(FileAt("original"));
            var digest = original.Digest();
            try { FakePublication.Import(original, digest, 1); throw new InvalidDataException(); }
            catch (IOException) { }
            var corrupt = Image.Load(FileAt("original"));
            corrupt.Objects.Values.First()[0] ^= 1;
            try { FakePublication.Import(corrupt, digest); throw new InvalidOperationException(); }
            catch (InvalidDataException) { }
            Require(store.Capture().Digest() == digest, "Failed staging changed live state");
            var staged = FakePublication.Import(original, digest);
            foreach (var name in new[] { "candidate", "original", "candidate" })
            {
                var validating = store.Switch(frozen, name, name == "original" ? original : staged, digest);
                try { store.Switch(frozen, "stale", original, digest); throw new InvalidDataException(); }
                catch (PublicationConflict) { }
                try { store.Read().Write(); throw new InvalidDataException(); }
                catch (PublicationConflict) { }
                var actual = store.Capture();
                actual.Rows[CatalogWrite.Epoch] = original.Rows[CatalogWrite.Epoch];
                Require(actual.Digest() == digest, "Owner sources or heads drifted");
                await using var reader = await Fixture.Start("", store);
                using var guest = reader.Client(null);
                using var other = reader.Client("other");
                await Reply(other.GetAsync(Status), 404);
                Require((await Reply(reader.Api.GetAsync(Status))).GetProperty("version").GetString() == version, "Head changed");
                foreach (var pair in urls)
                    Require(Enumerable.SequenceEqual(pair.Value, await guest.GetByteArrayAsync(pair.Key)), "URL mismatch");
                frozen = store.Rotate(validating, "frozen");
            }
            var ready = store.Rotate(frozen, "validating");
            store.Rotate(ready, "writable");
            Require(!store.Commit(delayed) && !pending(), "Delayed writer escaped");
            var path = FileAt("root");
            store.Capture().Persist(path);
            var failure = FakePublication.Open(path);
            var prior = failure.Capture().Digest();
            failure.Checkpoint = FileAt("missing/root");
            try { failure.Rotate(failure.Read().Epoch, "frozen"); throw new InvalidDataException(); }
            catch (DirectoryNotFoundException) { }
            Require(failure.Capture().Digest() == prior && Image.Load(path).Digest() == prior, "Replace failure leaked");
            var damaged = File.ReadAllBytes(path);
            damaged[^1] ^= 1;
            File.WriteAllBytes(FileAt("broken"), damaged);
            try { FakePublication.Open(FileAt("broken")); throw new InvalidOperationException(); }
            catch (InvalidDataException) { }
            Console.WriteLine("PASS failed checkpoint rolled back and damaged checkpoint refused");
            Console.WriteLine("PASS immutable import, corrupt/interrupted staging, stale root, pre-write reversal, exact URLs and owner rows");
            await Restart(id);
            store = FakePublication.Open(path);
            var client = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(FileAt("client")));
            await Confirm(store, client, urls, true);
            Console.WriteLine("PASS process restart after lost commit acknowledgement, exact save, positive and negative publication receipts");
            frozen = store.Rotate(store.Read().Epoch, "frozen");
            store.Capture().Persist(path);
            var after = Image.Load(path);
            try { Replay(after, digest, after); throw new InvalidOperationException(); }
            catch (InvalidDataException) { }
            var restored = Replay(Image.Load(FileAt("original")), digest, after);
            var verify = store.Switch(frozen, "rollback", restored, after.Digest());
            await Confirm(store, client, urls, false);
            store.Rotate(verify, "writable");
            Require(!store.Commit(delayed) && !pending() && !store.LegacyPut(target, [42])(), "Writer survived rollback");
            store.Capture().Persist(path);
            var cold = FakePublication.Open(path);
            await Confirm(cold, client, urls, false);
            cold.Stage([98, 99, 100]);
            cold.Now = cold.Now.AddHours(25);
            await using var expired = await Fixture.Start("", cold);
            await Reply(expired.Api.GetAsync(ReceiptUrl), 404);
            await Reply(expired.Api.PostAsJsonAsync(Drafts + "/resolve", client.GetProperty("handle")), 404);
            await Reply(expired.Api.PostAsJsonAsync(Root + "/publish", client.GetProperty("publish")), 409);
            var reclaimed = FakePublication.Open(path);
            var freeze = reclaimed.Rotate(reclaimed.Read().Epoch, "frozen");
            Require(reclaimed.Collect(freeze) > 0 && reclaimed.Collect(freeze) == 0, "Unreachable object sweep");
            var readOnly = reclaimed.Rotate(freeze, "validating");
            reclaimed.Rotate(readOnly, "writable");
            await using var reloaded = await Fixture.Start("", FakePublication.Open(path));
            await Reply(reloaded.Api.GetAsync(ReceiptUrl), 404);
            foreach (var pair in urls)
                Require(Enumerable.SequenceEqual(pair.Value, await reloaded.Api.GetByteArrayAsync(pair.Key)), "Swept history");
            Console.WriteLine("PASS durable expiry, frozen sweep reclaims unreachable bytes and preserves all URLs");
            Console.WriteLine("PASS persisted net-delta replay, drift refusal, cold rollback with all three URLs, old writer denial and expiry");
        }
        finally { folder.Delete(recursive: true); }
    }
}
