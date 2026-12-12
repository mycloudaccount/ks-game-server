using System.Text.Json;
using System.Text.RegularExpressions;

namespace KingdomStack.World;

/// <summary>
/// A character placed in a Studio scene, published as a non-player character (NPC). It stands at X
/// (the middle of its cell) with its feet at row Y, on a world layer, facing right (1) or left (-1).
/// Character is a <see cref="WorldCharacter"/> ID.
/// </summary>
public sealed record PlacedNpc(
    string Character,
    string Layer,
    double X,
    int Y,
    int Facing,
    // How it moves and what it says. Left out for the defaults (stands, faces players, says nothing).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NpcBehavior? Behavior = null,
    // The Studio brick's ID: stays the same across republishes, so a player's memory of talking to
    // this NPC does too. Left out for older saves without one.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Id = null);

/// <summary>
/// The look of the characters a world's NPCs use: the creator's saved character (its Character Editor
/// definition), copied into the world when it is published, like stack stamps. Later changes to the
/// saved character show after republishing.
/// </summary>
public sealed record WorldCharacter(string Id, string Name, JsonElement Definition);

/// <summary>A character brick in a Studio scene, on Studio's grid (gy grows downward), with its raw NPC behaviour.</summary>
public sealed record StudioCharacter(string? LayerId, int Gx, int Gy, string? CharacterId, string? Direction, JsonElement? Behavior = null, string? Id = null);

/// <summary>Turns a scene's placed characters into NPCs.</summary>
public static partial class Npcs
{
    public const int MaxPerScene = 64;
    public const int MaxCharactersPerWorld = 32;

    /// <summary>The player's saved characters have IDs like char-{32 hex}. Others are from before them.</summary>
    public static bool IsSavedCharacterId(string? id) => id is not null && SavedCharacterId().IsMatch(id);

    /// <summary>
    /// The NPCs of a scene: its characters whose look is in <paramref name="characters"/>, on a world
    /// layer and inside the world. Anything left out is added to <paramref name="warnings"/>.
    /// </summary>
    public static IReadOnlyList<PlacedNpc> FromStudio(
        IReadOnlyList<StudioCharacter>? placed,
        IReadOnlyDictionary<string, WorldCharacter> characters,
        string sceneName,
        List<string>? warnings)
    {
        var npcs = new List<PlacedNpc>();
        int missing = 0, otherLayer = 0, outside = 0, tooMany = 0, droppedPoints = 0;
        foreach (var character in placed ?? [])
        {
            // Characters from before saved characters (the old built-in set) are dropped without a
            // word, as Studio drops them.
            if (!IsSavedCharacterId(character.CharacterId))
            {
                continue;
            }
            var layer = SceneEdits.WorldLayerForStudioLayer(character.LayerId);
            var y = -character.Gy;
            if (!characters.ContainsKey(character.CharacterId!))
            {
                missing++;
            }
            else if (layer is null)
            {
                otherLayer++;
            }
            else if (y is < 0 or >= ChunkLayout.Height || Math.Abs((long)character.Gx) > SceneGenerationSettings.MaxAbsX)
            {
                outside++;
            }
            else if (npcs.Count >= MaxPerScene)
            {
                tooMany++;
            }
            else
            {
                // In Studio a character's direction "right" shows it facing left (its sprites are
                // mirrored); "left", the default, faces right.
                var facing = string.Equals(character.Direction, "right", StringComparison.Ordinal) ? -1 : 1;
                var behavior = NpcBehaviors.FromStudio(character.Behavior, out var dropped);
                droppedPoints += dropped;
                var id = character.Id is { Length: > 0 and <= 64 } brickId && brickId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? brickId : null;
                npcs.Add(new PlacedNpc(character.CharacterId!, layer, character.Gx + 0.5, y, facing, behavior, id));
            }
        }
        if (missing > 0)
        {
            warnings?.Add($"{sceneName}: {Count(missing, "character")} no longer {(missing == 1 ? "exists" : "exist")} in your library and {(missing == 1 ? "was" : "were")} left out.");
        }
        if (otherLayer > 0)
        {
            warnings?.Add($"{sceneName}: {Count(otherLayer, "character")} {(otherLayer == 1 ? "is" : "are")} on a custom layer, which isn't published yet.");
        }
        if (outside > 0)
        {
            warnings?.Add($"{sceneName}: {Count(outside, "character")} {(outside == 1 ? "is" : "are")} outside the world (rows 0 to -127) and {(outside == 1 ? "was" : "were")} left out.");
        }
        if (droppedPoints > 0)
        {
            warnings?.Add($"{sceneName}: {Count(droppedPoints, "patrol point")} {(droppedPoints == 1 ? "is" : "are")} outside the world and {(droppedPoints == 1 ? "was" : "were")} left out.");
        }
        if (tooMany > 0)
        {
            warnings?.Add($"{sceneName}: only the first {MaxPerScene} characters are published; {tooMany} more {(tooMany == 1 ? "was" : "were")} left out.");
        }
        return npcs.OrderBy(npc => npc.X).ThenBy(npc => npc.Y).ToList();
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    [GeneratedRegex("^char-[0-9a-f]{32}$")]
    private static partial Regex SavedCharacterId();
}
