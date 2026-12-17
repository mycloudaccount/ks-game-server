using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>The player start point set in Studio's Scene Generation settings.</summary>
public class PlayerStartTests
{
    private static StudioGame Game(string startJson) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-start", "name": "Start" },
              "game": { "startSceneId": "scene-start" },
              "scenes": [ { "document": { "id": "scene-start", "name": "Started" }, "scene": { "generation": { "seed": 5, "biome": "forest", "intendedArea": null, "rules": []{{startJson}} } }, "bricks": [] } ]
            }
            """).RootElement)!;

    [Fact]
    public void The_start_point_is_kept_with_or_without_a_row()
    {
        Assert.Equal(new PlayerStart(-40, 90), GameWorldBuilder.Build("start-abc123", Game(""", "start": { "x": -40, "y": 90 }""")).Scenes[0].Start);
        Assert.Equal(new PlayerStart(12, null), GameWorldBuilder.Build("start-abc123", Game(""", "start": { "x": 12 }""")).Scenes[0].Start);
    }

    [Fact]
    public void Without_a_start_point_the_version_hash_is_unchanged()
    {
        var plain = GameWorldBuilder.Build("start-abc123", Game(""));
        var started = GameWorldBuilder.Build("start-abc123", Game(""", "start": { "x": 3 }"""));
        Assert.Null(plain.Scenes[0].Start);
        Assert.DoesNotContain("\"start\"", JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.NotEqual(plain.VersionHash, started.VersionHash);
    }

    [Theory]
    [InlineData(""", "start": { "y": 10 }""", "needs a column")]
    [InlineData(""", "start": { "x": 900000 }""", "needs a column")]
    [InlineData(""", "start": { "x": 1, "y": 128 }""", "inside the world")]
    [InlineData(""", "start": { "x": 1, "y": -1 }""", "inside the world")]
    public void A_start_point_outside_the_world_stops_the_publish(string startJson, string expected)
    {
        var error = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("start-abc123", Game(startJson)));
        Assert.Contains(expected, error.Message);
    }
}
