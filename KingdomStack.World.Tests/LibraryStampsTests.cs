using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Phase 4d: Studio stack stamps placed by generation rules.</summary>
public class LibraryStampsTests
{
    private const string GameId = "game-library";
    private const string SceneId = "scene-library";
    private const string StampId = "stack-0123456789abcdef0123456789abcdef";

    /// <summary>
    /// A 3 x 2 stamp drawn in Studio (rows grow downward): a gold top row over a stone bottom row,
    /// with the anchor at the top left, as the Stack Stamp editor saves it.
    /// </summary>
    private static readonly StackStampSource Pillar = new(StampId, "Gold pillar",
    [
        new StackStampTile(0, 0, "minecraft_gold_block"),
        new StackStampTile(1, 0, "minecraft_gold_block"),
        new StackStampTile(2, 0, "minecraft_gold_block"),
        new StackStampTile(0, 1, "minecraft_stone"),
        new StackStampTile(1, 1, "minecraft_stone"),
        new StackStampTile(2, 1, "minecraft_stone"),
        new StackStampTile(5, 5, null),
    ]);

    private static readonly Dictionary<string, StackStampSource> Library = new() { [StampId] = Pillar };

    private static string Rule(string stamp, string fit = "FlatMain", string extra = "") =>
        $$"""{ "stamp": "{{stamp}}", "fit": "{{fit}}", "sameStampSpacing": 20, "anyStampSpacing": 6, "chance": 1{{extra}} }""";

