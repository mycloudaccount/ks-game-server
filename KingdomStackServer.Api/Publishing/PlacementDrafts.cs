using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Publishing;

internal sealed partial class ConditionalRegistry
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record DraftInput(string GameId, JsonElement Document, string? BaseRevision, long EditEpoch,
        JsonElement? LibraryOverlays = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record DraftAction(string GameId, string DraftToken, long EditEpoch, JsonElement? Document = null);
    private sealed record Manifest(string Game, long EditEpoch, string Binding, BlobRef Document,
        DateTimeOffset Expires, bool Closed = false);

    private static string DraftKey(string owner, string token) => "draft/" + PublicationIndex.Id(owner, "draft", token);

    // Mapped explicitly by the isolated host only. No production routes or save handlers.
    internal void MapDrafts(WebApplication app)
    {
        var group = app.MapGroup("/api/worlds/placement-drafts").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });
        group.MapPost("", async (DraftInput input, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            if (input.LibraryOverlays.HasValue)
                return Results.UnprocessableEntity(new { message = "Only saved library references are supported." });
            if (!Canonical(input)) return Results.BadRequest();
            var state = Index();
            var key = RevisionSources.Key(owner, "save", input.GameId);
            if (state.Get<SourceRef>(key)?.Revision != input.BaseRevision) return Results.Conflict();
            var preview = Prepare(state, owner, input.GameId, ct, input.Document);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var blob = objects.Stage(JsonSerializer.SerializeToUtf8Bytes(input.Document));
            var row = new Manifest(input.GameId, input.EditEpoch, preview.Ticket, blob, objects.Now.AddMinutes(10));
            var write = new CatalogWrite();
            foreach (var source in preview.Keys) state.Check(write, source);
            FenceWorld(state, owner, input.GameId, preview, write);
            write.Add(DraftKey(owner, token), null, JsonSerializer.Serialize(row));
            Commit(write, ct);
            return Results.Ok(new { draftToken = token, row.Expires, input.EditEpoch, preview.Revision.Issues, preview.Warnings });
        });
        group.MapPost("/cancel", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            var state = Index();
            var row = Lookup(state, owner, action.GameId, action.DraftToken, action.EditEpoch);
            var write = new CatalogWrite();
            state.Put(write, DraftKey(owner, action.DraftToken), row with { Closed = true });
            Commit(write, ct);
            return Results.NoContent();
        });
        group.MapPost("/promote", async (DraftAction action, IUserContextProvider users, CancellationToken ct) =>
        {
            var owner = (await users.GetUserContextAsync(ct)).ScopeKey;
            return Promote(owner, action, ct);
        });
    }

    private static bool Canonical(DraftInput input)
    {
        static bool Text(JsonElement e, string key, out string? value)
        {
            value = null;
            return e.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value = field.GetString());
        }
        return input.GameId is { Length: > 0 and <= 200 } && input.Document.ValueKind == JsonValueKind.Object &&
            input.Document.TryGetProperty("document", out var doc) && doc.ValueKind == JsonValueKind.Object &&
            Text(doc, "schema", out var schema) && schema == "ks.game" && Text(doc, "id", out var id) && id == input.GameId &&
            Text(doc, "name", out _) && doc.TryGetProperty("version", out var version) &&
            version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int number) && number > 0 &&
            input.Document.TryGetProperty("scenes", out var scenes) && scenes.ValueKind == JsonValueKind.Array &&
            scenes.GetArrayLength() != 0;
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
        var state = Index();
        var row = Lookup(state, owner, game, token, epoch);
        var doc = JsonSerializer.Deserialize<JsonElement>(Verified(row.Document, MaxSource));
        var candidate = Prepare(state, owner, game, ct, doc);
        if (row.Binding != candidate.Ticket) throw new PublicationConflict();
        return candidate;
    }

    private IResult Promote(string owner, DraftAction action, CancellationToken ct)
    {
        var state = Index();
        var game = action.GameId;
        var row = Lookup(state, owner, game, action.DraftToken, action.EditEpoch);
        if (action.Document is not { } doc ||
            !Verified(row.Document, MaxSource).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(doc)))
            throw new PublicationConflict();
        var preview = Prepare(state, owner, game, ct, doc);
        if (preview.Ticket != row.Binding) throw new PublicationConflict();
        if (preview.Revision.Issues.Count != 0) return Results.UnprocessableEntity(preview.Revision.Issues);

        var write = new CatalogWrite();
        var saveKey = RevisionSources.Key(owner, "save", game);
        var saved = new SourceRef(Guid.NewGuid().ToString("N"), row.Document);
        foreach (var source in preview.Keys)
            if (source != saveKey) state.Check(write, source);
        FenceWorld(state, owner, game, preview, write);
        state.Put(write, saveKey, saved);
        state.Put(write, DraftKey(owner, action.DraftToken), row with { Closed = true });
        if (row.Expires <= objects.Now) throw new PublicationConflict();
        Commit(write, ct);

        // Derive the ticket from exactly the successful transaction, never from a
        // subsequent save or a different library revision that raced the acknowledgement.
        var validated = Prepare(state.With(saveKey, saved), owner, game, ct);
        if (validated.Revision.Key != preview.Revision.Key) throw new InvalidDataException();
        return Results.Ok(new { saved.Revision, placementTicket = validated.Ticket, action.EditEpoch });
    }
}
