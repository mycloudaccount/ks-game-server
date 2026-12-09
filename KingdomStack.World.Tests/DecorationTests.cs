using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Decorations (grass, shrubs, trees) scattered along the ground, drawn in front of the player.</summary>
public class DecorationTests
{
    private static readonly WorldDefinition World = Worlds.ForgottenKingdom;
    private static readonly SceneDefinition Overworld = World.FindScene("overworld")!;

    private static StudioGame Game(string extraJson) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-decor", "name": "Decor" },
              "game": { "startSceneId": "scene-decor" },
              "scenes": [ { "document": { "id": "scene-decor", "name": "Decorated" }, "scene": { "generation": { "seed": 31, "biome": "forest", "intendedArea": null, "rules": []{{extraJson}} } }, "bricks": [] } ]
            }
            """).RootElement)!;

    [Fact]
    public void The_built_in_world_has_decorations_and_a_new_version()
    {
        Assert.Equal("4338fc0b8143e16b", World.VersionHash);
        var placed = Enumerable.Range(-4, 8).SelectMany(cx => SceneGenerator.Generate(World, Overworld, cx).Decorations).ToList();
        foreach (var id in BuiltInDecorations.Ids)
        {
            Assert.Contains(placed, d => d.Decoration == id);
        }
    }

    [Fact]
    public void Decorations_stand_on_grass_with_open_air_above()
    {
        for (var cx = -3; cx <= 3; cx++)
        {
            var chunk = SceneGenerator.Generate(World, Overworld, cx);
            foreach (var d in chunk.Decorations)
            {
                var lx = (int)Math.Floor(d.X) - cx * ChunkLayout.Width;
                Assert.InRange(lx, 0, ChunkLayout.Width - 1);
                var y = (int)d.Y;
                Assert.Equal("minecraft_dirt_grass", chunk.TileAt("main", lx, y - 1));
                for (var above = y; above < ChunkLayout.Height; above++)
                {
                    Assert.Null(chunk.TileAt("main", lx, above));
                }
                var rule = Overworld.Decorations!.First(r => r.Decoration == d.Decoration);
                Assert.InRange(d.Z, rule.ZMin, rule.ZMax);
                Assert.InRange(d.Scale, rule.ScaleMin, rule.ScaleMax);
            }
        }
    }

    [Fact]
    public void Chunks_agree_whichever_is_generated_first()
    {
        var forward = Enumerable.Range(-2, 5).Select(cx => SceneGenerator.Generate(World, Overworld, cx).Hash).ToList();
        var backward = Enumerable.Range(-2, 5).Reverse().Select(cx => SceneGenerator.Generate(World, Overworld, cx).Hash).Reverse().ToList();
        Assert.Equal(forward, backward);
    }

    [Fact]
    public void Studio_scenes_get_the_defaults_unless_turned_off()
    {
        var defaults = GameWorldBuilder.Build("decor-abc123", Game(""));
        var off = GameWorldBuilder.Build("decor-abc123", Game(""", "decorations": []"""));
        var grassOnly = GameWorldBuilder.Build("decor-abc123", Game(""", "decorations": [ { "decoration": "grass-tuft", "chance": 1, "spacing": 1, "zMin": 9, "zMax": 10 } ]"""));
        Assert.Equal(BuiltInDecorations.Defaults, defaults.Scenes[0].Decorations);
        Assert.Empty(off.Scenes[0].Decorations!);
        Assert.Empty(SceneGenerator.Generate(off, off.Scenes[0], 0).Decorations);
        var grass = SceneGenerator.Generate(grassOnly, grassOnly.Scenes[0], 0).Decorations;
        Assert.NotEmpty(grass);
        Assert.All(grass, d => Assert.Equal("grass-tuft", d.Decoration));
    }

    [Theory]
    [InlineData("""[ { "decoration": "rock" } ]""", "isn't available")]
    [InlineData("""[ { "decoration": "shrub", "chance": 2 } ]""", "chance")]
    [InlineData("""[ { "decoration": "shrub", "zMin": 5, "zMax": 2 } ]""", "distance")]
    [InlineData("""[ { "decoration": "shrub", "scaleMin": 9 } ]""", "size")]
    public void Bad_decoration_rules_stop_the_publish(string decorationsJson, string expected)
    {
        var error = Assert.Throws<PublishException>(() => GameWorldBuilder.Build("decor-abc123", Game($", \"decorations\": {decorationsJson}")));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Chunk_json_lists_decorations_only_when_there_are_some()
    {
        var off = GameWorldBuilder.Build("decor-abc123", Game(""", "decorations": []"""));
        var plain = System.Text.Encoding.UTF8.GetString(ChunkJson.Serialize(SceneGenerator.Generate(off, off.Scenes[0], 0), off));
        Assert.DoesNotContain("decorations", plain);

        var decorated = ChunkJson.Serialize(SceneGenerator.Generate(World, Overworld, 0), World);
        var document = ChunkJson.Deserialize(decorated)!;
        Assert.NotEmpty(document.Decorations!);
        Assert.Equal(SceneGenerator.Generate(World, Overworld, 0).Decorations.Count, document.Decorations!.Count);
    }

    [Fact]
    public void Grass_sprigs_stand_on_grass_in_clusters_of_one_to_three()
    {
        var sprigs = Enumerable.Range(-6, 12)
            .SelectMany(cx => SceneGenerator.Generate(World, Overworld, cx).Decorations.Select(d => (cx, d)))
            .Where(pair => pair.d.Decoration == BuiltInDecorations.SprigId)
            .ToList();
        Assert.NotEmpty(sprigs);
        foreach (var (cx, d) in sprigs)
        {
            Assert.True(d.OnGround);
            Assert.Equal(0.5, d.X - Math.Floor(d.X));
            Assert.InRange(d.Z, -0.3, 0.3);
            var chunk = SceneGenerator.Generate(World, Overworld, cx);
            Assert.Equal("minecraft_dirt_grass", chunk.TileAt("main", (int)Math.Floor(d.X) - cx * ChunkLayout.Width, (int)d.Y - 1));
        }
        // Runs of neighbouring columns are 1 to 3 long (two clusters can touch when slots line up: at most 6).
        var columns = sprigs.Select(pair => (int)Math.Floor(pair.d.X)).Distinct().Order().ToList();
        var runs = new List<int>();
        for (var i = 0; i < columns.Count; i++)
        {
            if (i == 0 || columns[i] != columns[i - 1] + 1)
            {
                runs.Add(1);
            }
            else
            {
                runs[^1]++;
            }
        }
        Assert.Contains(runs, run => run >= 2);
        Assert.All(runs, run => Assert.InRange(run, 1, 6));
    }

    [Fact]
    public void Chunk_json_marks_ground_decorations_only()
    {
        var bytes = ChunkJson.Serialize(SceneGenerator.Generate(World, Overworld, 0), World);
        var document = ChunkJson.Deserialize(bytes)!;
        Assert.All(document.Decorations!, d => Assert.Equal(d.Id == BuiltInDecorations.SprigId ? true : null, d.Ground));
        Assert.DoesNotContain("\"ground\":false", System.Text.Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Rules_without_the_ground_fields_serialize_as_before()
    {
        var rule = new DecorationRule("shrub", 0.25, 10, 8, 11, 0.8, 1.3);
        var json = JsonSerializer.Serialize(rule, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal("{\"decoration\":\"shrub\",\"chance\":0.25,\"spacing\":10,\"zMin\":8,\"zMax\":11,\"scaleMin\":0.8,\"scaleMax\":1.3}", json);
    }
}
