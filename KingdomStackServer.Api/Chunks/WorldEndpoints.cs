using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using KingdomStack.World;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.Options;

namespace KingdomStackServer.Api.Chunks;

/// <summary>Where generated chunks are stored. On AWS the CDK stack sets Chunks__BucketName.</summary>
public sealed class ChunkStorageOptions
{
    public const string SectionName = "Chunks";

    /// <summary>S3 bucket for chunks. Empty locally: chunks are generated but not stored.</summary>
    public string BucketName { get; set; } = string.Empty;

    /// <summary>Largest |cx| served, so random coordinates can't fill the bucket.</summary>
    public int MaxAbsChunkX { get; set; } = 10_000;
}

/// <summary>
/// Worlds and chunks (architecture sections 5.2 and 5.4).
/// Public: the world list, world details and chunks, so the world browser works signed out and
/// CloudFront can cache chunks for everyone.
/// Signed in: publishing a saved Studio game, checking whether a game is published, and unpublishing.
/// </summary>
public static class WorldEndpoints
{
    /// <summary>Chunks never change: the URL holds the world version hash.</summary>
    private const string ImmutableCacheControl = "public, max-age=31536000, immutable";

    public static void AddWorlds(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<ChunkStorageOptions>(builder.Configuration.GetSection(ChunkStorageOptions.SectionName));
        builder.Services.Configure<WorldRegistryOptions>(builder.Configuration.GetSection(WorldRegistryOptions.SectionName));
        builder.Services.AddSingleton<WorldRegistry>();
    }

