using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

internal sealed partial class ConditionalRegistry
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record DraftInput(string GameId, JsonElement Document, string? BaseRevision, long EditEpoch,
        JsonElement? LibraryOverlays = null, bool PrivateOnly = false);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record DraftAction(string GameId, string DraftToken, long EditEpoch, JsonElement? Document = null);
    private sealed record Manifest(string Game, long EditEpoch, string Binding, BlobRef Document,
        DateTimeOffset Expires, string[] Fences, string FenceHash, CommittedVersion? Plan,
        string Version, string[] StudioIds, string[] Warnings, bool Closed = false, string? SavedRevision = null);

    private readonly Dictionary<string, Lazy<Candidate>> plans = new();
    private int restores;
    internal int DraftRestores => Volatile.Read(ref restores);

    private static string Fingerprint(PublicationIndex state, string[] keys) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            keys.Select(k => new { key = k, body = state.Body(k) }))));

    private static string DraftKey(string owner, string token) => "draft/" + PublicationIndex.Id(owner, "draft", token);

    // The full contract: mapped explicitly by the isolated host only. Production maps only MapDraftPreviews (below).
    internal void MapDrafts(WebApplication app)
    {
        var group = app.MapGroup("/api/worlds/placement-drafts").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });
        // A missing receipt can mean a publish is still in flight. Never replay it here.
        group.MapGet("/{gameId}/publication/{operationId}", async (string gameId, string operationId,
            IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            var key = "receipt/" + PublicationIndex.Id(owner, "publish", operationId);
            var receipt = Index().Get<Receipt>(key);
            return receipt?.Result?.GameId == gameId
                ? Results.Ok(Chunks.WorldEndpoints.ToStatus(receipt.Result))
                : Results.NotFound();
        });
        // An absent read alone cannot rule out a delayed publish. Compete for its
        // receipt row in the same conditional catalog used by Publish.
        group.MapPost("/{gameId}/publication/{operationId}/resolve", async (string gameId, string operationId,
            IUserContextProvider users, CancellationToken ct) =>
        {
            if (operationId.Length > 128 || gameId.Length > 200) return Results.BadRequest();
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            var key = "receipt/" + PublicationIndex.Id(owner, "publish", operationId);
            var state = Index();
            if (state.Get<Receipt>(key) is { } receipt)
            {
                if (receipt.Result is { } published)
                    return published.GameId == gameId ? Results.Ok(Chunks.WorldEndpoints.ToStatus(published)) : Results.NotFound();
                if (receipt.ClosedGame != gameId) return Results.NotFound();
            }
            else
            {
                var write = state.Write();
                state.Put(write, key, new Receipt("", null, gameId));
                Commit(write, ct);
            }
            return Results.Ok(new { closed = true });
        });
        group.MapGet("/{gameId}", async (string gameId, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            var source = Index().Get<SourceRef>(RevisionSources.Key(owner, "save", gameId));
            if (source?.Blob == null) return Results.NotFound();
            var document = JsonSerializer.Deserialize<JsonElement>(Verified(source.Blob, MaxSource));
            return Results.Ok(new { source.Revision, source.PrivateOnly, document });
        });
        group.MapPost("", async (DraftInput input, IUserContextProvider users, CancellationToken ct) =>
            CreateDraft(input, (await users.GetUserContextAsync(ct)).ScopeKey, ct));
        group.MapPost("/cancel", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
            CancelDraft(action, (await users.GetUserContextAsync(ct)).ScopeKey, ct));
        // Resolve an ambiguous promotion. Closing an open row uses the same conditional
        // write as promotion, so an older request cannot commit after a negative answer.
        group.MapPost("/resolve", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            var state = Index();
            var key = DraftKey(owner, action.DraftToken);
            var row = state.Get<Manifest>(key);
            if (row == null || row.Game != action.GameId || row.EditEpoch != action.EditEpoch)
                return Results.NotFound();
            if (!row.Closed)
            {
                var write = state.Write();
                state.Put(write, key, row with { Closed = true });
                Commit(write, ct);
            }
            return Results.Ok(new { revision = row.SavedRevision, row.EditEpoch });
        });
        group.MapPost("/promote", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            return Promote(owner, action, ct);
        });
    }

    /// <summary>
    /// #155 stage 4 (#153 8184909385, proposed): the production subset of the draft contract, mapped by the catalog
    /// composition only (PublishingCatalog on). It restores Studio's preview of UNSAVED terrain and Scene Forge scenes:
    /// create a full world draft from the unsaved document, preview its chunks through /api/worlds/preview-chunks with
    /// the draft token, cancel it. It writes no save and no publication: promote, resolve and the publication-receipt
    /// routes stay test-host only, so the save path (and its X-Ks-Studio-Fields guard) is still the only way a world is
    /// saved. Private-only drafts (which only promote uses) and library overlays are refused. Ownership and fencing are
    /// the draft contract's own: the token is bound to the caller's scope, expires after 10 minutes, and any save,
    /// publish or library change behind its fences makes it stale (409).
    /// </summary>
    internal RouteGroupBuilder MapDraftPreviews(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/worlds/placement-drafts").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });
        group.MapPost("", async (DraftInput input, IUserContextProvider users, CancellationToken ct) =>
            input.PrivateOnly
                ? Results.UnprocessableEntity(new { message = "Private drafts aren't available here; save the world instead." })
                : CreateDraft(input, (await users.GetUserContextAsync(ct)).ScopeKey, ct));
        group.MapPost("/cancel", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
            CancelDraft(action, (await users.GetUserContextAsync(ct)).ScopeKey, ct));
        return group;
    }

    private IResult CancelDraft(DraftAction action, string owner, CancellationToken ct)
    {
        var state = Index();
        var row = Lookup(state, owner, action.GameId, action.DraftToken, action.EditEpoch);
        var write = state.Write();
        state.Put(write, DraftKey(owner, action.DraftToken), row with { Closed = true });
        Commit(write, ct);
        return Results.NoContent();
    }

    private IResult CreateDraft(DraftInput input, string owner, CancellationToken ct)
    {
        {
            if (input.LibraryOverlays.HasValue)
                return Results.UnprocessableEntity(new { message = "Only saved library references are supported." });
            if (!Canonical(input)) return Results.BadRequest();
            var state = Index();
            var key = RevisionSources.Key(owner, "save", input.GameId);
            if (state.Get<SourceRef>(key)?.Revision != input.BaseRevision) return Results.Conflict();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (input.PrivateOnly)
            {
                // Validate the saved envelope but allow placement errors and unavailable references.
                var bytes = JsonSerializer.SerializeToUtf8Bytes(input.Document);
                if (bytes.Length > MaxSource) throw new CatalogLimit("Private document exceeds 4 MiB.");
                if (input.Document.GetProperty("scenes").EnumerateArray().Any(scene =>
                    scene.ValueKind != JsonValueKind.Object || !scene.TryGetProperty("scene", out var body) ||
                    body.ValueKind != JsonValueKind.Object)) return Results.BadRequest();
                var draft = new Manifest(input.GameId, input.EditEpoch, "", objects.Stage(bytes),
                    objects.Now.AddMinutes(10), [CatalogWrite.Epoch, key], Fingerprint(state, [CatalogWrite.Epoch, key]), null, "", [], []);
                var save = state.Write();
                state.Check(save, key);
                save.Add(DraftKey(owner, token), null, JsonSerializer.Serialize(draft));
                Commit(save, ct);
                return Results.Ok(new { draftToken = token, draft.Expires, input.EditEpoch,
                    issues = Array.Empty<object>(), warnings = Array.Empty<string>() });
            }
            var preview = Prepare(state, owner, input.GameId, ct, input.Document);
            var blob = objects.Stage(JsonSerializer.SerializeToUtf8Bytes(input.Document));
            var world = preview.Revision.Describe((w, _) => w.Id);
            string[] fences = [CatalogWrite.Epoch, .. preview.Keys, "head/" + world,
                "game/" + PublicationIndex.Id(owner, "game", input.GameId)];
            var frozen = preview.Revision.Freeze();
            if (frozen.Length > MaxArtifact) throw new CatalogLimit("Draft plan exceeds 8 MiB.");
            var plan = new CommittedVersion(world, preview.Revision.Key, objects.Stage(frozen));
            var row = new Manifest(input.GameId, input.EditEpoch, preview.Ticket, blob, objects.Now.AddMinutes(10),
                fences, Fingerprint(state, fences), plan, preview.Revision.Version, preview.StudioIds, preview.Warnings.ToArray());
            var write = state.Write();
            foreach (var source in preview.Keys) state.Check(write, source);
            FenceWorld(state, owner, input.GameId, preview, write);
            write.Add(DraftKey(owner, token), null, JsonSerializer.Serialize(row));
            Commit(write, ct);
            return Results.Ok(new { draftToken = token, row.Expires, input.EditEpoch, preview.Revision.Issues, preview.Warnings });
        }
    }

    private static bool Canonical(DraftInput input)
    {
        if (input.GameId is not { Length: > 0 and <= 200 } ||
            Controllers.CanonicalSave.Validate(input.Document, input.GameId, null) != null ||
            !input.Document.TryGetProperty("scenes", out var scenes) ||
            scenes.ValueKind != JsonValueKind.Array || scenes.GetArrayLength() == 0) return false;
        // Catalog keys must agree with the ID used by the existing save path.
        try { return AzureBlobProxyService.NormalizeGameId(input.GameId) == input.GameId; }
        catch (ArgumentException) { return false; }
    }

    private static void FenceWorld(PublicationIndex state, string owner, string game, Candidate preview, CatalogWrite write)
    {
        state.Check(write, "game/" + PublicationIndex.Id(owner, "game", game));
        state.Check(write, "head/" + preview.Revision.Describe((world, _) => world.Id));
    }

    private Manifest Lookup(PublicationIndex state, string owner, string game, string token, long? epoch)
    {
        var row = state.Get<Manifest>(DraftKey(owner, token));
        if (row == null || row.Game != game) throw new KeyNotFoundException();
        if (row.Closed || row.Expires <= objects.Now || row.EditEpoch != epoch) throw new PublicationConflict();
        return row;
    }

    internal Candidate Open(string owner, string game, string token, long? epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = DraftKey(owner, token);
        var first = Index();
        var row = Lookup(first, owner, game, token, epoch);
        if (row.Plan == null) throw new PublicationConflict();
        // Confirm the handle and all its fences in one transactional read, including warm hits.
        var snapshot = objects.Snapshot([key, .. row.Fences]);
        if (first.Body(key) != snapshot.Body(key) || Fingerprint(snapshot, row.Fences) != row.FenceHash)
            throw new PublicationConflict();
        var result = Cached(row.Binding, () =>
        {
            Interlocked.Increment(ref restores);
            var plan = row.Plan;
            var revision = KingdomStack.World.PlacementSession.Revision.Thaw(
                Verified(plan.Artifact, MaxArtifact), plan.World, plan.Key, row.Version, privateDraft: true);
            return new Candidate(row.Binding, revision, row.Fences.Where(k => k.StartsWith("source/", StringComparison.Ordinal)).ToArray(),
                revision.Describe((world, _) => world.Scenes.Select(s => s.Id).ToArray()), row.StudioIds, row.Warnings);
        });
        if (row.Expires <= objects.Now) throw new PublicationConflict();
        return result;
    }

    private string? recent;

    private Candidate Cached(string binding, Func<Candidate> factory)
    {
        Lazy<Candidate> load;
        lock (plans)
        {
            if (!plans.TryGetValue(binding, out load!))
            {
                if (plans.Count >= 2)
                {
                    var old = plans.FirstOrDefault(p => p.Value.IsValueCreated && p.Key != recent);
                    if (old.Key == null) old = plans.FirstOrDefault(p => p.Value.IsValueCreated);
                    if (old.Key == null) throw new IOException("Draft cache busy.");
                    plans.Remove(old.Key);
                }
                plans.Add(binding, load = new(factory));
            }
            recent = binding;
        }
        Candidate result;
        try { result = load.Value; }
        catch
        {
            lock (plans)
                if (plans.GetValueOrDefault(binding) == load) plans.Remove(binding);
            throw;
        }
        return result;
    }

    private IResult Promote(string owner, DraftAction action, CancellationToken ct)
    {
        var state = Index();
        var game = action.GameId;
        var row = Lookup(state, owner, game, action.DraftToken, action.EditEpoch);
        if (action.Document is not { } doc ||
            !Verified(row.Document, MaxSource).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(doc)))
            throw new PublicationConflict();
        if (!Canonical(new(game, doc, null, action.EditEpoch))) return Results.BadRequest();
        if (row.Plan == null)
        {
            var key = RevisionSources.Key(owner, "save", game);
            if (Fingerprint(state, row.Fences) != row.FenceHash) throw new PublicationConflict();
            var source = new SourceRef(Guid.NewGuid().ToString("N"), row.Document, PrivateOnly: true);
            var save = state.Write();
            state.Put(save, key, source);
            state.Put(save, DraftKey(owner, action.DraftToken), row with { Closed = true, SavedRevision = source.Revision });
            if (row.Expires <= objects.Now) throw new PublicationConflict();
            Commit(save, ct);
            return Results.Ok(new { source.Revision, source.PrivateOnly, action.EditEpoch });
        }
        var preview = Prepare(state, owner, game, ct, doc);
        if (preview.Ticket != row.Binding) throw new PublicationConflict();
        if (preview.Revision.Issues.Count != 0) return Results.UnprocessableEntity(preview.Revision.Issues);

        var write = state.Write();
        var saveKey = RevisionSources.Key(owner, "save", game);
        var saved = new SourceRef(Guid.NewGuid().ToString("N"), row.Document);
        foreach (var source in preview.Keys)
            if (source != saveKey) state.Check(write, source);
        FenceWorld(state, owner, game, preview, write);
        state.Put(write, saveKey, saved);
        state.Put(write, DraftKey(owner, action.DraftToken), row with { Closed = true, SavedRevision = saved.Revision });
        if (row.Expires <= objects.Now) throw new PublicationConflict();
        Commit(write, ct);

        // Derive the ticket from exactly the successful transaction, never from a
        // subsequent save or a different library revision that raced the acknowledgement.
        var validated = Prepare(state.With(saveKey, saved), owner, game, ct);
        if (validated.Revision.Key != preview.Revision.Key) throw new InvalidDataException();
        return Results.Ok(new { saved.Revision, placementTicket = validated.Ticket, action.EditEpoch });
    }
}
