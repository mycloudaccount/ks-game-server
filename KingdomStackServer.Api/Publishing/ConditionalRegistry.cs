using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

// Local injection only. Each read pins just the requested rows. The catalog must cover
// source revisions AND visibility. Staging an immutable object never grants read access.
internal interface IPlacementObjects
{
    DateTimeOffset Now { get; }
    PublicationIndex Read();
    PublicationIndex Snapshot(string[] keys);
    IReadOnlyList<PublishedWorld> ListPublished();
    byte[] Fetch(BlobRef reference, int maxBytes);
    BlobRef Stage(byte[] data);
    bool Commit(CatalogWrite write);
}

internal sealed record BlobRef(string Digest, int Length);
internal sealed record CommittedVersion(string World, string Key, BlobRef Artifact);
internal sealed record WorldLink(string Owner, string Game, string World);

internal sealed class PublicationConflict : Exception;

internal sealed partial class ConditionalRegistry : IDisposable
{
    private readonly IPlacementObjects objects;
    private const int ResidentMiB = 192, RequestMiB = 40;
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
        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (context.Request.ContentLength > MaxSource) { response.StatusCode = 413; return; }
            var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxSource;
        }
        if (!permits.Wait(0)) { response.Headers[CatalogOutcomes.Header] = CatalogOutcomes.Busy; response.StatusCode = 503; return; }
        if (!LocalPlacementHost.TryReserve(RequestMiB))
        {
            permits.Release();
            response.Headers[CatalogOutcomes.Header] = CatalogOutcomes.Busy;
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
        catch (BadHttpRequestException error) when (!response.HasStarted)
        {
            response.StatusCode = error.StatusCode;
        }
        catch (CatalogLimit limit) when (!response.HasStarted)
        {
            response.Headers.CacheControl = "no-store";
            response.StatusCode = 422;
            await response.WriteAsJsonAsync(new { message = limit.Message });
        }
        catch (Exception error) when (!response.HasStarted &&
            error is PublicationConflict or PublishException or KeyNotFoundException or
            UnauthorizedAccessException or JsonException or InvalidDataException or IOException)
        {
            response.Headers.CacheControl = "no-store";
            if (error switch { PublicationConflict => CatalogOutcomes.Stale, CatalogAmbiguous => CatalogOutcomes.Unknown, CatalogTransient => CatalogOutcomes.Retry, _ => null } is { } outcome)
                response.Headers[CatalogOutcomes.Header] = outcome;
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
        string[] Keys, string[] SceneIds, string[] StudioIds, IReadOnlyList<string> Warnings, BuiltAssets? Assets = null,
        IReadOnlyList<string>? PublishProblems = null);

    /// <summary>How long a superseded version's assets stay readable for players still on it. Unpublishing revokes at once.</summary>
    internal static TimeSpan RetainFor { get; set; } = TimeSpan.FromHours(24);

    /// <summary>At most this many superseded versions are retained per world; the oldest drop first (provisional, local).</summary>
    internal const int MaxRetained = 8;

    internal sealed record Retained(string Version, DateTimeOffset Until);

    /// <summary>The server's own pictures and sounds for published worlds. Null: any media reference refuses the publish.</summary>
    internal IAuthoritativeMedia? Media { get; init; }
    /// <summary>The private creator libraries (#155 batch 12), read for the publishing owner only. Null: creator pictures refuse the publish.</summary>
    internal ICreatorPictures? Creator { get; set; }

    /// <summary>
    /// The readable published versions (current, or retained and unexpired) of the owner's games whose pinned assets
    /// payload lists the creator picture: the snapshots that keep their own copy when the picture is deleted.
    /// </summary>
    internal IReadOnlyList<string> VersionsHoldingCreatorImage(string owner, IEnumerable<string> gameIds, string imageId)
    {
        var state = Index();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var gameId in gameIds)
        {
            if (state.Get<WorldLink>("game/" + PublicationIndex.Id(owner, "game", gameId)) is not { } link || link.Owner != owner) continue;
            var versions = new List<string>();
            if (state.Get<HeadRow>("head/" + link.World)?.Active is { } active) versions.Add(active.Version);
            versions.AddRange((state.Get<List<Retained>>("retained/" + link.World) ?? []).Where(r => r.Until > objects.Now).Select(r => r.Version));
            foreach (var version in versions.Distinct())
            {
                if (Asset(version, null) is not { } payload) continue;
                using var doc = JsonDocument.Parse(payload.Bytes);
                if (doc.RootElement.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array &&
                    images.EnumerateArray().Any(i => i.TryGetProperty("library", out var l) && l.GetString() == "creator" && i.TryGetProperty("id", out var id) && id.GetString() == imageId))
                    found.Add(version);
            }
        }
        return [.. found];
    }

    private const int MaxPayload = PublishedAssets.MaxPayloadBytes, MaxAssetBody = 4 * 1024 * 1024;

    /// <summary>
    /// A published version's assets payload (bytesHash null) or one body it lists, verified against the version's pinned
    /// assetsHash on every read: the payload must be canonical for the world and hash to the pin, and a body must be
    /// listed in that payload and match its digest. Null when the version pins no such asset.
    /// </summary>
    internal (byte[] Bytes, string Type)? Asset(string version, string? bytesHash)
    {
        if (Resolve(version) is not { } revision) return null;
        var (world, pinned) = revision.Describe((w, _) => (w.Id, w.AssetsHash));
        if (pinned is null) return null;
        var state = Index();
        // Authorization on every read: the world is published and this is its current version, or a superseded version
        // still inside its retention window. Unpublished, revoked, expired or other-world versions are not served.
        if (state.Get<HeadRow>("head/" + world)?.Active is not { } active) return null;
        if (active.Version != version
            && state.Get<List<Retained>>("retained/" + world)?.Any(r => r.Version == version && r.Until > objects.Now) != true) return null;
        // A pinned version whose row is missing or names another world is an integrity failure, never a substitute.
        if (state.Get<AssetsRow>("assets/" + pinned) is not { } row || row.World != world)
            throw new InvalidDataException("The pinned assets row is missing or belongs to another world.");
        var payload = Verified(row.Payload, MaxPayload);
        if (PublishedAssets.Verify(payload, world, pinned).Count != 0) throw new InvalidDataException("Published assets differ from their pin.");
        if (bytesHash is null) return (payload, "application/json");
        if (!PublishedAssets.IsHash(bytesHash)) return null;
        var listed = System.Text.Json.Nodes.JsonNode.Parse(payload)!;
        var types = PublishedAssets.ReadImages(listed["images"]).SelectMany(i => i.Variants.Select(v => (v.BytesHash, v.Type, v.Bytes)))
            .Concat(PublishedAssets.ReadSounds(listed["sounds"]).Select(s => (s.BytesHash, s.Type, s.Bytes)));
        // Not listed in the version's payload: not part of it (404). Listed but missing from the pinned row: integrity.
        if (types.FirstOrDefault(t => t.BytesHash == bytesHash) is not { BytesHash: not null } entry) return null;
        if (!row.Bodies.TryGetValue(bytesHash, out var body)) throw new InvalidDataException("A body the payload lists is missing from the pinned row.");
        if (entry.Type != body.Type || entry.Bytes != body.Blob.Length) throw new InvalidDataException("A pinned body's row differs from its payload entry.");
        var bytes = Verified(body.Blob, MaxAssetBody);
        if (bytes.Length != entry.Bytes || PublishedAssets.Sha256Hex(bytes) != bytesHash) throw new InvalidDataException("A published asset differs from its hash.");
        return (bytes, body.Type);
    }
    private readonly object creators = new();
    private readonly object readers = new();
    internal int Builds { get; private set; }
    internal IReadOnlyList<PublishedWorld> ListPublished() => objects.ListPublished();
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
        if (version.Length != 16 || Index().Get<CommittedVersion>("version/" + version) is not { } entry) return null;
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

    internal Candidate Prepare(PublicationIndex state, string owner, string gameId, CancellationToken ct,
        JsonElement? overlay = null)
    {
        lock (creators) return Build(state, owner, gameId, ct, overlay);
    }

    private Candidate Build(PublicationIndex state, string owner, string gameId, CancellationToken ct, JsonElement? overlay)
    {
        int remaining = MaxSource;
        var inputs = new SortedDictionary<string, SourceRef?>(StringComparer.Ordinal);
        T Load<T>(string kind, string id)
        {
            var name = RevisionSources.Key(owner, kind, id);
            var source = state.Get<SourceRef>(name);
            if (source?.Blob == null) throw new KeyNotFoundException();
            var bytes = Verified(source.Blob, remaining);
            remaining -= bytes.Length;
            inputs[name] = source;
            return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException();
        }
        ct.ThrowIfCancellationRequested();
        var saveKey = RevisionSources.Key(owner, "save", gameId);
        inputs[saveKey] = state.Get<SourceRef>(saveKey);
        if (!overlay.HasValue && inputs[saveKey]?.PrivateOnly == true) throw new PublicationConflict();
        if (overlay.HasValue)
        {
            remaining -= JsonSerializer.SerializeToUtf8Bytes(overlay.Value).Length;
            if (remaining < 0) throw new CatalogLimit("Draft exceeds 4 MiB.");
        }
        var saved = overlay ?? Load<JsonElement>("save", gameId);
        var game = GameWorldBuilder.Read(saved);
        var (mediaReferences, mediaProblems) = PublishedAssetsSources.StoryScreenMedia(saved);
        // Built before the ticket and bound into it: if the authoritative media changes after a preview, the ticket
        // changes too, so a publish can never pin different contents than the preview showed.
        var id0 = state.Get<WorldLink>("game/" + PublicationIndex.Id(owner, "game", gameId))?.World ?? GameWorldBuilder.NewWorldId(owner, gameId, game?.Name ?? "");
        var assets = PublishedAssetsSources.Build(id0, mediaReferences, mediaProblems, Media, Creator, owner);
        if (game == null || game.Id != gameId) throw new InvalidDataException();
        var stampIds = GameWorldBuilder.StackStampIds(game);
        var characterIds = GameWorldBuilder.CharacterIds(game);
        // The builder deduplicates references across scenes within each library namespace.
        var libraries = stampIds.Count + characterIds.Count;
        if (libraries + 6 > 100)
            throw new CatalogLimit($"Planned publication needs {libraries + 6} actions for {libraries} library references. The atomic limit is 100.");
        var stamps = stampIds.ToDictionary(id => id, id =>
        {
            var stamp = Load<StackStampSource>("stamp", id);
            return stamp.Id == id ? stamp : throw new InvalidDataException();
        });
        var characters = characterIds.ToDictionary(id => id, id =>
        {
            var character = Load<WorldCharacter>("character", id);
            return character.Id == id ? character : throw new InvalidDataException();
        });
        var link = state.Get<WorldLink>("game/" + PublicationIndex.Id(owner, "game", gameId));
        var id = link?.World ?? GameWorldBuilder.NewWorldId(owner, gameId, game.Name);
        var head = state.Get<HeadRow>("head/" + id);
        if (Worlds.FindById(id) != null || (head != null && (head.Owner != owner || head.Game != gameId)) ||
            (link != null && (link.Owner != owner || link.Game != gameId)))
            throw new PublicationConflict();

        var ticket = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { state.Epoch, owner, gameId, id, link, head, overlay, inputs, schema = PlacementPlan.Version, ChunkJson.FormatVersion,
                assets = new { assets.AssetsHash, assets.Problems, Bodies = assets.Bodies.Keys.Order(StringComparer.Ordinal).ToArray() } })));
        // Unsaved previews use their persisted plan on first pan. Saved previews
        // can share the same bounded cache after all input checks have passed.
        return overlay.HasValue ? Construct() : Cached(ticket, Construct);

        Candidate Construct()
        {
            Builds++;
            var warnings = new List<string>();
            var world = GameWorldBuilder.BuildCore(id, game, warnings, stamps, characters, true);
            // The server built the published-assets payload from the save's references and its own media; pin it, and
            // publish the used Story Screens against exactly that payload.
            if (assets.HasAssets) world = world with { AssetsHash = assets.AssetsHash };
            var story = StoryScreensBuilder.Build(StoryScreensBuilder.WorldOf(saved), assets.Text is { } payloadText ? System.Text.Json.Nodes.JsonNode.Parse(payloadText) : null);
            var storyProblems = story.Problems.Count > 0 ? story.Problems : StoryScreensBuilder.RevisionProblems(story, world);
            if (storyProblems.Count == 0) world = StoryScreensBuilder.Apply(world, story);
            // #169 effects v1 against this revision's scenes, placed enemy keys and pinned effect-cue sounds.
            var layout = world.Scenes.ToDictionary(s => s.Id, s => (IReadOnlyList<string>)(s.Enemies ?? []).Select(e => e.Id).OfType<string>().ToList(), StringComparer.Ordinal);
            var effectSounds = assets.Text is { } assetText
                ? PublishedAssets.ReadSounds(System.Text.Json.Nodes.JsonNode.Parse(assetText)!["sounds"]).Where(s => s.Roles.Contains("effect-cue")).Select(s => s.Id!).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var savedEffects = saved.ValueKind == JsonValueKind.Object && saved.TryGetProperty("game", out var savedGame) && savedGame.ValueKind == JsonValueKind.Object
                && savedGame.TryGetProperty("effects", out var effectsElement) && effectsElement.ValueKind != JsonValueKind.Null ? effectsElement.GetRawText() : null;
            var (effectsInput, unreadable) = savedEffects is null ? (null, null) : PublishedEffects.Parse(savedEffects);
            var effects = unreadable is null ? PublishedEffects.Build(effectsInput, layout, effectSounds) : new EffectsResult(false, null, [], [unreadable]);
            var effectProblems = effects.Problems.Select(p => "Effects: " + p).ToList();
            warnings.AddRange(effects.Warnings.Select(w => "Effects: " + w));
            if (effects.Text is { } effectsText && effectProblems.Count == 0) world = world with { Effects = new PublishedEffectsText(effectsText) };
            PlacementSession.Admit(world);
            var digest = world.CanonicalDigest();
            var key = $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{digest}";
            var revision = new PlacementSession.Revision(world, digest[..16], key, ct);
            ct.ThrowIfCancellationRequested();
            return new(ticket, revision, inputs.Keys.ToArray(), world.Scenes.Select(s => s.Id).ToArray(),
                game.Scenes.Select(s => s.Id).ToArray(), warnings.AsReadOnly(), assets, [.. assets.Problems, .. storyProblems, .. effectProblems]);
        }
    }

    internal PublishedWorld Publish(string owner, string gameId, string? creator, string ticket,
        CancellationToken ct, string operationId) => Publish(owner, gameId, creator, ticket, ct, operationId, out _);

    /// <summary>Publishes, returning the preview's warnings (left-out tiles, dropped effects assignments). A replay has none.</summary>
    internal PublishedWorld Publish(string owner, string gameId, string? creator, string ticket,
        CancellationToken ct, string operationId, out IReadOnlyList<string> warnings)
    {
        warnings = [];
        var state = Index();
        var operation = "receipt/" + PublicationIndex.Id(owner, "publish", operationId);
        var request = PublicationIndex.Id(owner, gameId, ticket);
        if (state.Get<Receipt>(operation) is { } prior)
        {
            // A replay returns the original result with the warnings that publish reported.
            warnings = prior.Warnings ?? [];
            return prior.Request == request && prior.Result is { } result ? result : throw new PublicationConflict();
        }
        var candidate = Prepare(state, owner, gameId, ct);
        if (candidate.Ticket != ticket) throw new PublicationConflict();
        warnings = candidate.Warnings;
        var revision = candidate.Revision;
        if (revision.Issues.Count != 0) throw new PublishException("Resolve blocked placements before publishing.");
        if (candidate.PublishProblems is { Count: > 0 } refused) throw new PublishException(string.Join(" ", refused));
        var head = revision.Describe((world, version) => new PublishedWorld(world.Id, world.Name,
            creator, owner, gameId, version, world.Scenes.Count, world.StartingScene, DateTimeOffset.UtcNow));
        if (Worlds.FindByVersionHash(head.Version) != null) throw new PublicationConflict();
        var data = revision.Freeze();
        if (data.Length > MaxArtifact) throw new IOException("Artifact exceeds worker budget.");
        var artifact = objects.Stage(data);
        if (!Verified(artifact, MaxArtifact).AsSpan().SequenceEqual(data)) throw new InvalidDataException();
        var entry = new CommittedVersion(head.WorldId, revision.Key, artifact);
        if (state.Get<CommittedVersion>("version/" + head.Version) is { } existing && existing != entry)
            throw new PublicationConflict();
        var write = state.Write();
        foreach (var key in candidate.Keys) state.Check(write, key);
        state.Put(write, "version/" + head.Version, entry);
        if (candidate.Assets is { HasAssets: true } assets)
        {
            // The payload and every body are staged immutably and pinned in the same transaction as the version.
            var payload = objects.Stage(System.Text.Encoding.UTF8.GetBytes(assets.Text!));
            var bodies = assets.Bodies.ToDictionary(b => b.Key, b => new AssetBody(objects.Stage(b.Value.Bytes), b.Value.Type), StringComparer.Ordinal);
            var row = new AssetsRow(head.WorldId, payload, bodies);
            var key = "assets/" + assets.AssetsHash;
            if (state.Get<AssetsRow>(key) is { } pinned)
            {
                // An existing pin must be identical in every field (payload, each body's blob and type), and is
                // condition-checked so it cannot change under this transaction.
                if (JsonSerializer.Serialize(pinned with { Bodies = new SortedDictionary<string, AssetBody>(pinned.Bodies.ToDictionary(), StringComparer.Ordinal) })
                    != JsonSerializer.Serialize(row with { Bodies = new SortedDictionary<string, AssetBody>(row.Bodies.ToDictionary(), StringComparer.Ordinal) }))
                    throw new PublicationConflict();
                state.Check(write, key);
            }
            else state.Put(write, key, row);
        }
        // Retention: the version this publish supersedes stays readable for RetainFor; expired entries are pruned.
        var previous = state.Get<HeadRow>("head/" + head.WorldId)?.Active;
        var retained = (state.Get<List<Retained>>("retained/" + head.WorldId) ?? []).Where(r => r.Until > objects.Now && r.Version != head.Version).ToList();
        if (previous != null && previous.Version != head.Version) retained.Add(new Retained(previous.Version, objects.Now + RetainFor));
        if (retained.Count > MaxRetained) retained = retained.OrderBy(r => r.Until).Skip(retained.Count - MaxRetained).ToList();
        state.Put(write, "retained/" + head.WorldId, retained);
        state.Put(write, "head/" + head.WorldId, new HeadRow(Guid.NewGuid().ToString("N"), owner, gameId, head));
        state.Put(write, "game/" + PublicationIndex.Id(owner, "game", gameId), new WorldLink(owner, gameId, head.WorldId));
        state.Put(write, operation, new Receipt(request, head, Warnings: candidate.Warnings));
        Commit(write, ct);
        return head;
    }

    private void Commit(CatalogWrite write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        write.Preflight();
        if (!objects.Commit(write)) throw new PublicationConflict();
    }

    internal UnpublishResult Unpublish(string owner, string id, CancellationToken ct)
    {
        var state = Index();
        if (state.Get<HeadRow>("head/" + id)?.Active is not { } head) return UnpublishResult.NotFound;
        if (head.OwnerKey != owner) return UnpublishResult.NotOwner;
        var write = state.Write();
        state.Put(write, "head/" + id, new HeadRow(Guid.NewGuid().ToString("N"), owner, head.GameId, null));
        // Unpublishing revokes every retained version's assets at once.
        state.Put(write, "retained/" + id, new List<Retained>());
        Commit(write, ct);
        return UnpublishResult.Removed;
    }
}
