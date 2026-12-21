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
    private const string WriteId = "X-Memory-Write";
    private const string MetadataKey = "memoryrevision";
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
            var blob = await store.DownloadAsync(path, ct);
            var revision = blob is null ? "empty" :
                blob.Properties.Metadata.GetValueOrDefault(MetadataKey) ?? blob.Properties.ETag;
            if (bound && headers[Revision].ToString() != revision) return Results.StatusCode(412);

            WorldMemoryDocument? memory = WorldMemoryDocument.Empty;
            if (blob is not null && (read || placeOnly))
            {
                using var existing = JsonDocument.Parse(blob.Content.ToMemory());
                memory = WorldMemory.Read(existing.RootElement);
                if (memory is null) return Results.Problem("Unreadable player memory.");
            }

            var response = context.Response.Headers;
            response.CacheControl = "no-store";
            if (read)
            {
                response["X-Memory-Owner"] = Uri.EscapeDataString(owner);
                response[Binding] = protector.Protect(owner, TimeSpan.FromHours(12));
                response[Revision] = revision;
                return Results.Ok(memory);
            }

            var limit = placeOnly ? 1024 : WorldMemory.MaxBytes;
            if (request.ContentLength > limit) return Results.StatusCode(413);
            try
            {
                using var reader = new StreamReader(request.Body);
                var chars = new char[limit + 1];
                var count = await reader.ReadBlockAsync(chars.AsMemory(), ct);
                if (count > limit) return Results.StatusCode(413);
                using var body = JsonDocument.Parse(chars.AsMemory(0, count));
                if (placeOnly)
                {
                    if (WorldMemory.ReadPlaceOnly(body.RootElement) is not { } place) return Results.BadRequest();
                    memory = memory with { Place = place };
                }
                else
                {
                    memory = WorldMemory.Read(body.RootElement);
                    if (memory is null) return Results.BadRequest();
                }
            }
            catch (JsonException) { return Results.BadRequest(); }

            // The metadata identifies this acknowledgement even when a reset writes identical JSON.
            // The actual storage precondition closes the gap between the read and the write.
            var next = writeId.ToString("D");
            var metadata = new Dictionary<string, string> { [MetadataKey] = next };
            var options = blob is null
                ? new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfNotExists)
                : new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfMatch, blob.Properties.ETag);
            try
            {
                await store.UploadAsync(path, JsonSerializer.Serialize(memory, Json), options, ct);
            }
            catch (BlobConditionFailedException) { return Results.StatusCode(412); }
            response[Revision] = next;
            if (bound) response[Binding] = protector.Protect(owner, TimeSpan.FromHours(12));
            return Results.NoContent();
        }
    }
}
