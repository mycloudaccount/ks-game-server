using System.Text.Json;
using System.Text.RegularExpressions;
namespace KingdomStack.World;
/// <summary>
/// An enemy placed in a Studio scene. Enemy is an ID in the shared enemy catalog
/// (game-assets/enemies/catalog.json), like "enemy-imp". It stands at X (the middle of its cell) with
/// its feet at row Y, on a world layer, facing right (1) or left (-1), and moves like an NPC.
/// Each player's game runs its own copy of the enemies; nothing about them goes through Nakama.
/// </summary>
public sealed record PlacedEnemy(
    string Enemy,
    string Layer,
    double X,
    int Y,
    int Facing,
    // How it moves. Left out when it stands still.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NpcMovement? Movement = null,
    // The Studio brick's ID, which stays the same across republishes. Left out for older saves without one.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Id = null,
    // How it gets around when it can fly. Left out when it only walks.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    EnemyFlight? Flight = null,
    // Whether it comes back after a player defeats it. Left out: it never does.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    EnemyRespawn? Respawn = null);
/// <summary>
/// When a defeated enemy comes back for the player who defeated it: Mode "after" (Seconds later) or
/// "return" (when they come back to the scene). Not set means never.
/// </summary>
public sealed record EnemyRespawn(
    string Mode,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Seconds = null);
/// <summary>
/// How an enemy that can fly gets around (Explorer uses it only when the enemy's catalog entry has
/// flying clips). Mode "fly" or "walk" is how it starts and, without Switching, how it always goes.
/// It flies Height tiles above the ground; over gaps it holds its height ("hold") or follows the
/// ground down ("follow"). With Switching on a patrol, each point's Fly says whether it flies there.
/// </summary>
public sealed record EnemyFlight(string Mode, double Height, string OverGaps, bool Switching);
/// <summary>
/// Turns a scene's enemy bricks into enemies. Studio places an enemy as a character brick whose
/// character ID is the enemy's catalog ID, so it gets the same placement, Settings and Movement tab.
/// </summary>
public static partial class Enemies
{
    public const int MaxPerScene = 64;
    /// <summary>Enemy catalog IDs: "enemy-" then lowercase words joined by hyphens, at most 48 characters.</summary>
    public static bool IsEnemyId(string? id) => id is { Length: <= 48 } && EnemyId().IsMatch(id);
    /// <summary>The enemies of a scene, on a world layer and inside the world. Anything left out is added to <paramref name="warnings"/>.</summary>
    public static IReadOnlyList<PlacedEnemy> FromStudio(IReadOnlyList<StudioCharacter>? placed, string sceneName, List<string>? warnings)
    {
        var enemies = new List<PlacedEnemy>();
        int otherLayer = 0, outside = 0, tooMany = 0, droppedPoints = 0;
        foreach (var brick in placed ?? [])
        {
            if (!IsEnemyId(brick.CharacterId))
            {
                continue;
            }
            var layer = SceneEdits.WorldLayerForStudioLayer(brick.LayerId);
            var y = -brick.Gy;
            if (layer is null)
            {
                otherLayer++;
            }
            else if (y is < 0 or >= ChunkLayout.Height || Math.Abs((long)brick.Gx) > SceneGenerationSettings.MaxAbsX)
            {
                outside++;
            }
            else if (enemies.Count >= MaxPerScene)
            {
                tooMany++;
            }
            else
            {
                // As for NPCs: Studio's direction "right" shows the sprite mirrored, facing left.
                var facing = string.Equals(brick.Direction, "right", StringComparison.Ordinal) ? -1 : 1;
                var flight = Flight(brick.Behavior);
                var movement = NpcBehaviors.MovementFromStudio(brick.Behavior, out var dropped, readFly: flight?.Switching == true);
                droppedPoints += dropped;
                var id = brick.Id is { Length: > 0 and <= 64 } brickId && brickId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? brickId : null;
                // Switching only means something on a patrol.
                if (flight is { Switching: true } && movement?.Kind != "patrol")
                {
                    flight = flight.Mode == "fly" ? flight with { Switching = false } : null;
                }
                enemies.Add(new PlacedEnemy(brick.CharacterId!, layer, brick.Gx + 0.5, y, facing, movement, id, flight, Respawn(brick.Behavior)));
            }
        }
        if (otherLayer > 0)
        {
            warnings?.Add($"{sceneName}: {Count(otherLayer, "enemy", "enemies")} {(otherLayer == 1 ? "is" : "are")} on a custom layer, which isn't published yet.");
        }
        if (outside > 0)
        {
            warnings?.Add($"{sceneName}: {Count(outside, "enemy", "enemies")} {(outside == 1 ? "is" : "are")} outside the world (rows 0 to -127) and {(outside == 1 ? "was" : "were")} left out.");
        }
        if (droppedPoints > 0)
        {
            warnings?.Add($"{sceneName}: {Count(droppedPoints, "enemy patrol point", "enemy patrol points")} {(droppedPoints == 1 ? "is" : "are")} outside the world and {(droppedPoints == 1 ? "was" : "were")} left out.");
        }
        if (tooMany > 0)
        {
            warnings?.Add($"{sceneName}: only the first {MaxPerScene} enemies are published; {tooMany} more {(tooMany == 1 ? "was" : "were")} left out.");
        }
        return enemies.OrderBy(enemy => enemy.X).ThenBy(enemy => enemy.Y).ToList();
    }
    public const int MinRespawnSeconds = 10;
    public const int MaxRespawnSeconds = 3600;
    /// <summary>The respawn setting from Studio (behavior.respawn), or null when it never comes back.</summary>
    private static EnemyRespawn? Respawn(JsonElement? behavior)
    {
        if (behavior is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("respawn", out var respawn) || respawn.ValueKind != JsonValueKind.Object
            || !respawn.TryGetProperty("mode", out var rawMode) || rawMode.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        switch (rawMode.GetString())
        {
            case "return":
                return new EnemyRespawn("return");
            case "after":
                var seconds = respawn.TryGetProperty("seconds", out var rawSeconds) && rawSeconds.ValueKind == JsonValueKind.Number && rawSeconds.TryGetDouble(out var number) && double.IsFinite(number) ? (int)Math.Round(number) : 120;
                return new EnemyRespawn("after", Math.Clamp(seconds, MinRespawnSeconds, MaxRespawnSeconds));
            default:
                return null;
        }
    }
    public const double MinFlightHeight = 1;
    public const double MaxFlightHeight = 8;
    /// <summary>The flight setting from Studio (behavior.flight), or null when it only walks.</summary>
    private static EnemyFlight? Flight(JsonElement? behavior)
    {
        if (behavior is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("flight", out var flight) || flight.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var mode = flight.TryGetProperty("mode", out var rawMode) && rawMode.ValueKind == JsonValueKind.String && rawMode.GetString() == "fly" ? "fly" : "walk";
        var switching = flight.TryGetProperty("switching", out var rawSwitching) && rawSwitching.ValueKind == JsonValueKind.True;
        if (mode == "walk" && !switching)
        {
            return null;
        }
        var height = flight.TryGetProperty("height", out var rawHeight) && rawHeight.ValueKind == JsonValueKind.Number && rawHeight.TryGetDouble(out var number) && double.IsFinite(number) ? number : 2;
        height = Math.Round(Math.Clamp(height, MinFlightHeight, MaxFlightHeight) * 2) / 2;
        var overGaps = flight.TryGetProperty("overGaps", out var rawGaps) && rawGaps.ValueKind == JsonValueKind.String && rawGaps.GetString() == "follow" ? "follow" : "hold";
        return new EnemyFlight(mode, height, overGaps, switching);
    }
    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
    [GeneratedRegex("^enemy-[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex EnemyId();
}
