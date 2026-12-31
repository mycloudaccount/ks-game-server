using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace KingdomStackServer.Api.Chunks;

public static class PlayerMemoryEndpoints
{
    private const string Binding = "X-Memory-Binding";
    private const string Revision = "X-Memory-Revision";
    private const string Progress = "X-Memory-Progress";
    private const string Position = "X-Memory-Position";
    private const string ProgressKey = "progressrevision";
    private const string PositionKey = "positionrevision";
    private const string WriteId = "X-Memory-Write";
    private const string MetadataKey = "memoryrevision";
    private const string ResetFence = "operatorreset";

    // Only called after operator confirmation. Never delete the blob: "empty" would
    // match clients that opened the world before the player first saved.
    public static async Task ResetProgressAsync(IBlobStore store, string path, string expectedETag, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        if (expectedETag == "*") throw new ArgumentException("Expected a specific memory version.");
        var metadata = new Dictionary<string, string>
        {
            [MetadataKey] = Guid.NewGuid().ToString("D"),
            [ProgressKey] = Guid.NewGuid().ToString("D"),
            [PositionKey] = Guid.NewGuid().ToString("D"),
            [ResetFence] = "1"
        };
        var stored = JsonSerializer.SerializeToNode(WorldMemoryDocument.Empty, Json)!.AsObject();
        stored["_storageRevision"] = Guid.NewGuid();
        await store.UploadAsync(path, stored.ToJsonString(Json),
            new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfMatch, expectedETag), ct);
    }
    // #166: tells Explorer this server keeps Story Screens progress; sent on every GET and accepted PUT.
    private const string StoryScreensCapability = "X-Memory-Story-Screens";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapPlayerMemory(this RouteGroupBuilder routes,
        Func<HttpContext, string, string, (IBlobStore Store, string Path)> locate)
    {
        routes.MapGet("/{worldId}/memory", (HttpContext c, string worldId) => Handle(c, worldId, false, false));
        // Separate paths: a pre-upgrade server must never treat a bound write as an ordinary PUT.
        routes.MapPut("/{worldId}/bound-memory", (HttpContext c, string worldId) => Handle(c, worldId, true, false));
        routes.MapPut("/{worldId}/bound-memory/place", (HttpContext c, string worldId) => Handle(c, worldId, true, true));
        routes.MapPut("/{worldId}/memory", (HttpContext c, string worldId) => Handle(c, worldId, false, false));
        routes.MapPut("/{worldId}/memory/place", (HttpContext c, string worldId) => Handle(c, worldId, false, true));

        async Task<IResult> Handle(HttpContext context, string worldId, bool bound, bool placeOnly)
        {
            if (!SceneIds.IsValid(worldId)) return Results.BadRequest();
            var ct = context.RequestAborted;
            var services = context.RequestServices;
            StorageUserContext user;
            try
            {
                user = await services.GetRequiredService<IUserContextProvider>().GetUserContextAsync(ct);
            }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }

            var owner = user.ObjectId ?? user.ScopeKey;
            var protector = services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Explorer.Memory.v1", user.ScopeKey, worldId).ToTimeLimitedDataProtector();
            var request = context.Request;
            var headers = request.Headers;
            var read = HttpMethods.IsGet(request.Method);
            if (!read && (bound || headers.ContainsKey(Binding)))
            {
                if (!headers.TryGetValue(Binding, out var token) || token.Count != 1 ||
                    string.IsNullOrWhiteSpace(token[0])) return Results.StatusCode(403);
                try
                {
                    if (protector.Unprotect(token[0]!) != owner) return Results.StatusCode(403);
                }
                catch (CryptographicException) { return Results.StatusCode(403); }
            }
            var writeId = Guid.NewGuid();
            if (bound && (!Guid.TryParseExact(headers[WriteId].ToString(), "D", out writeId) ||
                          !headers.ContainsKey(Revision))) return Results.BadRequest();

            var (store, path) = locate(context, user.ScopeKey, worldId);
            var response = context.Response.Headers;
            response.CacheControl = "no-store";
            var mode = headers["X-Memory-Mode"].ToString();
            var split = bound && headers.ContainsKey(Progress) && headers.ContainsKey(Position);
            if (bound && !split && (headers.ContainsKey(Progress) || headers.ContainsKey(Position) || mode.Length > 0))
                return Results.BadRequest();
            if (split && (placeOnly ? mode != "place" : mode is not ("progress" or "both" or "reset")))
                return Results.BadRequest();

            WorldPlace? place = null;
            WorldMemoryDocument? draft = null;
            if (!read)
            {
                var limit = placeOnly ? 1024 : WorldMemory.MaxBytes;
                if (request.ContentLength > limit) return Results.StatusCode(413);
                try
                {
                    using var reader = new StreamReader(request.Body);
                    var chars = new char[limit + 1];
                    var count = await reader.ReadBlockAsync(chars.AsMemory(), ct);
                    if (count > limit) return Results.StatusCode(413);
                    using var body = JsonDocument.Parse(chars.AsMemory(0, count));
                    if (placeOnly) place = WorldMemory.ReadPlaceOnly(body.RootElement);
                    else
                    {
                        // Story Screens progress is strict: a bad field refuses the whole write, never a truncation.
                        if (WorldMemory.StoryScreensProblem(body.RootElement) is { } problem) return Results.BadRequest(new { message = problem });
                        draft = WorldMemory.Read(body.RootElement);
                    }
                    if (place is null && draft is null) return Results.BadRequest();
                }
                catch (JsonException) { return Results.BadRequest(); }
            }

            // Re-evaluate both preconditions against a fresh blob if another tab wins the
            // storage race. Never retry the serialized result of an earlier read.
            for (var attempt = 0; ; attempt++)
            {
                var blob = await store.DownloadAsync(path, ct);
                var properties = blob?.Properties;
                // Persist across later saves so even an old offline, unbound writer cannot undo a reset.
                var fenced = properties?.Metadata.ContainsKey(ResetFence) == true;
                if (fenced && !read && !bound) return Results.StatusCode(412);
                var revision = properties?.Metadata.GetValueOrDefault(MetadataKey) ?? properties?.ETag ?? "empty";
                var progress = properties?.Metadata.GetValueOrDefault(ProgressKey) ?? revision;
                var position = properties?.Metadata.GetValueOrDefault(PositionKey) ?? revision;
                if (bound)
                {
                    // Old bound clients have one precondition and cannot safely merge.
                    var matches = !split ? headers[Revision].ToString() == revision
                        : placeOnly ? headers[Position].ToString() == position
                        : headers[Progress].ToString() == progress;
                    if (!matches) return Results.StatusCode(412);
                }

                var current = WorldMemoryDocument.Empty;
                if (blob is not null)
                {
                    using var existing = JsonDocument.Parse(blob.Content.ToMemory());
                    current = WorldMemory.Read(existing.RootElement);
                    if (current is null) return Results.Problem("Unreadable player memory.");
                    // A stored progress field that fails the strict rules is reported, never read as absent and silently
                    // overwritten. Only an explicit reset, which clears the progress on purpose, may replace it.
                    if (!(split && mode == "reset") && WorldMemory.StoryScreensProblem(existing.RootElement) is { } storedProblem)
                        return Results.Problem("Stored Story Screens progress is unreadable: " + storedProblem, statusCode: StatusCodes.Status500InternalServerError);
                }
                if (read)
                {
                    response["X-Memory-Owner"] = Uri.EscapeDataString(owner);
                    response[Binding] = protector.Protect(owner, TimeSpan.FromHours(12));
                    response[Revision] = revision;
                    response[Progress] = progress;
                    response[Position] = position;
                    response[StoryScreensCapability] = "1";
                    return Results.Ok(current);
                }

                // A journal/checkpoint draft never rolls back a newer position. Reset
                // clears the journal and also invalidates outstanding position updates.
                var replacePosition = placeOnly || !split ||
                    (mode == "both" && headers[Position].ToString() == position);
                var memory = placeOnly ? current with { Place = place }
                    : replacePosition ? draft! : draft! with { Place = current.Place };
                // A save without the field (an older client, or a position-only save) keeps the stored progress; only an
                // explicit reset clears it.
                if (!placeOnly) memory = memory with { StoryScreens = draft!.StoryScreens ?? (mode == "reset" ? null : current.StoryScreens) };
                var next = writeId.ToString("D");
                if (!placeOnly) progress = Guid.NewGuid().ToString("D");
                if (replacePosition || mode == "reset") position = next;
                var metadata = new Dictionary<string, string>
                {
                    [MetadataKey] = next, [ProgressKey] = progress, [PositionKey] = position
                };
                if (fenced) metadata[ResetFence] = "1";
                var options = properties is null
                    ? new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfNotExists)
                    : new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfMatch, properties.ETag);
                try
                {
                    // Identical saves and ABA resets must change a content-derived ETag.
                    // Only the stored copy gets this nonce. WorldMemory.Read projects
                    // both requests and stored blobs onto the public fields.
                    var stored = JsonSerializer.SerializeToNode(memory, Json)!.AsObject();
                    stored["_storageRevision"] = Guid.NewGuid();
                    await store.UploadAsync(path, stored.ToJsonString(Json), options, ct);
                }
                catch (BlobConditionFailedException)
                {
                    if (split && attempt < 2) continue;
                    return Results.StatusCode(412);
                }
                response[Revision] = next;
                response[Progress] = progress;
                response[Position] = position;
                if (bound) response[Binding] = protector.Protect(owner, TimeSpan.FromHours(12));
                response[StoryScreensCapability] = "1";
                return Results.NoContent();
            }
        }
    }
}
