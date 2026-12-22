using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KingdomStack.World;

/// <summary>World and scene IDs: lowercase letters, digits and hyphens, at most 64 characters (Nakama room labels use them).</summary>
public static class SceneIds
{
    public const int MaxLength = 64;

    public static bool IsValid(string value) =>
        value.Length is > 0 and <= MaxLength && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    /// <summary>Lowercase, with runs of other characters turned into one hyphen.</summary>
    public static string Slug(string text, int maxLength)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length > maxLength ? slug[..maxLength].TrimEnd('-') : slug;
    }
}

/// <summary>A saved Studio game reduced to what publishing needs.</summary>
public sealed record StudioGame(string Id, string Name, string? StartSceneId, IReadOnlyList<StudioScene> Scenes);

/// <summary>A scene, its raw generation settings (scene.generation), if any, and the tiles and characters placed in it.</summary>
public sealed record StudioScene(
    string Id,
    string Name,
    JsonElement? Generation = null,
    IReadOnlyList<StudioTile>? Tiles = null,
    IReadOnlyList<StudioCharacter>? Characters = null);

/// <summary>A tile brick in a Studio scene, on Studio's grid (gy grows downward).</summary>
public sealed record StudioTile(string? LayerId, int Gx, int Gy, string? TileId);

/// <summary>
/// Turns a saved Studio game into a world definition (architecture D14, D16). Every scene is generated
/// (Experiment 4's forest generator) with a seed that stays the same across republishes. Phase 4 adds
/// each scene's generation settings and hand-placed content from Studio.
/// </summary>
public static class GameWorldBuilder
{
    /// <summary>Reads a saved game in the canonical format ({ document, game, scenes }) or the older KsGame format.</summary>
    public static StudioGame? Read(JsonElement saved)
    {
        if (saved.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (saved.TryGetProperty("document", out var document) && saved.TryGetProperty("scenes", out var canonicalScenes))
        {
            var start = saved.TryGetProperty("game", out var game) ? Text(game, "startSceneId") : null;
            var scenes = Array(canonicalScenes)
                .Select(scene => scene.TryGetProperty("document", out var sceneDocument)
                    ? new StudioScene(Text(sceneDocument, "id") ?? "", Text(sceneDocument, "name") ?? "", Generation(scene.TryGetProperty("scene", out var body) ? body : default), CanonicalTiles(scene), CanonicalCharacters(scene))
                    : null)
                .OfType<StudioScene>()
                .ToList();
            return new StudioGame(Text(document, "id") ?? "", Text(document, "name") ?? "", start, scenes);
        }
        if (saved.TryGetProperty("scenes", out var legacyScenes))
        {
            var scenes = Array(legacyScenes)
                .Select(scene => new StudioScene(Text(scene, "id") ?? "", Text(scene, "name") ?? "", Generation(scene), LegacyTiles(scene), LegacyCharacters(scene)))
                .ToList();
            return new StudioGame(Text(saved, "id") ?? "", Text(saved, "name") ?? "", Text(saved, "activeSceneId"), scenes);
        }
        return null;
    }

    /// <summary>A world ID for a new world: the game's name plus a short hash of its owner and game ID.</summary>
    public static string NewWorldId(string ownerKey, string gameId, string gameName)
    {
        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ownerKey}/{gameId}")))[..6];
        var name = SceneIds.Slug(gameName, SceneIds.MaxLength - suffix.Length - 1);
        return string.IsNullOrEmpty(name) ? $"world-{suffix}" : $"{name}-{suffix}";
    }

    public static WorldDefinition Build(string worldId, StudioGame game) => Build(worldId, game, null);

