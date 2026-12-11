using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Mvc;

namespace KingdomStackServer.Api.Controllers;

[ApiController]
[Route("api/characters")]
public sealed class CharactersController : ControllerBase
{
    private const int MaxThumbnailBytes = 1024 * 1024;
    // A baked sheet is 4 rows of 8 frames of 256 px, about 300 KB. Base64 makes it a third larger,
    // and a Lambda request must stay under 6 MB.
    private const int MaxSpriteSheetBytes = 3 * 1024 * 1024;
    private const int MaxSpriteManifestChars = 32 * 1024;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    private readonly AzureBlobProxyService _azureBlobProxyService;

    public CharactersController(AzureBlobProxyService azureBlobProxyService)
    {
        _azureBlobProxyService = azureBlobProxyService;
    }

    [HttpGet]
    public async Task<IActionResult> ListCharacters(
        [FromQuery] string? prefix,
        [FromQuery] int? limit,
        [FromQuery] string? continuationToken,
        CancellationToken cancellationToken)
    {
        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var result = await _azureBlobProxyService.ListUserEditorCharactersAsync(
            userContext.ScopeKey,
            prefix,
            limit,
            continuationToken,
            cancellationToken);

        return Ok(new EditorCharacterListResponse(
            prefix?.Trim() ?? string.Empty,
            result.Items.Count,
            result.ContinuationToken,
            result.Items.Select(MapListItem).ToArray()));
    }

    [HttpGet("{characterId}")]
    public async Task<IActionResult> GetCharacter(
        string characterId,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var character = await _azureBlobProxyService.GetUserEditorCharacterAsync(
            userContext.ScopeKey,
            normalizedCharacterId,
            cancellationToken);

        if (character is null)
        {
            return NotFound();
        }

        return Ok(MapDetail(character));
    }

