using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
namespace KingdomStack.World;
/// <summary>
/// What a world remembers about one player (saved to their account): facts (named true/false flags
/// their NPC dialogue set), how many times they've talked to each NPC (by NPC ID), and their journal
/// of encounters, from which Explorer rebuilds the facts and talk counts. Facts and Talked are kept
/// too, for pages from before the journal.
/// </summary>
public sealed record WorldMemoryDocument(
    IReadOnlyList<string> Facts,
    IReadOnlyDictionary<string, int> Talked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    WorldJournal? Journal = null,
    // Where the player last stood, so coming back puts them there. Left out before they have one.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    WorldPlace? Place = null,
    // The milestone flag (its column) the player last reached in each scene. Left out before they reach one.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, int>? Checkpoints = null,
    // #166 Story Screens progress (seen, pending, completed trigger keys). Left out until the player has any.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StoryScreensProgress? StoryScreens = null)
{
    public static readonly WorldMemoryDocument Empty = new([], new Dictionary<string, int>());
}
/// <summary>
/// #166: which Story Screens a player has seen, which are pending, and which completions are recorded. Keys are
/// Explorer's trigger keys (`start/<scene>|<screen>`, `opening|<screen>`, ...); every value is true.
/// </summary>
public sealed record StoryScreensProgress(
    IReadOnlyDictionary<string, bool> Seen,
    IReadOnlyDictionary<string, bool> Pending,
    IReadOnlyDictionary<string, bool> Completed);
/// <summary>Where the player last stood in a world: Scene, X (column, any fraction) and the row Y their feet were on.</summary>
public sealed record WorldPlace(string Scene, double X, double Y);
/// <summary>The journal: what was remembered before its entries (Base), then every entry in order.</summary>
public sealed record WorldJournal(WorldJournalBase Base, IReadOnlyList<JournalEntry> Entries);
/// <summary>Memory from before the journal, and old entries folded in when it grew too long.</summary>
public sealed record WorldJournalBase(IReadOnlyList<string> Facts, IReadOnlyDictionary<string, int> Talked);
/// <summary>
/// One encounter: Kind "conversation" (Steps said and picked, Facts remembered or forgotten) or
/// "enemy" (Attacked). At and EndedAt are milliseconds since 1970; X and Y are where the player
/// stood in Scene when it started.
/// </summary>
public sealed record JournalEntry(
    string Id,
    string Kind,
    double At,
    string Scene,
    string SceneName,
    double X,
    double Y,
    JournalWho Who,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? EndedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<JournalStep>? Steps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NpcFactEffect>? Facts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Attacked = null,
    // Enemies: it defeated the player.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Defeated = null,
    // Enemies: the player defeated it.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Won = null);
/// <summary>The NPC (its memory ID) or enemy (its placed ID) met, and its name.</summary>
public sealed record JournalWho(string Id, string Name);
/// <summary>A line the NPC said (By "npc") or a choice the player picked (By "player").</summary>
public sealed record JournalStep(string By, string Text);
/// <summary>Reads a player's world memory from the browser, within the same limits as Explorer (@ks/character JOURNAL_LIMITS).</summary>
public static partial class WorldMemory
{
    public const int MaxFacts = 500;
    public const int MaxNpcs = 500;
    public const int MaxTalkedCount = 9999;
    public const int MaxEntries = 500;
    public const int MaxSteps = 120;
    public const int MaxStepLength = 280;
    public const int MaxEffects = 64;
    public const int MaxNameLength = 40;
    public const int MaxSceneNameLength = 80;
    /// <summary>The largest request accepted (Explorer keeps the journal under about 900 KB).</summary>
    public const int MaxBytes = 1024 * 1024;
    /// <summary>
    /// The memory from known fields only: valid fact names (deduplicated), NPC IDs with positive
    /// counts (clamped), and valid journal entries in time order. Null when the value isn't a memory object.
    /// </summary>
    public static WorldMemoryDocument? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var (facts, talked) = ReadBase(value);
        var journal = value.TryGetProperty("journal", out var rawJournal) && rawJournal.ValueKind == JsonValueKind.Object
            ? ReadJournal(rawJournal)
            : null;
        return new WorldMemoryDocument(facts, talked, journal, ReadPlace(value), ReadCheckpoints(value),
            StoryScreensProblem(value) is null ? ReadStoryScreens(value) : null);
    }

    public const int MaxProgressKeys = 512;
    public const int MaxProgressKeyLength = 400;
    private static readonly HashSet<string> UnsafeKeys = ["__proto__", "constructor", "prototype"];

    /// <summary>
    /// Why a memory document's storyScreens field can't be stored, or null when it is absent or valid. Strict, like
    /// Explorer's parseProgressStrict: an object with optional seen, pending and completed maps, each at most 512 keys
    /// of 1-400 characters (not __proto__, constructor or prototype), every value true, no duplicate keys. Nothing is
    /// ever truncated: anything else refuses the write.
    /// </summary>
    public static string? StoryScreensProblem(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("storyScreens", out var progress)) return null;
        // TryGetProperty would silently use one of two same-named properties, so duplicates are refused outright.
        if (value.EnumerateObject().Count(p => p.Name == "storyScreens") > 1) return "storyScreens is listed twice.";
        if (progress.ValueKind != JsonValueKind.Object) return "storyScreens must be an object.";
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in progress.EnumerateObject())
        {
            if (field.Name is not ("seen" or "pending" or "completed")) return $"storyScreens has an unknown field {Clip(field.Name, 40)}.";
            if (!fields.Add(field.Name)) return $"storyScreens.{field.Name} is listed twice.";
        }
        foreach (var name in new[] { "seen", "pending", "completed" })
        {
            if (!progress.TryGetProperty(name, out var map)) continue;
            if (map.ValueKind != JsonValueKind.Object) return $"storyScreens.{name} must be an object.";
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in map.EnumerateObject())
            {
                if (!keys.Add(entry.Name)) return $"storyScreens.{name} lists a key twice.";
                if (entry.Value.ValueKind != JsonValueKind.True || entry.Name.Length is 0 or > MaxProgressKeyLength || UnsafeKeys.Contains(entry.Name))
                    return $"storyScreens.{name} has an entry that isn't valid.";
            }
            if (keys.Count > MaxProgressKeys) return $"storyScreens.{name} has {keys.Count} entries; the most allowed is {MaxProgressKeys}.";
        }
        return null;
    }

    private static StoryScreensProgress? ReadStoryScreens(JsonElement value)
    {
        if (!value.TryGetProperty("storyScreens", out var progress) || progress.ValueKind != JsonValueKind.Object) return null;
        IReadOnlyDictionary<string, bool> Map(string name) => progress.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().ToDictionary(e => e.Name, _ => true, StringComparer.Ordinal)
            : new Dictionary<string, bool>(StringComparer.Ordinal);
        return new StoryScreensProgress(Map("seen"), Map("pending"), Map("completed"));
    }
    public const int MaxCheckpointScenes = 200;
    private static IReadOnlyDictionary<string, int>? ReadCheckpoints(JsonElement value)
    {
        if (!value.TryGetProperty("checkpoints", out var raw) || raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var checkpoints = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in raw.EnumerateObject())
        {
            if (checkpoints.Count >= MaxCheckpointScenes)
            {
                break;
            }
            if (SceneIds.IsValid(entry.Name) && entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out var x) && Math.Abs((long)x) <= SceneGenerationSettings.MaxAbsX)
            {
                checkpoints[entry.Name] = x;
            }
        }
        return checkpoints.Count > 0 ? checkpoints : null;
    }
    private static WorldPlace? ReadPlace(JsonElement value) =>
        value.TryGetProperty("place", out var place) ? ReadPlaceOnly(place) : null;
    /// <summary>A place on its own ({ scene, x, y }), or null when it isn't one inside the world.</summary>
    public static WorldPlace? ReadPlaceOnly(JsonElement place)
    {
        if (place.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var scene = Text(place, "scene");
        if (scene is null || !SceneIds.IsValid(scene) || Number(place, "x") is not { } x || Number(place, "y") is not { } y
            || Math.Abs(x) > SceneGenerationSettings.MaxAbsX + 1 || y < 0 || y >= ChunkLayout.Height)
        {
            return null;
        }
        return new WorldPlace(scene, Math.Round(x, 2), Math.Round(y, 2));
    }
    private static WorldJournal ReadJournal(JsonElement value)
    {
        var (facts, talked) = value.TryGetProperty("base", out var rawBase) && rawBase.ValueKind == JsonValueKind.Object
            ? ReadBase(rawBase)
            : ([], new Dictionary<string, int>());
        var entries = new List<JournalEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in Items(value, "entries"))
        {
            if (entries.Count >= MaxEntries)
            {
                break;
            }
            if (ReadEntry(raw) is { } entry && ids.Add(entry.Id))
            {
                entries.Add(entry);
            }
        }
        return new WorldJournal(new WorldJournalBase(facts, talked), entries.OrderBy(entry => entry.At).ToList());
    }
    private static JournalEntry? ReadEntry(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var id = Text(raw, "id");
        var kind = Text(raw, "kind");
        var scene = Text(raw, "scene");
        var who = raw.TryGetProperty("who", out var rawWho) && rawWho.ValueKind == JsonValueKind.Object ? rawWho : default;
        var whoId = who.ValueKind == JsonValueKind.Object ? Text(who, "id") : null;
        if (id is null || !EntryId().IsMatch(id) || kind is not ("conversation" or "enemy") || scene is null || !SceneIds.IsValid(scene)
            || whoId is null || !NpcKey().IsMatch(whoId) || Number(raw, "at") is not { } at || Number(raw, "x") is not { } x || Number(raw, "y") is not { } y)
        {
            return null;
        }
        var whoName = Clip(Text(who, "name"), MaxNameLength);
        var entry = new JournalEntry(
            id,
            kind,
            at,
            scene,
            Clip(Text(raw, "sceneName"), MaxSceneNameLength) is { Length: > 0 } sceneName ? sceneName : scene,
            x,
            y,
            new JournalWho(whoId, whoName.Length > 0 ? whoName : "Someone"),
            EndedAt: Number(raw, "endedAt"));
        if (kind == "conversation")
        {
            var steps = Items(raw, "steps")
                .Where(step => step.ValueKind == JsonValueKind.Object && Text(step, "by") is "npc" or "player")
                .Take(MaxSteps)
                .Select(step => new JournalStep(Text(step, "by")!, Clip(Text(step, "text"), MaxStepLength)))
                .ToList();
            var effects = Items(raw, "facts")
                .Where(effect => effect.ValueKind == JsonValueKind.Object && Text(effect, "fact") is { } fact && FactName().IsMatch(fact)
                    && effect.TryGetProperty("set", out var set) && set.ValueKind is JsonValueKind.True or JsonValueKind.False)
                .Take(MaxEffects)
                .Select(effect => new NpcFactEffect(Text(effect, "fact")!, effect.GetProperty("set").GetBoolean()))
                .ToList();
            return entry with { Steps = steps, Facts = effects };
        }
        return entry with
        {
            Attacked = raw.TryGetProperty("attacked", out var attacked) && attacked.ValueKind == JsonValueKind.True,
            Defeated = raw.TryGetProperty("defeated", out var defeated) && defeated.ValueKind == JsonValueKind.True ? true : null,
            Won = raw.TryGetProperty("won", out var won) && won.ValueKind == JsonValueKind.True ? true : null,
        };
    }
    private static (IReadOnlyList<string> Facts, IReadOnlyDictionary<string, int> Talked) ReadBase(JsonElement value)
    {
        var facts = Items(value, "facts")
            .Where(fact => fact.ValueKind == JsonValueKind.String)
            .Select(fact => fact.GetString()!)
            .Where(fact => FactName().IsMatch(fact))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxFacts)
            .ToList();
        var talked = new Dictionary<string, int>(StringComparer.Ordinal);
        if (value.TryGetProperty("talked", out var rawTalked) && rawTalked.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in rawTalked.EnumerateObject())
            {
                if (talked.Count >= MaxNpcs)
                {
                    break;
                }
                if (NpcKey().IsMatch(entry.Name) && entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt64(out var count) && count > 0)
                {
                    talked[entry.Name] = (int)Math.Min(count, MaxTalkedCount);
                }
            }
        }
        return (facts, talked);
    }
    private static IEnumerable<JsonElement> Items(JsonElement value, string name) =>
        value.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
    private static double? Number(JsonElement value, string name) =>
        value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out var result) && double.IsFinite(result) ? result : null;
    private static string Clip(string? text, int max) => text is null ? "" : text.Length > max ? text[..max] : text;
    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex FactName();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex EntryId();
    /// <summary>
    /// NPC IDs: a Studio brick ID, or for NPCs published without one, "scene:character:x:y". Enemies
    /// in the journal use their placed ID the same way.
    /// </summary>
    [GeneratedRegex("^[A-Za-z0-9:._-]{1,160}$")]
    private static partial Regex NpcKey();
}
