using System.Text.Json;
using System.Text.RegularExpressions;
using KingdomStack.World;

namespace LegacyExtract;

/// <summary>Regenerates what a chunk should contain. Null means no compatible generator exists for it.</summary>
public delegate byte[]? ChunkReference(string version, string scene, int cx);

/// <summary>Semantic checks over the frozen inventory. Errors block staging; info is recorded for review.</summary>
public static partial class Verifier
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("/users/([^/]+)/")] private static partial Regex UserPath();

    public static async Task<List<Finding>> VerifyAsync(
        IReadOnlyList<Entry> entries,
        Func<Entry, CancellationToken, Task<ObjectData?>> read,
        ChunkReference? chunkReference,
        IReadOnlyList<string>? allowedScopes,
        CancellationToken ct)
    {
        var findings = new List<Finding>();
        void Error(string code, string key, string message) => findings.Add(new("error", code, key, message));
        void Info(string code, string key, string message) => findings.Add(new("info", code, key, message));

        async Task<byte[]?> Bytes(Entry e) => (await read(e, ct))?.Bytes;

        foreach (var e in entries.Where(e => e.Scope is not null))
        {
            if (allowedScopes is not null && !allowedScopes.Contains(e.Scope!, StringComparer.Ordinal))
                Error("scope.notAllowed", e.Key, "The scope is not in the signed-off manifest.");
        }

        foreach (var e in entries.Where(e => e.Kind == Kind.Upload))
            Info("upload.classified", e.Key, "Arbitrary upload, tracked separately from saves.");

        foreach (var e in entries.Where(e => e.Kind == Kind.Save))
            VerifySave(e, await Bytes(e), Error, Info);

        foreach (var group in entries.Where(e => e.Kind is Kind.StampPart or Kind.CharacterPart).GroupBy(e => (e.Kind, e.Scope, e.Id)))
            await VerifyBundle(group.ToList(), Bytes, Error, Info);

        await VerifyWorlds(entries, Bytes, Error, Info);
        await VerifyChunks(entries, chunkReference, Error);
        return findings;
    }

    private static string? Meta(Entry e, string name) =>
        e.Metadata.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void VerifySave(Entry e, byte[]? bytes, Action<string, string, string> error, Action<string, string, string> info)
    {
        if (bytes is null) { error("save.unreadable", e.Key, "Bytes could not be read."); return; }
        JsonElement root;
        try { root = JsonDocument.Parse(bytes).RootElement.Clone(); }
        catch (JsonException) { error("save.unparseable", e.Key, "Not valid JSON."); return; }
        if (root.ValueKind != JsonValueKind.Object) { error("save.unsupported", e.Key, "A save must be a JSON object."); return; }

        // Same format rule as the API: the stored "format" metadata wins, otherwise document.schema == "ks.game".
        var format = Meta(e, "format");
        JsonElement doc = default;
        var hasDoc = root.TryGetProperty("document", out doc) && doc.ValueKind == JsonValueKind.Object;
        var canonical = format is not null
            ? string.Equals(format, "canonical", StringComparison.OrdinalIgnoreCase)
            : hasDoc && Str(doc, "schema") == "ks.game";
        if (format is not null && !canonical && !string.Equals(format, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            error("save.unsupported", e.Key, $"Unknown stored format '{format}'.");
            return;
        }

        var pathId = Keys.NormalizeId(e.Id!);
        if (Meta(e, "gameid") is { } metaGameId && Keys.NormalizeId(metaGameId) != pathId)
            error("save.metadataMismatch", e.Key, "The gameid metadata does not match the key.");

        if (canonical)
        {
            if (!hasDoc || Str(doc, "schema") != "ks.game" || !doc.TryGetProperty("version", out var ver)
                || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out var v) || v <= 0
                || string.IsNullOrWhiteSpace(Str(doc, "id")) || string.IsNullOrWhiteSpace(Str(doc, "name")))
            {
                error("save.unsupported", e.Key, "Canonical save is missing schema, version, id or name.");
                return;
            }
            if (Keys.NormalizeId(Str(doc, "id")!) != pathId)
                error("save.idMismatch", e.Key, "The embedded document id does not match the key.");
            if (Meta(e, "schema") is { } metaSchema && metaSchema != "ks.game")
                error("save.metadataMismatch", e.Key, "The schema metadata is not ks.game.");
            if (Meta(e, "schemaversion") is { } metaVersion && metaVersion != v.ToString())
                error("save.metadataMismatch", e.Key, "The schemaversion metadata does not match the document version.");
            if (Meta(e, "name") is { } metaName && metaName != Str(doc, "name"))
                error("save.metadataMismatch", e.Key, "The name metadata does not match the document name.");
        }
        else if (Str(root, "id") is { } legacyId)
        {
            if (Keys.NormalizeId(legacyId) != pathId) error("save.idMismatch", e.Key, "The embedded id does not match the key.");
        }
        else
        {
            info("save.noEmbeddedId", e.Key, "Legacy save with no embedded id. Path is the only identity evidence.");
        }

        // Owner evidence is checked at the root and inside the document.
        foreach (var holder in hasDoc ? new[] { root, doc } : new[] { root })
            foreach (var name in new[] { "ownerKey", "owner", "scope" })
                if (Str(holder, name) is { } owner && owner != e.Scope)
                    error("save.ownerMismatch", e.Key, $"Embedded {name} differs from the key's scope.");
    }

    private static async Task VerifyBundle(
        List<Entry> parts, Func<Entry, Task<byte[]?>> bytes,
        Action<string, string, string> error, Action<string, string, string> info)
    {
        var first = parts[0];
        var isStamp = first.Kind == Kind.StampPart;
        var present = parts.Select(p => p.Part!).ToHashSet();
        var label = $"{(isStamp ? "stack-stamp" : "character")} {first.Scope}/{first.Id}";
        var sidecar = isStamp ? "preview.png" : "thumbnail.png";
        var flag = isStamp ? "hasPreview" : "hasThumbnail";
        if (!present.Contains("definition.json")) error("bundle.partial", first.Key, $"{label} has no definition.json.");
        if (!present.Contains(sidecar)) error("bundle.partial", first.Key, $"{label} has no {sidecar}.");
        if (!isStamp && present.Contains("sprites.png") != present.Contains("sprites.json"))
            error("bundle.partial", first.Key, $"{label} has only one of sprites.png and sprites.json.");
        if (!isStamp && !present.Contains("sprites.png")) info("bundle.absence", first.Key, $"{label} has no sprites, recorded as absent.");

        var definition = parts.FirstOrDefault(p => p.Part == "definition.json");
        if (definition is null || await bytes(definition) is not { } body) return;
        JsonElement root;
        try { root = JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException) { error("bundle.malformed", definition.Key, "definition.json is not valid JSON."); return; }

        // Shape the API's stored document readers need: id, name, schemaVersion, version, hasPreview/hasThumbnail, definition.
        if (root.ValueKind != JsonValueKind.Object || Str(root, "id") is not { } id || string.IsNullOrWhiteSpace(Str(root, "name"))
            || !Has(root, "schemaVersion", JsonValueKind.Number) || !Has(root, "version", JsonValueKind.Number)
            || !Has(root, flag, JsonValueKind.True, JsonValueKind.False) || !Has(root, "definition", JsonValueKind.Object))
        {
            error("bundle.malformed", definition.Key, $"definition.json is missing id, name, schemaVersion, version, {flag} or definition.");
            return;
        }
        if (Keys.NormalizeId(id) != Keys.NormalizeId(first.Id!)) error("bundle.idMismatch", definition.Key, "The embedded id does not match the folder.");
        if (Flag(root, flag) && !present.Contains(sidecar)) error("bundle.sidecarMissing", definition.Key, $"{flag} is true but {sidecar} is absent.");
        if (!Flag(root, flag) && present.Contains(sidecar)) error("bundle.sidecarUnexpected", definition.Key, $"{flag} is false but {sidecar} exists.");
        foreach (var name in new[] { "ownerKey", "owner", "scope" })
            if (Str(root, name) is { } owner && owner != first.Scope)
                error("bundle.crossOwner", definition.Key, $"Embedded {name} differs from the key's scope.");

        // Any reference into another owner's tree is a cross-owner reference, whether or not that owner was scanned.
        foreach (var text in Strings(root))
            foreach (Match match in UserPath().Matches(text))
                if (match.Groups[1].Value != first.Scope)
                    error("bundle.crossOwner", definition.Key, "The definition references another owner's assets.");
    }

    private static async Task VerifyWorlds(
        IReadOnlyList<Entry> entries, Func<Entry, Task<byte[]?>> bytes,
        Action<string, string, string> error, Action<string, string, string> info)
    {
        var versions = new Dictionary<string, WorldDefinition>(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Kind == Kind.WorldVersion))
        {
            WorldDefinition? world = null;
            try { world = JsonSerializer.Deserialize<WorldDefinition>(await bytes(e) ?? [], Web); }
            catch (JsonException) { }
            if (world is null) { error("world.versionUnparseable", e.Key, "Not a readable world definition."); continue; }
            if (world.VersionHash != e.Id) { error("world.hashMismatch", e.Key, "The stored definition does not hash to its version name."); continue; }
            versions[e.Id!] = world;
        }

        var heads = new Dictionary<string, (Entry Entry, string Owner, string Game, string Version)>(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Kind == Kind.WorldHead))
        {
            var record = Parse(await bytes(e));
            if (record is null || Str(record.Value, "worldId") is not { } worldId || Str(record.Value, "ownerKey") is not { } owner
                || Str(record.Value, "gameId") is not { } game || Str(record.Value, "version") is not { } version)
            { error("world.headUnreadable", e.Key, "Published record is missing worldId, ownerKey, gameId or version."); continue; }
            if (worldId != e.Id) error("world.headIdMismatch", e.Key, "The published record's worldId does not match its key.");
            if (!Keys.IsScope(owner)) error("world.headOwnerInvalid", e.Key, "ownerKey is not a normalized scope.");
            if (!versions.TryGetValue(version, out var definition))
                error("world.orphanHead", e.Key, "The head points at a version that is absent or invalid.");
            else
            {
                // A valid hash for a different world must not pass: the definition has to be this world.
                if (definition.Id != worldId)
                    error("world.headWorldMismatch", e.Key, "The head names one world but its version holds another.");
                if (Str(record.Value, "name") is { } name && name != definition.Name
                    || record.Value.TryGetProperty("sceneCount", out var count) && (!count.TryGetInt32(out var n) || n != definition.Scenes.Count)
                    || Str(record.Value, "startingScene") is { } start && start != definition.StartingScene)
                    error("world.headEvidenceMismatch", e.Key, "The head's name, scene count or starting scene differs from its definition.");
            }
            heads[worldId] = (e, owner, game, version);
        }

        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Kind == Kind.WorldLink))
        {
            var record = Parse(await bytes(e));
            if (record is null || Str(record.Value, "worldId") is not { } worldId)
            { error("world.linkUnreadable", e.Key, "Game link has no worldId."); continue; }
            linked.Add(worldId);
            if (!heads.TryGetValue(worldId, out var head))
                info("world.unpublishedLink", e.Key, "The link has no published head. Kept as an unpublished link.");
            else if (head.Owner != e.Scope || Keys.NormalizeId(head.Game) != Keys.NormalizeId(e.Id!))
                error("world.linkAmbiguous", e.Key, "The link and the published head disagree on owner or game.");
        }
        foreach (var head in heads.Values.Where(h => !linked.Contains(h.Entry.Id!)))
            info("world.headWithoutLink", head.Entry.Key, "No game link found. Publication is not inferred from the definition alone.");
        var referenced = heads.Values.Select(h => h.Version).ToHashSet();
        foreach (var e in entries.Where(e => e.Kind == Kind.WorldVersion && !referenced.Contains(e.Id!)))
            info("world.historicalVersion", e.Key, "Not a current head. Preserved as history, not made a head.");
    }

    private static Task VerifyChunks(IReadOnlyList<Entry> entries, ChunkReference? reference, Action<string, string, string> error)
    {
        var known = entries.Where(e => e.Kind == Kind.WorldVersion).Select(e => e.Id!).ToHashSet(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Kind == Kind.Chunk))
        {
            if (!known.Contains(e.Id!) && Worlds.FindByVersionHash(e.Id!) is null)
            { error("chunk.unknownProvenance", e.Key, "The chunk's version is neither a retained nor a built-in world."); continue; }
            var parts = e.Part!.Split('/');
            var expected = reference?.Invoke(e.Id!, parts[0], int.Parse(parts[1][..^5]));
            if (expected is null) { error("chunk.noGenerator", e.Key, "No compatible generator is available to compare against."); continue; }
            if (Hashing.Sha256(expected) != e.Digest) error("chunk.collision", e.Key, "The stored chunk differs from what the generator produces.");
            else if (e.ContentType is not null && !e.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                error("chunk.contentType", e.Key, "Unexpected content type.");
        }
        return Task.CompletedTask;
    }

    private static JsonElement? Parse(byte[]? bytes)
    {
        try { return bytes is null ? null : JsonDocument.Parse(bytes).RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in element.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String) return p.Value.GetString();
        return null;
    }

    private static bool Has(JsonElement element, string name, params JsonValueKind[] kinds)
    {
        foreach (var p in element.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return kinds.Contains(p.Value.ValueKind);
        return false;
    }

    private static bool Flag(JsonElement element, string name) =>
        element.EnumerateObject().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);

    private static IEnumerable<string> Strings(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String: yield return e.GetString()!; break;
            case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) foreach (var s in Strings(p.Value)) yield return s; break;
            case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) foreach (var s in Strings(i)) yield return s; break;
        }
    }
}