    /// <summary>Maps the public routes and returns the signed-in routes, so the caller can require sign-in on them.</summary>
    public static RouteGroupBuilder MapWorldEndpoints(this WebApplication app)
    {
        app.MapGet("/api/worlds", async (HttpContext context, WorldRegistry registry, CancellationToken cancellationToken) =>
        {
            var published = await registry.ListAsync(cancellationToken);
            context.Response.Headers.CacheControl = "public, max-age=30";
            return Results.Ok(new
            {
                worlds = published
                    .Select(world => new
                    {
                        id = world.WorldId,
                        name = world.Name,
                        creator = world.CreatorName,
                        version = world.Version,
                        sceneCount = world.SceneCount,
                        startingScene = world.StartingScene,
                        publishedAt = (DateTimeOffset?)world.PublishedAt,
                    })
                    .Concat(Worlds.All.Select(world => new
                    {
                        id = world.Id,
                        name = world.Name,
                        creator = (string?)null,
                        version = world.VersionHash,
                        sceneCount = world.Scenes.Count,
                        startingScene = world.StartingScene,
                        publishedAt = (DateTimeOffset?)null,
                    })),
            });
        }).AllowAnonymous();

        app.MapGet("/api/worlds/{id}", async (string id, HttpContext context, WorldRegistry registry, CancellationToken cancellationToken) =>
        {
            var world = await registry.FindByIdAsync(id, cancellationToken);
            if (world is null)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=30";
            return Results.Ok(new
            {
                id = world.Id,
                name = world.Name,
                version = world.VersionHash,
                generator = world.GeneratorVersion,
                startingScene = world.StartingScene,
                scenes = world.Scenes.Select(scene => new
                {
                    id = scene.Id,
                    name = scene.Name,
                    biome = scene.Biome,
                    intendedArea = scene.IntendedArea is { } area
                        ? new { startX = area.StartX, endX = area.EndX, fadeWidth = area.FadeWidth }
                        : null,
                    // Where players appear; null means column 8 on the highest ground.
                    start = scene.Start is { } start ? new { x = start.X, y = start.Y } : null,
                    // Milestone flags (blue): where defeated players come back once they've reached one.
                    checkpoints = scene.Checkpoints?.Select(checkpoint => new { x = checkpoint.X, y = checkpoint.Y }),
                    // Scene links (#92): named arrival points, and invisible exits that lead to one (by scene and arrival ID).
                    arrivals = scene.Arrivals?.Select(arrival => new { id = arrival.Id, name = arrival.Name, x = arrival.X, y = arrival.Y }),
                    exits = scene.Exits?.Select(exit => new { id = exit.Id, x = exit.X, to = exit.To is { } to ? new { scene = to.Scene, arrival = to.Arrival } : null }),
                    // Characters standing in the scene; their looks are in characters.
                    npcs = scene.Npcs?.Select(npc => new { id = npc.Id, character = npc.Character, layer = npc.Layer, x = npc.X, y = npc.Y, facing = npc.Facing, behavior = npc.Behavior }),
                    // Enemies; how each looks and acts is in the enemy catalog (/api/assets/enemies/catalog.json).
                    enemies = scene.Enemies?.Select(enemy => new { id = enemy.Id, enemy = enemy.Enemy, layer = enemy.Layer, x = enemy.X, y = enemy.Y, facing = enemy.Facing, movement = enemy.Movement, flight = enemy.Flight, respawn = enemy.Respawn }),
                }),
                characters = world.Characters?.Select(character => new { id = character.Id, name = character.Name, definition = character.Definition }),
                chunkWidth = ChunkLayout.Width,
                chunkHeight = ChunkLayout.Height,
                layers = ChunkLayout.Layers.Select(layer => new { name = layer.Name, depth = layer.Depth }),
                chunkUrlTemplate = $"/chunks/{world.VersionHash}/{{scene}}/{{cx}}.json",
            });
        }).AllowAnonymous();

        app.MapGet("/chunks/{version}/{sceneId}/{cx:int}.json", async (
            string version,
            string sceneId,
            int cx,
            HttpContext context,
            WorldRegistry registry,
            IOptions<ChunkStorageOptions> options,
            IAmazonS3 s3,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var world = await registry.FindByVersionAsync(version, cancellationToken);
            var scene = world?.FindScene(sceneId);
            if (world is null || scene is null || Math.Abs((long)cx) > options.Value.MaxAbsChunkX)
            {
                return Results.NotFound();
            }

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var chunk = SceneGenerator.Generate(world, scene, cx);
            var json = ChunkJson.Serialize(chunk, world);
            var generatedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            var bucket = options.Value.BucketName;
            if (!string.IsNullOrWhiteSpace(bucket))
            {
                try
                {
                    using var body = new MemoryStream(json, writable: false);
                    await s3.PutObjectAsync(new PutObjectRequest
                    {
                        BucketName = bucket,
                        Key = $"chunks/{version}/{scene.Id}/{cx}.json",
                        InputStream = body,
                        ContentType = "application/json",
                        Headers = { CacheControl = ImmutableCacheControl },
                    }, cancellationToken);
                }
                catch (AmazonS3Exception exception)
                {
                    // Still serve the chunk; the next cache miss tries to store it again.
                    loggerFactory.CreateLogger("Chunks").LogWarning(exception, "Storing chunk {Version}/{Scene}/{Cx} failed", version, scene.Id, cx);
                }
            }

            context.Response.Headers.CacheControl = ImmutableCacheControl;
            context.Response.Headers["X-Ks-Chunk-Source"] = "generated";
            context.Response.Headers["Server-Timing"] = $"generate;dur={generatedMs:0.0}";
            return Results.Bytes(json, "application/json");
        }).AllowAnonymous();

        var signedIn = app.MapGroup("/api/worlds");

        // Publish (or republish) a saved Studio game. The game is read from the caller's own saves, so
        // only its owner can publish it. Republishing keeps the world's ID and address.
        signedIn.MapPost("/publish", async (
            PublishRequest request,
            IUserContextProvider users,
            AzureBlobProxyService games,
            WorldRegistry registry,
            CancellationToken cancellationToken) =>
        {
            if (!registry.IsConfigured)
            {
                return Results.Problem("Publishing isn't configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            if (string.IsNullOrWhiteSpace(request.GameId))
            {
                return Results.BadRequest(new { message = "gameId is required." });
            }

            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }

            var saved = await games.GetUserGameJsonAsync(user.ScopeKey, request.GameId, cancellationToken);
            var game = saved is null ? null : GameWorldBuilder.Read((saved.Document ?? saved.Game) ?? default);
            if (game is null)
            {
                return Results.NotFound(new { message = "Save the game to the server before publishing it." });
            }

            var worldId = await registry.GetWorldIdForGameAsync(user.ScopeKey, saved!.GameId, cancellationToken)
                ?? GameWorldBuilder.NewWorldId(user.ScopeKey, saved.GameId, game.Name);
            WorldDefinition definition;
            var warnings = new List<string>();
            // Phase 4d: stack stamps the rules place, from the creator's library, copied into the world.
            var stackStamps = await StackStampLibrary.LoadAsync(games, user.ScopeKey, GameWorldBuilder.StackStampIds(game), cancellationToken);
            // Step 6: the looks of the characters placed in the scenes, copied into the world as NPCs.
            var characters = await CharacterLibrary.LoadAsync(games, user.ScopeKey, GameWorldBuilder.CharacterIds(game), cancellationToken);
            try
            {
                definition = GameWorldBuilder.Build(worldId, game, warnings, stackStamps, characters);
            }
            catch (PublishException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }

            var creator = user.DisplayName
                ?? (user.Email is { } email && email.Contains('@') ? email[..email.IndexOf('@')] : null);
            var published = await registry.PublishAsync(definition, user.ScopeKey, creator, saved.GameId, cancellationToken);
            // Anything left out of the world (tiles outside it, custom layers), for Studio to show.
            return Results.Ok(ToStatus(published, warnings));
        });

        // The Scene Editor's preview of generated terrain (Phase 4b): chunks for a scene's current settings,
        // which may not be saved or published yet. Nothing is stored or cached.
        signedIn.MapPost("/preview-chunks", async (
            PreviewRequest request,
            IOptions<ChunkStorageOptions> options,
            IUserContextProvider users,
            AzureBlobProxyService games,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.GameId) || string.IsNullOrWhiteSpace(request.SceneId)
                || request.GameId.Length > 200 || request.SceneId.Length > 200)
            {
                return Results.BadRequest(new { message = "gameId and sceneId are required." });
            }
            var cxs = (request.Cx ?? []).Distinct().ToList();
            if (cxs.Count is 0 or > MaxPreviewChunks || cxs.Any(cx => Math.Abs((long)cx) > options.Value.MaxAbsChunkX))
            {
                return Results.BadRequest(new { message = $"Ask for 1 to {MaxPreviewChunks} chunks within the scene's limits." });
            }

            // Phase 4d: stack stamps come from the signed-in creator's library, as when publishing.
            IReadOnlyDictionary<string, StackStampSource>? stackStamps = null;
            var stampIds = request.Generation is { } generation ? SceneGenerationSettings.StackStampIds(generation) : [];
            if (stampIds.Count > 0)
            {
                StorageUserContext user;
                try
                {
                    user = await users.GetUserContextAsync(cancellationToken);
                }
                catch (UnauthorizedAccessException)
                {
                    return Results.Unauthorized();
                }
                stackStamps = await StackStampLibrary.LoadAsync(games, user.ScopeKey, stampIds, cancellationToken);
            }

            SceneDefinition scene;
            try
            {
                var name = string.IsNullOrWhiteSpace(request.SceneName) ? "Scene" : request.SceneName.Trim();
                scene = GameWorldBuilder.BuildScene(request.GameId, new StudioScene(request.SceneId, name, request.Generation), "preview", name, null, stackStamps);
            }
            catch (PublishException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
            var world = new WorldDefinition("preview", "Preview", SceneGenerator.Version, "experiment-1", scene.Id, [scene]);
            var chunks = cxs.Select(cx => ChunkJson.ToDocument(SceneGenerator.Generate(world, scene, cx), world)).ToList();
            return Results.Ok(new { chunks });
        });
        // Whether a saved game is published, for Studio's Publish dialog.
        signedIn.MapGet("/published-game/{gameId}", async (
            string gameId,
            IUserContextProvider users,
            WorldRegistry registry,
            CancellationToken cancellationToken) =>
        {
            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            var worldId = await registry.GetWorldIdForGameAsync(user.ScopeKey, gameId, cancellationToken);
            var published = worldId is null ? null : await registry.GetPublishedAsync(worldId, cancellationToken);
            return published is null ? Results.NotFound() : Results.Ok(ToStatus(published));
        });

        // What a world remembers about the signed-in player (facts and talk counts from NPC dialogue,
        // and their journal of encounters), so it follows them across devices. Empty before they have any.
        signedIn.MapGet("/{worldId}/memory", async (
            string worldId,
            HttpContext context,
            IUserContextProvider users,
            AzureBlobProxyService storage,
            CancellationToken cancellationToken) =>
        {
            if (!SceneIds.IsValid(worldId))
            {
                return Results.BadRequest(new { message = "That isn't a world ID." });
            }
            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            var stored = await storage.GetUserWorldMemoryAsync(user.ScopeKey, worldId, cancellationToken);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok((stored is { } value ? WorldMemory.Read(value) : null) ?? WorldMemoryDocument.Empty);
        });

        signedIn.MapPut("/{worldId}/memory", async (
            string worldId,
            HttpContext context,
            IUserContextProvider users,
            AzureBlobProxyService storage,
            CancellationToken cancellationToken) =>
        {
            if (!SceneIds.IsValid(worldId))
            {
                return Results.BadRequest(new { message = "That isn't a world ID." });
            }
            if (context.Request.ContentLength is > WorldMemory.MaxBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            JsonElement body;
            try
            {
                using var reader = new StreamReader(context.Request.Body);
                var text = await reader.ReadToEndAsync(cancellationToken);
                if (text.Length > WorldMemory.MaxBytes)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
                using var document = JsonDocument.Parse(text);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "The memory must be JSON." });
            }
            if (WorldMemory.Read(body) is not { } memory)
            {
                return Results.BadRequest(new { message = "The memory must be an object with facts and talked." });
            }
            await storage.SaveUserWorldMemoryAsync(user.ScopeKey, worldId, JsonSerializer.Serialize(memory, MemoryJson), cancellationToken);
            return Results.NoContent();
        });

