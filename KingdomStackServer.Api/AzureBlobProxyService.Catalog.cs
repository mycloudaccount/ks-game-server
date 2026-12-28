using System.Security.Cryptography;
using System.Text.Json;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api;

// #155 slice 2: catalog branches for stack stamps and saved characters. Each public stamp and character method in
// AzureBlobProxyService calls one of these only when CatalogSources was injected by an explicit test-host composition.
// They keep the legacy request and response semantics (409 for an existing id on create, not-found for a missing update,
// 412 for a mismatched If-Match) and add one guarantee: a document, its sidecar files and the placement input the
// registry reads always change in one transaction.
public partial class AzureBlobProxyService
{
    private const string StampKind = "stamp";
    private const string CharacterKind = "character";

    private static string Unquote(string? etag) => (etag ?? string.Empty).Trim().Trim('"');

    private static string Quote(string revision) => $"\"{revision}\"";

    private static string? Digest(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>The list-page view of a stored document: the document without its large payload property.</summary>
    private static string SummaryOf<T>(T document, string payloadProperty)
    {
        var node = JsonSerializer.SerializeToNode(document, JsonOptions)!.AsObject();
        node.Remove(payloadProperty);
        return node.ToJsonString();
    }

    private static T FromListing<T>(BundleListing entry, byte[]? document, Func<byte[], T> parse) =>
        document is { } bytes ? parse(bytes) : JsonSerializer.Deserialize<T>(entry.Summary!, JsonOptions) ?? throw new InvalidDataException("Unreadable summary.");

    /// <summary>A legacy continuation token is the last id returned; blank means the start.</summary>
    private static string? ContinuationOf(string? token) => string.IsNullOrWhiteSpace(token) ? null : token;

    private static AzureBlobContent BundleContent(BundleListing entry, BundleFile file, byte[] bytes) => new()
    {
        Content = new MemoryStream(bytes, writable: false),
        ContentType = file.ContentType,
        ContentLength = bytes.Length,
        ETag = Quote(entry.Revision),
        LastModified = entry.Modified
    };

    // ---- stack stamps ----

    private static StoredStackStampDocument StampDocument(byte[] bytes) =>
        DeserializeStoredStackStampDocument(System.Text.Encoding.UTF8.GetString(bytes));

    private static UserStackStampListItem StampItem(BundleListing entry, StoredStackStampDocument document) => new(
        document.Id, document.Name, document.Description, BuildStackStampDefinitionRelativePath(document.Id), document.HasPreview,
        document.SchemaVersion, document.Version, document.Tags, document.Footprint, document.EntryCount, document.TileReferences,
        document.CharacterReferences, entry.Created, entry.Modified, Quote(entry.ClientRevision));

    private static async Task<UserStackStampListResult> CatalogListStampsAsync(
        CatalogSources catalog, string scopeKey, string? prefix, string? search, string? tag, int? limit, string? continuationToken, CancellationToken ct)
    {
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var normalizedPrefix = prefix?.Trim().Trim('/');
        var (page, next) = await catalog.ListBundlesPageAsync(scopeKey, StampKind, ContinuationOf(continuationToken), pageSize,
            (entry, document) => StampItem(entry, FromListing(entry, document, StampDocument)),
            item => (string.IsNullOrWhiteSpace(normalizedPrefix) || item.BlobPath.StartsWith(normalizedPrefix, StringComparison.Ordinal))
                && MatchesStackStampFilters(item, search?.Trim(), tag?.Trim()), ct);
        return new UserStackStampListResult(page.ToArray(), next);
    }

    private static async Task<bool> CatalogStampNameExistsAsync(CatalogSources catalog, string scopeKey, string name, string? excludeId, CancellationToken ct)
    {
        var excluded = string.IsNullOrWhiteSpace(excludeId) ? null : NormalizeStackStampId(excludeId);
        return await catalog.NameTakenAsync(scopeKey, StampKind, name, excluded, ct);
    }

    private static async Task<UserStackStampContent?> CatalogGetStampAsync(CatalogSources catalog, string scopeKey, string stackStampId, CancellationToken ct)
    {
        var id = NormalizeStackStampId(stackStampId);
        if (await catalog.ReadBundleAsync(scopeKey, StampKind, id, ct) is not { } found) return null;
        var document = StampDocument(found.Document);
        return new UserStackStampContent(document.Id, document.Name, document.Description, BuildStackStampDefinitionRelativePath(id),
            document.HasPreview, document.SchemaVersion, document.Version, document.Tags, found.Entry.Created, found.Entry.Modified,
            Quote(found.Entry.ClientRevision), document.Definition);
    }

    private static async Task<UserStackStampSaveResult> CatalogSaveStampAsync(
        CatalogSources catalog, string scopeKey, string stackStampId, string name, string? description, IReadOnlyList<string>? tags,
        StackStampDefinitionDto definition, byte[]? previewBytes, string? previewContentType, string? ifMatchEtag, bool clearPreview,
        bool createOnly, CancellationToken ct)
    {
        var id = NormalizeStackStampId(stackStampId);
        var fingerprint = CatalogSources.Fingerprint("save-stamp", id, name, description, tags, JsonSerializer.Serialize(definition, JsonOptions),
            Digest(previewBytes), previewContentType, ifMatchEtag, clearPreview, createOnly);
        if (await catalog.ReplayBundleAsync(scopeKey, fingerprint, ct) is { } replay) return StampSaved(id, replay.Entry, StampDocument(replay.Document));
        var current = await catalog.ReadBundleAsync(scopeKey, StampKind, id, ct);
        StoredStackStampDocument? existing = null;
        if (createOnly)
        {
            if (current != null) throw new BlobConditionFailedException(409, $"Stack stamp '{id}' already exists.");
        }
        else
        {
            if (current is not { } live) throw new FileNotFoundException($"Stack stamp '{id}' was not found.");
            EnsureWriteConditionIsValid(ifMatchEtag, createOnly);
            if (Unquote(ifMatchEtag) != live.Entry.ClientRevision) throw new BlobConditionFailedException(412, "The stack stamp was modified by another request.");
            existing = StampDocument(live.Document);
        }

        var put = new Dictionary<string, (byte[], string)>();
        var remove = new List<string>();
        var hasPreview = existing?.HasPreview ?? false;
        if (previewBytes is not null)
        {
            put["preview.png"] = (previewBytes, string.IsNullOrWhiteSpace(previewContentType) ? "image/png" : previewContentType);
            hasPreview = true;
        }
        else if (clearPreview)
        {
            remove.Add("preview.png");
            hasPreview = false;
        }

        var document = BuildStoredStackStampDocument(id, name, description, NormalizeTags(tags), definition, existing?.Version, hasPreview);
        var input = JsonSerializer.SerializeToUtf8Bytes(StackStampLibrary.ToSource(id, document.Name, definition));
        var entry = await catalog.CommitBundleAsync(scopeKey, StampKind, id, current?.Entry.Revision,
            new BundleWrite(JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions), put, remove, input, document.Name, SummaryOf(document, "definition")), fingerprint, ct);
        return StampSaved(id, entry, document);
    }

