using System.Text.Json;
using System.Text.RegularExpressions;

namespace KingdomStack.World;

/// <summary>
/// What a world's NPCs remember about one player (saved to their account): facts (named true/false
/// flags their dialogue set) and how many times they've talked to each NPC (by NPC ID).
/// </summary>
public sealed record WorldMemoryDocument(IReadOnlyList<string> Facts, IReadOnlyDictionary<string, int> Talked)
{
    public static readonly WorldMemoryDocument Empty = new([], new Dictionary<string, int>());
}

/// <summary>Reads a player's world memory from the browser, within limits.</summary>
public static partial class WorldMemory
{
    public const int MaxFacts = 500;
    public const int MaxNpcs = 500;
    public const int MaxTalkedCount = 9999;
    /// <summary>The largest request accepted: well above what MaxFacts and MaxNpcs need.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>
    /// The memory from known fields only: valid fact names (deduplicated), NPC IDs with positive
    /// counts (clamped). Null when the value isn't a memory object.
    /// </summary>
    public static WorldMemoryDocument? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var facts = (value.TryGetProperty("facts", out var rawFacts) && rawFacts.ValueKind == JsonValueKind.Array
                ? rawFacts.EnumerateArray().ToList()
                : [])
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
        return new WorldMemoryDocument(facts, talked);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex FactName();

    /// <summary>
    /// NPC IDs: a Studio brick ID, or for NPCs published without one, "scene:character:x:y".
    /// </summary>
    [GeneratedRegex("^[A-Za-z0-9:._-]{1,160}$")]
    private static partial Regex NpcKey();
}
