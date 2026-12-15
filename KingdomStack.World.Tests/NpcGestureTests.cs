using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Gestures on NPC dialogue lines.</summary>
public class NpcGestureTests
{
    private const string Mary = "char-4ee809b182364e62931b170afec87e25";
    private static NpcDialogueLine Line(string gesture)
    {
        var game = GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-g", "name": "G" },
              "game": { "startSceneId": "scene-g" },
              "scenes": [ { "document": { "id": "scene-g", "name": "Village" }, "scene": {}, "bricks": [
                { "id": "b1", "kind": "character", "placement": { "grid": { "gx": 3, "gy": -6 }, "layerId": "details" },
                  "definitionRef": { "library": "character", "id": "{{Mary}}" },
                  "state": { "characterId": "{{Mary}}", "behavior": { "movement": { "kind": "stand" },
                    "dialogue": { "start": "l1", "lines": [ { "id": "l1", "text": "Hi", "choices": []{{gesture}} } ] } } } } ] } ]
            }
            """).RootElement)!;
        var library = new Dictionary<string, WorldCharacter> { [Mary] = new(Mary, "mary", JsonDocument.Parse("{}").RootElement) };
        return GameWorldBuilder.Build("g-abc123", game, null, null, library).Scenes[0].Npcs![0].Behavior!.Dialogue!.Lines[0];
    }
    [Theory]
    [InlineData("nod")]
    [InlineData("shake")]
    [InlineData("wave")]
    [InlineData("clap")]
    [InlineData("look")]
    public void A_known_gesture_is_published(string gesture) =>
        Assert.Equal(gesture, Line($", \"gesture\": \"{gesture}\"").Gesture);
    [Fact]
    public void An_unknown_or_missing_gesture_is_left_out()
    {
        Assert.Null(Line(", \"gesture\": \"dance\"").Gesture);
        var line = Line("");
        Assert.Null(line.Gesture);
        Assert.DoesNotContain("gesture", JsonSerializer.Serialize(line, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
}
