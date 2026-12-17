using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Phase 4a: Studio's per-scene generation settings, read when publishing.</summary>
public class SceneGenerationSettingsTests
{
    private static StudioGame GameWithSettings(string generationJson) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-1", "name": "Settings Test" },
              "game": { "startSceneId": "scene-1" },
              "scenes": [
                { "document": { "id": "scene-1", "name": "Valley" }, "scene": { "generation": {{generationJson}} } },
                { "document": { "id": "scene-2", "name": "Plain" }, "scene": {} }
              ]
            }
            """).RootElement)!;

    private const string FullSettings = """
        {
          "seed": 4242,
          "biome": "forest",
          "intendedArea": { "startX": -128, "endX": 128, "fadeWidth": 64 },
          "rules": [
            { "stamp": "grass-tree", "fit": "FlatBackground", "sameStampSpacing": 20, "anyStampSpacing": 8, "chance": 0.5 },
            { "stamp": "portal", "fit": "FlatMain", "sameStampSpacing": 96, "anyStampSpacing": 12, "chance": 1, "required": true, "repeatPastEdge": 128 }
          ]
        }
        """;

    [Fact]
    public void Studio_settings_become_the_scene_definition()
    {
        var world = GameWorldBuilder.Build("settings-test-abc123", GameWithSettings(FullSettings));
        var valley = world.Scenes[0];
        Assert.Equal(4242, valley.Seed);
        Assert.Equal(new IntendedArea(-128, 128, 64), valley.IntendedArea);
        Assert.Equal([TestStamps.TreeId, TestStamps.PortalId], valley.Rules.Select(rule => rule.Stamp));
        Assert.Equal(0.5, valley.Rules[0].Chance);
        Assert.Equal(20, valley.Rules[0].SameStampSpacing);
        Assert.True(valley.Rules[1].Required);
        Assert.Equal(128, valley.Rules[1].RepeatPastEdge);

        // The portal lands inside the intended area, and fog starts past it.
        var stamps = Enumerable.Range(-3, 6).SelectMany(cx => SceneGenerator.Generate(world, valley, cx).Stamps).Distinct().ToList();
        Assert.Contains(stamps, stamp => stamp.Stamp == TestStamps.PortalId && stamp.X >= -128 && stamp.X < 128);
        Assert.Equal(0, SceneGenerator.Edge(valley, 0));
        Assert.Equal(1, SceneGenerator.Edge(valley, 128 + 63));
    }

    [Fact]
    public void Scenes_without_settings_use_the_phase_3_defaults()
    {
        var world = GameWorldBuilder.Build("settings-test-abc123", GameWithSettings(FullSettings));
        var plain = world.Scenes[1];
        Assert.Equal(GameWorldBuilder.DefaultSeed("game-1", "scene-2"), plain.Seed);
        Assert.Null(plain.IntendedArea);
        Assert.Equal([TestStamps.BridgeId, TestStamps.TreeId], plain.Rules.Select(rule => rule.Stamp));
    }

    [Fact]
    public void Default_seed_matches_studio()
    {
        // Studio's defaultSceneSeed (SceneGeneration.ts) gives 80816971 for ("game-1", "scene-1"); checked in Node.
        Assert.Equal(80816971, GameWorldBuilder.DefaultSeed("game-1", "scene-1"));
        Assert.Equal(593457563, GameWorldBuilder.DefaultSeed("game-1", "scene-2"));
    }

    [Fact]
    public void Scene_editor_preview_matches_the_published_terrain()
    {
        // Phase 4b: the preview builds the scene the same way publishing does, so the chunks are identical.
        var game = GameWithSettings(FullSettings);
        var published = GameWorldBuilder.Build("settings-test-abc123", game);
        foreach (var (studioScene, index) in game.Scenes.Select((scene, index) => (scene, index)))
        {
            var preview = GameWorldBuilder.BuildScene(game.Id, studioScene, "preview", studioScene.Name);
            var previewWorld = new WorldDefinition("preview", "Preview", SceneGenerator.Version, "experiment-1", "preview", [preview]);
            foreach (var cx in new[] { -3, 0, 2 })
            {
                Assert.Equal(
                    SceneGenerator.Generate(published, published.Scenes[index], cx).Hash,
                    SceneGenerator.Generate(previewWorld, preview, cx).Hash);
            }
        }
    }

    [Fact]
    public void Older_saves_can_carry_settings_too()
    {
        var game = GameWorldBuilder.Read(JsonDocument.Parse($$"""
            { "id": "game-legacy", "name": "Old", "activeSceneId": "scene-a",
              "scenes": [ { "id": "scene-a", "name": "A", "generation": {{FullSettings}} } ] }
            """).RootElement)!;
        Assert.Equal(4242, GameWorldBuilder.Build("old-abc123", game).Scenes[0].Seed);
    }

    [Theory]
    [InlineData("""{ "seed": -1, "biome": "forest", "intendedArea": null, "rules": [] }""", "seed")]
    [InlineData("""{ "seed": 1073741824, "biome": "forest", "intendedArea": null, "rules": [] }""", "seed")]
    [InlineData("""{ "biome": "forest", "intendedArea": null, "rules": [] }""", "seed")]
    [InlineData("""{ "seed": 1, "biome": "desert", "intendedArea": null, "rules": [] }""", "desert")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": { "startX": 10, "endX": 10, "fadeWidth": 5 }, "rules": [] }""", "end to the right")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": { "startX": 0, "endX": 10, "fadeWidth": 0 }, "rules": [] }""", "fog distance")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": { "startX": -700000, "endX": 10, "fadeWidth": 5 }, "rules": [] }""", "within")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "castle", "fit": "Gap", "sameStampSpacing": 1, "anyStampSpacing": 1, "chance": 1 } ] }""", "isn't in your library")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "Castle!", "fit": "Gap", "sameStampSpacing": 1, "anyStampSpacing": 1, "chance": 1 } ] }""", "can't be generated yet")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "grass-tree", "fit": "FlatBackground", "sameStampSpacing": 1, "anyStampSpacing": 1, "chance": 1.5 } ] }""", "chance")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "grass-tree", "fit": "FlatBackground", "sameStampSpacing": -1, "anyStampSpacing": 1, "chance": 1 } ] }""", "spacing")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "portal", "fit": "FlatMain", "sameStampSpacing": 96, "anyStampSpacing": 12, "chance": 1, "required": true } ] }""", "needs an intended area")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "grass-tree", "fit": "Sideways", "sameStampSpacing": 1, "anyStampSpacing": 1, "chance": 1 } ] }""", "can't be read")]
    public void Bad_settings_stop_the_publish_with_a_clear_message(string settings, string expected)
    {
        var error = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("bad-abc123", GameWithSettings(settings)));
        Assert.Contains("Valley", error.Message);
        Assert.Contains(expected, error.Message);
    }
}
