using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>NPC behaviour from Studio's NPC Behavior dialog, published with each NPC.</summary>
public class NpcBehaviorTests
{
    private const string Mary = "char-4ee809b182364e62931b170afec87e25";

    private static readonly IReadOnlyDictionary<string, WorldCharacter> Library = new Dictionary<string, WorldCharacter>
    {
        [Mary] = new(Mary, "mary", JsonDocument.Parse("""{ "selectedPackId": "meshtint-characters" }""").RootElement),
    };

    private static PlacedNpc Publish(string behaviorJson, List<string>? warnings = null)
    {
        var game = GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-b", "name": "B" },
              "game": { "startSceneId": "scene-b" },
              "scenes": [ { "document": { "id": "scene-b", "name": "Village" }, "scene": {}, "bricks": [
                { "id": "b1", "kind": "character", "placement": { "grid": { "gx": 3, "gy": -6 }, "layerId": "details" },
                  "definitionRef": { "library": "character", "id": "{{Mary}}" },
                  "state": { "characterId": "{{Mary}}", "behavior": {{behaviorJson}} } }
              ] } ]
            }
            """).RootElement)!;
        return GameWorldBuilder.Build("b-abc123", game, warnings, null, Library).Scenes[0].Npcs!.Single();
    }

    [Fact]
    public void A_patrol_is_published_in_world_coordinates()
    {
        var npc = Publish("""
            { "version": 1, "facePlayers": false,
              "movement": { "kind": "patrol", "points": [ { "gx": 6, "gy": -6 }, { "gx": 9, "gy": -7 } ], "speed": 9, "pauseSeconds": 1.5, "route": "loop" } }
            """);
        var movement = npc.Behavior!.Movement;
        Assert.Equal("patrol", movement.Kind);
        Assert.Equal([new NpcRoutePoint(6.5, 6), new NpcRoutePoint(9.5, 7)], movement.Points);
        Assert.Equal(NpcBehaviors.MaxSpeed, movement.Speed);
        Assert.Equal("loop", movement.Route);
        Assert.False(npc.Behavior.FacePlayers);
    }

    [Theory]
    [InlineData("clip", "clip")]
    [InlineData("step", null)]
    [InlineData("spin", null)]
    public void How_it_turns_is_published_only_when_it_plays_the_turn_animation(string turn, string? expected)
    {
        var npc = Publish($$"""{ "movement": { "kind": "wander" }, "turn": "{{turn}}" }""");
        Assert.Equal(expected, npc.Behavior!.Turn);
        // Standing still with the turn animation still publishes it, so facing a player uses the clip.
        Assert.Equal(expected, Publish($$"""{ "movement": { "kind": "stand" }, "turn": "{{turn}}" }""").Behavior?.Turn);
    }

    [Fact]
    public void The_defaults_publish_no_behaviour()
    {
        Assert.Null(Publish("""{ "version": 1, "facePlayers": true, "movement": { "kind": "stand" } }""").Behavior);
        // A patrol without points stands still, which is the default too.
        Assert.Null(Publish("""{ "movement": { "kind": "patrol", "points": [] } }""").Behavior);
    }

    [Fact]
    public void Dialogue_keeps_its_lines_and_drops_links_to_missing_ones()
    {
        var npc = Publish("""
            { "movement": { "kind": "wander", "range": 99 },
              "dialogue": { "start": "nope", "lines": [
                { "id": "line-a", "text": "  Hello!  ", "position": { "x": 0, "y": 0 },
                  "choices": [ { "id": "choice-1", "text": "Hi", "target": "line-b" }, { "id": "choice-2", "text": "Bye", "target": "line-gone" } ],
                  "next": "line-b" },
                { "id": "line-b", "text": "Welcome.", "choices": [], "next": "line-gone" },
                { "id": "bad id!", "text": "dropped", "choices": [] }
              ] } }
            """);
        Assert.Equal(NpcBehaviors.MaxRange, npc.Behavior!.Movement.Range);
        var dialogue = npc.Behavior.Dialogue!;
        Assert.Equal("line-a", dialogue.Start);
        Assert.Equal(["line-a", "line-b"], dialogue.Lines.Select(line => line.Id));
        Assert.Equal("Hello!", dialogue.Lines[0].Text);
        // A line with choices has no Continue.
        Assert.Null(dialogue.Lines[0].Next);
        Assert.Equal(["line-b", null], dialogue.Lines[0].Choices.Select(choice => choice.Target));
        Assert.Null(dialogue.Lines[1].Next);
    }

    [Fact]
    public void Patrol_points_outside_the_world_are_dropped_with_a_warning()
    {
        var warnings = new List<string>();
        var npc = Publish("""{ "movement": { "kind": "patrol", "points": [ { "gx": 1, "gy": 5 }, { "gx": 2, "gy": -10 } ] } }""", warnings);
        Assert.Equal([new NpcRoutePoint(2.5, 10)], npc.Behavior!.Movement.Points);
        Assert.Contains(warnings, warning => warning.Contains("patrol point"));
    }

    [Fact]
    public void Without_behaviour_the_version_hash_is_unchanged()
    {
        var plain = Publish("""{ "movement": { "kind": "stand" } }""");
        Assert.DoesNotContain("behavior", JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
    [Theory]
    [InlineData("\"repeat\"", null, "repeat", null)]
    [InlineData("\"none\"", null, "none", null)]
    [InlineData("\"line\"", "\"l2\"", "line", "l2")]
    [InlineData("\"line\"", "\"gone\"", "none", null)]
    [InlineData("\"sometimes\"", null, null, null)]
    [InlineData(null, null, null, null)]
    public void What_happens_after_the_first_conversation_is_published(string? afterFirst, string? returnTo, string? expected, string? expectedReturn)
    {
        var fields = (afterFirst is null ? "" : $", \"afterFirst\": {afterFirst}") + (returnTo is null ? "" : $", \"returnTo\": {returnTo}");
        var npc = Publish($$"""
            { "movement": { "kind": "stand" }, "facePlayers": true,
              "dialogue": { "start": "l1", "lines": [ { "id": "l1", "text": "Hello!", "choices": [] }, { "id": "l2", "text": "Back again?", "choices": [] } ]{{fields}} } }
            """);
        Assert.Equal(expected, npc.Behavior!.Dialogue!.AfterFirst);
        Assert.Equal(expectedReturn, npc.Behavior.Dialogue.ReturnTo);
    }
}