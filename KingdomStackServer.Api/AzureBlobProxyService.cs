using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KingdomStackServer.Api;

public partial class AzureBlobProxyService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string StoredFormatCanonical = "canonical";
    private const string StoredFormatLegacy = "legacy";
    private const string StoredSchemaKsGame = "ks.game";
    private const string ParticleEffectTypeFootTrail = "footTrail";
    private const string ParticleEffectTypeLandingImpact = "landingImpact";
    private static readonly Regex InvalidGameIdCharacters = new("[^a-zA-Z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex InvalidCharacterIdCharacters = new("[^a-zA-Z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex InvalidStackStampIdCharacters = new("[^a-zA-Z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex InvalidParticleEffectIdCharacters = new("[^a-zA-Z0-9._-]+", RegexOptions.Compiled);
    private readonly AzureBlobProxyOptions _options;
    private readonly ILogger<AzureBlobProxyService> _logger;
    private readonly IUserContextProvider _userContextProvider;
    private readonly IBlobStore _assetsStore;
    private readonly IBlobStore _userGamesStore;
    private readonly IBlobStore _userPreferencesStore;
    private readonly IBlobStore _clientMessagesStore;
    private readonly IBlobStore _stackStampsStore;
    private readonly IBlobStore _particleEffectsStore;

    private readonly Publishing.WorldRegistry? registry;
    // #155: set only by an explicit test-host composition. Null in ordinary start-up, so every game path below is legacy.
    private readonly Publishing.CatalogSources? catalogSources;

    // Fail closed in the isolated registry. A legacy write would bypass its source fences.
    private void RequireLegacyWriter()
    {
        if (registry?.Verified != null) throw new Publishing.PublicationConflict();
    }

    public AzureBlobProxyService(
        IOptions<AzureBlobProxyOptions> options,
        ILogger<AzureBlobProxyService> logger,
        BlobStoreFactory blobStoreFactory,
        IUserContextProvider userContextProvider,
        Publishing.WorldRegistry? registry = null,
        Publishing.CatalogSources? catalogSources = null)
    {
        this.registry = registry;
        this.catalogSources = catalogSources;
        _options = options.Value;
        _logger = logger;
        _userContextProvider = userContextProvider;
        _assetsStore = blobStoreFactory.Create(_options.StorageBaseUrl, nameof(_options.StorageBaseUrl));
        _userGamesStore = blobStoreFactory.Create(
            string.IsNullOrWhiteSpace(_options.UserGamesStorageBaseUrl) ? _options.StorageBaseUrl : _options.UserGamesStorageBaseUrl,
            nameof(_options.UserGamesStorageBaseUrl));
        _userPreferencesStore = blobStoreFactory.Create(
            string.IsNullOrWhiteSpace(_options.UserPreferencesStorageBaseUrl) ? _options.StorageBaseUrl : _options.UserPreferencesStorageBaseUrl,
            nameof(_options.UserPreferencesStorageBaseUrl));
        _clientMessagesStore = blobStoreFactory.Create(
            string.IsNullOrWhiteSpace(_options.ClientMessagesStorageBaseUrl) ? _options.StorageBaseUrl : _options.ClientMessagesStorageBaseUrl,
            nameof(_options.ClientMessagesStorageBaseUrl));
        _stackStampsStore = blobStoreFactory.Create(
            string.IsNullOrWhiteSpace(_options.StackStampsStorageBaseUrl) ? _options.StorageBaseUrl : _options.StackStampsStorageBaseUrl,
            nameof(_options.StackStampsStorageBaseUrl));
        _particleEffectsStore = blobStoreFactory.Create(
            string.IsNullOrWhiteSpace(_options.ParticleEffectsStorageBaseUrl) ? _options.StorageBaseUrl : _options.ParticleEffectsStorageBaseUrl,
            nameof(_options.ParticleEffectsStorageBaseUrl));
    }

    public async Task<string> GetTilesManifestAsync(CancellationToken cancellationToken)
    {
        var blob = await _assetsStore.DownloadAsync(BuildBlobName(_options.TilesPrefix, "tiles.json"), cancellationToken);

        return blob?.Content.ToString()
            ?? throw new FileNotFoundException("tiles.json was not found in blob storage.");
    }

    public async Task<TileManifest> GetTileManifestModelAsync(CancellationToken cancellationToken)
    {
        var manifestJson = await GetTilesManifestAsync(cancellationToken);
        var manifest = JsonSerializer.Deserialize<TileManifest>(manifestJson, JsonOptions);

        if (manifest is null)
        {
            throw new InvalidOperationException("tiles.json could not be parsed.");
        }

        return manifest;
    }

    public async Task<AzureBlobContent?> GetTileAssetAsync(
        string blobPath,
        CancellationToken cancellationToken)
        => await GetAssetAsync(_options.TilesPrefix, blobPath, cancellationToken);



    public async Task<AzureBlobContent?> GetCharacterSourcePackAssetAsync(
        string blobPath,
        CancellationToken cancellationToken)
        => await GetAssetAsync(_options.CharacterSourcePacksPrefix, blobPath, cancellationToken);

    /// <summary>A shared enemy file: the catalog (catalog.json) or an enemy's model (for example imp/imp.glb).</summary>
    public async Task<AzureBlobContent?> GetEnemyAssetAsync(
        string blobPath,
        CancellationToken cancellationToken)
        => await GetAssetAsync(_options.EnemiesPrefix, blobPath, cancellationToken);

    public async Task<AzureBlobContent?> GetSoundAssetAsync(
        string blobPath,
        CancellationToken cancellationToken)
        => await GetAssetAsync(_options.SoundsPrefix, blobPath, cancellationToken);

    public async Task<AzureBlobContent?> GetUserGameAssetAsync(
        string scopeKey,
        string blobPath,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog)
        {
            if (await catalog.ReadAsync(scopeKey, blobPath, cancellationToken) is not { } found) return null;
            return new AzureBlobContent
            {
                Content = new MemoryStream(found.Data, writable: false),
                ContentType = found.Entry.ContentType,
                ContentLength = found.Data.Length,
                ETag = $"\"{found.Entry.Revision}\"",
                LastModified = found.Entry.Modified
            };
        }
        return await GetAssetAsync(
            _userGamesStore,
            BuildUserGamesRootPrefix(scopeKey),
            blobPath,
            cancellationToken);
    }

    public async Task<AzureBlobContent?> GetAssetAsync(
        string prefix,
        string blobPath,
        CancellationToken cancellationToken)
        => await GetAssetAsync(_assetsStore, prefix, blobPath, cancellationToken);

    private async Task<AzureBlobContent?> GetAssetAsync(
        IBlobStore store,
        string prefix,
        string blobPath,
        CancellationToken cancellationToken)
    {
        var blobName = BuildBlobName(prefix, blobPath);
        var blob = await store.OpenReadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        if (_options.RedirectToStorageAboveBytes is { } limit && blob.Properties.ContentLength > limit)
        {
            var url = await store.GetReadUrlAsync(blobName, TimeSpan.FromMinutes(5), cancellationToken);
            if (url is not null)
            {
                await blob.Content.DisposeAsync();
                return new AzureBlobContent
                {
                    Content = new BlobRedirectStream(url),
                    ContentType = blob.Properties.ContentType ?? "application/octet-stream"
                };
            }
        }

        return new AzureBlobContent
        {
            Content = blob.Content,
            ContentType = blob.Properties.ContentType ?? "application/octet-stream",
            ContentLength = blob.Properties.ContentLength,
            ETag = blob.Properties.ETag,
            LastModified = blob.Properties.LastModified
        };
    }

    public async Task<IReadOnlyList<TileAssetListItem>> ListTileAssetsAsync(
        string? prefix,
        CancellationToken cancellationToken)
        => await ListAssetsAsync(_options.TilesPrefix, prefix, cancellationToken);



    public async Task<IReadOnlyList<TileAssetListItem>> ListCharacterSourcePackAssetsAsync(
        string? prefix,
        CancellationToken cancellationToken)
        => await ListAssetsAsync(_options.CharacterSourcePacksPrefix, prefix, cancellationToken);

    public async Task<IReadOnlyList<TileAssetListItem>> ListSoundAssetsAsync(
        string? prefix,
        CancellationToken cancellationToken)
        => await ListAssetsAsync(_options.SoundsPrefix, prefix, cancellationToken);

    public async Task<IReadOnlyList<TileAssetListItem>> ListAssetsAsync(
        string rootPrefix,
        string? prefix,
        CancellationToken cancellationToken)
    {
        var items = new List<TileAssetListItem>();
        var requestedPrefix = BuildBlobName(rootPrefix, prefix);

        await foreach (var blobItem in _assetsStore.ListAllAsync(requestedPrefix, includeMetadata: false, cancellationToken))
        {
            var relativeName = TrimPrefix(rootPrefix, blobItem.Name);
            if (string.IsNullOrWhiteSpace(relativeName))
            {
                continue;
            }

            items.Add(new TileAssetListItem(
                relativeName,
                blobItem.ContentLength,
                blobItem.LastModified));
        }

        return items;
    }

    public async Task<BlobUploadResult> UploadUserGameAsync(
        string scopeKey,
        string blobPath,
        Stream content,
        string contentType,
        CancellationToken cancellationToken,
        string? studioFields = null)
    {
        if (catalogSources is { } catalog)
            return await UploadUserGameToCatalogAsync(catalog, scopeKey, blobPath, content, contentType, cancellationToken);
        RequireLegacyWriter();
        var normalizedBlobPath = NormalizeBlobPath(blobPath);
        var blobName = BuildBlobName(BuildUserGamesRootPrefix(scopeKey), normalizedBlobPath);
        var options = new BlobWriteOptions(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        StoredBlobProperties properties;
        if (Publishing.CatalogSources.IsSavePath(normalizedBlobPath) && !Publishing.StudioFields.DeclaresAll(studioFields))
        {
            // A raw upload over a save is a world write too: the same field guard, bounded like a save.
            var next = await Publishing.CatalogSources.ReadBoundedAsync(content, cancellationToken);
            properties = await Publishing.StudioFields.GuardedUploadAsync(_userGamesStore, blobName, next, options, studioFields, cancellationToken);
        }
        else properties = await _userGamesStore.UploadAsync(blobName, content, options, cancellationToken);

        return new BlobUploadResult(
            normalizedBlobPath,
            _userGamesStore.GetUri(blobName),
            properties.ETag,
            properties.ContentLength,
            properties.LastModified);
    }

    public async Task<IReadOnlyList<UserGameMetadataResponse>> ListUserGameAssetsAsync(
        string scopeKey,
        string? prefix,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog)
        {
            // Same fields and defaults the legacy listing derives from object metadata.
            return (await catalog.ListAsync(scopeKey, prefix, cancellationToken))
                .Select(entry =>
                {
                    var defaultGameId = Path.GetFileNameWithoutExtension(Path.GetFileName(entry.Path));
                    return new UserGameMetadataResponse(
                        string.IsNullOrWhiteSpace(entry.GameId) ? defaultGameId : entry.GameId,
                        string.IsNullOrWhiteSpace(entry.Name) ? defaultGameId : entry.Name,
                        entry.Path,
                        string.Empty,
                        string.Empty,
                        entry.Created,
                        entry.Modified,
                        entry.Length,
                        entry.Format,
                        entry.Schema,
                        entry.SchemaVersion);
                })
                .OrderByDescending(item => item.LastModified)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        var userRootPrefix = BuildUserGamesRootPrefix(scopeKey);
        var requestedPrefix = BuildBlobName(userRootPrefix, prefix);
        var items = new List<UserGameMetadataResponse>();

        await foreach (var blobItem in _userGamesStore.ListAllAsync(requestedPrefix, includeMetadata: true, cancellationToken))
        {
            var relativeBlobPath = TrimPrefix(userRootPrefix, blobItem.Name);
            if (string.IsNullOrWhiteSpace(relativeBlobPath))
            {
                continue;
            }

            var fileName = Path.GetFileName(relativeBlobPath);
            var defaultGameId = Path.GetFileNameWithoutExtension(fileName);
            blobItem.Metadata.TryGetValue("gameid", out var gameId);
            blobItem.Metadata.TryGetValue("name", out var name);
            blobItem.Metadata.TryGetValue("format", out var storedFormat);
            blobItem.Metadata.TryGetValue("schema", out var storedSchema);
            blobItem.Metadata.TryGetValue("schemaversion", out var storedVersionRaw);
            var storedVersion = TryParseNullableInt(storedVersionRaw);

            items.Add(new UserGameMetadataResponse(
                string.IsNullOrWhiteSpace(gameId) ? defaultGameId : gameId,
                string.IsNullOrWhiteSpace(name) ? defaultGameId : name,
                relativeBlobPath,
                string.Empty,
                string.Empty,
                blobItem.CreatedOn,
                blobItem.LastModified,
                blobItem.ContentLength,
                string.IsNullOrWhiteSpace(storedFormat) ? null : storedFormat,
                string.IsNullOrWhiteSpace(storedSchema) ? null : storedSchema,
                storedVersion));
        }

        return items
            .OrderByDescending(item => item.LastModified)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Whether this composition can move a game atomically (catalog mode only).</summary>
    public bool SupportsAtomicMove => catalogSources is not null;

    /// <summary>
    /// Moves or copies a save to another game id in one catalog transaction (see CatalogSources.MoveAsync). Catalog mode
    /// only; the legacy store has no atomic move.
    /// </summary>
    public async Task<UserGameSaveResult> MoveUserGameJsonAsync(
        string scopeKey,
        string fromGameId,
        string toGameId,
        string name,
        string jsonContent,
        string storedFormat,
        string? storedSchema,
        int? storedVersion,
        bool keepSource,
        CancellationToken cancellationToken)
    {
        if (catalogSources is not { } catalog) throw new NotSupportedException("Moving a game needs the catalog store.");
        var from = NormalizeGameId(fromGameId);
        var id = NormalizeGameId(toGameId);
        var moved = await catalog.MoveAsync(scopeKey, $"{from}.json", new Publishing.GameWrite(
            $"{id}.json", System.Text.Encoding.UTF8.GetBytes(jsonContent), "application/json",
            id, name, storedFormat, storedSchema, storedVersion), keepSource, cancellationToken);
        return new UserGameSaveResult(id, name, moved.Path, _userGamesStore.GetUri(BuildBlobName(BuildUserGamesRootPrefix(scopeKey), moved.Path)),
            moved.Created, moved.Modified, moved.Length);
    }

    public async Task<UserGameSaveResult> SaveUserGameJsonAsync(        string scopeKey,
        string gameId,
        string name,
        string jsonContent,
        string storedFormat,
        string? storedSchema,
        int? storedVersion,
        CancellationToken cancellationToken,
        string? studioFields = null)
    {
        if (catalogSources is { } catalog)
        {
            var id = NormalizeGameId(gameId);
            var saved = await catalog.WriteAsync(scopeKey, new Publishing.GameWrite(
                $"{id}.json", System.Text.Encoding.UTF8.GetBytes(jsonContent), "application/json",
                id, name, storedFormat, storedSchema, storedVersion), cancellationToken);
            return new UserGameSaveResult(id, name, saved.Path, _userGamesStore.GetUri(BuildBlobName(BuildUserGamesRootPrefix(scopeKey), saved.Path)),
                saved.Created, saved.Modified, saved.Length);
        }
        RequireLegacyWriter();
        var normalizedGameId = NormalizeGameId(gameId);
        var relativeBlobPath = $"{normalizedGameId}.json";
        var blobName = BuildBlobName(BuildUserGamesRootPrefix(scopeKey), relativeBlobPath);
        var metadata = BuildGameBlobMetadata(
            normalizedGameId,
            name,
            storedFormat,
            storedSchema,
            storedVersion);

        try
        {
            _logger.LogInformation(
                "Saving user game to blob storage. ScopeKey={ScopeKey}, GameId={GameId}, BlobName={BlobName}, Container={ContainerUri}, StoredFormat={StoredFormat}, StoredSchema={StoredSchema}, StoredVersion={StoredVersion}",
                scopeKey,
                normalizedGameId,
                blobName,
                _userGamesStore.Location,
                storedFormat,
                storedSchema,
                storedVersion);

            // Old Studios can't drop Effects or Story Screens (StudioFields); a current Studio writes as before.
            var properties = await Publishing.StudioFields.GuardedUploadAsync(
                _userGamesStore,
                blobName,
                System.Text.Encoding.UTF8.GetBytes(jsonContent),
                new BlobWriteOptions("application/json", metadata),
                studioFields,
                cancellationToken);

            return new UserGameSaveResult(
                normalizedGameId,
                name,
                relativeBlobPath,
                _userGamesStore.GetUri(blobName),
                properties.CreatedOn,
                properties.LastModified,
                properties.ContentLength);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not Publishing.CatalogRefused)
        {
            _logger.LogError(
                ex,
                "Failed to save user game blob. ScopeKey={ScopeKey}, GameId={GameId}, BlobName={BlobName}, Container={ContainerUri}",
                scopeKey,
                normalizedGameId,
                blobName,
                _userGamesStore.Location);
            throw;
        }
    }

    public async Task<UserPreferencesSaveResult> SaveUserPreferencesJsonAsync(
        string scopeKey,
        string jsonContent,
        CancellationToken cancellationToken)
    {
        var relativeBlobPath = "preferences.json";
        var blobName = BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), relativeBlobPath);
        var properties = await _userPreferencesStore.UploadAsync(
            blobName,
            jsonContent,
            new BlobWriteOptions("application/json"),
            cancellationToken);

        return new UserPreferencesSaveResult(
            relativeBlobPath,
            _userPreferencesStore.GetUri(blobName),
            properties.CreatedOn,
            properties.LastModified,
            properties.ContentLength);
    }

    public async Task<UserPreferencesContentResponse?> GetUserPreferencesJsonAsync(
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var relativeBlobPath = "preferences.json";
        var blobName = BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), relativeBlobPath);
        var blob = await _userPreferencesStore.DownloadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(blob.Content.ToString());

        return new UserPreferencesContentResponse(
            relativeBlobPath,
            blob.Properties.ContentLength,
            blob.Properties.CreatedOn,
            blob.Properties.LastModified,
            document.RootElement.Clone());
    }

    internal (IBlobStore Store, string Path) PlayerMemoryBlob(string scopeKey, string worldId)
        => (_userPreferencesStore, BuildUserWorldMemoryBlobName(scopeKey, worldId));

    /// <summary>One file per world, next to the player's preferences. worldId is a checked world ID.</summary>
    private string BuildUserWorldMemoryBlobName(string scopeKey, string worldId)
        => BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), $"world-memory/{worldId}.json");

    public async Task<bool> DeleteUserPreferencesAsync(
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var relativeBlobPath = "preferences.json";
        var blobName = BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), relativeBlobPath);
        return await _userPreferencesStore.DeleteIfExistsAsync(blobName, cancellationToken);
    }

    public async Task<ClientMessagesResponse> GetClientMessagesAsync(
        StorageUserContext userContext,
        CancellationToken cancellationToken)
    {
        var document = await GetClientMessagesDocumentAsync(cancellationToken);
        var state = await GetClientMessagesStateAsync(userContext.ScopeKey, cancellationToken);
        var messages = document.Messages
            .Where(message => MessageMatchesUser(message, userContext))
            .Select(message =>
            {
                state.TryGetValue(message.Id, out var userState);
                return message with
                {
                    Read = userState?.ReadAt is not null,
                    Dismissed = userState?.DismissedAt is not null,
                    ReadAt = userState?.ReadAt,
                    DismissedAt = userState?.DismissedAt
                };
            })
            .ToArray();

        return document with { Messages = messages };
    }

    public async Task MarkClientMessageReadAsync(
        string scopeKey,
        string messageId,
        CancellationToken cancellationToken)
    {
        await UpdateClientMessageStateAsync(
            scopeKey,
            messageId,
            readAt: DateTimeOffset.UtcNow,
            dismissedAt: null,
            markDismissed: false,
            cancellationToken);
    }

    public async Task DismissClientMessageAsync(
        string scopeKey,
        string messageId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await UpdateClientMessageStateAsync(
            scopeKey,
            messageId,
            readAt: now,
            dismissedAt: now,
            markDismissed: true,
            cancellationToken);
    }

    public async Task MarkAllClientMessagesReadAsync(
        StorageUserContext userContext,
        CancellationToken cancellationToken)
    {
        var document = await GetClientMessagesDocumentAsync(cancellationToken);
        var state = await GetClientMessagesStateAsync(userContext.ScopeKey, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        foreach (var message in document.Messages.Where(message => MessageMatchesUser(message, userContext)))
        {
            state.TryGetValue(message.Id, out var existingState);
            state[message.Id] = new ClientMessageUserState(
                existingState?.ReadAt ?? now,
                existingState?.DismissedAt);
        }

        await SaveClientMessagesStateAsync(userContext.ScopeKey, state, cancellationToken);
    }

    public async Task<UserGameContentResponse?> GetUserGameJsonAsync(
        string scopeKey,
        string gameId,
        CancellationToken cancellationToken)
    {
        var normalizedGameId = NormalizeGameId(gameId);
        var relativeBlobPath = $"{normalizedGameId}.json";
        string text;
        long contentLength;
        DateTimeOffset? createdOn;
        DateTimeOffset lastModified;
        string? name, storedFormatRaw, storedSchemaRaw, storedVersionRaw;
        if (catalogSources is { } catalog)
        {
            if (await catalog.ReadAsync(scopeKey, relativeBlobPath, cancellationToken) is not { } found)
            {
                return null;
            }

            text = System.Text.Encoding.UTF8.GetString(found.Data);
            contentLength = found.Data.Length;
            createdOn = found.Entry.Created;
            lastModified = found.Entry.Modified;
            name = found.Entry.Name;
            storedFormatRaw = found.Entry.Format;
            storedSchemaRaw = found.Entry.Schema;
            storedVersionRaw = found.Entry.SchemaVersion?.ToString();
        }
        else
        {
            var blobName = BuildBlobName(BuildUserGamesRootPrefix(scopeKey), relativeBlobPath);
            var blob = await _userGamesStore.DownloadAsync(blobName, cancellationToken);
            if (blob is null)
            {
                return null;
            }

            text = blob.Content.ToString();
            contentLength = blob.Properties.ContentLength;
            createdOn = blob.Properties.CreatedOn;
            lastModified = blob.Properties.LastModified;
            blob.Properties.Metadata.TryGetValue("name", out name);
            blob.Properties.Metadata.TryGetValue("format", out storedFormatRaw);
            blob.Properties.Metadata.TryGetValue("schema", out storedSchemaRaw);
            blob.Properties.Metadata.TryGetValue("schemaversion", out storedVersionRaw);
        }

        using var document = JsonDocument.Parse(text);
        var payload = document.RootElement.Clone();

        var resolvedFormat = ResolveStoredGameFormat(storedFormatRaw, payload);
        var resolvedSchema = string.IsNullOrWhiteSpace(storedSchemaRaw)
            ? (resolvedFormat == StoredFormatCanonical ? StoredSchemaKsGame : null)
            : storedSchemaRaw;
        var resolvedVersion = TryParseNullableInt(storedVersionRaw);
        var asDocument = resolvedFormat == StoredFormatCanonical ? payload : (JsonElement?)null;
        var asGame = resolvedFormat == StoredFormatLegacy ? payload : (JsonElement?)null;

        return new UserGameContentResponse(
            normalizedGameId,
            string.IsNullOrWhiteSpace(name) ? normalizedGameId : name,
            relativeBlobPath,
            contentLength,
            createdOn,
            string.Empty,
            string.Empty,
            lastModified,
            resolvedFormat,
            resolvedSchema,
            resolvedVersion,
            asDocument,
            asGame);
    }

    public async Task<bool> DeleteUserGameAsync(
        string scopeKey,
        string gameId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog)
        {
            return await catalog.DeleteAsync(scopeKey, $"{NormalizeGameId(gameId)}.json", cancellationToken);
        }

        RequireLegacyWriter();
        var normalizedGameId = NormalizeGameId(gameId);
        var relativeBlobPath = $"{normalizedGameId}.json";
        var blobName = BuildBlobName(BuildUserGamesRootPrefix(scopeKey), relativeBlobPath);
        return await _userGamesStore.DeleteIfExistsAsync(blobName, cancellationToken);
    }

    // #155: a raw upload in catalog mode. A top-level "{id}.json" is the save slot, so it must be a readable save whose
    // embedded id (if any) matches; anything else there is refused rather than stored as an unclassified placement input.
    private async Task<BlobUploadResult> UploadUserGameToCatalogAsync(
        Publishing.CatalogSources catalog,
        string scopeKey,
        string blobPath,
        Stream content,
        string contentType,
        CancellationToken cancellationToken)
    {
        var path = Publishing.CatalogSources.NormalizePath(blobPath);
        var data = await Publishing.CatalogSources.ReadBoundedAsync(content, cancellationToken);
        string? gameId = null;
        if (Publishing.CatalogSources.IsSavePath(path))
        {
            gameId = path[..^5];
            if (NormalizeGameId(gameId) != gameId)
            {
                throw new Publishing.SourceRejected("A save upload must use a normalized game id as its file name.");
            }

            JsonElement payload;
            try
            {
                using var parsed = JsonDocument.Parse(data);
                payload = parsed.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new Publishing.SourceRejected("A top-level .json upload must be a readable save.");
            }

            if (payload.ValueKind != JsonValueKind.Object)
            {
                throw new Publishing.SourceRejected("A top-level .json upload must be a readable save.");
            }

            var canonical = ResolveStoredGameFormat(null, payload) == StoredFormatCanonical;
            var embedded = canonical
                ? Controllers.CanonicalSave.TryGetNestedString(payload, "document", "id")
                : payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            if (canonical && Controllers.CanonicalSave.Validate(payload, gameId, null) is { } issue)
            {
                throw new Publishing.SourceRejected("The uploaded save is not valid: " + issue.Message);
            }

            if (embedded != null && embedded != gameId)
            {
                throw new Publishing.SourceRejected("The uploaded save's embedded id does not match its file name.");
            }
        }

        var written = await catalog.WriteAsync(scopeKey, new Publishing.GameWrite(
            path, data, string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType, gameId), cancellationToken);
        return new BlobUploadResult(
            written.Path,
            string.Empty, // no storage URL: the committed bytes are private catalog bodies the legacy store URL would not resolve
            $"\"{written.Revision}\"",
            written.Length,
            written.Modified);
    }

    public async Task<UserStackStampListResult> ListUserStackStampsAsync(
        string scopeKey,
        string? prefix,
        string? search,
        string? tag,
        int? limit,
        string? continuationToken,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogListStampsAsync(catalog, scopeKey, prefix, search, tag, limit, continuationToken, cancellationToken);
        var normalizedPrefix = prefix?.Trim();
        var normalizedSearch = search?.Trim();
        var normalizedTag = tag?.Trim();
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var blobPrefix = string.IsNullOrWhiteSpace(normalizedPrefix)
            ? BuildUserStackStampsRootPrefix(scopeKey)
            : BuildBlobName(BuildUserStackStampsRootPrefix(scopeKey), normalizedPrefix);

        var items = new List<UserStackStampListItem>(pageSize);
        var pageToken = continuationToken;
        while (true)
        {
            var page = await _stackStampsStore.ListPageAsync(blobPrefix, includeMetadata: false, pageSize, pageToken, cancellationToken);
            foreach (var blobItem in page.Items)
            {
                if (!blobItem.Name.EndsWith("/definition.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var item = await CreateUserStackStampListItemAsync(blobItem, scopeKey, cancellationToken);
                if (item is null || !MatchesStackStampFilters(item, normalizedSearch, normalizedTag))
                {
                    continue;
                }

                items.Add(item);
            }

            if (items.Count >= pageSize)
            {
                return new UserStackStampListResult(items.Take(pageSize).ToArray(), page.ContinuationToken);
            }

            if (string.IsNullOrWhiteSpace(page.ContinuationToken))
            {
                return new UserStackStampListResult(items, null);
            }

            pageToken = page.ContinuationToken;
        }
    }

    public async Task<bool> UserStackStampNameExistsAsync(
        string scopeKey,
        string name,
        string? excludeStackStampId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogStampNameExistsAsync(catalog, scopeKey, name, excludeStackStampId, cancellationToken);
        var rootPrefix = BuildUserStackStampsRootPrefix(scopeKey);
        var normalizedName = name.Trim();
        var normalizedExcludedId = string.IsNullOrWhiteSpace(excludeStackStampId)
            ? null
            : NormalizeStackStampId(excludeStackStampId);

        await foreach (var blobItem in _stackStampsStore.ListAllAsync(rootPrefix, includeMetadata: false, cancellationToken))
        {
            if (!blobItem.Name.EndsWith("/definition.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var item = await CreateUserStackStampListItemAsync(blobItem, scopeKey, cancellationToken);
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(normalizedExcludedId)
                && string.Equals(item.Id, normalizedExcludedId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<UserStackStampContent?> GetUserStackStampAsync(
        string scopeKey,
        string stackStampId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogGetStampAsync(catalog, scopeKey, stackStampId, cancellationToken);
        var normalizedStackStampId = NormalizeStackStampId(stackStampId);
        var relativeBlobPath = BuildStackStampDefinitionRelativePath(normalizedStackStampId);
        var blobName = BuildBlobName(BuildUserStackStampsRootPrefix(scopeKey), relativeBlobPath);
        var blob = await _stackStampsStore.DownloadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var properties = blob.Properties;
        var document = DeserializeStoredStackStampDocument(blob.Content.ToString());

        return new UserStackStampContent(
            document.Id,
            document.Name,
            document.Description,
            relativeBlobPath,
            document.HasPreview,
            document.SchemaVersion,
            document.Version,
            document.Tags,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Definition);
    }

    public async Task<UserStackStampSaveResult> SaveUserStackStampAsync(
        string scopeKey,
        string stackStampId,
        string name,
        string? description,
        IReadOnlyList<string>? tags,
        StackStampDefinitionDto definition,
        byte[]? previewBytes,
        string? previewContentType,
        string? ifMatchEtag,
        bool clearPreview,
        bool createOnly,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogSaveStampAsync(catalog, scopeKey, stackStampId, name, description, tags, definition, previewBytes, previewContentType, ifMatchEtag, clearPreview, createOnly, cancellationToken);
        RequireLegacyWriter();
        var normalizedStackStampId = NormalizeStackStampId(stackStampId);
        var relativeBlobPath = BuildStackStampDefinitionRelativePath(normalizedStackStampId);
        var rootPrefix = BuildUserStackStampsRootPrefix(scopeKey);
        var blobName = BuildBlobName(rootPrefix, relativeBlobPath);
        StoredStackStampDocument? existingDocument = null;
        if (!createOnly)
        {
            existingDocument = await GetStoredStackStampDocumentAsync(_stackStampsStore, blobName, cancellationToken);
            if (existingDocument is null)
            {
                throw new FileNotFoundException($"Stack stamp '{normalizedStackStampId}' was not found.");
            }
        }

        EnsureWriteConditionIsValid(ifMatchEtag, createOnly);
        var previewBlobName = BuildBlobName(rootPrefix, BuildStackStampPreviewRelativePath(normalizedStackStampId));

        var finalHasPreview = existingDocument?.HasPreview ?? false;
        if (previewBytes is not null)
        {
            await _stackStampsStore.UploadAsync(
                previewBlobName,
                previewBytes,
                new BlobWriteOptions(string.IsNullOrWhiteSpace(previewContentType) ? "image/png" : previewContentType),
                cancellationToken);

            finalHasPreview = true;
        }
        else if (clearPreview)
        {
            await _stackStampsStore.DeleteIfExistsAsync(previewBlobName, cancellationToken);
            finalHasPreview = false;
        }

        var document = BuildStoredStackStampDocument(
            normalizedStackStampId,
            name,
            description,
            NormalizeTags(tags),
            definition,
            existingDocument?.Version,
            finalHasPreview);

        var json = JsonSerializer.Serialize(document, JsonOptions);
        var properties = await _stackStampsStore.UploadAsync(
            blobName,
            json,
            BuildConditionalJsonWriteOptions(BuildStackStampBlobMetadata(document), ifMatchEtag, createOnly),
            cancellationToken);

        return new UserStackStampSaveResult(
            document.Id,
            document.Name,
            document.Description,
            relativeBlobPath,
            document.HasPreview,
            document.SchemaVersion,
            document.Version,
            document.Tags,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Definition);
    }

    public async Task<AzureBlobContent?> GetUserStackStampPreviewAsync(
        string scopeKey,
        string stackStampId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogBundleFileAsync(catalog, scopeKey, StampKind, NormalizeStackStampId(stackStampId), "preview.png", cancellationToken);
        var normalizedStackStampId = NormalizeStackStampId(stackStampId);
        return await GetAssetAsync(
            _stackStampsStore,
            BuildUserStackStampsRootPrefix(scopeKey),
            BuildStackStampPreviewRelativePath(normalizedStackStampId),
            cancellationToken);
    }

    public async Task<bool> DeleteUserStackStampAsync(
        string scopeKey,
        string stackStampId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await catalog.DeleteBundleAsync(scopeKey, StampKind, NormalizeStackStampId(stackStampId), cancellationToken);
        RequireLegacyWriter();
        var normalizedStackStampId = NormalizeStackStampId(stackStampId);
        var rootPrefix = BuildUserStackStampsRootPrefix(scopeKey);

        var definitionDeleted = await _stackStampsStore.DeleteIfExistsAsync(
            BuildBlobName(rootPrefix, BuildStackStampDefinitionRelativePath(normalizedStackStampId)),
            cancellationToken);
        var previewDeleted = await _stackStampsStore.DeleteIfExistsAsync(
            BuildBlobName(rootPrefix, BuildStackStampPreviewRelativePath(normalizedStackStampId)),
            cancellationToken);

        return definitionDeleted || previewDeleted;
    }

    public async Task<UserEditorCharacterListResult> ListUserEditorCharactersAsync(
        string scopeKey,
        string? prefix,
        int? limit,
        string? continuationToken,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogListCharactersAsync(catalog, scopeKey, prefix, limit, continuationToken, cancellationToken);
        var normalizedPrefix = prefix?.Trim();
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);
        var blobPrefix = string.IsNullOrWhiteSpace(normalizedPrefix)
            ? rootPrefix
            : BuildBlobName(rootPrefix, normalizedPrefix);
        var items = new List<UserEditorCharacterListItem>(pageSize);
        var pageToken = continuationToken;
        while (true)
        {
            var page = await _assetsStore.ListPageAsync(blobPrefix, includeMetadata: false, pageSize, pageToken, cancellationToken);
            foreach (var blobItem in page.Items)
            {
                if (!blobItem.Name.EndsWith("/definition.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var item = await CreateUserEditorCharacterListItemAsync(blobItem, scopeKey, cancellationToken);
                if (item is null)
                {
                    continue;
                }

                items.Add(item);
            }

            if (items.Count >= pageSize)
            {
                return new UserEditorCharacterListResult(items.Take(pageSize).ToArray(), page.ContinuationToken);
            }

            if (string.IsNullOrWhiteSpace(page.ContinuationToken))
            {
                return new UserEditorCharacterListResult(items, null);
            }

            pageToken = page.ContinuationToken;
        }
    }

    public async Task<bool> UserEditorCharacterNameExistsAsync(
        string scopeKey,
        string name,
        string? excludeCharacterId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogCharacterNameExistsAsync(catalog, scopeKey, name, excludeCharacterId, cancellationToken);
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);
        var normalizedName = name.Trim();
        var normalizedExcludedId = string.IsNullOrWhiteSpace(excludeCharacterId)
            ? null
            : NormalizeCharacterId(excludeCharacterId);

        await foreach (var blobItem in _assetsStore.ListAllAsync(rootPrefix, includeMetadata: false, cancellationToken))
        {
            if (!blobItem.Name.EndsWith("/definition.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var item = await CreateUserEditorCharacterListItemAsync(blobItem, scopeKey, cancellationToken);
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(normalizedExcludedId)
                && string.Equals(item.Id, normalizedExcludedId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<UserEditorCharacterContent?> GetUserEditorCharacterAsync(
        string scopeKey,
        string characterId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogGetCharacterAsync(catalog, scopeKey, characterId, cancellationToken);
        var normalizedCharacterId = NormalizeCharacterId(characterId);
        var relativeBlobPath = BuildEditorCharacterDefinitionRelativePath(normalizedCharacterId);
        var blobName = BuildBlobName(BuildUserEditorCharactersRootPrefix(scopeKey), relativeBlobPath);
        var blob = await _assetsStore.DownloadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var properties = blob.Properties;
        var document = DeserializeStoredEditorCharacterDocument(blob.Content.ToString());

        return new UserEditorCharacterContent(
            document.Id,
            document.Name,
            relativeBlobPath,
            document.HasThumbnail,
            document.SchemaVersion,
            document.Version,
            document.SelectedPackId,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Definition);
    }

    public async Task<UserEditorCharacterSaveResult> SaveUserEditorCharacterAsync(
        string scopeKey,
        string characterId,
        string name,
        EditorCharacterDefinitionDto definition,
        byte[]? thumbnailBytes,
        string? thumbnailContentType,
        string? ifMatchEtag,
        bool clearThumbnail,
        bool createOnly,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogSaveCharacterAsync(catalog, scopeKey, characterId, name, definition, thumbnailBytes, thumbnailContentType, ifMatchEtag, clearThumbnail, createOnly, cancellationToken);
        RequireLegacyWriter();
        var normalizedCharacterId = NormalizeCharacterId(characterId);
        var relativeBlobPath = BuildEditorCharacterDefinitionRelativePath(normalizedCharacterId);
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);
        var blobName = BuildBlobName(rootPrefix, relativeBlobPath);
        StoredEditorCharacterDocument? existingDocument = null;
        if (!createOnly)
        {
            existingDocument = await GetStoredEditorCharacterDocumentAsync(_assetsStore, blobName, cancellationToken);
            if (existingDocument is null)
            {
                throw new FileNotFoundException($"Character '{normalizedCharacterId}' was not found.");
            }
        }

        var thumbnailBlobName = BuildBlobName(rootPrefix, BuildEditorCharacterThumbnailRelativePath(normalizedCharacterId));

        var finalHasThumbnail = existingDocument?.HasThumbnail ?? false;
        if (thumbnailBytes is not null)
        {
            await _assetsStore.UploadAsync(
                thumbnailBlobName,
                thumbnailBytes,
                new BlobWriteOptions(string.IsNullOrWhiteSpace(thumbnailContentType) ? "image/png" : thumbnailContentType),
                cancellationToken);

            finalHasThumbnail = true;
        }
        else if (clearThumbnail)
        {
            await _assetsStore.DeleteIfExistsAsync(thumbnailBlobName, cancellationToken);
            finalHasThumbnail = false;
        }

        var document = new StoredEditorCharacterDocument(
            normalizedCharacterId,
            name,
            1,
            (existingDocument?.Version ?? 0) + 1,
            definition.SelectedPackId,
            finalHasThumbnail,
            definition);
        var json = JsonSerializer.Serialize(document, JsonOptions);
        var properties = await _assetsStore.UploadAsync(
            blobName,
            json,
            BuildConditionalJsonWriteOptions(BuildEditorCharacterBlobMetadata(document), ifMatchEtag, createOnly),
            cancellationToken);

        return new UserEditorCharacterSaveResult(
            document.Id,
            document.Name,
            relativeBlobPath,
            document.HasThumbnail,
            document.SchemaVersion,
            document.Version,
            document.SelectedPackId,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Definition);
    }

    public async Task<AzureBlobContent?> GetUserEditorCharacterThumbnailAsync(
        string scopeKey,
        string characterId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogBundleFileAsync(catalog, scopeKey, CharacterKind, NormalizeCharacterId(characterId), "thumbnail.png", cancellationToken);
        var normalizedCharacterId = NormalizeCharacterId(characterId);
        return await GetAssetAsync(
            _assetsStore,
            BuildUserEditorCharactersRootPrefix(scopeKey),
            BuildEditorCharacterThumbnailRelativePath(normalizedCharacterId),
            cancellationToken);
    }

    public async Task<bool> DeleteUserEditorCharacterAsync(
        string scopeKey,
        string characterId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await catalog.DeleteBundleAsync(scopeKey, CharacterKind, NormalizeCharacterId(characterId), cancellationToken);
        RequireLegacyWriter();
        var normalizedCharacterId = NormalizeCharacterId(characterId);
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);

        var definitionDeleted = await _assetsStore.DeleteIfExistsAsync(
            BuildBlobName(rootPrefix, BuildEditorCharacterDefinitionRelativePath(normalizedCharacterId)),
            cancellationToken);
        var thumbnailDeleted = await _assetsStore.DeleteIfExistsAsync(
            BuildBlobName(rootPrefix, BuildEditorCharacterThumbnailRelativePath(normalizedCharacterId)),
            cancellationToken);
        foreach (var spriteFile in EditorCharacterSpriteFileNames)
        {
            await _assetsStore.DeleteIfExistsAsync(
                BuildBlobName(rootPrefix, $"{normalizedCharacterId}/{spriteFile}"),
                cancellationToken);
        }

        return definitionDeleted || thumbnailDeleted;
    }

    /// <summary>The files of a saved character's baked sprites, next to its definition.</summary>
    private static readonly string[] EditorCharacterSpriteFileNames = ["sprites.png", "sprites.json"];

    /// <summary>
    /// Stores a saved character's baked sprites (sheet, then manifest, so a manifest never names a
    /// sheet that isn't there). False when the character does not exist.
    /// </summary>
    public async Task<bool> SaveUserEditorCharacterSpritesAsync(
        string scopeKey,
        string characterId,
        byte[] sheetBytes,
        string manifestJson,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogSaveSpritesAsync(catalog, scopeKey, characterId, sheetBytes, manifestJson, cancellationToken);
        RequireLegacyWriter();
        var normalizedCharacterId = NormalizeCharacterId(characterId);
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);
        var definitionBlobName = BuildBlobName(rootPrefix, BuildEditorCharacterDefinitionRelativePath(normalizedCharacterId));
        if (await GetStoredEditorCharacterDocumentAsync(_assetsStore, definitionBlobName, cancellationToken) is null)
        {
            return false;
        }

        await _assetsStore.UploadAsync(
            BuildBlobName(rootPrefix, $"{normalizedCharacterId}/sprites.png"),
            sheetBytes,
            new BlobWriteOptions("image/png"),
            cancellationToken);
        await _assetsStore.UploadAsync(
            BuildBlobName(rootPrefix, $"{normalizedCharacterId}/sprites.json"),
            manifestJson,
            new BlobWriteOptions("application/json"),
            cancellationToken);
        return true;
    }

    /// <summary>One of a saved character's sprite files (sprites.png or sprites.json), or null.</summary>
    public async Task<AzureBlobContent?> GetUserEditorCharacterSpriteFileAsync(
        string scopeKey,
        string characterId,
        string fileName,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog && EditorCharacterSpriteFileNames.Contains(fileName)) return await CatalogBundleFileAsync(catalog, scopeKey, CharacterKind, NormalizeCharacterId(characterId), fileName, cancellationToken);
        if (!EditorCharacterSpriteFileNames.Contains(fileName))
        {
            throw new ArgumentException($"Unknown sprite file '{fileName}'.", nameof(fileName));
        }

        var normalizedCharacterId = NormalizeCharacterId(characterId);
        return await GetAssetAsync(
            _assetsStore,
            BuildUserEditorCharactersRootPrefix(scopeKey),
            $"{normalizedCharacterId}/{fileName}",
            cancellationToken);
    }

    public async Task<UserParticleEffectListResult> ListUserFootTrailParticleEffectsAsync(
        string scopeKey,
        string? prefix,
        int? limit,
        string? continuationToken,
        CancellationToken cancellationToken)
        => await ListUserParticleEffectsAsync(
            scopeKey,
            ParticleEffectTypeFootTrail,
            prefix,
            limit,
            continuationToken,
            cancellationToken);

    public async Task<UserParticleEffectListResult> ListUserLandingImpactParticleEffectsAsync(
        string scopeKey,
        string? prefix,
        int? limit,
        string? continuationToken,
        CancellationToken cancellationToken)
        => await ListUserParticleEffectsAsync(
            scopeKey,
            ParticleEffectTypeLandingImpact,
            prefix,
            limit,
            continuationToken,
            cancellationToken);

    public async Task<UserParticleEffectListResult> ListUserParticleEffectsAsync(
        string scopeKey,
        string effectType,
        string? prefix,
        int? limit,
        string? continuationToken,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogListEffectsAsync(catalog, scopeKey, effectType, prefix, limit, continuationToken, cancellationToken);
        var normalizedPrefix = prefix?.Trim();
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var rootPrefix = BuildUserParticleEffectsRootPrefix(scopeKey, effectType);
        var blobPrefix = string.IsNullOrWhiteSpace(normalizedPrefix)
            ? rootPrefix
            : BuildBlobName(rootPrefix, normalizedPrefix);
        var items = new List<UserParticleEffectListItem>(pageSize);
        var pageToken = continuationToken;
        while (true)
        {
            var page = await _particleEffectsStore.ListPageAsync(blobPrefix, includeMetadata: false, pageSize, pageToken, cancellationToken);
            foreach (var blobItem in page.Items)
            {
                if (!blobItem.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var item = await CreateUserParticleEffectListItemAsync(blobItem, scopeKey, effectType, cancellationToken);
                if (item is null)
                {
                    continue;
                }

                items.Add(item);
            }

            if (items.Count >= pageSize)
            {
                return new UserParticleEffectListResult(items.Take(pageSize).ToArray(), page.ContinuationToken);
            }

            if (string.IsNullOrWhiteSpace(page.ContinuationToken))
            {
                return new UserParticleEffectListResult(items, null);
            }

            pageToken = page.ContinuationToken;
        }
    }

    public async Task<UserParticleEffectContent?> GetUserFootTrailParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        CancellationToken cancellationToken)
        => await GetUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeFootTrail,
            particleEffectId,
            cancellationToken);

    public async Task<UserParticleEffectContent?> GetUserLandingImpactParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        CancellationToken cancellationToken)
        => await GetUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeLandingImpact,
            particleEffectId,
            cancellationToken);

    public async Task<UserParticleEffectContent?> GetUserParticleEffectAsync(
        string scopeKey,
        string effectType,
        string particleEffectId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogGetEffectAsync(catalog, scopeKey, effectType, particleEffectId, cancellationToken);
        var normalizedParticleEffectId = NormalizeParticleEffectId(particleEffectId);
        var relativeBlobPath = BuildParticleEffectRelativePath(normalizedParticleEffectId);
        var blobName = BuildBlobName(BuildUserParticleEffectsRootPrefix(scopeKey, effectType), relativeBlobPath);
        var blob = await _particleEffectsStore.DownloadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var properties = blob.Properties;
        var document = DeserializeStoredParticleEffectDocument(blob.Content.ToString());

        return new UserParticleEffectContent(
            document.Id,
            document.Name,
            document.Type,
            relativeBlobPath,
            document.SchemaVersion,
            document.Version,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Effect);
    }

    public async Task<UserParticleEffectSaveResult> SaveUserFootTrailParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        string name,
        JsonElement effect,
        string? ifMatchEtag,
        bool createOnly,
        CancellationToken cancellationToken)
        => await SaveUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeFootTrail,
            particleEffectId,
            name,
            effect,
            ifMatchEtag,
            createOnly,
            cancellationToken);

    public async Task<UserParticleEffectSaveResult> SaveUserLandingImpactParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        string name,
        JsonElement effect,
        string? ifMatchEtag,
        bool createOnly,
        CancellationToken cancellationToken)
        => await SaveUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeLandingImpact,
            particleEffectId,
            name,
            effect,
            ifMatchEtag,
            createOnly,
            cancellationToken);

    public async Task<UserParticleEffectSaveResult> SaveUserParticleEffectAsync(
        string scopeKey,
        string effectType,
        string particleEffectId,
        string name,
        JsonElement effect,
        string? ifMatchEtag,
        bool createOnly,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await CatalogSaveEffectAsync(catalog, scopeKey, effectType, particleEffectId, name, effect, ifMatchEtag, createOnly, cancellationToken);
        RequireLegacyWriter();
        var normalizedParticleEffectId = NormalizeParticleEffectId(particleEffectId);
        var relativeBlobPath = BuildParticleEffectRelativePath(normalizedParticleEffectId);
        var blobName = BuildBlobName(BuildUserParticleEffectsRootPrefix(scopeKey, effectType), relativeBlobPath);
        StoredParticleEffectDocument? existingDocument = null;
        if (!createOnly)
        {
            existingDocument = await GetStoredParticleEffectDocumentAsync(_particleEffectsStore, blobName, cancellationToken);
            if (existingDocument is null)
            {
                throw new FileNotFoundException($"Particle effect '{normalizedParticleEffectId}' was not found.");
            }
        }

        var document = new StoredParticleEffectDocument(
            normalizedParticleEffectId,
            name,
            effectType,
            1,
            (existingDocument?.Version ?? 0) + 1,
            effect);
        var json = JsonSerializer.Serialize(document, JsonOptions);
        var properties = await _particleEffectsStore.UploadAsync(
            blobName,
            json,
            BuildConditionalJsonWriteOptions(BuildParticleEffectBlobMetadata(document), ifMatchEtag, createOnly),
            cancellationToken);

        return new UserParticleEffectSaveResult(
            document.Id,
            document.Name,
            document.Type,
            relativeBlobPath,
            document.SchemaVersion,
            document.Version,
            properties.CreatedOn,
            properties.LastModified,
            properties.ETag,
            document.Effect);
    }

    public async Task<bool> DeleteUserFootTrailParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        CancellationToken cancellationToken)
        => await DeleteUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeFootTrail,
            particleEffectId,
            cancellationToken);

    public async Task<bool> DeleteUserLandingImpactParticleEffectAsync(
        string scopeKey,
        string particleEffectId,
        CancellationToken cancellationToken)
        => await DeleteUserParticleEffectAsync(
            scopeKey,
            ParticleEffectTypeLandingImpact,
            particleEffectId,
            cancellationToken);

    public async Task<bool> DeleteUserParticleEffectAsync(
        string scopeKey,
        string effectType,
        string particleEffectId,
        CancellationToken cancellationToken)
    {
        if (catalogSources is { } catalog) return await catalog.DeleteBundleAsync(scopeKey, EffectKind(effectType), NormalizeParticleEffectId(particleEffectId), cancellationToken);
        RequireLegacyWriter();
        var normalizedParticleEffectId = NormalizeParticleEffectId(particleEffectId);
        var blobName = BuildBlobName(
            BuildUserParticleEffectsRootPrefix(scopeKey, effectType),
            BuildParticleEffectRelativePath(normalizedParticleEffectId));
        return await _particleEffectsStore.DeleteIfExistsAsync(blobName, cancellationToken);
    }

    public Task<AzureStorageIdentityInfo> GetStorageIdentityInfoAsync(CancellationToken cancellationToken)
        => _userContextProvider.GetIdentityInfoAsync(cancellationToken);

    public Task<StorageUserContext> GetStorageUserContextAsync(CancellationToken cancellationToken)
        => _userContextProvider.GetUserContextAsync(cancellationToken);

    private async Task<ClientMessagesResponse> GetClientMessagesDocumentAsync(CancellationToken cancellationToken)
    {
        var blobName = _options.ClientMessagesBlobName.Trim('/');
        var blob = await _clientMessagesStore.DownloadAsync(blobName, cancellationToken);
        if (blob is null)
        {
            return new ClientMessagesResponse(
                1,
                DateTimeOffset.UnixEpoch.ToString("O"),
                [],
                null,
                null);
        }

        using var document = JsonDocument.Parse(blob.Content.ToString());
        var root = document.RootElement;
        var messages = root.TryGetProperty("messages", out var messagesElement) &&
                       messagesElement.ValueKind == JsonValueKind.Array
            ? messagesElement
                .EnumerateArray()
                .Select(ParseClientMessage)
                .Where(message => message is not null)
                .Select(message => message!)
                .ToArray()
            : [];

        return new ClientMessagesResponse(
            GetInt32Property(root, "version", 1),
            GetStringProperty(root, "updatedAt") ?? DateTimeOffset.UnixEpoch.ToString("O"),
            messages,
            blob.Properties.ETag,
            blob.Properties.LastModified);
    }

    private async Task<Dictionary<string, ClientMessageUserState>> GetClientMessagesStateAsync(
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ClientMessageUserState>(StringComparer.OrdinalIgnoreCase);
        var blob = await _userPreferencesStore.DownloadAsync(
            BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), "messages-state.json"),
            cancellationToken);
        if (blob is null)
        {
            return result;
        }

        using var document = JsonDocument.Parse(blob.Content.ToString());
        var root = document.RootElement;

        if (!root.TryGetProperty("messages", out var messagesElement) ||
            messagesElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in messagesElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            result[property.Name] = new ClientMessageUserState(
                GetDateTimeOffsetProperty(property.Value, "readAt"),
                GetDateTimeOffsetProperty(property.Value, "dismissedAt"));
        }

        return result;
    }

    private async Task UpdateClientMessageStateAsync(
        string scopeKey,
        string messageId,
        DateTimeOffset? readAt,
        DateTimeOffset? dismissedAt,
        bool markDismissed,
        CancellationToken cancellationToken)
    {
        var state = await GetClientMessagesStateAsync(scopeKey, cancellationToken);
        state.TryGetValue(messageId, out var existingState);
        state[messageId] = new ClientMessageUserState(
            existingState?.ReadAt ?? readAt,
            markDismissed ? (existingState?.DismissedAt ?? dismissedAt) : existingState?.DismissedAt);

        await SaveClientMessagesStateAsync(scopeKey, state, cancellationToken);
    }

    private async Task SaveClientMessagesStateAsync(
        string scopeKey,
        IReadOnlyDictionary<string, ClientMessageUserState> state,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            version = 1,
            updatedAt = DateTimeOffset.UtcNow,
            messages = state
        };
        var jsonContent = JsonSerializer.Serialize(payload, JsonOptions);

        await _userPreferencesStore.UploadAsync(
            BuildBlobName(BuildUserPreferencesRootPrefix(scopeKey), "messages-state.json"),
            jsonContent,
            new BlobWriteOptions("application/json"),
            cancellationToken);
    }

    private static ClientMessageResponse? ParseClientMessage(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = GetStringProperty(element, "id");
        var title = GetStringProperty(element, "title");
        var body = GetStringProperty(element, "body");
        if (string.IsNullOrWhiteSpace(id) ||
            string.IsNullOrWhiteSpace(title) ||
            string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return new ClientMessageResponse(
            id,
            DescribeAudience(element),
            title,
            body,
            GetStringProperty(element, "kind") ?? "news",
            GetStringProperty(element, "severity") ?? "info",
            GetStringProperty(element, "startsAt") ?? DateTimeOffset.UnixEpoch.ToString("O"),
            GetStringProperty(element, "expiresAt"),
            GetBooleanProperty(element, "dismissible", true),
            ParseClientMessageAction(element),
            GetStringProperty(element, "createdAt") ?? DateTimeOffset.UnixEpoch.ToString("O"),
            false,
            false,
            null,
            null);
    }

    private static ClientMessageActionResponse? ParseClientMessageAction(JsonElement element)
    {
        if (!element.TryGetProperty("action", out var actionElement) ||
            actionElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var label = GetStringProperty(actionElement, "label");
        return string.IsNullOrWhiteSpace(label)
            ? null
            : new ClientMessageActionResponse(
                label,
                GetStringProperty(actionElement, "url"),
                GetStringProperty(actionElement, "route"));
    }

    private static bool MessageMatchesUser(ClientMessageResponse message, StorageUserContext userContext)
    {
        if (message.Audience.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return message.Audience
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(value => StringMatchesUser(value, userContext));
    }

    private static bool MessageMatchesUser(JsonElement messageElement, StorageUserContext userContext)
    {
        if (!messageElement.TryGetProperty("audience", out var audienceElement))
        {
            return true;
        }

        if (audienceElement.ValueKind == JsonValueKind.String)
        {
            var audience = audienceElement.GetString();
            return string.IsNullOrWhiteSpace(audience) ||
                   audience.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                   StringMatchesUser(audience, userContext);
        }

        if (audienceElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return AudienceArrayMatchesUser(audienceElement, "users", userContext) ||
               AudienceArrayMatchesUser(audienceElement, "userIds", userContext) ||
               AudienceArrayMatchesUser(audienceElement, "emails", userContext);
    }

    private static bool MessageMatchesUser(ClientMessageResponse message, JsonElement messageElement, StorageUserContext userContext)
        => message.Audience.Equals("all", StringComparison.OrdinalIgnoreCase) ||
           MessageMatchesUser(messageElement, userContext);

    private static bool AudienceArrayMatchesUser(JsonElement audienceElement, string propertyName, StorageUserContext userContext)
    {
        if (!audienceElement.TryGetProperty(propertyName, out var valuesElement) ||
            valuesElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return valuesElement.EnumerateArray().Any(value =>
            value.ValueKind == JsonValueKind.String &&
            StringMatchesUser(value.GetString(), userContext));
    }

    private static bool StringMatchesUser(string? value, StorageUserContext userContext)
        => !string.IsNullOrWhiteSpace(value) &&
           (value.Equals(userContext.ScopeKey, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(userContext.ObjectId) &&
             value.Equals(userContext.ObjectId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(userContext.Email) &&
             value.Equals(userContext.Email, StringComparison.OrdinalIgnoreCase)));

    private static string DescribeAudience(JsonElement element)
    {
        if (!element.TryGetProperty("audience", out var audienceElement))
        {
            return "all";
        }

        return audienceElement.ValueKind == JsonValueKind.String
            ? audienceElement.GetString() ?? "all"
            : string.Join(",", EnumerateAudienceValues(audienceElement));
    }

    private static IEnumerable<string> EnumerateAudienceValues(JsonElement audienceElement)
    {
        if (audienceElement.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var propertyName in new[] { "users", "userIds", "emails" })
        {
            if (!audienceElement.TryGetProperty(propertyName, out var valuesElement) ||
                valuesElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var value in valuesElement.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    yield return value.GetString()!;
                }
            }
        }
    }

    private static string? GetStringProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.String &&
           !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static int GetInt32Property(JsonElement element, string propertyName, int fallback)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var result)
            ? result
            : fallback;

    private static bool GetBooleanProperty(JsonElement element, string propertyName, bool fallback)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private static DateTimeOffset? GetDateTimeOffsetProperty(JsonElement element, string propertyName)
    {
        var value = GetStringProperty(element, propertyName);
        return DateTimeOffset.TryParse(value, out var result) ? result : null;
    }

    private static string BuildBlobName(string prefix, string? blobPath)
    {
        var sanitizedPrefix = prefix.Trim('/');
        var sanitizedBlobPath = blobPath?.Trim('/');

        return string.IsNullOrWhiteSpace(sanitizedBlobPath)
            ? sanitizedPrefix
            : $"{sanitizedPrefix}/{sanitizedBlobPath}";
    }

    private static string TrimPrefix(string prefix, string blobName)
    {
        var sanitizedPrefix = prefix.Trim('/');
        if (blobName.StartsWith($"{sanitizedPrefix}/", StringComparison.OrdinalIgnoreCase))
        {
            return blobName[(sanitizedPrefix.Length + 1)..];
        }

        return blobName;
    }

    private static string NormalizeBlobPath(string blobPath)
    {
        var normalizedPath = blobPath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            throw new ArgumentException("A blob path is required.", nameof(blobPath));
        }

        return normalizedPath;
    }

    private async Task<UserStackStampListItem?> CreateUserStackStampListItemAsync(
        StoredBlobItem blobItem,
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var rootPrefix = BuildUserStackStampsRootPrefix(scopeKey);
        var relativeBlobPath = TrimPrefix(rootPrefix, blobItem.Name);
        var blob = await _stackStampsStore.DownloadAsync(blobItem.Name, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var document = DeserializeStoredStackStampDocument(blob.Content.ToString());

        return new UserStackStampListItem(
            document.Id,
            document.Name,
            document.Description,
            relativeBlobPath,
            document.HasPreview,
            document.SchemaVersion,
            document.Version,
            document.Tags,
            document.Footprint,
            document.EntryCount,
            document.TileReferences,
            document.CharacterReferences,
            blob.Properties.CreatedOn,
            blob.Properties.LastModified,
            blob.Properties.ETag);
    }

    private async Task<UserEditorCharacterListItem?> CreateUserEditorCharacterListItemAsync(
        StoredBlobItem blobItem,
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var rootPrefix = BuildUserEditorCharactersRootPrefix(scopeKey);
        var relativeBlobPath = TrimPrefix(rootPrefix, blobItem.Name);
        var blob = await _assetsStore.DownloadAsync(blobItem.Name, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var document = DeserializeStoredEditorCharacterDocument(blob.Content.ToString());

        return new UserEditorCharacterListItem(
            document.Id,
            document.Name,
            relativeBlobPath,
            document.HasThumbnail,
            document.SchemaVersion,
            document.Version,
            document.SelectedPackId,
            blob.Properties.CreatedOn,
            blob.Properties.LastModified,
            blob.Properties.ETag);
    }

    private async Task<UserParticleEffectListItem?> CreateUserParticleEffectListItemAsync(
        StoredBlobItem blobItem,
        string scopeKey,
        string effectType,
        CancellationToken cancellationToken)
    {
        var rootPrefix = BuildUserParticleEffectsRootPrefix(scopeKey, effectType);
        var relativeBlobPath = TrimPrefix(rootPrefix, blobItem.Name);
        var blob = await _particleEffectsStore.DownloadAsync(blobItem.Name, cancellationToken);
        if (blob is null)
        {
            return null;
        }

        var document = DeserializeStoredParticleEffectDocument(blob.Content.ToString());

        return new UserParticleEffectListItem(
            document.Id,
            document.Name,
            document.Type,
            relativeBlobPath,
            document.SchemaVersion,
            document.Version,
            blob.Properties.CreatedOn,
            blob.Properties.LastModified,
            blob.Properties.ETag);
    }

    private static bool MatchesStackStampFilters(
        UserStackStampListItem item,
        string? search,
        string? tag)
    {
        var matchesSearch = string.IsNullOrWhiteSpace(search)
            || item.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
            || item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(item.Description)
                && item.Description.Contains(search, StringComparison.OrdinalIgnoreCase));

        var matchesTag = string.IsNullOrWhiteSpace(tag)
            || item.Tags.Any(existingTag => string.Equals(existingTag, tag, StringComparison.OrdinalIgnoreCase));

        return matchesSearch && matchesTag;
    }

    private async Task<StoredStackStampDocument?> GetStoredStackStampDocumentAsync(
        IBlobStore store,
        string blobName,
        CancellationToken cancellationToken)
    {
        var blob = await store.DownloadAsync(blobName, cancellationToken);
        return blob is null ? null : DeserializeStoredStackStampDocument(blob.Content.ToString());
    }

    private static StoredStackStampDocument DeserializeStoredStackStampDocument(string json)
    {
        var document = JsonSerializer.Deserialize<StoredStackStampDocument>(json, JsonOptions);
        if (document is null)
        {
            throw new InvalidOperationException("Stack stamp document could not be parsed.");
        }

        return document;
    }

    private async Task<StoredEditorCharacterDocument?> GetStoredEditorCharacterDocumentAsync(
        IBlobStore store,
        string blobName,
        CancellationToken cancellationToken)
    {
        var blob = await store.DownloadAsync(blobName, cancellationToken);
        return blob is null ? null : DeserializeStoredEditorCharacterDocument(blob.Content.ToString());
    }

    private static StoredEditorCharacterDocument DeserializeStoredEditorCharacterDocument(string json)
    {
        var document = JsonSerializer.Deserialize<StoredEditorCharacterDocument>(json, JsonOptions);
        if (document is null)
        {
            throw new InvalidOperationException("Character document could not be parsed.");
        }

        return document;
    }

    private async Task<StoredParticleEffectDocument?> GetStoredParticleEffectDocumentAsync(
        IBlobStore store,
        string blobName,
        CancellationToken cancellationToken)
    {
        var blob = await store.DownloadAsync(blobName, cancellationToken);
        return blob is null ? null : DeserializeStoredParticleEffectDocument(blob.Content.ToString());
    }

    private static StoredParticleEffectDocument DeserializeStoredParticleEffectDocument(string json)
    {
        var document = JsonSerializer.Deserialize<StoredParticleEffectDocument>(json, JsonOptions);
        if (document is null)
        {
            throw new InvalidOperationException("Particle effect document could not be parsed.");
        }

        return document;
    }

    private static Dictionary<string, string> BuildStackStampBlobMetadata(StoredStackStampDocument document)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = document.Id,
            ["name"] = document.Name,
            ["schemaversion"] = document.SchemaVersion.ToString(),
            ["version"] = document.Version.ToString(),
            ["entrycount"] = document.EntryCount.ToString(),
            ["haspreview"] = document.HasPreview ? "true" : "false"
        };
    }

    private static Dictionary<string, string> BuildEditorCharacterBlobMetadata(StoredEditorCharacterDocument document)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = document.Id,
            ["name"] = document.Name,
            ["schemaversion"] = document.SchemaVersion.ToString(),
            ["version"] = document.Version.ToString(),
            ["hasthumbnail"] = document.HasThumbnail ? "true" : "false"
        };

        if (!string.IsNullOrWhiteSpace(document.SelectedPackId))
        {
            metadata["selectedpackid"] = document.SelectedPackId;
        }

        return metadata;
    }

    private static Dictionary<string, string> BuildParticleEffectBlobMetadata(StoredParticleEffectDocument document)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = document.Id,
            ["name"] = document.Name,
            ["type"] = document.Type,
            ["schemaversion"] = document.SchemaVersion.ToString(),
            ["version"] = document.Version.ToString()
        };
    }

    private static StoredStackStampDocument BuildStoredStackStampDocument(
        string id,
        string name,
        string? description,
        string[] tags,
        StackStampDefinitionDto definition,
        int? currentVersion,
        bool hasPreview)
    {
        var tileReferences = definition.Entries
            .Where(entry => string.Equals(entry.EntityType, "tile", StringComparison.OrdinalIgnoreCase))
            .Select(entry => TryGetPayloadString(entry.Payload, "tileId"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var characterReferences = definition.Entries
            .Where(entry => string.Equals(entry.EntityType, "character", StringComparison.OrdinalIgnoreCase))
            .Select(entry => TryGetPayloadString(entry.Payload, "characterId"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var footprint = BuildFootprint(definition);

        return new StoredStackStampDocument(
            id,
            name,
            description,
            definition.SchemaVersion,
            (currentVersion ?? 0) + 1,
            tags,
            definition.Entries.Length,
            tileReferences,
            characterReferences,
            footprint,
            hasPreview,
            definition);
    }

    private static StackStampFootprintResponse BuildFootprint(StackStampDefinitionDto definition)
    {
        var minDx = definition.Entries.Min(entry => entry.Dx);
        var minDy = definition.Entries.Min(entry => entry.Dy);
        var maxDx = definition.Entries.Max(entry => entry.Dx);
        var maxDy = definition.Entries.Max(entry => entry.Dy);

        return new StackStampFootprintResponse(
            minDx,
            minDy,
            maxDx,
            maxDy,
            maxDx - minDx + 1,
            maxDy - minDy + 1);
    }

    private static string? TryGetPayloadString(JsonElement payload, string propertyName)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private string BuildUserGamesRootPrefix(string scopeKey)
        => BuildBlobName(_options.UserGamesPrefix, $"users/{scopeKey}/saves");

    private string BuildUserPreferencesRootPrefix(string scopeKey)
        => BuildBlobName(_options.UserPreferencesPrefix, $"users/{scopeKey}");

    private string BuildUserEditorCharactersRootPrefix(string scopeKey)
        => BuildBlobName(_options.CharactersPrefix, $"users/{scopeKey}/characters");

    private string BuildUserStackStampsRootPrefix(string scopeKey)
        => BuildBlobName(_options.StackStampsPrefix, $"users/{scopeKey}/stack-stamps");

    private string BuildUserParticleEffectsRootPrefix(string scopeKey, string effectType)
        => BuildBlobName(_options.ParticleEffectsPrefix, $"users/{scopeKey}/{ToParticleEffectPathSegment(effectType)}");

    private static string BuildStackStampDefinitionRelativePath(string stackStampId)
        => $"{stackStampId}/definition.json";

    private static string BuildStackStampPreviewRelativePath(string stackStampId)
        => $"{stackStampId}/preview.png";

    private static string BuildEditorCharacterDefinitionRelativePath(string characterId)
        => $"{characterId}/definition.json";

    private static string BuildEditorCharacterThumbnailRelativePath(string characterId)
        => $"{characterId}/thumbnail.png";

    private static string BuildParticleEffectRelativePath(string particleEffectId)
        => $"{particleEffectId}.json";

    internal static string NormalizeGameId(string gameId)
    {
        var normalized = InvalidGameIdCharacters.Replace(gameId.Trim(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("A valid gameId is required.", nameof(gameId));
        }

        return normalized;
    }

    private static int? TryParseNullableInt(string? value)
    {
        return int.TryParse(value, out var parsed) ? parsed : null;
    }

    private static Dictionary<string, string> BuildGameBlobMetadata(
        string gameId,
        string name,
        string storedFormat,
        string? storedSchema,
        int? storedVersion)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gameid"] = gameId,
            ["name"] = name,
            ["format"] = storedFormat
        };

        if (!string.IsNullOrWhiteSpace(storedSchema))
        {
            metadata["schema"] = storedSchema;
        }

        if (storedVersion.HasValue)
        {
            metadata["schemaversion"] = storedVersion.Value.ToString();
        }

        return metadata;
    }

    private static string ResolveStoredGameFormat(string? metadataFormat, JsonElement payload)
    {
        if (string.Equals(metadataFormat, StoredFormatCanonical, StringComparison.OrdinalIgnoreCase))
        {
            return StoredFormatCanonical;
        }

        if (string.Equals(metadataFormat, StoredFormatLegacy, StringComparison.OrdinalIgnoreCase))
        {
            return StoredFormatLegacy;
        }

        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("document", out var documentNode)
            && documentNode.ValueKind == JsonValueKind.Object
            && documentNode.TryGetProperty("schema", out var schemaNode)
            && schemaNode.ValueKind == JsonValueKind.String
            && string.Equals(schemaNode.GetString(), StoredSchemaKsGame, StringComparison.Ordinal))
        {
            return StoredFormatCanonical;
        }

        return StoredFormatLegacy;
    }

    public static string NormalizeStackStampId(string stackStampId)
    {
        var normalized = InvalidStackStampIdCharacters.Replace(stackStampId.Trim(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("A valid stackStampId is required.", nameof(stackStampId));
        }

        return normalized;
    }

    public static string NormalizeCharacterId(string characterId)
    {
        var normalized = InvalidCharacterIdCharacters.Replace(characterId.Trim(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("A valid characterId is required.", nameof(characterId));
        }

        return normalized;
    }

    public static string NormalizeParticleEffectId(string particleEffectId)
    {
        var normalized = InvalidParticleEffectIdCharacters.Replace(particleEffectId.Trim(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("A valid particleEffectId is required.", nameof(particleEffectId));
        }

        return normalized;
    }

    private static string ToParticleEffectPathSegment(string effectType)
        => effectType switch
        {
            _ when string.Equals(effectType, ParticleEffectTypeFootTrail, StringComparison.OrdinalIgnoreCase) => "foot-trails",
            _ when string.Equals(effectType, ParticleEffectTypeLandingImpact, StringComparison.OrdinalIgnoreCase) => "landing-impacts",
            _ => NormalizeParticleEffectId(effectType)
        };

    private static void EnsureWriteConditionIsValid(string? ifMatchEtag, bool createOnly)
    {
        if (!createOnly && string.IsNullOrWhiteSpace(ifMatchEtag))
        {
            throw new ArgumentException("An etag is required for updates.", nameof(ifMatchEtag));
        }
    }

    private static BlobWriteOptions BuildConditionalJsonWriteOptions(
        IReadOnlyDictionary<string, string> metadata,
        string? ifMatchEtag,
        bool createOnly)
    {
        EnsureWriteConditionIsValid(ifMatchEtag, createOnly);

        return createOnly
            ? new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfNotExists)
            : new BlobWriteOptions("application/json", metadata, BlobWriteCondition.IfMatch, ifMatchEtag);
    }
    private static string[] NormalizeTags(IReadOnlyList<string>? tags)
    {
        return (tags ?? [])
            .Select(tag => tag?.Trim())
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

}