    /// <summary>The saved characters the game's scenes place (step 6), to load from the creator's library.</summary>
    public static IReadOnlyList<string> CharacterIds(StudioGame game) =>
        game.Scenes
            .SelectMany(scene => scene.Characters ?? [])
            .Select(character => character.CharacterId)
            .Where(Npcs.IsSavedCharacterId)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>The stack stamps the game's scenes generate (Phase 4d), to load from the creator's library.</summary>
    public static IReadOnlyList<string> StackStampIds(StudioGame game) =>
        game.Scenes
            .SelectMany(scene => scene.Generation is { } generation ? SceneGenerationSettings.StackStampIds(generation) : [])
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Builds the world. Anything left out (tiles outside the world, custom layers) is added to
    /// <paramref name="warnings"/>. Rules for stack stamps need them in <paramref name="stackStamps"/>;
    /// placed characters become NPCs when their looks are in <paramref name="characters"/>.
    /// </summary>
    public static WorldDefinition Build(
        string worldId,
        StudioGame game,
        List<string>? warnings,
        IReadOnlyDictionary<string, StackStampSource>? stackStamps = null,
        IReadOnlyDictionary<string, WorldCharacter>? characters = null) =>
        BuildCore(worldId, game, warnings, stackStamps, characters, false);

    internal static WorldDefinition BuildCore(
        string worldId, StudioGame game, List<string>? warnings,
        IReadOnlyDictionary<string, StackStampSource>? stackStamps,
        IReadOnlyDictionary<string, WorldCharacter>? characters, bool preparing)
    {
        if (game.Scenes.Count == 0)
        {
            throw new PublishException("The game has no scenes to publish.");
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        var scenes = new List<SceneDefinition>();
        var startingScene = (string?)null;
        foreach (var (scene, index) in game.Scenes.Select((scene, index) => (scene, index)))
        {
            var id = SceneId(scene, index, used);
            if (scene.Id == game.StartSceneId)
            {
                startingScene = id;
            }
            scenes.Add(BuildSceneCore(game.Id, scene, id, string.IsNullOrWhiteSpace(scene.Name) ? $"Scene {index + 1}" : scene.Name.Trim(), warnings, stackStamps, characters, preparing));

        }
        ResolveSceneLinks(game, scenes, scenes.Select(scene => scene.Id).ToList(), warnings);

        var name = string.IsNullOrWhiteSpace(game.Name) ? "Untitled World" : game.Name.Trim();
        return new WorldDefinition(
            Id: worldId,
            Name: name.Length > 80 ? name[..80] : name,
            GeneratorVersion: SceneGenerator.Version,
            ManifestVersion: "experiment-1",
            StartingScene: startingScene ?? scenes[0].Id,
            Scenes: scenes,
            Characters: WorldCharacters(scenes, characters));
    }

    /// <summary>The looks the scenes' NPCs use, in ID order, or null when no scene has NPCs.</summary>
    private static IReadOnlyList<WorldCharacter>? WorldCharacters(
        IReadOnlyList<SceneDefinition> scenes,
        IReadOnlyDictionary<string, WorldCharacter>? characters)
    {
        var used = scenes.SelectMany(scene => scene.Npcs ?? []).Select(npc => npc.Character).ToHashSet(StringComparer.Ordinal);
        if (characters is null || used.Count == 0)
        {
            return null;
        }
        return used.Order(StringComparer.Ordinal).Select(id => characters[id]).ToList();
    }

    /// <summary>
    /// One scene's definition: Studio's settings (Phase 4a), or the defaults (forest, a stable seed,
    /// fully open, bridges and trees). Shared by publishing and the Scene Editor's preview, so both
    /// generate the same terrain.
    /// </summary>
    public static SceneDefinition BuildScene(
        string gameId,
        StudioScene scene,
        string id,
        string name,
        List<string>? warnings = null,
        IReadOnlyDictionary<string, StackStampSource>? stackStamps = null,
        IReadOnlyDictionary<string, WorldCharacter>? characters = null) =>
        BuildSceneCore(gameId, scene, id, name, warnings, stackStamps, characters, false);

    private static SceneDefinition BuildSceneCore(
        string gameId, StudioScene scene, string id, string name, List<string>? warnings,
        IReadOnlyDictionary<string, StackStampSource>? stackStamps,
        IReadOnlyDictionary<string, WorldCharacter>? characters, bool preparing)
    {
        var settings = scene.Generation is { } generation
            ? SceneGenerationSettings.Parse(generation, name, stackStamps)
            : new SceneGenerationSettings(DefaultSeed(gameId, scene.Id), "forest", null, [TestStamps.BridgeRule, TestStamps.TreeRule]);
        if (settings.PlacementVersion != null && !preparing)
            throw new PublishException($"Scene \"{name}\" needs full placement preparation before preview or publication.");
        var edits = new SceneEdits(PlacedTiles(scene, name, warnings), settings.Erased, settings.Suppressed);
        // The Scene Editor's preview passes no characters: NPCs don't change the terrain.
        var npcs = characters is null ? [] : Npcs.FromStudio(scene.Characters, characters, name, warnings);
        // Enemies need nothing from the creator's library, but like NPCs they are left out of the preview.
        var enemies = characters is null ? [] : Enemies.FromStudio(scene.Characters, name, warnings);
        return new SceneDefinition(
            Id: id,
            Name: name,
            Seed: settings.Seed,
            Biome: settings.Biome,
            IntendedArea: settings.IntendedArea,
            Rules: settings.Rules,
            HandPlaced: [],
            Edits: edits.IsEmpty ? null : edits,
            Stamps: settings.Stamps,
            Start: settings.Start,
            Decorations: settings.Decorations ?? BuiltInDecorations.Defaults,
            Npcs: npcs.Count > 0 ? npcs : null,
            Enemies: enemies.Count > 0 ? enemies : null,
            Checkpoints: settings.Checkpoints,
            Arrivals: settings.Arrivals,
            Exits: settings.Exits,
            PlacementVersion: settings.PlacementVersion);
    }

    /// <summary>
    /// Scene links (#92) across the world: an exit's destination is a Studio scene ID, rewritten to that
    /// scene's published ID. An exit with no destination, or one whose scene or arrival point isn't in the
    /// world, is kept (Explorer leaves the player where they are) and reported as a warning.
    /// </summary>
    private static void ResolveSceneLinks(StudioGame game, List<SceneDefinition> scenes, IReadOnlyList<string> publishedIds, List<string>? warnings)
    {
        var byStudioId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < game.Scenes.Count; i++)
        {
            byStudioId.TryAdd(game.Scenes[i].Id, i);
        }
        for (var i = 0; i < scenes.Count; i++)
        {
            if (scenes[i].Exits is not { Count: > 0 } exits)
            {
                continue;
            }
            var resolved = new List<SceneExit>();
            foreach (var exit in exits)
            {
                if (exit.To is not { } to)
                {
                    warnings?.Add($"Scene \"{scenes[i].Name}\": the exit in column {exit.X} has no destination yet, so it does nothing.");
                    resolved.Add(exit);
                    continue;
                }
                if (!byStudioId.TryGetValue(to.Scene, out var target))
                {
                    warnings?.Add($"Scene \"{scenes[i].Name}\": the exit in column {exit.X} leads to a scene that isn't in this game, so it does nothing.");
                    resolved.Add(exit);
                    continue;
                }
                if (!(scenes[target].Arrivals ?? []).Any(arrival => arrival.Id == to.Arrival))
                {
                    warnings?.Add($"Scene \"{scenes[i].Name}\": the exit in column {exit.X} leads to an arrival point that isn't in \"{scenes[target].Name}\", so it does nothing.");
                }
                resolved.Add(exit with { To = to with { Scene = publishedIds[target] } });
            }
            scenes[i] = scenes[i] with { Exits = resolved };
        }
    }

