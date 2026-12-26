using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;

internal sealed partial class FakePublication : IPlacementObjects
{
    private readonly object gate = new();
    private readonly Dictionary<string, byte[]> blobs = new();
    private TimeSpan offset;
    public DateTimeOffset Now
    {
        get => DateTimeOffset.UtcNow + offset;
        set => offset = value - DateTimeOffset.UtcNow;
    }
    internal readonly LocalDynamo db = new();
    /// <summary>When set before construction, catalog reads, snapshots, lists and commits go through AsyncCatalog.</summary>
    internal static bool UseAdapter;
    internal readonly AdapterBridge? Adapter;
    /// <summary>Transactional reads on whichever path is active.</summary>
    internal int SnapshotReads => Adapter?.SnapshotCalls ?? db.TransactionReads;
    public FakePublication()
    {
        if (UseAdapter) Adapter = new AdapterBridge(db, () => Now);
    }
    internal Action? BeforeCommit;
    internal Barrier? Race;
    internal bool Corrupt, LoseAck;

    internal int ObjectFaults, Stages;
    public PublicationIndex Snapshot(string[] keys) => Adapter is { } a ? a.Snapshot(keys) : db.Snapshot(keys);
    public IReadOnlyList<PublishedWorld> ListPublished() => Adapter is { } a ? a.List() : db.ListPublished();
    public PublicationIndex Read()
    {
        if (db.Due(Now)) Change(() => { db.Expire(Now); return true; });
        return Adapter is { } a ? a.Read() : db.Read();
    }

    public bool Commit(CatalogWrite write)
    {
        // In adapter mode the adapter builds and measures its own extended request.
        var request = Adapter is null ? LocalDynamo.Build(write) : null;
        if (Adapter is { } admit) admit.Admit(write);
        Interlocked.Exchange(ref BeforeCommit, null)?.Invoke();
        if (Race?.SignalAndWait(TimeSpan.FromSeconds(10)) == false) throw new TimeoutException();
        var committed = Change(() =>
        {
            db.Expire(Now);
            return Adapter is { } a ? a.Commit(write) : db.Execute(request!, Now);
        });
        if (committed && LoseAck) throw new IOException("Lost acknowledgement");
        return committed;
    }

    public BlobRef Stage(byte[] data)
    {
        Interlocked.Increment(ref Stages);
        var hash = Convert.ToHexString(SHA256.HashData(data));
        using var stream = new MemoryStream(data, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = "private-local", Key = "private/revisions/" + hash,
            IfNoneMatch = "*", InputStream = stream
        };
        if (request.BucketName != "private-local" || !request.Key.StartsWith("private/revisions/", StringComparison.Ordinal)
            || request.IfNoneMatch != "*") throw new InvalidDataException("Unsafe staging path");
        lock (db.Sync) lock (gate)
        {
            if (!db.Read().Epoch.EndsWith("/writable", StringComparison.Ordinal)) throw new PublicationConflict();
            if (!blobs.ContainsKey(request.Key))
            {
                if (blobs.Values.Sum(b => b.Length) + data.Length > 128 * 1024 * 1024) throw new IOException();
                blobs.Add(request.Key, ((MemoryStream)request.InputStream).ToArray());
            }
        }
        return new(hash, data.Length);
    }

    public byte[] Fetch(BlobRef reference, int maxBytes)
    {
        lock (gate)
        {
            var request = new GetObjectRequest { BucketName = "private-local", Key = "private/revisions/" + reference.Digest };
            var bytes = LocalDynamo.Retry(() =>
            {
                if (ObjectFaults > 0) { ObjectFaults--; throw new TimeoutException(); }
                return blobs[request.Key];
            });
            if (bytes.Length > maxBytes) throw new IOException();
            var result = bytes.ToArray();
            if (Corrupt) result[0] ^= 1;
            return result;
        }
    }

    internal void Save(string kind, string id, object data)
    {
        var key = RevisionSources.Key("owner", kind, id);
        RevisionSources.Write(this, "owner", kind, id, Read().Get<SourceRef>(key)?.Revision,
            JsonSerializer.SerializeToUtf8Bytes(data));
    }
}

internal static partial class RegistryChecks
{
    private const string Root = "/api/worlds";
    private static async Task<JsonElement> Reply(Task<HttpResponseMessage> task, int expected = 200)
    {
        using var response = await task;
        if ((int)response.StatusCode != expected)
            throw new InvalidDataException($"{response.RequestMessage?.RequestUri} expected {expected}, got {response.StatusCode}");
        return expected == 200 ? await response.Content.ReadFromJsonAsync<JsonElement>() : default;
    }

