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

public sealed record StudioScene(string Id, string Name);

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
                    ? new StudioScene(Text(sceneDocument, "id") ?? "", Text(sceneDocument, "name") ?? "")
                    : null)
                .OfType<StudioScene>()
                .ToList();
            return new StudioGame(Text(document, "id") ?? "", Text(document, "name") ?? "", start, scenes);
        }
        if (saved.TryGetProperty("scenes", out var legacyScenes))
        {
            var scenes = Array(legacyScenes)
                .Select(scene => new StudioScene(Text(scene, "id") ?? "", Text(scene, "name") ?? ""))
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

    public static WorldDefinition Build(string worldId, StudioGame game)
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
            scenes.Add(new SceneDefinition(
                Id: id,
                Name: string.IsNullOrWhiteSpace(scene.Name) ? $"Scene {index + 1}" : scene.Name.Trim(),
                Seed: Seed(game.Id, scene.Id),
                Biome: "forest",
                IntendedArea: null,
                Rules: [TestStamps.BridgeRule, TestStamps.TreeRule],
                HandPlaced: []));
        }

        var name = string.IsNullOrWhiteSpace(game.Name) ? "Untitled World" : game.Name.Trim();
        return new WorldDefinition(
            Id: worldId,
            Name: name.Length > 80 ? name[..80] : name,
            GeneratorVersion: SceneGenerator.Version,
            ManifestVersion: "experiment-1",
            StartingScene: startingScene ?? scenes[0].Id,
            Scenes: scenes);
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

    /// <summary>A seed from the game and scene IDs, so republishing gives the same terrain.</summary>
    private static int Seed(string gameId, string sceneId) =>
        // Below 2^30, so the generator's seed + offset arithmetic never wraps.
        BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes($"{gameId}/{sceneId}")), 0) & 0x3fffffff;

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IEnumerable<JsonElement> Array(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
}

public sealed class PublishException(string message) : Exception(message);
