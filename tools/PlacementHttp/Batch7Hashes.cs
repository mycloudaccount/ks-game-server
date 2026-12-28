using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStack.World;
// #155 batch 7: version-hash regression fixtures. The values below were computed at batch 6 head acdc807, before
// WorldDefinition gained the optional assetsHash property; every world that uses no new field must keep them exactly.
internal static class Batch7Hashes
{
    internal static IReadOnlyDictionary<string, string> Pinned { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["builtin:forgotten-kingdom"] = "56d51a5f8849c4ed",
        ["studio:seeded"] = "06307c2b4bbf4090",
        ["studio:story-additive"] = "7b8ed6d8603fe11a",
        ["studio:story-plain"] = "7b8ed6d8603fe11a",
    };

    private static WorldDefinition Built(JsonObject doc, string id)
    {
        var game = GameWorldBuilder.Read(JsonSerializer.SerializeToElement(doc)) ?? throw new InvalidDataException("unreadable fixture");
        return GameWorldBuilder.Build(id, game);
    }

    private static JsonObject Unprepared(JsonObject doc)
    {
        var direct = doc.DeepClone().AsObject();
        var generation = direct["scenes"]![0]!["scene"]!["generation"]!.AsObject();
        generation.Remove("placementVersion");
        foreach (var rule in generation["rules"]!.AsArray())
            foreach (var planned in new[] { "required", "guaranteedRepeatsPerSide", "repeatPastEdge", "continueNaturally" })
                rule!.AsObject().Remove(planned);
        return direct;
    }

    /// <summary>Every fixture's current version hash: the built-in worlds and Studio-built worlds with and without #166 fields.</summary>
    internal static SortedDictionary<string, string> Current()
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var world in Worlds.All) result["builtin:" + world.Id] = world.VersionHash;
        result["studio:story-plain"] = Built(Unprepared(Batch3Checks.StoryGame(additions: false)), "world-fixed").VersionHash;
        result["studio:story-additive"] = Built(Unprepared(Batch3Checks.StoryGame(additions: true)), "world-fixed").VersionHash;
        var seeded = JsonNode.Parse("""{"document":{"id":"tale","name":"Tale"},"game":{"startSceneId":"valley"},"scenes":[{"document":{"id":"valley","name":"Valley"},"scene":{"generation":{"seed":81}},"bricks":[]}]}""")!.AsObject();
        result["studio:seeded"] = Built(seeded, "tale-abc123").VersionHash;
        return result;
    }
}
