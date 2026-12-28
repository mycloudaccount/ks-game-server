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
        builder.Services.AddDataProtection(); // Player memory bindings use the configured key ring.
    }

    /// <summary>The saved world's creator pictures, read before a publish or preview (#155 batch 13).</summary>
    private static async Task<object?> PreloadCreatorPictures(HttpContext context, ICreatorPictures creator, string owner, string gameId, CancellationToken ct)
    {
        var saved = await context.RequestServices.GetRequiredService<AzureBlobProxyService>().GetUserGameJsonAsync(owner, gameId, ct);
        return (saved?.Document ?? saved?.Game) is { } save ? await creator.PreloadAsync(owner, save, ct) : null;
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
            return Details(world, world.VersionHash);
        }).AllowAnonymous();

        app.MapGet("/chunks/{version}/{sceneId}/{cx:int}.json", async (
            string version,
            string sceneId,
            int cx,
            HttpContext context,
            WorldRegistry registry,
            IOptions<ChunkStorageOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (registry.Verified is { } verified && Worlds.FindByVersionHash(version) == null)
            {
                if (Math.Abs((long)cx) > options.Value.MaxAbsChunkX) return Results.NotFound();
                var selected = verified.Resolve(version);
                if (selected == null || !selected.Describe((w, _) => w.FindScene(sceneId) != null))
                    return Results.NotFound();
                context.Response.OnCompleted(() => { GC.KeepAlive(selected); return Task.CompletedTask; });
                var bytes = selected.Chunk(sceneId, cx);
                context.Response.Headers.CacheControl = ImmutableCacheControl;
                context.Response.Headers["X-Ks-Chunk-Source"] = "generated";
                return Results.Bytes(bytes, "application/json");
            }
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
            // #155: with the isolated registry injected the chunk cache is not an independent writer. Chunks are still
            // generated and served (the same bytes), but nothing is stored, so no unmanaged writer can touch the bucket.
            if (!string.IsNullOrWhiteSpace(bucket) && registry.Verified == null)
            {
                try
                {
                    using var body = new MemoryStream(json, writable: false);
                    await context.RequestServices.GetRequiredService<IAmazonS3>().PutObjectAsync(new PutObjectRequest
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

        // #155: a published version's pictures and sounds, pinned by the version's assetsHash and verified on every read
        // (the payload must be canonical and hash to the pin; a body must be listed in it and match its hash). Only the
        // isolated registry pins assets; ordinary mode has none. Every read is authorized against the world's current or
        // retained versions, so nothing is cached (no-store) until a CDN policy for revocation is approved.
        IResult Asset(string version, string? bytesHash, WorldRegistry registry, HttpContext context)
        {
            if (registry.Verified is not { } verified || version.Length != 16 || !version.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return Results.NotFound();
            try
            {
                context.Response.Headers.CacheControl = "no-store";
                if (verified.Asset(version, bytesHash) is not { } asset) return Results.NotFound();
                return Results.Bytes(asset.Bytes, asset.Type);
            }
            catch (InvalidDataException)
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers[CatalogOutcomes.Header] = CatalogOutcomes.Integrity;
                return Results.Problem("The published assets failed verification.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
        app.MapGet("/assets/{version}/manifest.json", (string version, WorldRegistry registry, HttpContext context) => Asset(version, null, registry, context)).AllowAnonymous();
        app.MapGet("/assets/{version}/{bytesHash}", (string version, string bytesHash, WorldRegistry registry, HttpContext context) => Asset(version, bytesHash, registry, context)).AllowAnonymous();
        var signedIn = app.MapGroup("/api/worlds");

        // Publish (or republish) a saved Studio game. The game is read from the caller's own saves, so
        // only its owner can publish it. Republishing keeps the world's ID and address.
        signedIn.MapPost("/publish", async (
            PublishRequest request,
            IUserContextProvider users,
            HttpContext context,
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

            if (registry.Verified is { } verified)
            {
                if (string.IsNullOrEmpty(request.PlacementTicket)) return Results.Conflict();
                if (string.IsNullOrWhiteSpace(request.OperationId) || request.OperationId.Length > 128)
                    return Results.BadRequest(new { message = "A stable publish operation ID is required." });
                // Creator pictures are read now, asynchronously, so the synchronous publish below never waits on storage.
                // The curated release's pinned files too (#155 deployment prep), loaded once per instance.
                if (verified.Media is ICuratedPreload curated) await curated.PreloadAsync(cancellationToken);
                if (verified.Creator is { } creatorPictures)
                    CreatorPreloadScope.Current.Value = await PreloadCreatorPictures(context, creatorPictures, user.ScopeKey, request.GameId, cancellationToken);
                try
                {
                    var record = verified.Publish(user.ScopeKey, request.GameId, user.DisplayName,
                        request.PlacementTicket, cancellationToken, request.OperationId, out var publishWarnings);
                    return Results.Ok(ToStatus(record, publishWarnings));
                }
                catch (PublishException exception)
                {
                    // Every problem (blocked placements, refused pictures and sounds) in one message, nothing committed.
                    return Results.BadRequest(new { message = exception.Message });
                }
            }
            var games = context.RequestServices.GetRequiredService<AzureBlobProxyService>();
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
            WorldRegistry registry,
            IOptions<ChunkStorageOptions> options,
            IUserContextProvider users,
            HttpContext context,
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

            if (registry.Verified is { } verified)
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var owner = await users.GetUserContextAsync(cancellationToken);
                if (request.Generation != null) return Results.BadRequest(new { message = "Preview unsaved settings through a full world draft." });
                if (verified.Media is ICuratedPreload curated) await curated.PreloadAsync(cancellationToken);
                if (verified.Creator is { } creatorPictures)
                    CreatorPreloadScope.Current.Value = await PreloadCreatorPictures(context, creatorPictures, owner.ScopeKey, request.GameId, cancellationToken);
                var preview = request.DraftToken is { } token
                    ? verified.Open(owner.ScopeKey, request.GameId, token, request.EditEpoch, cancellationToken)
                    : verified.Prepare(verified.Index(), owner.ScopeKey, request.GameId, cancellationToken);
                int index = Array.IndexOf(preview.StudioIds, request.SceneId);
                if (index < 0) return Results.NotFound();
                var selected = preview.Revision;
                context.Response.OnCompleted(() => { GC.KeepAlive(selected); return Task.CompletedTask; });
                var documents = cxs.Select(x => ChunkJson.Deserialize(selected.Chunk(preview.SceneIds[index], x))).ToList();
                if (request.DraftToken != null)
                    return Results.Ok(new { chunks = documents, request.EditEpoch, selected.Issues, preview.Warnings });
                return Results.Ok(new { chunks = documents, placementTicket = preview.Ticket, selected.Issues, preview.Warnings });
            }
            var games = context.RequestServices.GetRequiredService<AzureBlobProxyService>();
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

        signedIn.MapPlayerMemory((context, owner, world) =>
            context.RequestServices.GetRequiredService<AzureBlobProxyService>().PlayerMemoryBlob(owner, world));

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

    internal static IResult Details(WorldDefinition world, string version) => WithAssets(world, version, new
        {
            id = world.Id,
            name = world.Name,
            version = version,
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
            chunkUrlTemplate = $"/chunks/{version}/{{scene}}/{{cx}}.json",
        });

    /// <summary>
    /// The details as before for a world that pins no assets (byte-identical); a world that does also gets assetsHash and
    /// the version-addressed manifest URL, so Explorer can read and verify its pictures and sounds.
    /// </summary>
    private static IResult WithAssets<T>(WorldDefinition world, string version, T details)
    {
        if (world.AssetsHash is null && world.StoryScreens is null && world.Effects is null && world.Scenes.All(s => s.Milestones is null)) return Results.Ok(details);
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var node = System.Text.Json.JsonSerializer.SerializeToNode(details, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.AsObject();
        // #166: the published Story Screens and each scene's milestones, exactly as in the version (nulls left out).
        if (world.Effects is { } effects) node["effects"] = System.Text.Json.Nodes.JsonNode.Parse(effects.Text);
        if (world.StoryScreens is { } screens) node["storyScreens"] = System.Text.Json.Nodes.JsonNode.Parse(StoryScreensText.Of(screens));
        for (var i = 0; i < world.Scenes.Count; i++)
            if (world.Scenes[i].Milestones is { } milestones) node["scenes"]![i]!["milestones"] = System.Text.Json.JsonSerializer.SerializeToNode(milestones, web);
        if (world.AssetsHash is { } assetsHash)
        {
            node["assetsHash"] = assetsHash;
            node["assetsUrl"] = $"/assets/{version}/manifest.json";
        }
        return Results.Ok(node);
    }

    internal static object ToStatus(PublishedWorld world, IReadOnlyList<string>? warnings = null) => new
    {
        worldId = world.WorldId,
        name = world.Name,
        version = world.Version,
        sceneCount = world.SceneCount,
        publishedAt = world.PublishedAt,
        url = $"/world/{world.WorldId}",
        warnings = warnings ?? [],
    };

    public sealed record PublishRequest(string GameId, string? PlacementTicket = null, string? OperationId = null);

    public sealed record PreviewRequest(string GameId, string SceneId, string? SceneName, System.Text.Json.JsonElement? Generation, List<int>? Cx, string? DraftToken = null, long? EditEpoch = null);

    /// <summary>Most chunks one preview request can ask for (about 33 KB each).</summary>
    private const int MaxPreviewChunks = 12;
}