    private static UserStackStampSaveResult StampSaved(string id, BundleListing entry, StoredStackStampDocument document) => new(
        document.Id, document.Name, document.Description, BuildStackStampDefinitionRelativePath(id), document.HasPreview, document.SchemaVersion,
        document.Version, document.Tags, entry.Created, entry.Modified, Quote(entry.ClientRevision), document.Definition);

    private static async Task<AzureBlobContent?> CatalogBundleFileAsync(CatalogSources catalog, string scopeKey, string kind, string id, string file, CancellationToken ct) =>
        await catalog.ReadBundleFileAsync(scopeKey, kind, id, file, ct) is { } found ? BundleContent(found.Entry, found.File, found.Bytes) : null;

    // ---- particle effects ----
    // Not placement inputs today, so they have no registry source row. In catalog mode the catalog is their only writer,
    // so their revisions are pinned in the same ordered log a later published-assets pin can reference.

    private static string EffectKind(string effectType) => "effect-" + effectType;

    private static StoredParticleEffectDocument EffectDocument(byte[] bytes) =>
        DeserializeStoredParticleEffectDocument(System.Text.Encoding.UTF8.GetString(bytes));

    private static async Task<UserParticleEffectListResult> CatalogListEffectsAsync(
        CatalogSources catalog, string scopeKey, string effectType, string? prefix, int? limit, string? continuationToken, CancellationToken ct)
    {
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var normalizedPrefix = prefix?.Trim().Trim('/');
        var (page, next) = await catalog.ListBundlesPageAsync(scopeKey, EffectKind(effectType), ContinuationOf(continuationToken), pageSize,
            (entry, bytes) =>
            {
                var document = FromListing(entry, bytes, EffectDocument);
                return new UserParticleEffectListItem(document.Id, document.Name, document.Type, BuildParticleEffectRelativePath(document.Id),
                    document.SchemaVersion, document.Version, entry.Created, entry.Modified, Quote(entry.ClientRevision));
            },
            item => string.IsNullOrWhiteSpace(normalizedPrefix) || item.BlobPath.StartsWith(normalizedPrefix, StringComparison.Ordinal), ct);
        return new UserParticleEffectListResult(page.ToArray(), next);
    }

