using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Milestone flags (checkpoints) set in Studio, and the one each player last reached.</summary>
public class CheckpointTests
{
    private static StudioGame Game(string json) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-cp", "name": "Checkpoints" },
              "game": { "startSceneId": "scene-cp" },
              "scenes": [ { "document": { "id": "scene-cp", "name": "Road" }, "scene": { "generation": { "seed": 5, "biome": "forest", "intendedArea": null, "rules": []{{json}} } }, "bricks": [] } ]
            }
            """).RootElement)!;
    [Fact]
    public void Milestone_flags_are_published_in_column_order_one_per_column()
    {
        var world = GameWorldBuilder.Build("cp-abc123", Game(""", "checkpoints": [ { "x": 140, "y": 60 }, { "x": 40 }, { "x": 140 } ]"""));
        Assert.Equal([new PlayerStart(40, null), new PlayerStart(140, 60)], world.Scenes[0].Checkpoints);
    }
    [Fact]
    public void Without_milestone_flags_the_version_hash_is_unchanged()
    {
        var plain = GameWorldBuilder.Build("cp-abc123", Game(""));
        var empty = GameWorldBuilder.Build("cp-abc123", Game(""", "checkpoints": []"""));
        Assert.Null(plain.Scenes[0].Checkpoints);
        Assert.Equal(plain.VersionHash, empty.VersionHash);
        Assert.DoesNotContain("checkpoints", JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.NotEqual(plain.VersionHash, GameWorldBuilder.Build("cp-abc123", Game(""", "checkpoints": [ { "x": 9 } ]""")).VersionHash);
    }
    [Theory]
    [InlineData(""", "checkpoints": [ { "y": 10 } ]""", "needs a column")]
    [InlineData(""", "checkpoints": [ { "x": 1, "y": 128 } ]""", "inside the world")]
    public void A_milestone_flag_outside_the_world_stops_the_publish(string json, string expected)
    {
        var error = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("cp-abc123", Game(json)));
        Assert.Contains(expected, error.Message);
    }
    [Fact]
    public void The_checkpoint_reached_in_each_scene_is_kept_in_the_memory()
    {
        var memory = WorldMemory.Read(JsonDocument.Parse("""{ "facts": [], "talked": {}, "checkpoints": { "overworld": 140, "Bad Scene": 3, "cave": "x", "far": 9999999 } }""").RootElement)!;
        Assert.Equal(new Dictionary<string, int> { ["overworld"] = 140 }, memory.Checkpoints);
        Assert.Null(WorldMemory.Read(JsonDocument.Parse("""{ "facts": [], "talked": {} }""").RootElement)!.Checkpoints);
    }
    [Fact]
    public void A_defeat_is_kept_on_an_enemy_entry()
    {
        var memory = WorldMemory.Read(JsonDocument.Parse("""
            { "journal": { "entries": [ { "id": "j1", "kind": "enemy", "at": 1, "scene": "overworld", "x": 1, "y": 1, "who": { "id": "imp", "name": "Imp" }, "attacked": true, "defeated": true } ] } }
            """).RootElement)!;
        Assert.True(memory.Journal!.Entries[0].Defeated);
    }
}