    /// <summary>
    /// Studio tiles in world coordinates (x = gx, y = -gy; Studio row 0 is the bottom of the world).
    /// A later tile in the same cell wins. Tiles outside the world or on custom layers are left out.
    /// </summary>
    private static IReadOnlyList<PlacedTile> PlacedTiles(StudioScene scene, string sceneName, List<string>? warnings)
    {
        var byCell = new Dictionary<(string Layer, int X, int Y), PlacedTile>();
        int outside = 0, otherLayer = 0, unknownTile = 0;
        foreach (var tile in scene.Tiles ?? [])
        {
            var layer = SceneEdits.WorldLayerForStudioLayer(tile.LayerId);
            var y = -tile.Gy;
            if (layer is null)
            {
                otherLayer++;
            }
            else if (!SceneEdits.IsTileId(tile.TileId))
            {
                unknownTile++;
            }
            else if (y is < 0 or >= ChunkLayout.Height || Math.Abs((long)tile.Gx) > SceneGenerationSettings.MaxAbsX)
            {
                outside++;
            }
            else
            {
                byCell[(layer, tile.Gx, y)] = new PlacedTile(layer, tile.Gx, y, tile.TileId!);
            }
        }
        if (byCell.Count > SceneEdits.MaxTiles)
        {
            throw new PublishException($"Scene \"{sceneName}\" has more than {SceneEdits.MaxTiles:N0} placed tiles.");
        }
        if (outside > 0)
        {
            warnings?.Add($"{sceneName}: {outside} tile{(outside == 1 ? " is" : "s are")} outside the world (rows 0 to -127) and {(outside == 1 ? "was" : "were")} left out.");
        }
        if (otherLayer > 0)
        {
            warnings?.Add($"{sceneName}: {otherLayer} tile{(otherLayer == 1 ? " is" : "s are")} on a custom layer, which isn't published yet.");
        }
        if (unknownTile > 0)
        {
            warnings?.Add($"{sceneName}: {unknownTile} tile{(unknownTile == 1 ? " has" : "s have")} no usable tile ID and {(unknownTile == 1 ? "was" : "were")} left out.");
        }
        return byCell.Values.OrderBy(t => t.Layer, StringComparer.Ordinal).ThenBy(t => t.X).ThenBy(t => t.Y).ToList();
    }