    private static StudioGame Game(string rulesJson) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "{{GameId}}", "name": "Library" },
              "game": { "startSceneId": "{{SceneId}}" },
              "scenes": [ { "document": { "id": "{{SceneId}}", "name": "Stamped" }, "scene": { "generation": { "seed": 99, "biome": "forest", "intendedArea": null, "rules": [ {{rulesJson}} ] } }, "bricks": [] } ]
            }
            """).RootElement)!;

    [Fact]
    public void Stack_stamps_flip_to_world_rows_with_the_bottom_row_at_zero()
    {
        var stamp = LibraryStamps.FromStackStamp(Pillar, "main", "Scene");
        Assert.Equal((3, 2), (stamp.Width, stamp.Height));
        Assert.All(stamp.Cells.Where(cell => cell.Dy == 0), cell => Assert.Equal("minecraft_stone", cell.Tile));
        Assert.All(stamp.Cells.Where(cell => cell.Dy == 1), cell => Assert.Equal("minecraft_gold_block", cell.Tile));
        Assert.Equal(6, stamp.Cells.Count);
    }

    [Fact]
    public void The_builder_lists_the_stack_stamps_a_game_uses()
    {
        var game = Game($"{Rule(StampId)}, {Rule("grass-tree", "FlatBackground")}");
        Assert.Equal([StampId], GameWorldBuilder.StackStampIds(game));
    }

    [Fact]
    public void Rules_place_library_stamps_with_their_tiles_on_the_rule_layer()
    {
        var world = GameWorldBuilder.Build("library-abc123", Game(Rule(StampId, extra: """, "layer": "foreground" """)), null, Library);
        var scene = world.Scenes[0];
        Assert.Equal("foreground", Assert.Single(scene.Stamps!).Layer);

        var placed = Enumerable.Range(-4, 8)
            .Select(cx => SceneGenerator.Generate(world, scene, cx))
            .SelectMany(chunk => chunk.Stamps.Select(stamp => (chunk, stamp)))
            .Where(pair => pair.stamp.Stamp == StampId && pair.stamp.X >= pair.chunk.Cx * 64 && pair.stamp.X + 2 < (pair.chunk.Cx + 1) * 64)
            .ToList();
        Assert.NotEmpty(placed);
        var (chunk, stamp) = placed[0];
        var lx = stamp.X - chunk.Cx * 64;
        Assert.Equal("minecraft_stone", chunk.TileAt("foreground", lx, stamp.Y));
        Assert.Equal("minecraft_gold_block", chunk.TileAt("foreground", lx + 2, stamp.Y + 1));
        Assert.Contains("minecraft_gold_block", chunk.Palette);
    }

    [Fact]
    public void Library_stamps_change_the_version_and_load_back_the_same()
    {
        var plain = GameWorldBuilder.Build("library-abc123", Game(Rule("grass-tree", "FlatBackground")), null, Library);
        var stamped = GameWorldBuilder.Build("library-abc123", Game($"{Rule("grass-tree", "FlatBackground")}, {Rule(StampId)}"), null, Library);
        Assert.Null(plain.Scenes[0].Stamps);
        Assert.DoesNotContain("\"stamps\"", JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.NotEqual(plain.VersionHash, stamped.VersionHash);

        var json = JsonSerializer.Serialize(stamped, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var loaded = JsonSerializer.Deserialize<WorldDefinition>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(stamped.VersionHash, loaded.VersionHash);
        Assert.Equal(SceneGenerator.Generate(stamped, stamped.Scenes[0], 0).Hash, SceneGenerator.Generate(loaded, loaded.Scenes[0], 0).Hash);
    }

    [Fact]
    public void The_layer_defaults_to_the_one_the_fit_looks_at()
    {
        var background = GameWorldBuilder.Build("library-abc123", Game(Rule(StampId, "FlatBackground")), null, Library);
        var main = GameWorldBuilder.Build("library-abc123", Game(Rule(StampId, "Gap")), null, Library);
        Assert.Equal("background", background.Scenes[0].Stamps![0].Layer);
        Assert.Equal("main", main.Scenes[0].Stamps![0].Layer);
    }

    [Fact]
    public void Missing_or_oversized_stamps_stop_the_publish_with_a_clear_message()
    {
        var missing = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("library-abc123", Game(Rule(StampId)), null, null));
        Assert.Contains("isn't in your library", missing.Message);

        var wide = new StackStampSource(StampId, "Long wall", Enumerable.Range(0, 70).Select(dx => new StackStampTile(dx, 0, "minecraft_stone")).ToList());
        var tooBig = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("library-abc123", Game(Rule(StampId)), null, new Dictionary<string, StackStampSource> { [StampId] = wide }));
        Assert.Contains("at most 64 x 64", tooBig.Message);

        var empty = new StackStampSource(StampId, "Characters only", [new StackStampTile(0, 0, null)]);
        var noTiles = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("library-abc123", Game(Rule(StampId)), null, new Dictionary<string, StackStampSource> { [StampId] = empty }));
        Assert.Contains("has no tiles", noTiles.Message);

        var badLayer = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("library-abc123", Game(Rule(StampId, extra: """, "layer": "sky" """)), null, Library));
        Assert.Contains("unknown layer", badLayer.Message);
    }

    [Fact]
    public void Wide_library_stamps_are_found_from_the_chunk_they_reach_into()
    {
        var wide = new StackStampSource(StampId, "Long deck", Enumerable.Range(0, 40).Select(dx => new StackStampTile(dx, 0, "minecraft_gold_block")).ToList());
        var world = GameWorldBuilder.Build("library-abc123", Game(Rule(StampId, extra: """, "layer": "foreground" """)), null, new Dictionary<string, StackStampSource> { [StampId] = wide });
        var scene = world.Scenes[0];
        // Every placement crossing a chunk boundary is listed by both chunks, with the same position.
        for (var cx = -6; cx < 6; cx++)
        {
            var here = SceneGenerator.Generate(world, scene, cx).Stamps.Where(s => s.Stamp == StampId).ToList();
            var next = SceneGenerator.Generate(world, scene, cx + 1).Stamps.Where(s => s.Stamp == StampId).ToList();
            var boundary = (cx + 1) * 64;
            foreach (var crossing in here.Where(s => s.X < boundary && s.X + s.Width > boundary))
            {
                Assert.Contains(crossing, next);
            }
        }
    }
}
