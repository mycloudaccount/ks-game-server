using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>Phase 4c: tiles placed in Studio, erased generated tiles and removed generated stamps.</summary>
public class SceneEditsTests
{
    private const string GameId = "game-edits";
    private const string SceneId = "scene-edits";

    /// <summary>A canonical save with the given bricks and generation settings for its only scene.</summary>
    private static StudioGame Game(string bricksJson, string generationJson = "null") =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "{{GameId}}", "name": "Edits" },
              "game": { "startSceneId": "{{SceneId}}" },
              "scenes": [ { "document": { "id": "{{SceneId}}", "name": "Edited" }, "scene": { "generation": {{generationJson}} }, "bricks": {{bricksJson}} } ]
            }
            """).RootElement)!;

    private static string Tile(string layerId, int gx, int gy, string tileId) =>
        $$"""{ "id": "b-{{layerId}}-{{gx}}-{{gy}}", "kind": "tile", "placement": { "grid": { "gx": {{gx}}, "gy": {{gy}} }, "layerId": "{{layerId}}" }, "definitionRef": { "library": "tile", "id": "{{tileId}}" }, "state": { "tileId": "{{tileId}}" } }""";

    private static string Settings(string extra) =>
        $$"""{ "seed": 77, "biome": "forest", "intendedArea": null, "rules": [ { "stamp": "grass-tree", "fit": "FlatBackground", "sameStampSpacing": 10, "anyStampSpacing": 6, "chance": 1 } ]{{extra}} }""";

    private static (WorldDefinition World, SceneDefinition Scene) Build(StudioGame game, List<string>? warnings = null)
    {
        var world = GameWorldBuilder.Build("edits-abc123", game, warnings);
        return (world, world.Scenes[0]);
    }

    [Fact]
    public void Placed_tiles_overwrite_generated_cells_at_world_coordinates()
    {
        // Studio (gx, gy) -> world (x, y) = (gx, -gy). gy = -100 is high in the sky, so it's empty without the edit.
        var (world, scene) = Build(Game($"[{Tile("details", 5, -100, "minecraft_stone")}, {Tile("default", -3, -101, "minecraft_sand")}, {Tile("actors", 70, -100, "minecraft_dirt")}]"));
        var chunk0 = SceneGenerator.Generate(world, scene, 0);
        var chunkMinus1 = SceneGenerator.Generate(world, scene, -1);
        var chunk1 = SceneGenerator.Generate(world, scene, 1);
        Assert.Equal("minecraft_stone", chunk0.TileAt("main", 5, 100));
        Assert.Equal("minecraft_sand", chunkMinus1.TileAt("background", 64 - 3, 101));
        Assert.Equal("minecraft_dirt", chunk1.TileAt("foreground", 70 - 64, 100));
    }

    [Fact]
    public void Tiles_from_stacks_count_and_the_last_tile_in_a_cell_wins()
    {
        var (world, scene) = Build(Game($"[{Tile("details", 1, -90, "minecraft_dirt")}, {Tile("details", 1, -90, "minecraft_water")}]"));
        Assert.Single(scene.Edits!.Tiles!);
        Assert.Equal("minecraft_water", SceneGenerator.Generate(world, scene, 0).TileAt("main", 1, 90));
    }

    [Fact]
    public void Tiles_the_forest_palette_lacks_extend_the_chunk_palette()
    {
        var (world, scene) = Build(Game($"[{Tile("details", 2, -95, "minecraft_gold_block")}]"));
        var chunk = SceneGenerator.Generate(world, scene, 0);
        Assert.Contains("minecraft_gold_block", chunk.Palette);
        Assert.Equal("minecraft_gold_block", chunk.TileAt("main", 2, 95));
        // Other chunks keep the plain forest palette.
        Assert.Equal(ForestGenerator.Palette, SceneGenerator.Generate(world, scene, 3).Palette);
    }

    [Fact]
    public void Tiles_outside_the_world_or_on_custom_layers_are_left_out_with_a_warning()
    {
        var warnings = new List<string>();
        var (_, scene) = Build(Game($"[{Tile("details", 0, 1, "minecraft_dirt")}, {Tile("details", 0, -128, "minecraft_dirt")}, {Tile("my-layer", 0, -10, "minecraft_dirt")}, {Tile("details", 4, -10, "minecraft_dirt")}]"), warnings);
        Assert.Single(scene.Edits!.Tiles!);
        Assert.Contains(warnings, warning => warning.Contains("2 tiles are outside the world"));
        Assert.Contains(warnings, warning => warning.Contains("custom layer"));
    }

    [Fact]
    public void Erased_cells_are_emptied()
    {
        var plain = Build(Game("[]", Settings("")));
        var solid = Enumerable.Range(0, 20).First(y => plain.World is not null && SceneGenerator.Generate(plain.World, plain.Scene, 0).TileAt("main", 10, y) is not null);
        var (world, scene) = Build(Game("[]", Settings($$""", "erased": { "main": [[10, {{solid}}]] }""")));
        Assert.Null(SceneGenerator.Generate(world, scene, 0).TileAt("main", 10, solid));
        Assert.NotNull(SceneGenerator.Generate(world, scene, 0).TileAt("main", 11, solid));
    }

    [Fact]
    public void A_removed_stamp_disappears_and_no_other_stamp_takes_its_place()
    {
        var plain = Build(Game("[]", Settings("")));
        var before = Enumerable.Range(-4, 8).SelectMany(cx => SceneGenerator.Generate(plain.World, plain.Scene, cx).Stamps).Distinct().ToList();
        var tree = before.First(stamp => stamp.Stamp == TestStamps.TreeId);
        var (world, scene) = Build(Game("[]", Settings($$""", "suppressed": [ { "stamp": "grass-tree", "x": {{tree.X}} } ]""")));
        var after = Enumerable.Range(-4, 8).SelectMany(cx => SceneGenerator.Generate(world, scene, cx).Stamps).Distinct().ToList();
        Assert.DoesNotContain(after, stamp => stamp.Stamp == tree.Stamp && stamp.X == tree.X);
        Assert.Equal(before.Count - 1, after.Count);
        Assert.All(after, stamp => Assert.Contains(stamp, before));
        // The tree's canopy cell is back to the generated terrain (open sky above flat ground).
        var cx = ForestGenerator.FloorDiv(tree.X, ChunkLayout.Width);
        Assert.Null(SceneGenerator.Generate(world, scene, cx).TileAt("background", tree.X + 2 - cx * ChunkLayout.Width, tree.Y + 5));
    }

    [Fact]
    public void Edits_are_part_of_the_version_and_worlds_without_edits_keep_theirs()
    {
        var plain = Build(Game("[]", Settings(""))).World;
        var edited = Build(Game($"[{Tile("details", 0, -100, "minecraft_dirt")}]", Settings(""))).World;
        Assert.Null(plain.Scenes[0].Edits);
        Assert.NotEqual(plain.VersionHash, edited.VersionHash);
        Assert.DoesNotContain("\"edits\":", JsonSerializer.Serialize(plain, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // Stored and loaded again, the edited world keeps its version and terrain.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var loaded = JsonSerializer.Deserialize<WorldDefinition>(JsonSerializer.Serialize(edited, options), options)!;
        Assert.Equal(edited.VersionHash, loaded.VersionHash);
        Assert.Equal(SceneGenerator.Generate(edited, edited.Scenes[0], 0).Hash, SceneGenerator.Generate(loaded, loaded.Scenes[0], 0).Hash);
    }

    [Fact]
    public void Older_saves_publish_their_tiles_too()
    {
        var game = GameWorldBuilder.Read(JsonDocument.Parse("""
            { "id": "game-old", "name": "Old", "activeSceneId": "s",
              "scenes": [ { "id": "s", "name": "S", "objectMap": { "entities": [
                { "id": "e1", "entityType": "tile", "gx": 3, "gy": -99, "layerId": "details", "payload": { "tileId": "minecraft_sand" } } ] } } ] }
            """).RootElement)!;
        var world = GameWorldBuilder.Build("old-abc123", game);
        Assert.Equal("minecraft_sand", SceneGenerator.Generate(world, world.Scenes[0], 0).TileAt("main", 3, 99));
    }

    [Theory]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [], "erased": { "roof": [[0, 1]] } }""", "unknown layer")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [], "erased": { "main": [[0, 200]] } }""", "outside the world")]
    [InlineData("""{ "seed": 1, "biome": "forest", "intendedArea": null, "rules": [], "suppressed": [ { "stamp": "", "x": 0 } ] }""", "stamp ID")]
    public void Bad_edits_stop_the_publish(string settings, string expected)
    {
        var error = Assert.Throws<PublishException>(() => Build(Game("[]", settings)));
        Assert.Contains(expected, error.Message);
    }
}
