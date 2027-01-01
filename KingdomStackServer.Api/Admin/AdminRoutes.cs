using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;

namespace KingdomStackServer.Api.Admin;

public sealed record AdminWorld(string Id, string Name, string? Owner, string Version);
public interface IAdminWorlds
{
    Task<IReadOnlyList<AdminWorld>> List(CancellationToken ct);
    (IBlobStore Store, string Path) Memory(string scope, string world);
}
public sealed class PublishedAdminWorlds(WorldRegistry registry, AzureBlobProxyService storage) : IAdminWorlds
{
    public async Task<IReadOnlyList<AdminWorld>> List(CancellationToken ct) =>
        (await registry.ListAsync(ct)).Select(w => new AdminWorld(w.WorldId, w.Name, w.OwnerKey, w.Version))
            .Concat(Worlds.All.Select(w => new AdminWorld(w.Id, w.Name, null, w.VersionHash))).ToArray();
    public (IBlobStore Store, string Path) Memory(string scope, string world) => storage.PlayerMemoryBlob(scope, world);
}

// Explicit opt-in composition only. No product startup switch or public bootstrap.
public static class AdminRoutes
{
    public sealed record Command(string Action, string? World, string? Ticket, string? Confirm);
    public sealed record NameRequest(string ShortName);
    private sealed record Plan(string Actor, long Grant, Guid Session, string Target, long Version, string Action,
        string? World, string? Publication, string? ETag, long? PermitUntil);
    private sealed record Access(Member Actor, DirectoryState Directory, AdminSession? Proof);
    private static Access Current(HttpContext c) => (Access)c.Items[typeof(Access)]!;