    private static async Task CheckLegacy(FakePublication storage, HttpClient guest)
    {
        var game = new StudioGame("old", "Legacy", "valley", [new StudioScene("valley", "Valley")]);
        var world = GameWorldBuilder.Build("legacy", game, null);
        var reader = DispatchProxy.Create<IAmazonS3, LegacyReader>();
        ((LegacyReader)reader).World = world;
        var registry = new WorldRegistry(reader, Options.Create(new WorldRegistryOptions { BucketName = "fake" }),
            NullLogger<WorldRegistry>.Instance);
        var version = world.VersionHash;
        var old = await registry.FindByVersionAsync(version, default) ?? throw new InvalidDataException();
        var expected = ChunkJson.Serialize(SceneGenerator.Generate(old, old.Scenes[0], -1), old);
        var url = $"/chunks/{version}/valley/-1.json";
        await Reply(guest.GetAsync(url), 404);

        // Model a trusted migration with prior publication evidence, outside normal requests.
        var key = $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{old.CanonicalDigest()}";
        var revision = new PlacementSession.Revision(old, version, key, default);
        var state = storage.Read();
        var import = state.Write();
        state.Put(import, "version/" + version, new CommittedVersion(old.Id, key, storage.Stage(revision.Freeze())));
        if (!storage.Commit(import)) throw new InvalidDataException();
        storage.Corrupt = true;
        await Reply(guest.GetAsync(url), 503);
        storage.Corrupt = false;
        if (!Enumerable.SequenceEqual(expected, await guest.GetByteArrayAsync(url))) throw new InvalidDataException();
        Console.WriteLine("PASS default legacy registry, committed import, corrupt cold retry, unchanged URL and bytes");
    }

