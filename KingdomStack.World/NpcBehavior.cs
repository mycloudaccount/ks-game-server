using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KingdomStack.World;

/// <summary>
/// How an NPC behaves (Studio's NPC Behavior dialog): how it moves, whether it turns to face a player
/// who comes near, and what it says. Null on a <see cref="PlacedNpc"/> means the defaults: it stands
/// still, faces nearby players and says nothing. Turn is how it turns round: left out it steps round
/// (walks on the spot as it turns smoothly, the turn added to any pause); "clip" plays the turn animation.
/// </summary>
public sealed record NpcBehavior(
    NpcMovement Movement,
    bool FacePlayers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    NpcDialogue? Dialogue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Turn = null);

/// <summary>
/// Kind is "stand", "wander" (to random spots within Range tiles either side of where it was placed)
/// or "patrol" (from where it was placed through Points; Route "loop" or "back-and-forth"). Speed is
/// in tiles per second, PauseSeconds the rest between walks.
/// </summary>
public sealed record NpcMovement(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Speed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? PauseSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Range = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcRoutePoint>? Points = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Route = null);

/// <summary>A patrol stop in world coordinates: X the middle of its column, feet at row Y.</summary>
/// <summary>
/// A patrol stop in world coordinates: X the middle of its column, feet at row Y. Fly is set (true)
/// only for enemies that switch between walking and flying, when they fly to this stop.
/// </summary>
public sealed record NpcRoutePoint(
    double X,
    int Y,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Fly = null);

/// <summary>
/// What the NPC says when a player talks to it, starting at Start (a line or a branch). Branches go
/// one way or the other on what the game remembers about the player. AfterFirst is what happens once
/// the player has talked to it: "repeat" (from Start again), "line" (from ReturnTo) or "none" (it no
/// longer offers to talk). Left out it means "none", or "repeat" when the dialogue checks how many
/// times the player has talked (it already handles coming back).
/// </summary>
public sealed record NpcDialogue(
    string Start,
    IReadOnlyList<NpcDialogueLine> Lines,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcDialogueBranch>? Branches = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AfterFirst = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReturnTo = null);

