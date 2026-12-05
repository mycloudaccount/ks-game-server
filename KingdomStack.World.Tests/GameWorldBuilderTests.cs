using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Publishing (Phase 3): saved Studio games become world definitions that survive storage.</summary>
public class GameWorldBuilderTests
{
    private const string CanonicalGame = """
        {
          "document": { "id": "game-c0e72adc-f242-4272-87fa-6b0fa81fe043", "name": "My Castle!", "schema": "ks.game", "version": 1 },
          "game": { "startSceneId": "scene-2b", "activeSceneId": "scene-2b", "mode": "edit" },
          "scenes": [
            { "document": { "id": "scene-51124126-41d2-4489-a8ad-16d391d73610", "name": "majorplay" }, "scene": {}, "bricks": [], "stacks": [] },
            { "document": { "id": "scene-2b", "name": "Caves" }, "scene": {}, "bricks": [], "stacks": [] },
            { "document": { "id": "Not A Valid ID", "name": "Sky Realm" }, "scene": {}, "bricks": [], "stacks": [] }
          ]
        }
        """;

    private const string LegacyGame = """
        { "version": 2, "id": "game-legacy-1", "name": "Old Save", "activeSceneId": "scene-a",
          "scenes": [ { "id": "scene-a", "name": "scene01" }, { "id": "scene-b", "name": "scene02" } ] }
        """;

    private static StudioGame Read(string json) => GameWorldBuilder.Read(JsonDocument.Parse(json).RootElement)!;

    [Fact]
    public void Reads_the_canonical_save_format()
    {
        var game = Read(CanonicalGame);
        Assert.Equal("game-c0e72adc-f242-4272-87fa-6b0fa81fe043", game.Id);
        Assert.Equal("My Castle!", game.Name);
        Assert.Equal("scene-2b", game.StartSceneId);
        Assert.Equal(["majorplay", "Caves", "Sky Realm"], game.Scenes.Select(scene => scene.Name));
    }

    [Fact]
    public void Reads_the_older_save_format()
    {
        var game = Read(LegacyGame);
        Assert.Equal("game-legacy-1", game.Id);
        Assert.Equal("scene-a", game.StartSceneId);
        Assert.Equal(2, game.Scenes.Count);
    }

    [Fact]
    public void Builds_a_world_with_every_scene_generated_and_the_right_starting_scene()
    {
        var world = GameWorldBuilder.Build("my-castle-abc123", Read(CanonicalGame));
        Assert.Equal("my-castle-abc123", world.Id);
        Assert.Equal("My Castle!", world.Name);
        Assert.Equal(SceneGenerator.Version, world.GeneratorVersion);
        Assert.Equal("scene-2b", world.StartingScene);
        Assert.Equal(["scene-51124126-41d2-4489-a8ad-16d391d73610", "scene-2b", "sky-realm"], world.Scenes.Select(scene => scene.Id));
        Assert.All(world.Scenes, scene => Assert.True(SceneIds.IsValid(scene.Id)));
        Assert.All(world.Scenes, scene => Assert.Null(scene.IntendedArea));
        // Every scene generates (Phase 3 defaults) and can be generated.
        Assert.All(world.Scenes, scene => Assert.NotEmpty(SceneGenerator.Generate(world, scene, 0).Hash));
    }

    [Fact]
    public void Republishing_the_same_game_gives_the_same_version()
    {
        var first = GameWorldBuilder.Build("my-castle-abc123", Read(CanonicalGame));
        var second = GameWorldBuilder.Build("my-castle-abc123", Read(CanonicalGame));
        Assert.Equal(first.VersionHash, second.VersionHash);
        Assert.NotEqual(first.Scenes[0].Seed, first.Scenes[1].Seed);
    }

    [Fact]
    public void Version_hash_survives_storage_as_json()
    {
        // The registry stores definitions with web JSON settings; a changed hash would break every chunk URL.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var world in new[] { GameWorldBuilder.Build("my-castle-abc123", Read(CanonicalGame)), Worlds.ForgottenKingdom })
        {
            var stored = JsonSerializer.Serialize(world, options);
            var loaded = JsonSerializer.Deserialize<WorldDefinition>(stored, options)!;
            Assert.Equal(world.VersionHash, loaded.VersionHash);
            Assert.Equal(
                SceneGenerator.Generate(world, world.Scenes[^1], 3).Hash,
                SceneGenerator.Generate(loaded, loaded.Scenes[^1], 3).Hash);
            Assert.DoesNotContain("versionHash", stored);
        }
    }

    [Theory]
    [InlineData("My Castle!", "my-castle-")]
    [InlineData("   ", "world-")]
    [InlineData("Ünïcødé Wörld", "n-c-d-w-rld-")]
    public void New_world_ids_are_address_safe_and_stable(string name, string prefix)
    {
        var id = GameWorldBuilder.NewWorldId("owner-1", "game-1", name);
        Assert.StartsWith(prefix, id);
        Assert.True(SceneIds.IsValid(id));
        Assert.Equal(id, GameWorldBuilder.NewWorldId("owner-1", "game-1", name));
        Assert.NotEqual(id, GameWorldBuilder.NewWorldId("owner-2", "game-1", name));
    }

    [Fact]
    public void A_game_without_scenes_cannot_be_published()
    {
        Assert.Throws<PublishException>(() => GameWorldBuilder.Build("empty-abc123", new StudioGame("g", "Empty", null, [])));
    }
}