    [HttpPost]
    public async Task<IActionResult> CreateCharacter(
        [FromBody] CreateEditorCharacterRequest request,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateCreateOrUpdateRequest(request.Name, request.Definition);
        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        var thumbnailBytesResult = TryDecodeThumbnailPng(request.ThumbnailImageBase64, allowMissing: true);
        if (!thumbnailBytesResult.Success)
        {
            return BadRequest(thumbnailBytesResult.ErrorMessage);
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var characterId = $"char-{Guid.NewGuid():N}";

        if (await _azureBlobProxyService.UserEditorCharacterNameExistsAsync(
                userContext.ScopeKey,
                request.Name!.Trim(),
                excludeCharacterId: null,
                cancellationToken))
        {
            return Conflict("A character with this name already exists.");
        }

        try
        {
            var result = await _azureBlobProxyService.SaveUserEditorCharacterAsync(
                userContext.ScopeKey,
                characterId,
                request.Name!.Trim(),
                request.Definition!,
                thumbnailBytesResult.Bytes,
                thumbnailBytesResult.Bytes is null ? null : "image/png",
                null,
                clearThumbnail: false,
                createOnly: true,
                cancellationToken);

            return CreatedAtAction(
                nameof(GetCharacter),
                new { characterId = result.Id },
                MapDetail(result));
        }
        catch (BlobConditionFailedException ex) when (ex.Status == 409 || ex.Status == 412)
        {
            return Conflict("A character with this id already exists.");
        }
    }

    [HttpPut("{characterId}")]
    public async Task<IActionResult> UpdateCharacter(
        string characterId,
        [FromBody] UpdateEditorCharacterRequest request,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        var validationError = ValidateCreateOrUpdateRequest(request.Name, request.Definition);
        if (validationError is not null)
        {
            return BadRequest(validationError);
        }

        if (string.IsNullOrWhiteSpace(request.ETag))
        {
            return BadRequest("An etag is required for updates.");
        }

        if (!string.IsNullOrWhiteSpace(request.ThumbnailImageBase64) && request.ClearThumbnail == true)
        {
            return BadRequest("thumbnailImageBase64 and clearThumbnail cannot both be provided.");
        }

        var thumbnailBytesResult = TryDecodeThumbnailPng(request.ThumbnailImageBase64, allowMissing: true);
        if (!thumbnailBytesResult.Success)
        {
            return BadRequest(thumbnailBytesResult.ErrorMessage);
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);

        if (await _azureBlobProxyService.UserEditorCharacterNameExistsAsync(
                userContext.ScopeKey,
                request.Name!.Trim(),
                normalizedCharacterId,
                cancellationToken))
        {
            return Conflict("A character with this name already exists.");
        }

        try
        {
            var result = await _azureBlobProxyService.SaveUserEditorCharacterAsync(
                userContext.ScopeKey,
                normalizedCharacterId,
                request.Name!.Trim(),
                request.Definition!,
                thumbnailBytesResult.Bytes,
                thumbnailBytesResult.Bytes is null ? null : "image/png",
                request.ETag,
                request.ClearThumbnail == true,
                createOnly: false,
                cancellationToken);

            return Ok(MapDetail(result));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (BlobConditionFailedException ex) when (ex.Status == 412)
        {
            return StatusCode(StatusCodes.Status412PreconditionFailed, "The character was modified by another request.");
        }
    }

    [HttpDelete("{characterId}")]
    public async Task<IActionResult> DeleteCharacter(
        string characterId,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var deleted = await _azureBlobProxyService.DeleteUserEditorCharacterAsync(
            userContext.ScopeKey,
            normalizedCharacterId,
            cancellationToken);

        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("{characterId}/thumbnail")]
    public async Task<IActionResult> GetCharacterThumbnail(
        string characterId,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var thumbnail = await _azureBlobProxyService.GetUserEditorCharacterThumbnailAsync(
            userContext.ScopeKey,
            normalizedCharacterId,
            cancellationToken);

        if (thumbnail is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(thumbnail))

        {

            return StatusCode(StatusCodes.Status304NotModified);

        }
        return File(
            thumbnail.Content,
            thumbnail.ContentType,
            fileDownloadName: $"{normalizedCharacterId}.png",
            enableRangeProcessing: true);
    }

    /// <summary>Stores the character's baked sprites, replacing any earlier ones.</summary>
    [HttpPut("{characterId}/sprites")]
    public async Task<IActionResult> PutCharacterSprites(
        string characterId,
        [FromBody] SaveEditorCharacterSpritesRequest request,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        if (request.Manifest is not { ValueKind: System.Text.Json.JsonValueKind.Object } manifest)
        {
            return BadRequest("manifest must be a JSON object.");
        }

        var manifestJson = manifest.GetRawText();
        if (manifestJson.Length > MaxSpriteManifestChars)
        {
            return BadRequest($"manifest must be {MaxSpriteManifestChars / 1024} KB or smaller.");
        }

        var sheet = TryDecodePng(request.SheetImageBase64, allowMissing: false, MaxSpriteSheetBytes, "sprite sheet");
        if (!sheet.Success)
        {
            return BadRequest(sheet.ErrorMessage);
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var saved = await _azureBlobProxyService.SaveUserEditorCharacterSpritesAsync(
            userContext.ScopeKey,
            normalizedCharacterId,
            sheet.Bytes!,
            manifestJson,
            cancellationToken);
        return saved ? NoContent() : NotFound();
    }

    [HttpGet("{characterId}/sprites.json")]
    public Task<IActionResult> GetCharacterSpriteManifest(string characterId, CancellationToken cancellationToken)
        => GetCharacterSpriteFile(characterId, "sprites.json", "application/json", cancellationToken);

    [HttpGet("{characterId}/sprites.png")]
    public Task<IActionResult> GetCharacterSpriteSheet(string characterId, CancellationToken cancellationToken)
        => GetCharacterSpriteFile(characterId, "sprites.png", "image/png", cancellationToken);

    private async Task<IActionResult> GetCharacterSpriteFile(
        string characterId,
        string fileName,
        string contentType,
        CancellationToken cancellationToken)
    {
        var normalizedCharacterId = characterId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCharacterId))
        {
            return BadRequest("A characterId is required.");
        }

        var userContext = await _azureBlobProxyService.GetStorageUserContextAsync(cancellationToken);
        var file = await _azureBlobProxyService.GetUserEditorCharacterSpriteFileAsync(
            userContext.ScopeKey,
            normalizedCharacterId,
            fileName,
            cancellationToken);
        if (file is null)
        {
            return NotFound();
        }

        if (ApplyAssetHeaders(file))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return File(file.Content, contentType, enableRangeProcessing: true);
    }

    private EditorCharacterListItemResponse MapListItem(UserEditorCharacterListItem item)
    {
        return new EditorCharacterListItemResponse(
            item.Id,
            item.Name,
            item.BlobPath,
            BuildLoadUrl(item.Id),
            item.HasThumbnail ? BuildThumbnailUrl(item.Id) : null,
            item.SchemaVersion,
            item.Version,
            item.SelectedPackId,
            item.CreatedAt,
            item.LastModified,
            item.ETag);
    }

    private EditorCharacterResponse MapDetail(UserEditorCharacterContent item)
    {
        return new EditorCharacterResponse(
            item.Id,
            item.Name,
            item.BlobPath,
            BuildLoadUrl(item.Id),
            item.HasThumbnail ? BuildThumbnailUrl(item.Id) : null,
            item.SchemaVersion,
            item.Version,
            item.SelectedPackId,
            item.CreatedAt,
            item.LastModified,
            item.ETag,
            item.Definition);
    }

    private EditorCharacterResponse MapDetail(UserEditorCharacterSaveResult item)
    {
        return new EditorCharacterResponse(
            item.Id,
            item.Name,
            item.BlobPath,
            BuildLoadUrl(item.Id),
            item.HasThumbnail ? BuildThumbnailUrl(item.Id) : null,
            item.SchemaVersion,
            item.Version,
            item.SelectedPackId,
            item.CreatedAt,
            item.LastModified,
            item.ETag,
            item.Definition);
    }

    private string BuildLoadUrl(string characterId)
        => $"/api/characters/{characterId}";

    private string BuildThumbnailUrl(string characterId)
        => $"/api/characters/{characterId}/thumbnail";

    private static string? ValidateCreateOrUpdateRequest(
        string? name,
        EditorCharacterDefinitionDto? definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "A character name is required.";
        }

        if (definition is null)
        {
            return "A character definition is required.";
        }

        if (definition.Recipe is null)
        {
            return "A character recipe is required.";
        }

        if (definition.Recipe.EnabledAttachmentCategories is null)
        {
            return "enabledAttachmentCategories is required.";
        }

        if (definition.Recipe.SelectedModelIds is null)
        {
            return "selectedModelIds is required.";
        }

        if (definition.AttachmentPositionOffsets is null)
        {
            return "attachmentPositionOffsets is required.";
        }

        if (definition.AttachmentRotationOffsets is null)
        {
            return "attachmentRotationOffsets is required.";
        }

        return null;
    }