    private static async Task<UserParticleEffectContent?> CatalogGetEffectAsync(CatalogSources catalog, string scopeKey, string effectType, string particleEffectId, CancellationToken ct)
    {
        var id = NormalizeParticleEffectId(particleEffectId);
        if (await catalog.ReadBundleAsync(scopeKey, EffectKind(effectType), id, ct) is not { } found) return null;
        var document = EffectDocument(found.Document);
        return new UserParticleEffectContent(document.Id, document.Name, document.Type, BuildParticleEffectRelativePath(id), document.SchemaVersion,
            document.Version, found.Entry.Created, found.Entry.Modified, Quote(found.Entry.ClientRevision), document.Effect);
    }

    private static async Task<UserParticleEffectSaveResult> CatalogSaveEffectAsync(
        CatalogSources catalog, string scopeKey, string effectType, string particleEffectId, string name, JsonElement effect,
        string? ifMatchEtag, bool createOnly, CancellationToken ct)
    {
        var id = NormalizeParticleEffectId(particleEffectId);
        var kind = EffectKind(effectType);
        var fingerprint = CatalogSources.Fingerprint("save-effect", effectType, id, name, effect.GetRawText(), ifMatchEtag, createOnly);
        if (await catalog.ReplayBundleAsync(scopeKey, fingerprint, ct) is { } replay) return EffectSaved(id, replay.Entry, EffectDocument(replay.Document));
        var current = await catalog.ReadBundleAsync(scopeKey, kind, id, ct);
        StoredParticleEffectDocument? existing = null;
        if (createOnly)
        {
            if (current != null) throw new BlobConditionFailedException(409, $"Particle effect '{id}' already exists.");
        }
        else
        {
            if (current is not { } live) throw new FileNotFoundException($"Particle effect '{id}' was not found.");
            EnsureWriteConditionIsValid(ifMatchEtag, createOnly);
            if (Unquote(ifMatchEtag) != live.Entry.ClientRevision) throw new BlobConditionFailedException(412, "The particle effect was modified by another request.");
            existing = EffectDocument(live.Document);
        }

        var document = new StoredParticleEffectDocument(id, name, effectType, 1, (existing?.Version ?? 0) + 1, effect);
        var entry = await catalog.CommitBundleAsync(scopeKey, kind, id, current?.Entry.Revision,
            new BundleWrite(JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions), new Dictionary<string, (byte[], string)>(), [], null, null, SummaryOf(document, "effect")), fingerprint, ct);
        return EffectSaved(id, entry, document);
    }

    private static UserParticleEffectSaveResult EffectSaved(string id, BundleListing entry, StoredParticleEffectDocument document) => new(
        document.Id, document.Name, document.Type, BuildParticleEffectRelativePath(id), document.SchemaVersion, document.Version,
        entry.Created, entry.Modified, Quote(entry.ClientRevision), document.Effect);

    // ---- saved characters ----

    private static StoredEditorCharacterDocument CharacterDocument(byte[] bytes) =>
        DeserializeStoredEditorCharacterDocument(System.Text.Encoding.UTF8.GetString(bytes));

    private static async Task<UserEditorCharacterListResult> CatalogListCharactersAsync(
        CatalogSources catalog, string scopeKey, string? prefix, int? limit, string? continuationToken, CancellationToken ct)
    {
        var pageSize = Math.Clamp(limit ?? 50, 1, 200);
        var normalizedPrefix = prefix?.Trim().Trim('/');
        var (page, next) = await catalog.ListBundlesPageAsync(scopeKey, CharacterKind, ContinuationOf(continuationToken), pageSize,
            (entry, bytes) =>
            {
                var document = FromListing(entry, bytes, CharacterDocument);
                return new UserEditorCharacterListItem(document.Id, document.Name, BuildEditorCharacterDefinitionRelativePath(document.Id),
                    document.HasThumbnail, document.SchemaVersion, document.Version, document.SelectedPackId, entry.Created,
                    entry.Modified, Quote(entry.ClientRevision));
            },
            item => string.IsNullOrWhiteSpace(normalizedPrefix) || item.BlobPath.StartsWith(normalizedPrefix, StringComparison.Ordinal), ct);
        return new UserEditorCharacterListResult(page.ToArray(), next);
    }

    private static async Task<bool> CatalogCharacterNameExistsAsync(CatalogSources catalog, string scopeKey, string name, string? excludeId, CancellationToken ct)
    {
        var excluded = string.IsNullOrWhiteSpace(excludeId) ? null : NormalizeCharacterId(excludeId);
        return await catalog.NameTakenAsync(scopeKey, CharacterKind, name, excluded, ct);
    }

    private static async Task<UserEditorCharacterContent?> CatalogGetCharacterAsync(CatalogSources catalog, string scopeKey, string characterId, CancellationToken ct)
    {
        var id = NormalizeCharacterId(characterId);
        if (await catalog.ReadBundleAsync(scopeKey, CharacterKind, id, ct) is not { } found) return null;
        var document = CharacterDocument(found.Document);
        return new UserEditorCharacterContent(document.Id, document.Name, BuildEditorCharacterDefinitionRelativePath(id), document.HasThumbnail,
            document.SchemaVersion, document.Version, document.SelectedPackId, found.Entry.Created, found.Entry.Modified,
            Quote(found.Entry.ClientRevision), document.Definition);
    }

    private static async Task<UserEditorCharacterSaveResult> CatalogSaveCharacterAsync(
        CatalogSources catalog, string scopeKey, string characterId, string name, EditorCharacterDefinitionDto definition,
        byte[]? thumbnailBytes, string? thumbnailContentType, string? ifMatchEtag, bool clearThumbnail, bool createOnly, CancellationToken ct)
    {
        var id = NormalizeCharacterId(characterId);
        var fingerprint = CatalogSources.Fingerprint("save-character", id, name, JsonSerializer.Serialize(definition, JsonOptions),
            Digest(thumbnailBytes), thumbnailContentType, ifMatchEtag, clearThumbnail, createOnly);
        if (await catalog.ReplayBundleAsync(scopeKey, fingerprint, ct) is { } replay) return CharacterSaved(id, replay.Entry, CharacterDocument(replay.Document));
        var current = await catalog.ReadBundleAsync(scopeKey, CharacterKind, id, ct);
        StoredEditorCharacterDocument? existing = null;
        if (createOnly)
        {
            if (current != null) throw new BlobConditionFailedException(409, $"Character '{id}' already exists.");
        }
        else
        {
            if (current is not { } live) throw new FileNotFoundException($"Character '{id}' was not found.");
            EnsureWriteConditionIsValid(ifMatchEtag, createOnly);
            if (Unquote(ifMatchEtag) != live.Entry.ClientRevision) throw new BlobConditionFailedException(412, "The character was modified by another request.");
            existing = CharacterDocument(live.Document);
        }

        var put = new Dictionary<string, (byte[], string)>();
        var remove = new List<string>();
        var hasThumbnail = existing?.HasThumbnail ?? false;
        if (thumbnailBytes is not null)
        {
            put["thumbnail.png"] = (thumbnailBytes, string.IsNullOrWhiteSpace(thumbnailContentType) ? "image/png" : thumbnailContentType);
            hasThumbnail = true;
        }
        else if (clearThumbnail)
        {
            remove.Add("thumbnail.png");
            hasThumbnail = false;
        }

        var document = new StoredEditorCharacterDocument(id, name, 1, (existing?.Version ?? 0) + 1, definition.SelectedPackId, hasThumbnail, definition);
        var input = JsonSerializer.SerializeToUtf8Bytes(CharacterLibrary.ToWorldCharacter(id, document.Name, definition));
        var entry = await catalog.CommitBundleAsync(scopeKey, CharacterKind, id, current?.Entry.Revision,
            new BundleWrite(JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions), put, remove, input, document.Name, SummaryOf(document, "definition")), fingerprint, ct);
        return CharacterSaved(id, entry, document);
    }

    private static UserEditorCharacterSaveResult CharacterSaved(string id, BundleListing entry, StoredEditorCharacterDocument document) => new(
        document.Id, document.Name, BuildEditorCharacterDefinitionRelativePath(id), document.HasThumbnail, document.SchemaVersion, document.Version,
        document.SelectedPackId, entry.Created, entry.Modified, Quote(entry.ClientRevision), document.Definition);

    /// <summary>Sheet and manifest change together. The placement input is untouched, so publication tickets stay valid.</summary>
    private static async Task<bool> CatalogSaveSpritesAsync(CatalogSources catalog, string scopeKey, string characterId, byte[] sheetBytes, string manifestJson, CancellationToken ct)
    {
        var id = NormalizeCharacterId(characterId);
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestJson);
        var fingerprint = CatalogSources.Fingerprint("save-sprites", id, Digest(sheetBytes), Digest(manifestBytes));
        if (await catalog.ReplayBundleAsync(scopeKey, fingerprint, ct) is not null) return true;
        if (await catalog.ReadBundleAsync(scopeKey, CharacterKind, id, ct) is not { } current) return false;
        await catalog.CommitBundleAsync(scopeKey, CharacterKind, id, current.Entry.Revision, new BundleWrite(null,
            new Dictionary<string, (byte[], string)>
            {
                ["sprites.png"] = (sheetBytes, "image/png"),
                ["sprites.json"] = (manifestBytes, "application/json"),
            }, [], null), fingerprint, ct);
        return true;
    }

    // ---- legacy import (#155 reconciliation) ----

    /// <summary>
    /// How the catalog writers would describe a stored legacy document: its id, unique name (stamps and characters), list
    /// summary and registry placement input. Built with the same functions the catalog writers use, so an imported row is
    /// indistinguishable from one the catalog wrote. Throws when the document cannot be read.
    /// </summary>
    internal static DescribedBundle DescribeLegacyBundle(string kind, byte[] document)
    {
        if (kind == StampKind)
        {
            var stamp = StampDocument(document);
            return new DescribedBundle(stamp.Id, stamp.Name, SummaryOf(stamp, "definition"),
                JsonSerializer.SerializeToUtf8Bytes(StackStampLibrary.ToSource(stamp.Id, stamp.Name, stamp.Definition)));
        }
        if (kind == CharacterKind)
        {
            var character = CharacterDocument(document);
            return new DescribedBundle(character.Id, character.Name, SummaryOf(character, "definition"),
                JsonSerializer.SerializeToUtf8Bytes(CharacterLibrary.ToWorldCharacter(character.Id, character.Name, character.Definition)));
        }
        if (kind.StartsWith("effect-", StringComparison.Ordinal))
        {
            var effect = EffectDocument(document);
            if (EffectKind(effect.Type) != kind) throw new InvalidDataException($"The effect is of type '{effect.Type}', not '{kind}'.");
            return new DescribedBundle(effect.Id, null, SummaryOf(effect, "effect"), null);
        }
        throw new InvalidDataException($"Unknown bundle kind '{kind}'.");
    }
}