/// <summary>
/// A line the NPC says: with choices the player picks one; without, Continue goes to Next or ends.
/// Showing it applies Effects.
/// </summary>
public sealed record NpcDialogueLine(
    string Id,
    string Text,
    IReadOnlyList<NpcDialogueChoice> Choices,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Next = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcFactEffect>? Effects = null,
    // What the NPC does as it says the line: "nod", "shake", "wave", "clap" or "look". Left out: it talks as usual.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Gesture = null);

/// <summary>
/// A reply the player can pick; without a Target it ends the conversation. Offered only when all of
/// ShowIf hold; picking it applies Effects.
/// </summary>
public sealed record NpcDialogueChoice(
    string Id,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcCondition>? ShowIf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcFactEffect>? Effects = null);

/// <summary>A fork the player doesn't see: to WhenTrue when all Conditions hold, else WhenFalse (missing ends it).</summary>
public sealed record NpcDialogueBranch(
    string Id,
    IReadOnlyList<NpcCondition> Conditions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WhenTrue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WhenFalse = null);

/// <summary>
/// Kind "fact": the fact Fact is set (Is true) or not (Is false). Kind "talked": the player has talked
/// to this NPC at least AtLeast times before this conversation.
/// </summary>
public sealed record NpcCondition(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Fact = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Is = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? AtLeast = null);

/// <summary>Remembers the fact (Set true) or forgets it (Set false), for this player in this world.</summary>
public sealed record NpcFactEffect(string Fact, bool Set);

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
    public const int MaxBranches = 30;
    public const int MaxChoices = 6;
    public const int MaxConditions = 4;
    public const int MaxEffects = 4;
    public const int MaxLineLength = 280;
    public const int MaxChoiceLength = 80;
    public const int MaxTalkedCount = 99;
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
        string? turn = Text(behavior, "turn") == "clip" ? "clip" : null;
        if (movement.Kind == "stand" && facePlayers && dialogue is null && turn is null)
        {
            return null;
        }
        return new NpcBehavior(movement, facePlayers, dialogue, turn);
    }

    /// <summary>
    /// Only the movement of a Studio behaviour (enemies have no dialogue), or null when it stands
    /// still. Patrol points outside the world are dropped and counted in <paramref name="droppedPoints"/>.
    /// </summary>
    public static NpcMovement? MovementFromStudio(JsonElement? value, out int droppedPoints, bool readFly = false)
    {
        droppedPoints = 0;
        if (value is not { ValueKind: JsonValueKind.Object } behavior)
        {
            return null;
        }
        var movement = Movement(behavior.TryGetProperty("movement", out var raw) ? raw : default, ref droppedPoints, readFly);
        return movement.Kind == "stand" ? null : movement;
    }
    private static NpcMovement Movement(JsonElement value, ref int droppedPoints, bool readFly = false)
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
            var fly = readFly && point.TryGetProperty("fly", out var flies) && flies.ValueKind == JsonValueKind.True ? true : (bool?)null;
            points.Add(new NpcRoutePoint(x + 0.5, y, fly));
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
                .Where(choice => Text(choice, "id") is { } choiceId && IsId(choiceId) && choiceIds.Add(choiceId))
                .Take(MaxChoices)
                .Select(choice => new NpcDialogueChoice(
                    Text(choice, "id")!,
                    Limit(Text(choice, "text"), MaxChoiceLength),
                    Text(choice, "target"),
                    Conditions(choice, "showIf"),
                    Effects(choice)))
                .ToList();
            var gesture = Text(line, "gesture") is "nod" or "shake" or "wave" or "clap" or "look" ? Text(line, "gesture") : null;
            lines.Add(new NpcDialogueLine(id, Limit(Text(line, "text"), MaxLineLength), choices, Text(line, "next"), Effects(line), gesture));
        }
        if (lines.Count == 0)
        {
            return null;
        }
        var branches = new List<NpcDialogueBranch>();
        foreach (var branch in Array(value, "branches"))
        {
            var id = Text(branch, "id");
            if (id is null || !IsId(id) || branches.Count >= MaxBranches || !ids.Add(id))
            {
                continue;
            }
            branches.Add(new NpcDialogueBranch(id, Conditions(branch, "conditions") ?? [], Text(branch, "whenTrue"), Text(branch, "whenFalse")));
        }
        // Links to lines or branches that don't exist end the conversation instead. A line with
        // choices has no Next.
        string? Keep(string? id) => id is not null && ids.Contains(id) ? id : null;
        var linked = lines
            .Select(line => line with
            {
                Next = line.Choices.Count == 0 ? Keep(line.Next) : null,
                Choices = line.Choices.Select(choice => choice with { Target = Keep(choice.Target) }).ToList(),
            })
            .ToList();
        var linkedBranches = branches.Select(branch => branch with { WhenTrue = Keep(branch.WhenTrue), WhenFalse = Keep(branch.WhenFalse) }).ToList();
        var start = Keep(Text(value, "start")) ?? linked[0].Id;
        // A return line that no longer exists means none (it stops offering to talk).
        var afterFirst = Text(value, "afterFirst") is "repeat" or "line" or "none" ? Text(value, "afterFirst") : null;
        var returnTo = afterFirst == "line" ? Keep(Text(value, "returnTo")) : null;
        if (afterFirst == "line" && returnTo is null)
        {
            afterFirst = "none";
        }
        return new NpcDialogue(start, linked, linkedBranches.Count > 0 ? linkedBranches : null, afterFirst, returnTo);
    }

    /// <summary>Conditions with a valid fact name (or a talked count), or null when there are none.</summary>
    private static IReadOnlyList<NpcCondition>? Conditions(JsonElement owner, string property)
    {
        var conditions = Array(owner, property)
            .Take(MaxConditions)
            .Select(condition => Text(condition, "kind") switch
            {
                "talked" => new NpcCondition("talked", AtLeast: (int)Math.Round(Math.Clamp(Number(condition, "atLeast") ?? 1, 0, MaxTalkedCount))),
                "fact" when Text(condition, "fact") is { } fact && IsFact(fact) =>
                    new NpcCondition("fact", fact, Is: !(condition.TryGetProperty("is", out var holds) && holds.ValueKind == JsonValueKind.False)),
                _ => null,
            })
            .OfType<NpcCondition>()
            .ToList();
        return conditions.Count > 0 ? conditions : null;
    }

    /// <summary>The facts to remember or forget, or null when there are none.</summary>
    private static IReadOnlyList<NpcFactEffect>? Effects(JsonElement owner)
    {
        var effects = Array(owner, "effects")
            .Take(MaxEffects)
            .Select(effect => Text(effect, "fact") is { } fact && IsFact(fact)
                ? new NpcFactEffect(fact, !(effect.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.False))
                : null)
            .OfType<NpcFactEffect>()
            .ToList();
        return effects.Count > 0 ? effects : null;
    }

    private static bool IsId(string id) => DialogueId().IsMatch(id);

    private static bool IsFact(string fact) => FactName().IsMatch(fact);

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

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex FactName();
}