    internal static async Task Run(LocalPlacementHost.Inputs input)
    {
        LocalDynamo.CheckLimits();
        var storage = new FakePublication();
        await using var first = await Fixture.Start("", storage);
        await using var second = await Fixture.Start("", storage);
        using var other = second.Client("other");
        using var guest = first.Client(null);
        await CheckLegacy(storage, guest);
        await CheckWriters(first.Services);
        var a = first.Api;
        var b = second.Api;
        var query = new { gameId = "game", sceneId = "valley", cx = new[] { 0 } };
        Task<JsonElement> Preview(HttpClient client, int expected = 200) =>
            Reply(client.PostAsJsonAsync(Root + "/preview-chunks", query), expected);
        Task<HttpResponseMessage> Publish(HttpClient client, JsonElement draft) =>
            client.PostAsJsonAsync(Root + "/publish", new { gameId = "game", operationId = Guid.NewGuid().ToString("N"), placementTicket = draft.GetProperty("placementTicket") });
        const string status = Root + "/published-game/game";
        const string stamp = "stack-accent";
        const string character = "char-0123456789abcdef0123456789abcdef";
        var doc = JsonSerializer.Deserialize<JsonElement>(input.Document.GetRawText().Replace("enemy-imp", character));
        var npc = new WorldCharacter(character, "Guard", JsonSerializer.SerializeToElement(new { look = "red" }));
        void Save() => storage.Save("save", "game", doc);
        Save();
        storage.Save("stamp", stamp, input.Stamps[stamp]);
        await Preview(a, 404);
        storage.Save("character", character, npc);
        await Preview(guest, 401);
        await Preview(other, 404);
        var draft = await Preview(a);
        await Reply(Publish(other, draft), 404);
        await Reply(a.PostAsJsonAsync(Root + "/publish", new { gameId = "game" }), 409);
        Save();
        await Reply(Publish(b, draft), 409);
        draft = await Preview(b);
        storage.Save("stamp", stamp, input.Stamps[stamp]);
        await Reply(Publish(a, draft), 409);
        draft = await Preview(a);
        storage.Save("character", character, npc);
        await Reply(Publish(b, draft), 409);
        draft = await Preview(a);
        storage.Corrupt = true;
        await Reply(Publish(a, draft), 503);
        storage.Corrupt = false;
        storage.BeforeCommit = Save;
        await Reply(Publish(a, draft), 409);
        draft = await Preview(a);
        var preview = draft.GetProperty("chunks")[0].Deserialize<ChunkDocument>(JsonSerializerOptions.Web)!;
        var url = $"/chunks/{preview.WorldVersion}/valley/0.json";
        storage.BeforeCommit = () => throw new IOException();
        await Reply(Publish(a, draft), 503);
        await Reply(guest.GetAsync(url), 404);
        await Reply(b.GetAsync(status), 404);
        if (storage.Read().Body("game/" + PublicationIndex.Id("owner", "game", "game")) != null || storage.Read().Body("version/" + preview.WorldVersion) != null) throw new InvalidDataException();
        Console.WriteLine("PASS saved game, stamp and character fences, integrity, owner isolation, interrupted staging invisible");

        using var race = new Barrier(2);
        storage.Race = race;
        var replies = await Task.WhenAll(Publish(a, draft), Publish(b, draft));
        storage.Race = null;
        if (!replies.Select(r => (int)r.StatusCode).Order().SequenceEqual([200, 409])) throw new InvalidDataException("CAS");
        foreach (var response in replies) response.Dispose();
        var head = await Reply(b.GetAsync(status));
        var id = head.GetProperty("worldId").GetString();
        var path = Root + "/" + id;
        await Reply(other.GetAsync(status), 404);
        await Reply(other.DeleteAsync(path), 403);
        var bytes = await guest.GetByteArrayAsync(url);
        if (!Enumerable.SequenceEqual(bytes, await b.GetByteArrayAsync(url)) || ChunkJson.Deserialize(bytes)!.Hash != preview.Hash)
            throw new InvalidDataException("Chunk mismatch");
        await Reply(a.DeleteAsync(path), 204);
        await Reply(b.GetAsync(path), 404);
        if (!Enumerable.SequenceEqual(bytes, await b.GetByteArrayAsync(url))) throw new InvalidDataException();
        doc = JsonSerializer.Deserialize<JsonElement>(doc.GetRawText().Replace("Game", "Renamed"));
        Save();
        var next = await Reply(Publish(b, await Preview(a)));
        if (next.GetProperty("worldId").GetString() != id || next.GetProperty("version").GetString() == preview.WorldVersion)
            throw new InvalidDataException("Republish mapping");
        await Reply(guest.GetAsync(path));
        await Reply(guest.GetAsync(Root));
        doc = JsonSerializer.Deserialize<JsonElement>(doc.GetRawText().Replace("Renamed", "Third"));
        Save();
        var replacement = await Preview(b);
        var third = replacement.GetProperty("chunks")[0].GetProperty("worldVersion").GetString();
        var thirdUrl = $"/chunks/{third}/valley/0.json";
        storage.BeforeCommit = () => throw new IOException();
        await Reply(Publish(b, replacement), 503);
        await Reply(guest.GetAsync(thirdUrl), 404);
        if ((await Reply(a.GetAsync(status))).GetProperty("version").GetString() != next.GetProperty("version").GetString())
            throw new InvalidDataException("Failed replacement displaced head");
        var lost = new { gameId = "game", placementTicket = replacement.GetProperty("placementTicket"), operationId = "lost-1" };
        storage.LoseAck = true;
        await Reply(b.PostAsJsonAsync(Root + "/publish", lost), 503);
        storage.LoseAck = false;
        if ((await Reply(a.GetAsync(status))).GetProperty("version").GetString() != third)
            throw new InvalidDataException("Lost commit");
        var receipt = await Reply(a.PostAsJsonAsync(Root + "/publish", lost));
        if (receipt.GetProperty("version").GetString() != third) throw new InvalidDataException();
        await Reply(Publish(a, replacement), 409);
        await Reply(guest.GetAsync(thirdUrl));
        Console.WriteLine("PASS prior head survives interruption, lost acknowledgement reconciled from another worker");
        await CheckReads(storage, guest, thirdUrl);
        await CheckDrafts(storage, input, a, b, other, guest,
            [first.Services.GetRequiredService<WorldRegistry>().Verified!,
             second.Services.GetRequiredService<WorldRegistry>().Verified!]);
        storage.Save("save", "game", new string('x', 4 * 1024 * 1024));
        await Preview(a, 503);
        if (!Enumerable.SequenceEqual(bytes, await guest.GetByteArrayAsync(url))) throw new InvalidDataException();
        Console.WriteLine("PASS two independent HTTP writers, one commit, old URL, unpublish/republish, bounded source admission");
    }
}

// The default registry only gets a local test double. Any operation beyond this read fails.
public class LegacyReader : DispatchProxy
{
    public WorldDefinition World { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name != "GetObjectAsync" ||
            args is not ["fake", string key, CancellationToken] || key != $"worlds/versions/{World.VersionHash}.json")
            throw new InvalidOperationException();
        return Task.FromResult(new GetObjectResponse
        {
            ResponseStream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(World, JsonSerializerOptions.Web))
        });
    }
}
