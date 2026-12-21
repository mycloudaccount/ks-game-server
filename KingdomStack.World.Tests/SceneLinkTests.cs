using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Scene links (#92): named arrival points and exit thresholds that lead to them, by ID.</summary>
public class SceneLinkTests
{
    /// <summary>Two scenes: A (with <paramref name="a"/> added to its generation) and B (with <paramref name="b"/>).</summary>
    private static StudioGame Game(string a, string b = "") =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-links", "name": "Links" },
              "game": { "startSceneId": "scene-a" },
              "scenes": [
                { "document": { "id": "scene-a", "name": "Bridge" }, "scene": { "generation": { "seed": 5, "biome": "forest", "intendedArea": null, "rules": []{{a}} } }, "bricks": [] },
                { "document": { "id": "scene-b", "name": "Riverside" }, "scene": { "generation": { "seed": 6, "biome": "forest", "intendedArea": null, "rules": []{{b}} } }, "bricks": [] }
              ]
            }
            """).RootElement)!;

    private const string Arrival = """, "arrivals": [ { "id": "arrival-1", "name": "  Ford  ", "x": 40, "y": 60 } ]""";

    [Fact]
    public void An_exit_leads_to_a_named_arrival_point_by_id()
    {
        var warnings = new List<string>();
        var world = GameWorldBuilder.Build("links-abc123", Game(""", "exits": [ { "id": "exit-1", "x": 36, "to": { "scene": "scene-b", "arrival": "arrival-1" } } ]""", Arrival), warnings);
        Assert.Equal([new SceneExit("exit-1", 36, new SceneLink("scene-b", "arrival-1"))], world.Scenes[0].Exits);
        Assert.Equal([new ArrivalPoint("arrival-1", "Ford", 40, 60)], world.Scenes[1].Arrivals);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Broken_or_unfinished_links_are_published_with_a_warning()
    {
        var warnings = new List<string>();
        const string exits = """, "exits": [ { "id": "exit-1", "x": 10 }, { "id": "exit-2", "x": 20, "to": { "scene": "scene-gone", "arrival": "arrival-1" } }, { "id": "exit-3", "x": 30, "to": { "scene": "scene-b", "arrival": "arrival-gone" } } ]""";
        var world = GameWorldBuilder.Build("links-abc123", Game(exits), warnings);
        Assert.Equal(3, world.Scenes[0].Exits!.Count);
        Assert.Collection(
            warnings,
            w => Assert.Contains("column 10 has no destination", w),
            w => Assert.Contains("column 20 leads to a scene that isn't in this game", w),
            w => Assert.Contains("column 30 leads to an arrival point that isn't in \"Riverside\"", w));
    }

    [Fact]
    public void Without_links_the_version_hash_is_unchanged()
    {
        var plain = GameWorldBuilder.Build("links-abc123", Game(""));
        var empty = GameWorldBuilder.Build("links-abc123", Game(""", "arrivals": [], "exits": []"""));
        Assert.Equal(plain.VersionHash, empty.VersionHash);
        var json = JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.DoesNotContain("arrivals", json);
        Assert.DoesNotContain("exits", json);
    }

    [Theory]
    [InlineData(""", "arrivals": [ { "id": "spot", "name": "A", "x": 1 } ]""", "own ID (arrival-")]
    [InlineData(""", "arrivals": [ { "id": "arrival-1", "name": "A", "x": 1 }, { "id": "arrival-1", "name": "B", "x": 2 } ]""", "own ID (arrival-")]
    [InlineData(""", "arrivals": [ { "id": "arrival-1", "name": " ", "x": 1 } ]""", "name of 1 to 40")]
    [InlineData(""", "arrivals": [ { "id": "arrival-1", "name": "A", "x": 1, "y": 128 } ]""", "inside the world")]
    [InlineData(""", "exits": [ { "id": "exit-1", "x": 1 }, { "id": "exit-2", "x": 1 } ]""", "two exits are in column 1")]
    [InlineData(""", "exits": [ { "id": "exit-1", "x": 1, "to": { "scene": "scene-b" } } ]""", "needs a scene ID and an arrival point ID")]
    [InlineData(""", "exits": [ { "id": "exit-1", "x": 700000 } ]""", "within 640,000")]
    public void Invalid_links_stop_the_publish(string json, string expected)
    {
        var error = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("links-abc123", Game(json)));
        Assert.Contains(expected, error.Message);
    }
}
