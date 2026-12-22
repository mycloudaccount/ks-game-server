using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

// Local injection only. Every read returns an independent snapshot. The catalog must cover
// source revisions AND visibility. Staging an immutable object never grants read access.
internal interface IPlacementObjects
{
    PublicationIndex Read();
    byte[] Fetch(BlobRef reference, int maxBytes);
    BlobRef Stage(byte[] data);
    bool CompareExchange(long expectedGeneration, PublicationIndex next);
}

internal sealed record BlobRef(string Digest, int Length);
internal sealed record SourceRef(string Revision, BlobRef Blob);
internal sealed record CommittedVersion(string World, string Key, BlobRef Artifact);
internal sealed record WorldLink(string Owner, string Game, string World);

internal sealed class PublicationIndex
{
    public long Generation { get; set; }
    public Dictionary<string, SourceRef> Sources { get; init; } = new();
    public Dictionary<string, WorldLink> Games { get; init; } = new();
    public Dictionary<string, PublishedWorld> Heads { get; init; } = new();
    public Dictionary<string, CommittedVersion> Versions { get; init; } = new();

    internal static string Id(string owner, string kind, string id) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { owner, kind, id })));
}

internal sealed class PublicationConflict : Exception;

internal sealed class ConditionalRegistry : IDisposable
{
    private readonly IPlacementObjects objects;
    private const int ResidentMiB = 160, RequestMiB = 40;
    private readonly SemaphoreSlim permits = new(8, 8);
    private bool disposed;

    internal ConditionalRegistry(IPlacementObjects objects)
    {
        if (!LocalPlacementHost.TryReserve(ResidentMiB, RequestMiB)) throw new IOException("Worker budget unavailable.");
        this.objects = objects;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        permits.Dispose();
        LocalPlacementHost.ReturnBudget(ResidentMiB);
    }

    internal async Task Dispatch(HttpContext context, RequestDelegate next)
    {
        var response = context.Response;
        if (!permits.Wait(0)) { response.StatusCode = 503; return; }
        if (!LocalPlacementHost.TryReserve(RequestMiB))
        {
            permits.Release();
            response.StatusCode = 503;
            return;
        }
        response.OnCompleted(() =>
        {
            LocalPlacementHost.ReturnBudget(RequestMiB);
            permits.Release();
            return Task.CompletedTask;
        });
        try { await next(context); }
        catch (Exception error) when (!response.HasStarted &&
            error is PublicationConflict or PublishException or KeyNotFoundException or
            UnauthorizedAccessException or JsonException or InvalidDataException or IOException)
        {
            response.Headers.CacheControl = "no-store";
            response.StatusCode = error switch
            {
                PublicationConflict => 409,
                PublishException => 400,
                KeyNotFoundException => 404,
                UnauthorizedAccessException => 401,
                _ => 503
            };
        }
    }

    internal sealed record Candidate(string Ticket, PlacementSession.Revision Revision,
        string[] SceneIds, string[] StudioIds, IReadOnlyList<string> Warnings);
    private readonly object creators = new();
    private readonly object readers = new();
    private Candidate? draft;
    private (string Owner, string Game, long Generation) draftSource;
    private readonly Dictionary<CommittedVersion, Lazy<PlacementSession.Revision>> cache = new();
    private const int MaxArtifact = 8 * 1024 * 1024;
    private const int MaxSource = 4 * 1024 * 1024;

    internal PublicationIndex Index() => objects.Read();

    private byte[] Verified(BlobRef blob, int limit)
    {
        if (blob.Length <= 0 || blob.Length > limit) throw new InvalidDataException("Object outside budget.");
        var data = objects.Fetch(blob, limit);
        if (data.Length != blob.Length || Convert.ToHexString(SHA256.HashData(data)) != blob.Digest)
            throw new InvalidDataException("Object differs from committed identity.");
        return data;
    }

    internal PlacementSession.Revision? Resolve(string version)
    {
        if (!Index().Versions.TryGetValue(version, out var entry)) return null;
        Lazy<PlacementSession.Revision> load;
        lock (readers)
        {
            if (!cache.TryGetValue(entry, out load!))
            {
                if (cache.Count >= 2)
                {
                    var old = cache.FirstOrDefault(pair => pair.Value.IsValueCreated);
                    if (old.Key == null) throw new IOException("Cold reader slots busy.");
                    cache.Remove(old.Key);
                }
                cache.Add(entry, load = new Lazy<PlacementSession.Revision>(() =>
                    PlacementSession.Revision.Thaw(Verified(entry.Artifact, MaxArtifact),
                        entry.World, entry.Key, version)));
            }
        }
        try
        {
            var revision = load.Value;
            return revision.Version == version ? revision : throw new InvalidDataException();
        }
        catch
        {
            lock (readers)
                if (cache.GetValueOrDefault(entry) == load) cache.Remove(entry);
            throw;
        }
    }