    /// <summary>Tile bricks in a canonical scene document: bricks[] with kind "tile".</summary>
    private static IReadOnlyList<StudioTile> CanonicalTiles(JsonElement scene)
    {
        var tiles = new List<StudioTile>();
        foreach (var brick in Array(scene.TryGetProperty("bricks", out var bricks) ? bricks : default))
        {
            if (Text(brick, "kind") != "tile" || !brick.TryGetProperty("placement", out var placement)
                || !placement.TryGetProperty("grid", out var grid) || Int(grid, "gx") is not { } gx || Int(grid, "gy") is not { } gy)
            {
                continue;
            }
            var tileId = brick.TryGetProperty("state", out var state) ? Text(state, "tileId") : null;
            tileId ??= brick.TryGetProperty("definitionRef", out var definition) ? Text(definition, "id") : null;
            tiles.Add(new StudioTile(Text(placement, "layerId"), gx, gy, tileId));
        }
        return tiles;
    }

    /// <summary>Character bricks in a canonical scene document: bricks[] with kind "character".</summary>
    private static IReadOnlyList<StudioCharacter> CanonicalCharacters(JsonElement scene)
    {
        var characters = new List<StudioCharacter>();
        foreach (var brick in Array(scene.TryGetProperty("bricks", out var bricks) ? bricks : default))
        {
            if (Text(brick, "kind") != "character" || !brick.TryGetProperty("placement", out var placement)
                || !placement.TryGetProperty("grid", out var grid) || Int(grid, "gx") is not { } gx || Int(grid, "gy") is not { } gy)
            {
                continue;
            }
            var state = brick.TryGetProperty("state", out var value) ? value : default;
            var characterId = brick.TryGetProperty("definitionRef", out var definition) ? Text(definition, "id") : null;
            characters.Add(new StudioCharacter(Text(placement, "layerId"), gx, gy, characterId ?? Text(state, "characterId"), Text(state, "direction"), Behavior(state), Text(brick, "id")));
        }
        return characters;
    }

