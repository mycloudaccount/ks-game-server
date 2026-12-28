using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace KingdomStackServer.Api.Controllers;

[ApiController]
[Route("api/assets/tiles")]
public class AssetsController : ControllerBase
{
    private const string StoredFormatCanonical = "canonical";
    private const string StoredFormatLegacy = "legacy";
    private readonly AzureBlobProxyService _azureBlobProxyService;
    private readonly AzureBlobProxyOptions _options;

    public AssetsController(
        AzureBlobProxyService azureBlobProxyService,
        IOptions<AzureBlobProxyOptions> options)
    {
        _azureBlobProxyService = azureBlobProxyService;
        _options = options.Value;
    }

    [HttpGet("list")]
    public async Task<IActionResult> ListTileAssets(
        [FromQuery] string? prefix,
        CancellationToken cancellationToken)
    {
        var items = await _azureBlobProxyService.ListTileAssetsAsync(prefix, cancellationToken);
        var normalizedPrefix = prefix?.Trim('/');

        var response = new TileAssetListResponse(
            normalizedPrefix ?? string.Empty,
            items.Count,
            items.Select(item => new TileAssetListResponseItem(
                Path.GetFileNameWithoutExtension(item.BlobPath),
                Path.GetFileName(item.BlobPath),
                item.BlobPath,
                $"{Request.Scheme}://{Request.Host}/api/assets/tiles/{item.BlobPath}",
                item.ContentLength,
                item.LastModified))
                .ToArray());

        return Ok(response);
    }


    [HttpGet("/api/assets/character-source-packs/list")]
    public async Task<IActionResult> ListCharacterSourcePackAssets(
        [FromQuery] string? prefix,
        CancellationToken cancellationToken)
    {
        var items = await _azureBlobProxyService.ListCharacterSourcePackAssetsAsync(prefix, cancellationToken);
        var normalizedPrefix = prefix?.Trim('/');
        var packItems = items
            .Where(item => item.BlobPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var response = new TileAssetListResponse(
            normalizedPrefix ?? string.Empty,
            packItems.Length,
            packItems.Select(item => new TileAssetListResponseItem(
                Path.GetFileNameWithoutExtension(item.BlobPath),
                Path.GetFileName(item.BlobPath),
                item.BlobPath,
                $"{Request.Scheme}://{Request.Host}/api/assets/character-source-packs/{item.BlobPath}",
                item.ContentLength,
                item.LastModified))
                .ToArray());

        return Ok(response);
    }

    [HttpGet("catalog")]
    public async Task<IActionResult> GetTileCatalog(CancellationToken cancellationToken)
    {
        var manifest = await _azureBlobProxyService.GetTileManifestModelAsync(cancellationToken);
        var response = new TileCatalogResponse
        {
            Version = manifest.Version,
            GeneratedBy = manifest.GeneratedBy,
            Tiles = manifest.Tiles.Select(tile => new TileCatalogItem
            {
                Id = tile.Id,
                Kind = tile.Kind,
                Images = tile.Images,
                ImageUrls = tile.Images.ToDictionary(
                    pair => pair.Key,
                    pair => $"{Request.Scheme}://{Request.Host}/api/assets/tiles/{pair.Value}"),
                Variants = tile.Variants,
                UiColor = tile.UiColor,
                PhaserColor = tile.PhaserColor,
                Properties = tile.Properties,
                Metadata = tile.Metadata
            }).ToArray()
        };

        return Ok(response);
    }

    [HttpGet("tiles.json")]
    public async Task<IActionResult> GetTilesManifest(CancellationToken cancellationToken)
    {
        var manifest = await _azureBlobProxyService.GetTilesManifestAsync(cancellationToken);
        return Content(manifest, "application/json");
    }

    [HttpGet("bundle")]
    public async Task<IActionResult> DownloadTilesBundle(CancellationToken cancellationToken)
    {
        var asset = await _azureBlobProxyService.GetTileAssetAsync(
            _options.TilesBundleFileName,
            cancellationToken);

        if (asset is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(asset))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return File(
            asset.Content,
            asset.ContentType,
            fileDownloadName: _options.TilesBundleFileName,
            enableRangeProcessing: true);
    }


    [HttpGet("/api/assets/character-source-packs/bundle")]
    public async Task<IActionResult> DownloadCharacterSourcePacksBundle(CancellationToken cancellationToken)
    {
        var asset = await _azureBlobProxyService.GetCharacterSourcePackAssetAsync(
            _options.CharacterSourcePacksBundleFileName,
            cancellationToken);

        if (asset is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(asset))

        {

            return StatusCode(StatusCodes.Status304NotModified);

        }

        return File(
            asset.Content,
            "application/zip",
            fileDownloadName: _options.CharacterSourcePacksBundleFileName,
            enableRangeProcessing: true);
    }

    [HttpGet("{**blobPath}")]
    public async Task<IActionResult> GetTileAsset(string blobPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(blobPath))
        {
            return BadRequest("A blob path is required.");
        }

        var asset = await _azureBlobProxyService.GetTileAssetAsync(blobPath, cancellationToken);
        if (asset is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(asset))

        {

            return StatusCode(StatusCodes.Status304NotModified);

        }

        var fileName = Path.GetFileName(blobPath);
        var contentType = blobPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip"
            : asset.ContentType;

        return File(
            asset.Content,
            contentType,
            fileDownloadName: fileName,
            enableRangeProcessing: true);
    }