        // Only where the player stands ({ scene, x, y }), so saving it doesn't send the whole journal.
        signedIn.MapPut("/{worldId}/memory/place", async (
            string worldId,
            HttpContext context,
            IUserContextProvider users,
            AzureBlobProxyService storage,
            CancellationToken cancellationToken) =>
        {
            if (!SceneIds.IsValid(worldId))
            {
                return Results.BadRequest(new { message = "That isn't a world ID." });
            }
            if (context.Request.ContentLength is > 1024)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            WorldPlace? place;
            try
            {
                using var reader = new StreamReader(context.Request.Body);
                var text = await reader.ReadToEndAsync(cancellationToken);
                if (text.Length > 1024)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
                using var document = JsonDocument.Parse(text);
                place = WorldMemory.ReadPlaceOnly(document.RootElement);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "The place must be JSON." });
            }
            if (place is null)
            {
                return Results.BadRequest(new { message = "The place must be { scene, x, y } inside the world." });
            }
            var stored = await storage.GetUserWorldMemoryAsync(user.ScopeKey, worldId, cancellationToken);
            var memory = (stored is { } value ? WorldMemory.Read(value) : null) ?? WorldMemoryDocument.Empty;
            await storage.SaveUserWorldMemoryAsync(user.ScopeKey, worldId, JsonSerializer.Serialize(memory with { Place = place }, MemoryJson), cancellationToken);
            return Results.NoContent();
        });

        signedIn.MapDelete("/{worldId}", async (
            string worldId,
            IUserContextProvider users,
            WorldRegistry registry,
            CancellationToken cancellationToken) =>
        {
            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            return await registry.UnpublishAsync(user.ScopeKey, worldId, cancellationToken) switch
            {
                UnpublishResult.Removed => Results.NoContent(),
                UnpublishResult.NotOwner => Results.Forbid(),
                _ => Results.NotFound(),
            };
        });

        return signedIn;
    }

    private static object ToStatus(PublishedWorld world, IReadOnlyList<string>? warnings = null) => new
    {
        worldId = world.WorldId,
        name = world.Name,
        version = world.Version,
        sceneCount = world.SceneCount,
        publishedAt = world.PublishedAt,
        url = $"/world/{world.WorldId}",
        warnings = warnings ?? [],
    };

    public sealed record PublishRequest(string GameId);

    public sealed record PreviewRequest(string GameId, string SceneId, string? SceneName, System.Text.Json.JsonElement? Generation, List<int>? Cx);

    private static readonly System.Text.Json.JsonSerializerOptions MemoryJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Most chunks one preview request can ask for (about 33 KB each).</summary>
    private const int MaxPreviewChunks = 12;
}
