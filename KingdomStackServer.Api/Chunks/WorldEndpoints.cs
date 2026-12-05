using Amazon.S3;
using Amazon.S3.Model;
using KingdomStack.World;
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
/// Architecture section 5.2. CloudFront serves /chunks/* from the chunks bucket and falls back to
/// this API when a chunk doesn't exist yet. The API generates it in C#, stores it (it never changes),
/// and returns it. Public worlds' chunks need no sign-in, so CloudFront can cache them for everyone.
/// </summary>
public static class WorldEndpoints
{
    /// <summary>Chunks never change: the URL holds the world version hash.</summary>
    private const string ImmutableCacheControl = "public, max-age=31536000, immutable";

    public static void AddWorlds(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<ChunkStorageOptions>(builder.Configuration.GetSection(ChunkStorageOptions.SectionName));
    }

    public static void MapWorldEndpoints(this WebApplication app)
    {
        // The world browser at / (architecture D13, flow 5.4). Public. Phase 3 replaces the built-in
        // list with worlds published from Studio.
        app.MapGet("/api/worlds", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "public, max-age=60";
            return Results.Ok(new
            {
                worlds = Worlds.All.Select(world => new
                {
                    id = world.Id,
                    name = world.Name,
                    creator = (string?)null,
                    version = world.VersionHash,
                    sceneCount = world.Scenes.Count,
                    startingScene = world.StartingScene,
                    publishedAt = (string?)null,
                }),
            });
        }).AllowAnonymous();

        app.MapGet("/api/worlds/{id}", (string id, HttpContext context) =>
        {
            var world = Worlds.FindById(id);
            if (world is null)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=60";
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
                }),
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
            IOptions<ChunkStorageOptions> options,
            IAmazonS3 s3,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var world = Worlds.FindByVersionHash(version);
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
    }
}