    public static void MapAdmin(this WebApplication app, AdminDirectory directory, IAdminWorlds worlds,
        string origin, Func<string?, CancellationToken, Task<IResult>> asset, bool readOnly = false)
    {
        if (directory.Realm == "dev" && origin != "https://dn2b9xiqserj6.cloudfront.net")
            throw new InvalidOperationException("Unexpected Admin origin.");
        var protector = app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("KS.Admin.v1", directory.Realm).ToTimeLimitedDataProtector();

        // admin: a stamped, listed step-up proof for this login. shell: a current verified Admin grant only, so the
        // operator can load the page and verify. Neither: any directory member (profile).
        async ValueTask<object?> Authorize(EndpointFilterInvocationContext call, EndpointFilterDelegate next, bool admin, bool shell = false)
        {
            var c = call.HttpContext;
            c.Response.Headers.CacheControl = "private, no-store";
            c.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
            c.Response.Headers.XContentTypeOptions = "nosniff";
            if (c.User.Identity?.IsAuthenticated != true || c.User.FindFirst("sub")?.Value is not string id)
            {
                // The entry URL also works when a browser or proxy omits Fetch Metadata.
                if (shell && HttpMethods.IsGet(c.Request.Method) &&
                    (c.Request.Path.Value is "/admin" or "/admin/" || c.Request.Headers["Sec-Fetch-Mode"] == "navigate"))
                    return Results.Redirect("/api/auth/login?post_login_redirect_uri=%2Fadmin%2F");
                return Results.Unauthorized();
            }
            if (!AdminSession.Bound(c.User, directory.Realm, id)) return Results.Unauthorized();
            var expectedOrigin = directory.Realm == "fixture" ? "http://" + c.Request.Host : origin;
            if (!HttpMethods.IsGet(c.Request.Method) && (!c.Request.HasJsonContentType()
                || c.Request.Headers["X-KS-Action"] != "1" || c.Request.Headers.Origin != expectedOrigin))
                return Results.StatusCode(403);
            var snapshot = await directory.Read(c.RequestAborted);
            if (!snapshot.Members.TryGetValue(id, out var actor)) return Results.StatusCode(403);
            var ticket = await c.AuthenticateAsync();
            var proof = AdminSession.Read(ticket.Properties, directory.Realm, actor);
            if (proof != null && (!snapshot.SessionActive(actor.Id, proof.Session) || proof.Login != AdminLogin.Read(ticket.Properties).Id))
                proof = null;
            if (shell && (!actor.Admin || !actor.Verified)) return Results.StatusCode(403);
            if (admin && (!actor.Admin || !actor.Verified || proof == null))
            {
                if (!actor.Admin) return Results.StatusCode(403);
                await directory.Denied(id, id, "step-up", c.RequestAborted);
                return Results.Json(new { stepUp = true, message = "Verify with your passkey." }, statusCode: 403);
            }
            c.Items[typeof(Access)] = new Access(actor, snapshot, proof);
            return await next(call);
        }

        var routes = app.MapGroup("").AddEndpointFilter((call, next) => Authorize(call, next, true));
        app.MapGet("/admin/{**route}", (string? route, CancellationToken ct) => asset(route, ct))
            .AddEndpointFilter((call, next) => Authorize(call, next, false, shell: true));
        var permit = app.Services.GetService<ResetPermit>();
        var access = app.Services.GetService<TestUserAccess>();
        IResult? ReadOnly() => readOnly
            ? Results.Json(new { message = "The Admin pilot is read-only. Changes need a separate approval." }, statusCode: 403)
            : null;
        const string path = "/api/admin/users";
        routes.MapGet(path, (HttpContext c) => Results.Ok(new {
            environment = directory.Realm == "dev" ? "DEV" : "DEV · FIXTURE",
            readOnly = readOnly && access?.Selected(Current(c).Actor) != true && !(permit is { Active: true } &&
                permit.Operator == AdminComposition.SubjectHash(Current(c).Actor.Id) &&
                Current(c).Directory.Members.Values.Any(t => permit.Allows(Current(c).Actor, t, "reset", permit.World))),
            users = Current(c).Directory.Members.Values
        }));
        routes.MapGet(path + "/{id}", async (HttpContext c, string id, CancellationToken ct) =>
        {
            if (!Current(c).Directory.Members.TryGetValue(id, out var user)) return Results.NotFound();
            var scope = ScopeKeys.Normalize(user.Id)!;
            var rows = new List<object>();
            foreach (var w in await worlds.List(ct))
            {
                if (!SceneIds.IsValid(w.Id)) return Results.StatusCode(503);
                var (store, key) = worlds.Memory(scope, w.Id);
                var blob = await store.DownloadAsync(key, ct);
                if (w.Owner == scope || blob != null) rows.Add(new { w.Id, w.Name, owned = w.Owner == scope,
                    played = blob != null, progress = Describe(blob) });
            }
            return Results.Ok(new { user, worlds = rows, deleteBlock = "Shared identity pool. Account removal is disabled." });
        });
        routes.MapPost(path + "/{id}", async (HttpContext c, string id, Command input, CancellationToken ct) =>
        {
            var (actor, state, proof) = Current(c);
            if (access != null)
            {
                if (!state.Members.TryGetValue(id, out var candidate) || !access.Allows(actor, candidate, input.Action, input.World))
                {
                    if (candidate != null) await directory.Denied(actor.Id, candidate.Id, "eligibility", ct);
                    return Results.StatusCode(403);
                }
            }
            else if (readOnly && (permit == null || !state.Members.TryGetValue(id, out var selected) ||
                !permit.Allows(actor, selected, input.Action, input.World))) return ReadOnly()!;
            if (!state.Members.TryGetValue(id, out var target)) return Results.NotFound();
            if ((permit != null || access != null) && state.Events.Any(e => e.Target == id && e.Outcome == "started"))
                return Results.Conflict(new { message = "Previous reset unresolved. Reconcile before continuing." });
            if (target.Admin || actor.Id == id || input.Action is not ("mark" or "unmark" or "reset") ||
                (input.Action == "mark" ? target.Test : !target.Test))
            {
                await directory.Denied(actor.Id, target.Id, "eligibility", ct);
                return Results.StatusCode(403);
            }
            if ((input.Action == "reset") != (input.World != null)) return Results.BadRequest();
            StoredBlob? blob = null;
            AdminWorld? world = null;
            (IBlobStore Store, string Path) memory = default;
            if (input.World != null)
            {
                if (!SceneIds.IsValid(input.World)) return Results.BadRequest();
                world = (await worlds.List(ct)).SingleOrDefault(w => w.Id == input.World);
                if (world == null) return Results.NotFound();
                memory = worlds.Memory(ScopeKeys.Normalize(id)!, world.Id);
                blob = await memory.Store.DownloadAsync(memory.Path, ct);
                if (blob == null) return Results.Conflict();
            }
            var plan = new Plan(actor.Id, actor.Version, proof!.Session, id, target.Version, input.Action, input.World,
                world?.Version, blob?.Properties.ETag, permit?.Until);
            var phrase = input.Action.ToUpperInvariant();
            if (input.Ticket == null)
            {
                var ticket = protector.Protect(JsonSerializer.Serialize(plan), TimeSpan.FromMinutes(2));
                return Results.Ok(new { ticket, phrase, progress = Describe(blob) });
            }
            Plan? preview;
            try { preview = JsonSerializer.Deserialize<Plan>(protector.Unprotect(input.Ticket)); }
            catch (CryptographicException) { preview = null; }
            if (input.Confirm != phrase || preview != plan)
            {
                await directory.Denied(actor.Id, target.Id, "confirmation", ct);
                return Results.Conflict(new { message = "Target or session changed. Review again." });
            }
            var operation = Guid.NewGuid();
            if (!await directory.Admit(actor, proof, target, input.Action, input.World, operation, ct, permit, access)) return Results.Conflict();
            if (world == null) return Results.NoContent();
            // Admission consumes the target version before I/O. On ambiguous failure keep
            // the durable started record for reconciliation. Never retry against a new ETag.
            try
            {
                var copy = app.Services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("KS.Admin.Recovery.v1", directory.Realm, id, world.Id, operation.ToString("N"))
                    .ToTimeLimitedDataProtector().Protect(blob!.Content.ToArray(), TimeSpan.FromHours(24));
                await directory.Backup(operation, copy, CancellationToken.None);
                await PlayerMemoryEndpoints.ResetProgressAsync(memory.Store!, memory.Path!, plan.ETag!, CancellationToken.None);
            }
            catch (BlobConditionFailedException)
            {
                await directory.Finish(operation, "conflict", CancellationToken.None);
                return Results.Conflict(new { message = "Progress changed. Review again." });
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return Results.Json(new { message = "Reset outcome uncertain. Operator reconciliation required." }, statusCode: 503);
            }
            if (!await directory.Finish(operation, "ok", CancellationToken.None)) return Results.StatusCode(503);
            return Results.NoContent();
        });
        app.MapPost("/api/profile/short-name", async (HttpContext c, NameRequest request, CancellationToken ct) =>
        {
            if (ReadOnly() is { } refused) return refused;
            if (PlayerNames.Normalize(request.ShortName) == null) return Results.BadRequest();
            return await directory.Choose(Current(c).Actor.Id, request.ShortName, ct) ? Results.NoContent() : Results.Conflict();
        }).AddEndpointFilter((call, next) => Authorize(call, next, false));
    }

    private static object? Describe(StoredBlob? blob)
    {
        if (blob == null) return null;
        using var doc = JsonDocument.Parse(blob.Content.ToMemory());
        var m = WorldMemory.Read(doc.RootElement) ?? throw new InvalidDataException();
        return new { scene = m.Place?.Scene ?? "Start", facts = m.Facts.Count, checkpoints = m.Checkpoints?.Count ?? 0,
            seen = m.StoryScreens?.Seen.Count ?? 0, journalEntries = m.Journal?.Entries.Count ?? 0 };
    }
}