    /// <summary>Character entities in an older KsGame scene: objectMap.entities[] with entityType "character".</summary>
    private static IReadOnlyList<StudioCharacter> LegacyCharacters(JsonElement scene)
    {
        var characters = new List<StudioCharacter>();
        var entities = scene.TryGetProperty("objectMap", out var objectMap) && objectMap.TryGetProperty("entities", out var list) ? list : default;
        foreach (var entity in Array(entities))
        {
            if (Text(entity, "entityType") != "character" || Int(entity, "gx") is not { } gx || Int(entity, "gy") is not { } gy)
            {
                continue;
            }
            var payload = entity.TryGetProperty("payload", out var value) ? value : default;
            characters.Add(new StudioCharacter(Text(entity, "layerId"), gx, gy, Text(payload, "characterId"), Text(payload, "direction"), Behavior(payload), Text(entity, "id")));
        }
        return characters;
    }

    /// <summary>Tile entities in an older KsGame scene: objectMap.entities[] with entityType "tile".</summary>
    private static IReadOnlyList<StudioTile> LegacyTiles(JsonElement scene)
    {
        var tiles = new List<StudioTile>();
        var entities = scene.TryGetProperty("objectMap", out var objectMap) && objectMap.TryGetProperty("entities", out var list) ? list : default;
        foreach (var entity in Array(entities))
        {
            if (Text(entity, "entityType") != "tile" || Int(entity, "gx") is not { } gx || Int(entity, "gy") is not { } gy)
            {
                continue;
            }
            var tileId = entity.TryGetProperty("payload", out var payload) ? Text(payload, "tileId") : null;
            tiles.Add(new StudioTile(Text(entity, "layerId"), gx, gy, tileId));
        }
        return tiles;
    }
    /// <summary>Studio's scene ID when it's usable in addresses (scene-{uuid}), otherwise a slug of the name.</summary>
    private static string SceneId(StudioScene scene, int index, HashSet<string> used)
    {
        var id = SceneIds.IsValid(scene.Id) ? scene.Id : SceneIds.Slug(scene.Name, SceneIds.MaxLength - 4);
        if (string.IsNullOrEmpty(id))
        {
            id = $"scene-{index + 1}";
        }
        var candidate = id;
        for (var n = 2; !used.Add(candidate); n++)
        {
            candidate = $"{id[..Math.Min(id.Length, SceneIds.MaxLength - 4)]}-{n}";
        }
        return candidate;
    }

    /// <summary>
    /// The seed a scene gets without settings: from the game and scene IDs, so republishing gives the same
    /// terrain. Studio computes the same value (SceneGeneration.ts, defaultSceneSeed) to show it.
    /// </summary>
    public static int DefaultSeed(string gameId, string sceneId) =>
        // Below 2^30, so the generator's seed + offset arithmetic never wraps.
        BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes($"{gameId}/{sceneId}")), 0) & 0x3fffffff;

    /// <summary>A character's NPC behaviour (payload.behavior), if present.</summary>
    private static JsonElement? Behavior(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("behavior", out var behavior) && behavior.ValueKind == JsonValueKind.Object
            ? behavior.Clone()
            : null;

    /// <summary>The scene.generation object, if present and not null.</summary>
    private static JsonElement? Generation(JsonElement sceneBody) =>
        sceneBody.ValueKind == JsonValueKind.Object && sceneBody.TryGetProperty("generation", out var generation) && generation.ValueKind == JsonValueKind.Object
            ? generation.Clone()
            : null;

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static IEnumerable<JsonElement> Array(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
}

public sealed class PublishException(string message) : Exception(message);