    // This proof uses saved full inputs only. The catalog generation is a conservative
    // fence: unrelated writes can force a fresh preview. Never trust metadata alone.
    internal Candidate Prepare(PublicationIndex state, string owner, string gameId, CancellationToken ct,
        bool verifyAgain = false)
    {
        lock (creators)
        {
            ct.ThrowIfCancellationRequested();
            var identity = (owner, gameId, state.Generation);
            if (!verifyAgain && draft != null && draftSource == identity) return draft;
            var prepared = Build(state, owner, gameId, ct);
            draftSource = identity;
            return draft = prepared;
        }
    }

    private Candidate Build(PublicationIndex state, string owner, string gameId, CancellationToken ct)
    {
        int remaining = MaxSource;
        var inputs = new List<SourceRef>();
        T Load<T>(string kind, string id)
        {
            var name = PublicationIndex.Id(owner, kind, id);
            if (!state.Sources.TryGetValue(name, out var source)) throw new KeyNotFoundException();
            var bytes = Verified(source.Blob, remaining);
            remaining -= bytes.Length;
            inputs.Add(source);
            return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException();
        }
        ct.ThrowIfCancellationRequested();
        var game = GameWorldBuilder.Read(Load<JsonElement>("save", gameId));
        if (game == null || game.Id != gameId) throw new InvalidDataException();
        var stamps = GameWorldBuilder.StackStampIds(game).ToDictionary(id => id, id =>
        {
            var stamp = Load<StackStampSource>("stamp", id);
            return stamp.Id == id ? stamp : throw new InvalidDataException();
        });
        var characters = GameWorldBuilder.CharacterIds(game).ToDictionary(id => id, id =>
        {
            var character = Load<WorldCharacter>("character", id);
            return character.Id == id ? character : throw new InvalidDataException();
        });
        var link = state.Games.GetValueOrDefault(PublicationIndex.Id(owner, "game", gameId));
        var id = link?.World ?? GameWorldBuilder.NewWorldId(owner, gameId, game.Name);
        if (Worlds.FindById(id) != null ||
            state.Games.Values.Any(g => g.World == id && (g.Owner != owner || g.Game != gameId)))
            throw new PublicationConflict();

        var ticket = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { owner, gameId, id, state.Generation, inputs, schema = PlacementPlan.Version, ChunkJson.FormatVersion })));
        if (draft?.Ticket == ticket) return draft;
        var warnings = new List<string>();
        var world = GameWorldBuilder.BuildCore(id, game, warnings, stamps, characters, true);
        PlacementSession.Admit(world);
        var digest = world.CanonicalDigest();
        var key = $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{digest}";
        var revision = new PlacementSession.Revision(world, digest[..16], key, ct);
        ct.ThrowIfCancellationRequested();
        return new(ticket, revision, world.Scenes.Select(s => s.Id).ToArray(),
            game.Scenes.Select(s => s.Id).ToArray(), warnings.AsReadOnly());
    }

    internal PublishedWorld Publish(string owner, string gameId, string? creator, string ticket,
        CancellationToken ct)
    {
        var state = Index();
        var candidate = Prepare(state, owner, gameId, ct, verifyAgain: true);
        if (candidate.Ticket != ticket) throw new PublicationConflict();
        var revision = candidate.Revision;
        if (revision.Issues.Count != 0) throw new PublishException("Resolve blocked placements before publishing.");
        var head = revision.Describe((world, version) => new PublishedWorld(world.Id, world.Name,
            creator, owner, gameId, version, world.Scenes.Count, world.StartingScene, DateTimeOffset.UtcNow));
        if (Worlds.FindByVersionHash(head.Version) != null) throw new PublicationConflict();
        var data = revision.Freeze();
        if (data.Length > MaxArtifact) throw new IOException("Artifact exceeds worker budget.");
        var artifact = objects.Stage(data);
        if (!Verified(artifact, MaxArtifact).AsSpan().SequenceEqual(data)) throw new InvalidDataException();
        var entry = new CommittedVersion(head.WorldId, revision.Key, artifact);
        if (state.Versions.TryGetValue(head.Version, out var existing) && existing != entry)
            throw new PublicationConflict();
        state.Versions[head.Version] = entry;
        state.Heads[head.WorldId] = head;
        state.Games[PublicationIndex.Id(owner, "game", gameId)] = new(owner, gameId, head.WorldId);
        Commit(state, ct);
        return head;
    }

    private void Commit(PublicationIndex state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (state.Versions.Count > 2048 || JsonSerializer.SerializeToUtf8Bytes(state).Length > 1024 * 1024)
            throw new IOException("Catalog exceeds local budget.");
        if (!objects.CompareExchange(state.Generation, state)) throw new PublicationConflict();
    }

    internal UnpublishResult Unpublish(string owner, string id, CancellationToken ct)
    {
        var state = Index();
        if (!state.Heads.TryGetValue(id, out var head)) return UnpublishResult.NotFound;
        if (head.OwnerKey != owner) return UnpublishResult.NotOwner;
        state.Heads.Remove(id);
        Commit(state, ct);
        return UnpublishResult.Removed;
    }
}
