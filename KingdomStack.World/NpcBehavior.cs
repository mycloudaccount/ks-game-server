using System.Text.Json;
using System.Text.RegularExpressions;

namespace KingdomStack.World;

/// <summary>
/// How an NPC behaves (Studio's NPC Behavior dialog): how it moves, whether it turns to face a player
/// who comes near, and what it says. Null on a <see cref="PlacedNpc"/> means the defaults: it stands
/// still, faces nearby players and says nothing.
/// </summary>
public sealed record NpcBehavior(
    NpcMovement Movement,
    bool FacePlayers,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NpcDialogue? Dialogue = null);

/// <summary>
/// Kind is "stand", "wander" (to random spots within Range tiles either side of where it was placed)
/// or "patrol" (from where it was placed through Points; Route "loop" or "back-and-forth"). Speed is
/// in tiles per second, PauseSeconds the rest between walks.
/// </summary>
public sealed record NpcMovement(
    string Kind,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double? Speed = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double? PauseSeconds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Range = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcRoutePoint>? Points = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Route = null);

/// <summary>A patrol stop in world coordinates: X the middle of its column, feet at row Y.</summary>
public sealed record NpcRoutePoint(double X, int Y);

/// <summary>What the NPC says when a player talks to it, starting at line Start.</summary>
public sealed record NpcDialogue(string Start, IReadOnlyList<NpcDialogueLine> Lines);

/// <summary>A line the NPC says: with choices the player picks one; without, Continue goes to Next or ends.</summary>
public sealed record NpcDialogueLine(
    string Id,
    string Text,
    IReadOnlyList<NpcDialogueChoice> Choices,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Next = null);

/// <summary>A reply the player can pick; without a Target it ends the conversation.</summary>
public sealed record NpcDialogueChoice(
    string Id,
    string Text,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Target = null);

/// <summary>
/// Reads an NPC's behaviour from Studio (payload.behavior) into the published form, from known fields
/// only and within the same limits as Studio (@ks/character NPC_LIMITS).
/// </summary>
public static partial class NpcBehaviors
{
    public const int MaxPoints = 32;
    public const int MaxRange = 32;
    public const double MinSpeed = 0.5;
    public const double MaxSpeed = 5;
    public const double MaxPauseSeconds = 30;
    public const int MaxLines = 100;
    public const int MaxChoices = 6;
    public const int MaxLineLength = 280;
    public const int MaxChoiceLength = 80;
    private const double DefaultSpeed = 1.5;

    /// <summary>
    /// The published behaviour, or null for the defaults (or no behaviour at all). Patrol points
    /// outside the world are dropped and counted in <paramref name="droppedPoints"/>.
    /// </summary>
    public static NpcBehavior? FromStudio(JsonElement? value, out int droppedPoints)
    {
        droppedPoints = 0;
        if (value is not { ValueKind: JsonValueKind.Object } behavior)
        {
            return null;
        }
        var movement = Movement(behavior.TryGetProperty("movement", out var raw) ? raw : default, ref droppedPoints);
        var facePlayers = !(behavior.TryGetProperty("facePlayers", out var face) && face.ValueKind == JsonValueKind.False);
        var dialogue = Dialogue(behavior.TryGetProperty("dialogue", out var rawDialogue) ? rawDialogue : default);
        if (movement.Kind == "stand" && facePlayers && dialogue is null)
        {
            return null;
        }
        return new NpcBehavior(movement, facePlayers, dialogue);
    }

    private static NpcMovement Movement(JsonElement value, ref int droppedPoints)
    {
        var kind = Text(value, "kind");
        var speed = Math.Round(Math.Clamp(Number(value, "speed") ?? DefaultSpeed, MinSpeed, MaxSpeed), 2);
        var pause = Math.Round(Math.Clamp(Number(value, "pauseSeconds") ?? 2, 0, MaxPauseSeconds), 2);
        if (kind == "wander")
        {
            var range = (int)Math.Round(Math.Clamp(Number(value, "range") ?? 4, 1, MaxRange));
            return new NpcMovement("wander", speed, pause, Range: range);
        }
        if (kind != "patrol")
        {
            return new NpcMovement("stand");
        }
        var points = new List<NpcRoutePoint>();
        foreach (var point in Array(value, "points").Take(MaxPoints))
        {
            if (Number(point, "gx") is not { } gx || Number(point, "gy") is not { } gy)
            {
                continue;
            }
            var x = (int)Math.Round(gx);
            var y = -(int)Math.Round(gy);
            if (y is < 0 or >= ChunkLayout.Height || Math.Abs((long)x) > SceneGenerationSettings.MaxAbsX)
            {
                droppedPoints++;
                continue;
            }
            points.Add(new NpcRoutePoint(x + 0.5, y));
        }
        // A patrol without points stands still.
        return points.Count == 0
            ? new NpcMovement("stand")
            : new NpcMovement("patrol", speed, pause, Points: points, Route: Text(value, "route") == "loop" ? "loop" : "back-and-forth");
    }

    private static NpcDialogue? Dialogue(JsonElement value)
    {
        var lines = new List<NpcDialogueLine>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Array(value, "lines"))
        {
            var id = Text(line, "id");
            if (id is null || !IsId(id) || lines.Count >= MaxLines || !ids.Add(id))
            {
                continue;
            }
            var choiceIds = new HashSet<string>(StringComparer.Ordinal);
            var choices = Array(line, "choices")
                .Select(choice => (id: Text(choice, "id"), text: Text(choice, "text"), target: Text(choice, "target")))
                .Where(choice => choice.id is not null && IsId(choice.id) && choiceIds.Add(choice.id))
                .Take(MaxChoices)
                .Select(choice => new NpcDialogueChoice(choice.id!, Limit(choice.text, MaxChoiceLength), choice.target))
                .ToList();
            lines.Add(new NpcDialogueLine(id, Limit(Text(line, "text"), MaxLineLength), choices, Text(line, "next")));
        }
        if (lines.Count == 0)
        {
            return null;
        }
        // Links to lines that don't exist end the conversation instead. A line with choices has no Next.
        var linked = lines
            .Select(line => line with
            {
                Next = line.Choices.Count == 0 && line.Next is { } next && ids.Contains(next) ? next : null,
                Choices = line.Choices.Select(choice => choice with { Target = choice.Target is { } target && ids.Contains(target) ? target : null }).ToList(),
            })
            .ToList();
        var start = Text(value, "start") is { } wanted && ids.Contains(wanted) ? wanted : linked[0].Id;
        return new NpcDialogue(start, linked);
    }

    private static bool IsId(string id) => DialogueId().IsMatch(id);

    private static string Limit(string? text, int maxLength)
    {
        var trimmed = (text ?? "").Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? Number(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.GetDouble() is var number && double.IsFinite(number)
            ? number
            : null;

    private static IEnumerable<JsonElement> Array(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex DialogueId();
}
