using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Remembered facts, conditions and branches in NPC dialogue, and NPC IDs.</summary>
public class NpcMemoryTests
{
    private const string Mary = "char-4ee809b182364e62931b170afec87e25";

    private static readonly IReadOnlyDictionary<string, WorldCharacter> Library = new Dictionary<string, WorldCharacter>
    {
        [Mary] = new(Mary, "mary", JsonDocument.Parse("""{ "selectedPackId": "meshtint-characters" }""").RootElement),
    };

    private static PlacedNpc Publish(string dialogueJson) =>
        GameWorldBuilder.Build("m-abc123", GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-m", "name": "M" },
              "game": { "startSceneId": "scene-m" },
              "scenes": [ { "document": { "id": "scene-m", "name": "Village" }, "scene": {}, "bricks": [
                { "id": "brick-mary-1", "kind": "character", "placement": { "grid": { "gx": 3, "gy": -6 }, "layerId": "details" },
                  "definitionRef": { "library": "character", "id": "{{Mary}}" },
                  "state": { "characterId": "{{Mary}}", "behavior": { "movement": { "kind": "stand" }, "dialogue": {{dialogueJson}} } } }
              ] } ]
            }
            """).RootElement)!, null, null, Library).Scenes[0].Npcs!.Single();

    [Fact]
    public void Branches_conditions_and_effects_are_published()
    {
        var npc = Publish("""
            { "start": "branch-first", "lines": [
                { "id": "line-hello", "text": "Hello, stranger.", "choices": [
                    { "id": "choice-map", "text": "Got a map?", "target": "line-map",
                      "showIf": [ { "kind": "fact", "fact": "hasMap", "is": false } ],
                      "effects": [ { "fact": "hasMap", "set": true }, { "fact": "bad name!", "set": true } ] } ],
                  "effects": [ { "fact": "metMary", "set": true } ] },
                { "id": "line-back", "text": "Welcome back!", "choices": [] },
                { "id": "line-map", "text": "Here you go.", "choices": [] }
              ],
              "branches": [
                { "id": "branch-first", "conditions": [ { "kind": "talked", "atLeast": 1 }, { "kind": "fact", "fact": "" } ], "whenTrue": "line-back", "whenFalse": "line-hello", "position": { "x": 0, "y": 0 } }
              ] }
            """);
        var dialogue = npc.Behavior!.Dialogue!;
        Assert.Equal("branch-first", dialogue.Start);
        var branch = Assert.Single(dialogue.Branches!);
        // The condition without a fact name is dropped.
        Assert.Equal([new NpcCondition("talked", AtLeast: 1)], branch.Conditions);
        Assert.Equal(("line-back", "line-hello"), (branch.WhenTrue, branch.WhenFalse));
        var hello = dialogue.Lines[0];
        Assert.Equal([new NpcFactEffect("metMary", true)], hello.Effects);
        var choice = Assert.Single(hello.Choices);
        Assert.Equal([new NpcCondition("fact", "hasMap", false)], choice.ShowIf);
        Assert.Equal([new NpcFactEffect("hasMap", true)], choice.Effects);
    }

    [Fact]
    public void Links_to_missing_branches_end_the_conversation()
    {
        var npc = Publish("""
            { "start": "branch-gone", "lines": [ { "id": "line-a", "text": "Hi", "choices": [], "next": "branch-gone" } ],
              "branches": [ { "id": "branch-b", "conditions": [], "whenTrue": "line-a", "whenFalse": "branch-gone" } ] }
            """);
        var dialogue = npc.Behavior!.Dialogue!;
        Assert.Equal("line-a", dialogue.Start);
        Assert.Null(dialogue.Lines[0].Next);
        Assert.Null(dialogue.Branches![0].WhenFalse);
        Assert.Equal("line-a", dialogue.Branches[0].WhenTrue);
    }

    [Fact]
    public void An_npc_keeps_the_id_of_its_studio_brick()
    {
        Assert.Equal("brick-mary-1", Publish("""{ "lines": [ { "id": "line-a", "text": "Hi", "choices": [] } ] }""").Id);
    }
}
