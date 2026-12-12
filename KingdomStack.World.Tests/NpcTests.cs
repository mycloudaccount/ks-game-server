using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Characters placed in Studio scenes, published as NPCs (step 6).</summary>
public class NpcTests
{
    private const string Mary = "char-4ee809b182364e62931b170afec87e25";
    private const string George = "char-621e216d01d0464390435c14eab18efd";
    private const string Gone = "char-00000000000000000000000000000000";

    private static readonly IReadOnlyDictionary<string, WorldCharacter> Library = new Dictionary<string, WorldCharacter>
    {
        [Mary] = new(Mary, "mary", JsonDocument.Parse("""{ "selectedPackId": "meshtint-characters", "recipe": { "gender": "female" } }""").RootElement),
        [George] = new(George, "george", JsonDocument.Parse("""{ "selectedPackId": "meshtint-characters", "recipe": { "gender": "male" } }""").RootElement),
    };

    private static string Brick(string id, string characterId, int gx, int gy, string layer = "details", string? direction = null) => $$"""
        { "id": "{{id}}", "kind": "character", "placement": { "grid": { "gx": {{gx}}, "gy": {{gy}} }, "layerId": "{{layer}}" },
          "definitionRef": { "library": "character", "id": "{{characterId}}" },
          "state": { "characterId": "{{characterId}}"{{(direction is null ? "" : $", \"direction\": \"{direction}\"")}} } }
        """;

    private static StudioGame Game(params string[] bricks) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-npc", "name": "Npcs" },
              "game": { "startSceneId": "scene-npc" },
              "scenes": [ { "document": { "id": "scene-npc", "name": "Village" }, "scene": {}, "bricks": [ {{string.Join(",", bricks)}} ] } ]
            }
            """).RootElement)!;

    [Fact]
    public void A_placed_character_stands_in_the_middle_of_its_cell_with_its_feet_at_the_row()
    {
        var game = Game(Brick("b1", Mary, 7, -40), Brick("b2", George, -3, -12, layer: "default", direction: "right"));
        var world = GameWorldBuilder.Build("npc-abc123", game, null, null, Library);
        Assert.Equal(
            [new PlacedNpc(George, "background", -2.5, 12, -1, Id: "b2"), new PlacedNpc(Mary, "main", 7.5, 40, 1, Id: "b1")],
            world.Scenes[0].Npcs);
        // In ID order.
        Assert.Equal([Mary, George], world.Characters!.Select(character => character.Id));
    }

    [Fact]
    public void The_ids_to_load_are_the_saved_characters_only()
    {
        var game = Game(Brick("b1", Mary, 1, -10), Brick("b2", Mary, 2, -10), Brick("b3", "eddie", 3, -10));
        Assert.Equal([Mary], GameWorldBuilder.CharacterIds(game));
    }

    [Fact]
    public void Old_built_in_characters_are_dropped_and_missing_ones_are_reported()
    {
        var warnings = new List<string>();
        var game = Game(Brick("b1", "eddie", 1, -10), Brick("b2", Gone, 2, -10), Brick("b3", Mary, 3, -10, layer: "custom-1"), Brick("b4", Mary, 4, 5));
        var world = GameWorldBuilder.Build("npc-abc123", game, warnings, null, Library);
        Assert.Null(world.Scenes[0].Npcs);
        Assert.Null(world.Characters);
        Assert.Contains(warnings, warning => warning.Contains("no longer exists"));
        Assert.Contains(warnings, warning => warning.Contains("custom layer"));
        Assert.Contains(warnings, warning => warning.Contains("outside the world"));
        Assert.DoesNotContain(warnings, warning => warning.Contains("eddie"));
    }

    [Fact]
    public void Without_npcs_the_version_hash_is_unchanged()
    {
        var withoutLibrary = GameWorldBuilder.Build("npc-abc123", Game());
        var withLibrary = GameWorldBuilder.Build("npc-abc123", Game(), null, null, Library);
        var json = JsonSerializer.Serialize(withLibrary, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.DoesNotContain("\"npcs\"", json);
        Assert.DoesNotContain("\"characters\"", json);
        Assert.Equal(withoutLibrary.VersionHash, withLibrary.VersionHash);
        var withNpc = GameWorldBuilder.Build("npc-abc123", Game(Brick("b1", Mary, 1, -10)), null, null, Library);
        Assert.NotEqual(withoutLibrary.VersionHash, withNpc.VersionHash);
    }

    [Fact]
    public void Characters_in_an_older_ks_game_save_are_read_too()
    {
        var game = GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "id": "game-old", "name": "Old", "activeSceneId": "scene-old",
              "scenes": [ { "id": "scene-old", "name": "Old", "objectMap": { "entities": [
                { "entityType": "character", "gx": 5, "gy": -20, "layerId": "actors", "payload": { "characterId": "{{Mary}}", "direction": "left" } }
              ] } } ]
            }
            """).RootElement)!;
        var world = GameWorldBuilder.Build("old-abc123", game, null, null, Library);
        Assert.Equal([new PlacedNpc(Mary, "foreground", 5.5, 20, 1)], world.Scenes[0].Npcs);
    }
}