    private static (bool Success, byte[]? Bytes, string? ErrorMessage) TryDecodeThumbnailPng(
        string? thumbnailImageBase64,
        bool allowMissing)
        => TryDecodePng(thumbnailImageBase64, allowMissing, MaxThumbnailBytes, "thumbnail image");

    private static (bool Success, byte[]? Bytes, string? ErrorMessage) TryDecodePng(
        string? imageBase64,
        bool allowMissing,
        int maxBytes,
        string label)
    {
        if (string.IsNullOrWhiteSpace(imageBase64))
        {
            return allowMissing
                ? (true, null, null)
                : (false, null, $"A {label} is required.");
        }

        var normalized = imageBase64.Trim();
        var commaIndex = normalized.IndexOf(',');
        if (commaIndex >= 0)
        {
            normalized = normalized[(commaIndex + 1)..];
        }

        try
        {
            var bytes = Convert.FromBase64String(normalized);
            if (bytes.Length == 0)
            {
                return (false, null, $"The {label} was empty.");
            }

            if (bytes.Length > maxBytes)
            {
                return (false, null, $"The {label} must be {maxBytes / 1024} KB or smaller.");
            }

            if (bytes.Length < PngSignature.Length
                || !PngSignature.SequenceEqual(bytes.Take(PngSignature.Length)))
            {
                return (false, null, $"The {label} must be a PNG.");
            }

            return (true, bytes, null);
        }
        catch (FormatException)
        {
            return (false, null, $"The {label} was not valid base64.");
        }
    }

    // Caching headers for asset downloads; true means the browser's copy is current (send 304).
    private bool ApplyAssetHeaders(AzureBlobContent asset) => AssetResponseHeaders.Apply(HttpContext, asset);
}