    [HttpGet("/api/assets/character-source-packs/{**blobPath}")]
    public async Task<IActionResult> GetCharacterSourcePackAsset(string blobPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(blobPath))
        {
            return BadRequest("A blob path is required.");
        }

        var asset = await _azureBlobProxyService.GetCharacterSourcePackAssetAsync(blobPath, cancellationToken);
        if (asset is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(asset))

        {

            return StatusCode(StatusCodes.Status304NotModified);

        }

        var fileName = Path.GetFileName(blobPath);
        var contentType = blobPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip"
            : asset.ContentType;

        return File(
            asset.Content,
            contentType,
            fileDownloadName: fileName,
            enableRangeProcessing: true);
    }

    /// <summary>
    /// The shared enemy catalog (catalog.json) and each enemy's files (a GLB with its animations),
    /// from game-assets/enemies. Studio and Explorer read them; nobody writes them through the API.
    /// </summary>
    [HttpGet("/api/assets/enemies/{**blobPath}")]
    public async Task<IActionResult> GetEnemyAsset(string blobPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(blobPath))
        {
            return BadRequest("A blob path is required.");
        }

        var asset = await _azureBlobProxyService.GetEnemyAssetAsync(blobPath, cancellationToken);
        if (asset is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(asset))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var contentType = Path.GetExtension(blobPath).ToLowerInvariant() switch
        {
            ".glb" => "model/gltf-binary",
            ".json" => "application/json",
            _ => asset.ContentType,
        };
        return File(asset.Content, contentType, enableRangeProcessing: true);
    }

    [HttpPost("/api/assets/games")]
    [ApiExplorerSettings(IgnoreApi = true)]
    [Obsolete("Legacy file upload endpoint. Prefer POST /api/games for application saves.")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(262_144_000)]
    public async Task<IActionResult> UploadUserGameAsset(
        [FromForm] UploadUserGameAssetRequest request,
        CancellationToken cancellationToken)
    {
        if (request.File is null || request.File.Length == 0)
        {
            return BadRequest("A non-empty file is required.");
        }

        var fileName = Path.GetFileName(request.File.FileName);
        var blobPath = string.IsNullOrWhiteSpace(request.BlobPath)
            ? fileName
            : request.BlobPath.Trim();
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);

        await using var content = request.File.OpenReadStream();
        var result = await _azureBlobProxyService.UploadUserGameAsync(
            userContext.ScopeKey,
            blobPath,
            content,
            request.File.ContentType,
            cancellationToken,
            Request.Headers[Publishing.StudioFields.Header].ToString());

        return Ok(result);
    }

    [HttpPost("/api/games")]
    public async Task<IActionResult> SaveGame(
        [FromBody] SaveGameRequest request,
        CancellationToken cancellationToken)
    {
        var gameId = request.GameId?.Trim();
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return BadRequest("A gameId is required.");
        }

        var hasDocument = request.Document is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null };
        var hasGame = request.Game is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null };
        if (!hasDocument && !hasGame)
        {
            return BadRequest("A canonical document or legacy game payload is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        if (PrepareSave(request, gameId, hasDocument) is not { } prepared)
            return preparedError!;
        var (payload, name, storedFormat, storedSchema, storedVersion) = prepared;

        var (fenceError, releaseFence) = await FenceCreatorImagesAsync(userContext.ScopeKey, payload, cancellationToken);
        if (fenceError is not null) return fenceError;
        UserGameSaveResult result;
        try
        {
            result = await _azureBlobProxyService.SaveUserGameJsonAsync(
                userContext.ScopeKey,
                gameId,
                name,
                payload.GetRawText(),
                storedFormat,
                storedSchema,
                storedVersion,
                cancellationToken,
                Request.Headers[Publishing.StudioFields.Header].ToString());
        }
        finally { await releaseFence(); }

        return Ok(new UserGameMetadataResponse(
            result.GameId,
            result.Name,
            result.BlobPath,
            string.Empty,
            $"{Request.Scheme}://{Request.Host}/api/games/{result.GameId}",
            result.CreatedAt,
            result.LastModified,
            result.ContentLength,
            storedFormat,
            storedSchema,
            storedVersion));
    }

    private sealed record PreparedSave(JsonElement Payload, string Name, string Format, string? Schema, int? Version);

    /// <summary>The refusal from the last <see cref="PrepareSave"/> that returned null.</summary>
    private IActionResult? preparedError;

    /// <summary>
    /// The payload checks a save and a move share (after sign-in): canonical validation, embedded id and name, and the
    /// stored format metadata. Null with <see cref="preparedError"/> set when the payload is refused.
    /// </summary>
    private PreparedSave? PrepareSave(SaveGameRequest request, string gameId, bool hasDocument)
    {
        var requestName = request.Name?.Trim();
        var payload = hasDocument ? request.Document!.Value : request.Game!.Value;
        string storedFormat;
        string? storedSchema = null;
        int? storedVersion = null;
        string? embeddedGameId;
        string? embeddedGameName;

        if (hasDocument)
        {
            storedFormat = StoredFormatCanonical;
            storedSchema = CanonicalSave.TryGetNestedString(payload, "document", "schema");
            storedVersion = CanonicalSave.TryGetNestedInt(payload, "document", "version");
            embeddedGameId = CanonicalSave.TryGetNestedString(payload, "document", "id");
            embeddedGameName = CanonicalSave.TryGetNestedString(payload, "document", "name");

            if (CanonicalSave.Validate(payload, gameId, requestName) is { } issue)
            {
                preparedError = CanonicalValidationFailed(issue);
                return null;
            }
        }
        else
        {
            storedFormat = StoredFormatLegacy;
            embeddedGameId = TryGetEmbeddedString(payload, "gameId")
                ?? TryGetEmbeddedString(payload, "id");
            embeddedGameName = TryGetEmbeddedString(payload, "name");
        }

        if (!string.IsNullOrWhiteSpace(embeddedGameId)
            && !string.Equals(embeddedGameId, gameId, StringComparison.Ordinal))
        {
            preparedError = BadRequest("request.gameId must match the embedded game's id.");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(requestName)
            && !string.IsNullOrWhiteSpace(embeddedGameName)
            && !string.Equals(embeddedGameName, requestName, StringComparison.Ordinal))
        {
            preparedError = BadRequest("request.name must match the embedded game's name when provided.");
            return null;
        }

        var name = !string.IsNullOrWhiteSpace(requestName)
            ? requestName
            : !string.IsNullOrWhiteSpace(embeddedGameName)
                ? embeddedGameName
                : gameId;
        return new PreparedSave(payload, name, storedFormat, storedSchema, storedVersion);
    }

    /// <summary>
    /// Moves (or, with keepSource, copies) a save to a new game id as one catalog transaction: the source must still be at
    /// the If-Match revision and the destination must not exist. Requires an Idempotency-Key; resending the same request
    /// with the same key returns the original result and ETag. The source's published world and link are not touched.
    /// Catalog mode only: the legacy store has no atomic move and answers 501 without touching storage.
    /// </summary>
    /// <summary>
    /// #155 batch 12: where a creator image library is composed, a save or move that names creator pictures holds
    /// them for the length of the write, so a concurrent delete can't remove one the write is about to reference, and
    /// a picture that isn't in the owner's library is refused. Without a library (production today) nothing changes.
    /// </summary>
    private async Task<(IActionResult? Error, Func<Task> Release)> FenceCreatorImagesAsync(string owner, JsonElement payload, CancellationToken cancellationToken)
    {
        var fence = HttpContext?.RequestServices.GetService(typeof(Publishing.ICreatorReferenceFence)) as Publishing.ICreatorReferenceFence;
        if (fence is null) return (null, () => Task.CompletedTask);
        var ids = Publishing.PublishedAssetsSources.CreatorImageIds(payload);
        if (ids.Count == 0) return (null, () => Task.CompletedTask);
        var (token, problem) = await fence.ReserveAsync(owner, ids, cancellationToken);
        if (token is null) return (BadRequest(problem), () => Task.CompletedTask);
        return (null, () => fence.ReleaseAsync(owner, token, CancellationToken.None));
    }

    [HttpPost("/api/games/{fromId}/move")]
    public async Task<IActionResult> MoveGame(
        string fromId,
        [FromBody] MoveGameRequest request,
        CancellationToken cancellationToken)
    {
        var sourceId = fromId?.Trim();
        var gameId = request.ToGameId?.Trim();
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(gameId))
        {
            return BadRequest("The source game id and toGameId are required.");
        }

        var hasDocument = request.Document is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null };
        var hasGame = request.Game is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null };
        if (hasDocument == hasGame)
        {
            return BadRequest("Send exactly one of a canonical document or a legacy game payload.");
        }

        if (!_azureBlobProxyService.SupportsAtomicMove)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, "Moving a game needs the catalog store.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var save = new SaveGameRequest { GameId = gameId, Name = request.Name, Document = request.Document, Game = request.Game };
        if (PrepareSave(save, gameId, hasDocument) is not { } prepared)
            return preparedError!;
        if (!hasDocument)
        {
            // An ordinary legacy save may omit its embedded id and name; a move must state the destination's exactly.
            var embeddedId = TryGetEmbeddedString(prepared.Payload, "gameId") ?? TryGetEmbeddedString(prepared.Payload, "id");
            if (!string.Equals(embeddedId, gameId, StringComparison.Ordinal)
                || !string.Equals(TryGetEmbeddedString(prepared.Payload, "name"), prepared.Name, StringComparison.Ordinal))
            {
                return BadRequest("A moved legacy game must embed the destination id and name.");
            }
        }

        var (fenceError, releaseFence) = await FenceCreatorImagesAsync(userContext.ScopeKey, prepared.Payload, cancellationToken);
        if (fenceError is not null) return fenceError;
        UserGameSaveResult result;
        try
        {
            result = await _azureBlobProxyService.MoveUserGameJsonAsync(
                userContext.ScopeKey,
                sourceId,
                gameId,
                prepared.Name,
                prepared.Payload.GetRawText(),
                prepared.Format,
                prepared.Schema,
                prepared.Version,
                request.KeepSource == true,
                cancellationToken);
        }
        finally { await releaseFence(); }

        return Ok(new UserGameMetadataResponse(
            result.GameId,
            result.Name,
            result.BlobPath,
            string.Empty,
            $"{Request.Scheme}://{Request.Host}/api/games/{result.GameId}",
            result.CreatedAt,
            result.LastModified,
            result.ContentLength,
            prepared.Format,
            prepared.Schema,
            prepared.Version));
    }
    [HttpGet("/api/games")]
    public async Task<IActionResult> ListGames(
        [FromQuery] string? prefix,
        CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var items = await _azureBlobProxyService.ListUserGameAssetsAsync(userContext.ScopeKey, prefix, cancellationToken);
        var normalizedPrefix = prefix?.Trim('/') ?? string.Empty;

        return Ok(new GameListResponse(
            normalizedPrefix,
            items.Count,
            items.Select(item => new GameListItemResponse(
                item.GameId,
                item.Name,
                item.BlobPath,
                string.Empty,
                $"{Request.Scheme}://{Request.Host}/api/games/{item.GameId}",
                item.CreatedAt,
                item.LastModified,
                item.ContentLength,
                item.StoredFormat,
                item.StoredSchema,
                item.StoredVersion))
                .ToArray()));
    }

    [HttpPost("/api/preferences")]
    public async Task<IActionResult> SavePreferences(
        [FromBody] SaveUserPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Preferences is null || request.Preferences.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return BadRequest("A preferences payload is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var result = await _azureBlobProxyService.SaveUserPreferencesJsonAsync(
            userContext.ScopeKey,
            request.Preferences.Value.GetRawText(),
            cancellationToken);

        return Ok(new UserPreferencesResponse(
            result.BlobPath,
            result.ContentLength,
            result.CreatedAt,
            result.LastModified,
            $"{Request.Scheme}://{Request.Host}/api/preferences"));
    }

    [HttpGet("/api/preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var preferences = await _azureBlobProxyService.GetUserPreferencesJsonAsync(userContext.ScopeKey, cancellationToken);
        if (preferences is null)
        {
            return Ok(new UserPreferencesContentResponse(
                "preferences.json",
                0,
                null,
                null,
                CreateEmptyPreferencesJson()));
        }

        return Ok(new UserPreferencesContentResponse(
            preferences.BlobPath,
            preferences.ContentLength,
            preferences.CreatedAt,
            preferences.LastModified,
            preferences.Preferences));
    }

    [HttpDelete("/api/preferences")]
    public async Task<IActionResult> DeletePreferences(CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var deleted = await _azureBlobProxyService.DeleteUserPreferencesAsync(
            userContext.ScopeKey,
            cancellationToken);

        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("/api/client-messages")]
    public async Task<IActionResult> GetClientMessages(CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var messages = await _azureBlobProxyService.GetClientMessagesAsync(
            userContext,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(messages.ETag))
        {
            Response.Headers.ETag = messages.ETag;
        }

        if (messages.LastModified is not null)
        {
            Response.Headers.LastModified = messages.LastModified.Value.ToString("R");
        }

        return Ok(messages);
    }

    [HttpPost("/api/client-messages/{messageId}/read")]
    public async Task<IActionResult> MarkClientMessageRead(
        string messageId,
        CancellationToken cancellationToken)
    {
        var normalizedMessageId = messageId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedMessageId))
        {
            return BadRequest("A messageId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        await _azureBlobProxyService.MarkClientMessageReadAsync(
            userContext.ScopeKey,
            normalizedMessageId,
            cancellationToken);

        return NoContent();
    }

    [HttpPost("/api/client-messages/{messageId}/dismiss")]
    public async Task<IActionResult> DismissClientMessage(
        string messageId,
        CancellationToken cancellationToken)
    {
        var normalizedMessageId = messageId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedMessageId))
        {
            return BadRequest("A messageId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        await _azureBlobProxyService.DismissClientMessageAsync(
            userContext.ScopeKey,
            normalizedMessageId,
            cancellationToken);

        return NoContent();
    }

    [HttpPost("/api/client-messages/read-all")]
    public async Task<IActionResult> MarkAllClientMessagesRead(CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        await _azureBlobProxyService.MarkAllClientMessagesReadAsync(
            userContext,
            cancellationToken);

        return NoContent();
    }

    [HttpGet("/api/games/{gameId}")]
    public async Task<IActionResult> GetGame(
        string gameId,
        CancellationToken cancellationToken)
    {
        var normalizedGameId = gameId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedGameId))
        {
            return BadRequest("A gameId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var game = await _azureBlobProxyService.GetUserGameJsonAsync(userContext.ScopeKey, normalizedGameId, cancellationToken);
        if (game is null)
        {
            return NotFound();
        }

        return Ok(new GameResponse(
            game.GameId,
            game.Name,
            game.BlobPath,
            game.ContentLength,
            game.CreatedAt,
            game.LastModified,
            string.Empty,
            $"{Request.Scheme}://{Request.Host}/api/games/{game.GameId}",
            game.StoredFormat,
            game.StoredSchema,
            game.StoredVersion,
            game.Document,
            game.Game));
    }

    [HttpDelete("/api/games/{gameId}")]
    public async Task<IActionResult> DeleteGame(
        string gameId,
        CancellationToken cancellationToken)
    {
        var normalizedGameId = gameId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedGameId))
        {
            return BadRequest("A gameId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var deleted = await _azureBlobProxyService.DeleteUserGameAsync(
            userContext.ScopeKey,
            normalizedGameId,
            cancellationToken);

        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("/api/auth/dev-session")]
    public async Task<IActionResult> GetDevelopmentAuthSession(CancellationToken cancellationToken)
    {
        var hostEnvironment = HttpContext.RequestServices.GetRequiredService<IHostEnvironment>();
        if (!hostEnvironment.IsDevelopment())
        {
            return NotFound();
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var displayName = string.IsNullOrWhiteSpace(userContext.DisplayName)
            ? userContext.Email ?? userContext.ScopeKey
            : userContext.DisplayName;
        var userDetails = userContext.Email ?? displayName;

        return Ok(new
        {
            identityProvider = "development-azure",
            userId = userContext.ObjectId ?? userContext.ScopeKey,
            userDetails,
            userRoles = new[] { "anonymous", "authenticated", "local-dev" },
            claims = Array.Empty<object>(),
            displayName,
            email = userContext.Email
        });
    }

    [HttpGet("/api/assets/azure-identity")]
    public async Task<IActionResult> GetAzureStorageIdentity(CancellationToken cancellationToken)
    {
        var hostEnvironment = HttpContext.RequestServices.GetRequiredService<IHostEnvironment>();
        if (!hostEnvironment.IsDevelopment())
        {
            return NotFound();
        }

        var identity = await _azureBlobProxyService.GetStorageIdentityInfoAsync(cancellationToken);
        return Ok(identity);
    }

    // Caching headers for asset downloads; true means the browser's copy is current (send 304).
    private bool ApplyAssetHeaders(AzureBlobContent asset) => AssetResponseHeaders.Apply(HttpContext, asset);

    private static JsonElement CreateEmptyPreferencesJson()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    private static string? TryGetEmbeddedString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private IActionResult CanonicalValidationFailed(
        params CanonicalValidationIssueResponse[] issues)
    {
        return BadRequest(new CanonicalValidationErrorResponse(
            "canonical_validation_failed",
            "Canonical game document validation failed.",
            issues));
    }
}

