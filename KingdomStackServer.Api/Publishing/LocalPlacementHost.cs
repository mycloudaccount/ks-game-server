using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

/// <summary>
/// Opt-in isolated host for one local world. Not registered by Program. A single writer
/// owns both the save snapshot and the publication catalog for the lifetime of the host.
/// </summary>
internal sealed class LocalPlacementHost : IDisposable
{
    internal sealed record Inputs(JsonElement Document, Dictionary<string, StackStampSource> Stamps,
        Dictionary<string, WorldCharacter> Characters);
    private sealed record Saved(string Token, Inputs Inputs);
    internal sealed record PrepareRequest(string GameId, string Save);
    internal sealed record DraftRequest(string Save, string Revision);
    internal sealed record RollbackRequest(string Head, string Version);

    // One budget across local hosts. Reserve ahead for current, previous and draft
    // (32 MiB each), serialized preparation (64 MiB), plus 40 MiB per request for a
    // pinned or cold revision and temporary work. Estimates are not process RSS.
    private static readonly object BudgetLock = new();
    private static int availableMiB = 512;
    private const int ResidentMiB = 3 * 32 + 64;
    private const int RequestMiB = 40;
    private bool disposed;
    internal static bool TryReserve(int amount, int minimumFree = 0)
    {
        lock (BudgetLock)
        {
            if (availableMiB < amount + minimumFree) return false;
            availableMiB -= amount;
            return true;
        }
    }

    internal static void ReturnBudget(int amount)
    {
        lock (BudgetLock) availableMiB += amount;
    }

    private const int MaxInput = 4 * 1024 * 1024;
    private readonly string owner, gameId, worldId, file;
    private readonly object writes = new();
    private readonly FileStream writer;
    private readonly PlacementSession session;
    private string? draftToken;
    // Bound concurrent readers (including readers of revisions displaced during a switch).
    private readonly SemaphoreSlim slots = new(8, 8);
    internal int BuildCount => session.BuildCount;

    internal LocalPlacementHost(string root, string owner, string gameId, string worldId)
    {
        this.owner = owner;
        this.gameId = gameId;
        this.worldId = worldId;
        var directory = Path.Combine(root, Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { owner, gameId, worldId }))));
        Directory.CreateDirectory(directory);
        file = Path.Combine(directory, "input.json");
        writer = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        if (!TryReserve(ResidentMiB, RequestMiB))
        {
            writer.Dispose();
            throw new IOException("Local worker full.");
        }
        try { session = new PlacementSession(owner, gameId, worldId, directory); }
        catch { ReturnBudget(ResidentMiB); writer.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        writer.Dispose();
        slots.Dispose();
        ReturnBudget(ResidentMiB);
    }

    // Trusted storage side only. The token changes even if an edit reverts to identical bytes.
    // The document and the asset catalog are captured in one transaction in this local backend.
    internal string Save(Inputs inputs, string? expected)
    {
        lock (writes)
        {
            if ((File.Exists(file) ? Current().Token : null) != expected)
                throw new InvalidOperationException("Save changed.");
            var next = new Saved(Guid.NewGuid().ToString("N"), inputs);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(next);
            if (data.Length > MaxInput) throw new IOException("Local input budget exceeded.");
            using (var stream = new FileStream(file + ".pending", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(file + ".pending", file, true);
            draftToken = null;
            session.DiscardPreview(owner);
            return next.Token;
        }
    }

    private Saved Current()
    {
        if (!File.Exists(file)) throw new KeyNotFoundException();
        using var stream = File.OpenRead(file);
        if (stream.Length > MaxInput) throw new InvalidDataException();
        return JsonSerializer.Deserialize<Saved>(stream) ?? throw new InvalidDataException();
    }

    private IResult Prepare(PrepareRequest request, CancellationToken cancellation)
    {
        lock (writes)
        {
            if (request.GameId != gameId) return Results.NotFound();
            var save = Current();
            if (request.Save != save.Token) return Results.Conflict();
            var game = GameWorldBuilder.Read(save.Inputs.Document);
            if (game == null || game.Id != gameId) return Results.BadRequest();
            var stamps = GameWorldBuilder.StackStampIds(game).Where(save.Inputs.Stamps.ContainsKey)
                .ToDictionary(id => id, id => save.Inputs.Stamps[id]);
            var characters = GameWorldBuilder.CharacterIds(game).Where(save.Inputs.Characters.ContainsKey)
                .ToDictionary(id => id, id => save.Inputs.Characters[id]);
            draftToken = null;
            var preview = session.Prepare(owner, game, stamps, characters, cancellation);
            draftToken = save.Token;
            return Results.Ok(new { save = save.Token, preview.Revision, preview.Issues, preview.Warnings });
        }
    }

    private IResult Publish(DraftRequest request)
    {
        lock (writes)
        {
            if (draftToken == null || request.Save != draftToken || Current().Token != draftToken)
                return Results.Conflict();
            session.Publish(owner, request.Revision);
            draftToken = null;
            return Results.Ok(new { version = session.Head });
        }
    }

    private IResult Rollback(RollbackRequest request)
    {
        lock (writes)
        {
            session.Rollback(owner, request.Head, request.Version);
            draftToken = null;
            return Results.Ok(new { version = session.Head });
        }
    }

    internal void Map(WebApplication app)
    {
        var routes = app.MapGroup("");
        routes.AddEndpointFilter(async (context, next) =>
        {
            if (!slots.Wait(0)) return Results.StatusCode(503);
            if (!TryReserve(RequestMiB))
            {
                slots.Release();
                return Results.StatusCode(503);
            }
            // Endpoint filters finish before IResult writes the response.
            context.HttpContext.Response.OnCompleted(() =>
            {
                ReturnBudget(RequestMiB);
                slots.Release();
                return Task.CompletedTask;
            });
            try { return await next(context); }
            catch (PublishException e) { return Results.BadRequest(new { message = e.Message }); }
            catch (InvalidDataException) { return Results.StatusCode(503); }
            catch (IOException) { return Results.StatusCode(503); }
            // Identity is checked by the signed group. Filesystem denial is a storage failure.
            catch (UnauthorizedAccessException) { return Results.StatusCode(503); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException) { return Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        });
        var signed = routes.MapGroup("/api/worlds/placement").RequireAuthorization();
        signed.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            if (context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) != owner)
                return Results.StatusCode(403);
            return await next(context);
        });
        signed.MapPost("/prepare", (PrepareRequest request, CancellationToken token) => Prepare(request, token));
        signed.MapPost("/preview/{scene}/{cx:int}", (string scene, int cx, DraftRequest request) =>
        {
            if (request.Save == null || request.Save != Volatile.Read(ref draftToken)) return Results.Conflict();
            return Results.Bytes(session.PreviewChunk(owner, request.Revision, scene, cx), "application/json");
        });
        signed.MapPost("/publish", (DraftRequest request) => Publish(request));
        signed.MapPost("/rollback", (RollbackRequest request) => Rollback(request));

        routes.MapGet("/api/worlds/{id}", (string id) =>
        {
            return id != worldId ? Results.NotFound() :
                session.Describe<IResult>(Chunks.WorldEndpoints.Details, Results.NotFound());
        }).AllowAnonymous();
        routes.MapGet("/chunks/{version}/{scene}/{cx:int}.json", (HttpContext context, string version, string scene, int cx) =>
        {
            var bytes = session.PublicChunk(version, scene, cx, revision =>
                context.Response.OnCompleted(() =>
                {
                    GC.KeepAlive(revision);
                    return Task.CompletedTask;
                }));
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.Bytes(bytes, "application/json");
        }).AllowAnonymous();
    }
}
