using System.Text.Json;
using KingdomStackServer.Api.Auth;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KingdomStackServer.Api.Publishing.Creator;

// #155 batch 12: the creator image library routes (Hazel's binding decision on #153, 8110160367). Signed in; the
// owner is always the session's account, never a path or body field; another owner's id answers 404 exactly like a
// missing one. Every answer is no-store; private bytes are also nosniff and never reachable from the public
// /assets routes. Mapped only where a composition registers this class (the local test hosts).
internal sealed class CreatorLibraryEndpoints(CreatorLibrary library) : IOptionalEndpoints
{
    // Absent optional fields are left out rather than sent as null (Patches, #153 8111022216).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public IEndpointConventionBuilder Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/image-library");
        // A second parameter keeps these from binding as a RequestDelegate, which would drop the result.
        group.MapGet("", (HttpContext c, CancellationToken _) => Owner(c, async (owner, ct) => Ok(c, await library.ListAsync(owner, ct))));
        var production = library.Limits.Transport == CreatorTransport.Async;
        if (!production) group.MapPost("/uploads", (HttpContext c, CancellationToken _) => Owner(c, (owner, ct) => Upload(c, owner, ct)));
        else
        {
            // Production-shaped (batch 13): ask for an upload (JSON, no picture bytes), then poll it.
            group.MapPost("/uploads", (HttpContext c, CancellationToken _) => Owner(c, async (owner, ct) =>
            {
                var body = await Body<BeginBody>(c, 4096);
                if (body is null) return Error(c, new LibraryError("invalid", 422, "Send {\"name\", \"contentType\", \"bytes\", \"sha256\"}."));
                var (upload, replayed, error) = await library.BeginUploadAsync(owner, body.Name, body.ContentType, body.Bytes, body.Sha256, c.Request.Headers["Idempotency-Key"].ToString(), ct);
                if (upload is null) return Error(c, error!);
                if (replayed) c.Response.Headers["Idempotent-Replayed"] = "true";
                // 202 while under way; a replay of a finished upload answers 200 with its outcome and no target.
                return Results.Json(upload, Json, statusCode: upload.Status is "pending" or "processing" ? 202 : 200);
            }));
            group.MapGet("/uploads", (HttpContext c, CancellationToken _) => Owner(c, async (owner, ct) => Ok(c, new { uploads = await library.ListUploadsAsync(owner, ct) })));
            group.MapDelete("/uploads/{uploadId}", (HttpContext c, string uploadId) => Owner(c, async (owner, ct) =>
                await library.DismissUploadAsync(owner, uploadId, ct) is { } error ? Error(c, error) : Results.NoContent()));
            group.MapGet("/uploads/{uploadId}", (HttpContext c, string uploadId) => Owner(c, async (owner, ct) =>
            {
                var (status, error) = await library.UploadStatusAsync(owner, uploadId, ct);
                return status is null ? Error(c, error!) : Ok(c, status);
            }));
        }
        group.MapGet("/{id}", (HttpContext c, string id) => Owner(c, async (owner, ct) => Answer(c, await library.GetAsync(owner, id, ct))));
        group.MapPatch("/{id}", (HttpContext c, string id) => Owner(c, async (owner, ct) =>
        {
            var body = await Body<RenameBody>(c, 4096);
            if (body is null) return Error(c, new LibraryError("invalid", 422, "Send {\"name\": \"…\"}."));
            return Answer(c, await library.RenameAsync(owner, id, body.Name, c.Request.Headers.IfMatch.ToString(), ct));
        }));
        group.MapPost("/{id}/variants", (HttpContext c, string id) => Owner(c, async (owner, ct) =>
        {
            var body = await Body<FramingBody>(c, 4096);
            if (body is null || body.Fit is not ("cover" or "contain") || (body.Fit == "contain" && body.Focus is not null))
                return Error(c, new LibraryError("bad-framing", 422, "The framing isn't valid: cover with a focus between 0 and 1, or contain."));
            if (production)
            {
                // 200 ready, or 202 processing (ask again to poll); always the picture's current revision.
                var (asked, status, refused) = await library.RequestVariantAsync(owner, id, body.Fit, body.Focus?.X, body.Focus?.Y, ct);
                if (asked is null) return Error(c, refused!);
                c.Response.Headers.ETag = $"\"{asked.Revision}\"";
                return Results.Json(asked, Json, statusCode: status);
            }
            var (variant, error) = await library.PrepareVariantAsync(owner, id, body.Fit, body.Focus?.X, body.Focus?.Y, ct);
            if (variant is null) return Error(c, error!);
            // The picture's revision after preparing (also when the framing was already there), so If-Match never guesses.
            c.Response.Headers.ETag = $"\"{variant.Revision}\"";
            return Ok(c, variant);
        }));
        group.MapDelete("/{id}", (HttpContext c, string id) => Owner(c, async (owner, ct) =>
        {
            var (deleted, error) = await library.DeleteAsync(owner, id, c.Request.Headers.IfMatch.ToString(), ct);
            return deleted is null ? Error(c, error!) : Ok(c, deleted);
        }));
        if (!production)
        {
            group.MapGet("/{id}/master", (HttpContext c, string id) => Owner(c, (owner, ct) => Bytes(c, owner, id, "master", null, ct)));
            group.MapGet("/{id}/thumbnail", (HttpContext c, string id) => Owner(c, (owner, ct) => Bytes(c, owner, id, "thumbnail", null, ct)));
            group.MapGet("/{id}/variants/{key}", (HttpContext c, string id, string key) => Owner(c, (owner, ct) => Bytes(c, owner, id, "variant", key, ct)));
        }
        else
        {
            // Production-shaped: the owner gets a short-lived signed link to the storage origin, never the bytes or a redirect.
            group.MapGet("/{id}/master/link", (HttpContext c, string id) => Owner(c, (owner, ct) => Link(c, owner, id, "master", null, ct)));
            group.MapGet("/{id}/thumbnail/link", (HttpContext c, string id) => Owner(c, (owner, ct) => Link(c, owner, id, "thumbnail", null, ct)));
            group.MapGet("/{id}/variants/{key}/link", (HttpContext c, string id, string key) => Owner(c, (owner, ct) => Link(c, owner, id, "variant", key, ct)));
        }
        return group;
    }

    private sealed record RenameBody(string? Name);
    private sealed record BeginBody(string? Name, string? ContentType, long Bytes, string? Sha256);

    private async Task<IResult> Link(HttpContext c, string owner, string id, string kind, string? key, CancellationToken ct)
    {
        var (link, error) = await library.LinkAsync(owner, id, kind, key, ct);
        return link is null ? Error(c, error!) : Ok(c, link);
    }
    private sealed record FramingBody(string? Fit, FocusDto? Focus);

    private async Task<IResult> Owner(HttpContext c, Func<string, CancellationToken, Task<IResult>> run)
    {
        c.Response.Headers.CacheControl = "private, no-store";
        string owner;
        try { owner = (await c.RequestServices.GetRequiredService<IUserContextProvider>().GetUserContextAsync(c.RequestAborted)).ScopeKey; }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        // A restricted activation (the dev test identity only): everyone else sees no library at all.
        if (library.Limits.AllowedOwners is { } allowed && !allowed.Contains(owner)) return Results.NotFound();
        return await run(owner, c.RequestAborted);
    }

    private static IResult Ok(HttpContext c, object value) => Results.Json(value, Json);

    private static IResult Answer(HttpContext c, (CreatorImageDto? Image, LibraryError? Error) result)
    {
        if (result.Image is null) return Error(c, result.Error!);
        c.Response.Headers.ETag = $"\"{result.Image.Revision}\"";
        return Results.Json(result.Image, Json);
    }

    private static IResult Error(HttpContext c, LibraryError error) =>
        Results.Json(new { code = error.Code, message = error.Message, problems = error.Problems, uses = error.Uses }, Json, statusCode: error.Status);

    private static async Task<T?> Body<T>(HttpContext c, int max) where T : class
    {
        var bytes = await ReadBounded(c.Request, max, c.RequestAborted);
        if (bytes is null) return null;
        try { return JsonSerializer.Deserialize<T>(bytes, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The request body, read asynchronously up to `max` bytes; null past it, whatever Content-Length said.</summary>
    internal static async Task<byte[]?> ReadBounded(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength > max) return null;
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > max) return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    private async Task<IResult> Upload(HttpContext c, string owner, CancellationToken ct)
    {
        var body = await ReadBounded(c.Request, CreatorLimits.MaxInputBytes, ct);
        if (body is null)
            return Error(c, new LibraryError("too-large", 413, $"The file is larger than {CreatorLimits.MaxInputBytes / (1024 * 1024)} MB, the most allowed."));
        string? name;
        try { name = Uri.UnescapeDataString(c.Request.Headers["X-Image-Name"].ToString()); }
        catch (UriFormatException) { name = null; }
        var (image, replayed, error) = await library.UploadAsync(owner, body, c.Request.ContentType, name, c.Request.Headers["Idempotency-Key"].ToString(), ct);
        if (image is null) return Error(c, error!);
        c.Response.Headers.ETag = $"\"{image.Revision}\"";
        if (replayed) c.Response.Headers["Idempotent-Replayed"] = "true";
        return Results.Json(image, Json, statusCode: 201);
    }

    private async Task<IResult> Bytes(HttpContext c, string owner, string id, string kind, string? key, CancellationToken ct)
    {
        var (bytes, error) = await library.ReadAsync(owner, id, kind, key, ct);
        if (bytes is null) return Error(c, error!);
        c.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(bytes, "image/webp");
    }
}
