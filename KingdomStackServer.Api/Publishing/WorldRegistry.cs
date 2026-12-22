using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using KingdomStack.World;
using Microsoft.Extensions.Options;

namespace KingdomStackServer.Api.Publishing;

/// <summary>Where published worlds are stored. On AWS the CDK stack sets Worlds__BucketName (the data bucket).</summary>
public sealed class WorldRegistryOptions
{
    public const string SectionName = "Worlds";

    /// <summary>S3 bucket for world records. Empty: only the built-in worlds exist.</summary>
    public string BucketName { get; set; } = string.Empty;

    public string Prefix { get; set; } = "worlds";
}

/// <summary>A published world, as listed by the world browser. OwnerKey is never sent to clients.</summary>
public sealed record PublishedWorld(
    string WorldId,
    string Name,
    string? CreatorName,
    string OwnerKey,
    string GameId,
    string Version,
    int SceneCount,
    string StartingScene,
    DateTimeOffset PublishedAt);

/// <summary>
/// Published worlds (architecture section 4, flow 5.4) in S3:
///   {prefix}/published/{worldId}.json      the current published record (the world browser's list)
///   {prefix}/versions/{versionHash}.json   world definitions; never changed once written, so chunk
///                                          URLs that name a version always mean the same terrain
///   {prefix}/games/{ownerKey}/{gameId}.json  which world a game publishes to, so republishing keeps
///                                          the same world ID and address
/// The built-in worlds (KingdomStack.World.Worlds) are always available too.
/// </summary>
public sealed class WorldRegistry(IAmazonS3 s3, IOptions<WorldRegistryOptions> options, ILogger<WorldRegistry> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ListCacheDuration = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, WorldDefinition> _versions = new(StringComparer.Ordinal);
    private (DateTimeOffset At, IReadOnlyList<PublishedWorld> Worlds)? _listCache;

    internal ConditionalRegistry? Verified { get; init; }
    public bool IsConfigured => Verified != null || !string.IsNullOrWhiteSpace(options.Value.BucketName);

    private string Bucket => options.Value.BucketName;
    private string Key(string path) => $"{options.Value.Prefix.TrimEnd('/')}/{path}";

    /// <summary>Every published world, newest first. Cached for 30 seconds per Lambda instance.</summary>
    public async Task<IReadOnlyList<PublishedWorld>> ListAsync(CancellationToken cancellationToken)
    {
        if (Verified != null) return Verified.Index().Heads.Values.OrderByDescending(h => h.PublishedAt).ToList();
        if (!IsConfigured)
        {
            return [];
        }
        if (_listCache is { } cache && DateTimeOffset.UtcNow - cache.At < ListCacheDuration)
        {
            return cache.Worlds;
        }

        var worlds = new List<PublishedWorld>();
        string? continuation = null;
        do
        {
            var page = await s3.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = Bucket,
                Prefix = Key("published/"),
                ContinuationToken = continuation,
            }, cancellationToken);
            foreach (var item in page.S3Objects ?? [])
            {
                if (await ReadAsync<PublishedWorld>(item.Key, cancellationToken) is { } world)
                {
                    worlds.Add(world);
                }
            }
            continuation = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (continuation is not null);

        var sorted = worlds.OrderByDescending(world => world.PublishedAt).ToList();
        _listCache = (DateTimeOffset.UtcNow, sorted);
        return sorted;
    }

    public Task<PublishedWorld?> GetPublishedAsync(string worldId, CancellationToken cancellationToken) =>
        Verified != null ? Task.FromResult(Verified.Index().Heads.GetValueOrDefault(worldId)) :
        IsConfigured && IsWorldId(worldId)
            ? ReadAsync<PublishedWorld>(Key($"published/{worldId}.json"), cancellationToken)
            : Task.FromResult<PublishedWorld?>(null);

    /// <summary>A built-in world, or the current version of a published one.</summary>
    public async Task<WorldDefinition?> FindByIdAsync(string worldId, CancellationToken cancellationToken)
    {
        if (Worlds.FindById(worldId) is { } builtIn)
        {
            return builtIn;
        }
        var published = await GetPublishedAsync(worldId, cancellationToken);
        return published is null ? null : await FindByVersionAsync(published.Version, cancellationToken);
    }

    /// <summary>Any version ever published, so chunk URLs keep working after a republish.</summary>
    public async Task<WorldDefinition?> FindByVersionAsync(string version, CancellationToken cancellationToken)
    {
        if (Worlds.FindByVersionHash(version) is { } builtIn)
        {
            return builtIn;
        }
        if (!IsConfigured || !IsVersionHash(version))
        {
            return null;
        }
        if (Verified != null) return Verified.Resolve(version)?.Describe((world, _) => world);
        if (_versions.TryGetValue(version, out var cached))
        {
            return cached;
        }
        var definition = await ReadAsync<WorldDefinition>(Key($"versions/{version}.json"), cancellationToken);
        if (definition is null)
        {
            return null;
        }
        if (definition.VersionHash != version)
        {
            logger.LogError("World version {Version} doesn't match its stored definition ({Actual})", version, definition.VersionHash);
            return null;
        }
        _versions[version] = definition;
        return definition;
    }

    /// <summary>The world a game publishes to, if it has been published before.</summary>
    public async Task<string?> GetWorldIdForGameAsync(string ownerKey, string gameId, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            return null;
        }
        if (Verified != null)
            return Verified.Index().Games.GetValueOrDefault(PublicationIndex.Id(ownerKey, "game", gameId))?.World;
        var mapping = await ReadAsync<GameWorldLink>(Key($"games/{ownerKey}/{gameId}.json"), cancellationToken);
        return mapping?.WorldId;
    }

    /// <summary>Stores a new version (if it's new), then points the published record and game link at it.</summary>
    public async Task<PublishedWorld> PublishAsync(
        WorldDefinition definition,
        string ownerKey,
        string? creatorName,
        string gameId,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Publishing isn't configured (Worlds:BucketName).");
        }
        if (Verified != null) throw new InvalidOperationException("A verified preview is required.");
        var version = definition.VersionHash;
        var versionKey = Key($"versions/{version}.json");
        if (await ReadAsync<WorldDefinition>(versionKey, cancellationToken) is null)
        {
            await WriteAsync(versionKey, definition, cancellationToken);
        }
        _versions[version] = definition;

        var published = new PublishedWorld(
            definition.Id,
            definition.Name,
            creatorName,
            ownerKey,
            gameId,
            version,
            definition.Scenes.Count,
            definition.StartingScene,
            DateTimeOffset.UtcNow);
        await WriteAsync(Key($"published/{definition.Id}.json"), published, cancellationToken);
        await WriteAsync(Key($"games/{ownerKey}/{gameId}.json"), new GameWorldLink(definition.Id), cancellationToken);
        _listCache = null;
        return published;
    }

    /// <summary>Removes a world from the browser. Its versions stay, so nothing already cached breaks.</summary>
    public async Task<UnpublishResult> UnpublishAsync(string ownerKey, string worldId, CancellationToken cancellationToken)
    {
        if (Verified != null) return Verified.Unpublish(ownerKey, worldId, cancellationToken);
        var published = await GetPublishedAsync(worldId, cancellationToken);
        if (published is null)
        {
            return UnpublishResult.NotFound;
        }
        if (!string.Equals(published.OwnerKey, ownerKey, StringComparison.Ordinal))
        {
            return UnpublishResult.NotOwner;
        }
        await s3.DeleteObjectAsync(Bucket, Key($"published/{worldId}.json"), cancellationToken);
        _listCache = null;
        return UnpublishResult.Removed;
    }

    public static bool IsWorldId(string value) => SceneIds.IsValid(value);

    private static bool IsVersionHash(string value) =>
        value.Length == 16 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task<T?> ReadAsync<T>(string key, CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var response = await s3.GetObjectAsync(Bucket, key, cancellationToken);
            return await JsonSerializer.DeserializeAsync<T>(response.ResponseStream, Json, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    private async Task WriteAsync<T>(string key, T value, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(value, Json), writable: false);
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = key,
            InputStream = body,
            ContentType = "application/json",
        }, cancellationToken);
    }

    private sealed record GameWorldLink(string WorldId);
}

public enum UnpublishResult
{
    Removed,
    NotFound,
    NotOwner,
}
