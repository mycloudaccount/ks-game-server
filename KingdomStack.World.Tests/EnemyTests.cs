using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Enemies placed in Studio scenes (character bricks with an enemy catalog ID).</summary>
public class EnemyTests
{
    private const string Imp = "enemy-imp";
    private static readonly IReadOnlyDictionary<string, WorldCharacter> NoCharacters = new Dictionary<string, WorldCharacter>();
    private static string Brick(string id, string characterId, int gx, int gy, string layer = "details", string? direction = null, string? behavior = null) => $$"""
        { "id": "{{id}}", "kind": "character", "placement": { "grid": { "gx": {{gx}}, "gy": {{gy}} }, "layerId": "{{layer}}" },
          "definitionRef": { "library": "character", "id": "{{characterId}}" },
          "state": { "characterId": "{{characterId}}"{{(direction is null ? "" : $", \"direction\": \"{direction}\"")}}{{(behavior is null ? "" : $", \"behavior\": {behavior}")}} } }
        """;
    private static StudioGame Game(params string[] bricks) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-enemy", "name": "Enemies" },
              "game": { "startSceneId": "scene-enemy" },
              "scenes": [ { "document": { "id": "scene-enemy", "name": "Cave" }, "scene": {}, "bricks": [ {{string.Join(",", bricks)}} ] } ]
            }
            """).RootElement)!;
    [Theory]
    [InlineData("enemy-imp", true)]
    [InlineData("enemy-mushroom-monster", true)]
    [InlineData("enemy-", false)]
    [InlineData("enemy-Imp", false)]
    [InlineData("enemy-imp--x", false)]
    [InlineData("char-4ee809b182364e62931b170afec87e25", false)]
    [InlineData("imp", false)]
    public void Enemy_ids_are_enemy_then_lowercase_words(string id, bool valid) =>
        Assert.Equal(valid, Enemies.IsEnemyId(id));
    [Fact]
    public void A_placed_enemy_stands_in_the_middle_of_its_cell_and_is_not_an_npc()
    {
        var game = Game(Brick("e1", Imp, 7, -40), Brick("e2", Imp, -3, -12, layer: "default", direction: "right"));
        var world = GameWorldBuilder.Build("enemy-abc123", game, null, null, NoCharacters);
        Assert.Equal(
            [new PlacedEnemy(Imp, "background", -2.5, 12, -1, Id: "e2"), new PlacedEnemy(Imp, "main", 7.5, 40, 1, Id: "e1")],
            world.Scenes[0].Enemies);
        Assert.Null(world.Scenes[0].Npcs);
        Assert.Null(world.Characters);
        // Enemies are not loaded from the creator's character library.
        Assert.Empty(GameWorldBuilder.CharacterIds(game));
    }
    [Fact]
    public void An_enemy_keeps_only_its_movement()
    {
        var behavior = """
            { "movement": { "kind": "patrol", "speed": 2, "points": [ { "gx": 12, "gy": -40 }, { "gx": 9999999, "gy": -40 } ], "route": "loop" },
              "facePlayers": false,
              "dialogue": { "start": "l1", "lines": [ { "id": "l1", "text": "Grr", "choices": [] } ] } }
            """;
        var warnings = new List<string>();
        var world = GameWorldBuilder.Build("enemy-abc123", Game(Brick("e1", Imp, 7, -40, behavior: behavior)), warnings, null, NoCharacters);
        var enemy = Assert.Single(world.Scenes[0].Enemies!);
        Assert.Equal("patrol", enemy.Movement!.Kind);
        Assert.Equal(2, enemy.Movement.Speed);
        Assert.Equal([new NpcRoutePoint(12.5, 40)], enemy.Movement.Points);
        Assert.Contains(warnings, warning => warning.Contains("1 enemy patrol point"));
        var json = JsonSerializer.Serialize(world, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.DoesNotContain("Grr", json);
    }
    [Fact]
    public void A_standing_enemy_has_no_movement()
    {
        var behavior = """{ "movement": { "kind": "stand" } }""";
        var world = GameWorldBuilder.Build("enemy-abc123", Game(Brick("e1", Imp, 7, -40, behavior: behavior)), null, null, NoCharacters);
        Assert.Null(Assert.Single(world.Scenes[0].Enemies!).Movement);
    }
    [Fact]
    public void Enemies_on_custom_layers_or_outside_the_world_are_reported()
    {
        var warnings = new List<string>();
        var game = Game(Brick("e1", Imp, 3, -10, layer: "custom-1"), Brick("e2", Imp, 4, 5));
        var world = GameWorldBuilder.Build("enemy-abc123", game, warnings, null, NoCharacters);
        Assert.Null(world.Scenes[0].Enemies);
        Assert.Contains(warnings, warning => warning.Contains("1 enemy is on a custom layer"));
        Assert.Contains(warnings, warning => warning.Contains("1 enemy is outside the world"));
    }
    [Fact]
    public void Without_enemies_the_version_hash_is_unchanged()
    {
        var without = GameWorldBuilder.Build("enemy-abc123", Game(), null, null, NoCharacters);
        var json = JsonSerializer.Serialize(without, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.DoesNotContain("\"enemies\"", json);
        Assert.Equal(GameWorldBuilder.Build("enemy-abc123", Game()).VersionHash, without.VersionHash);
        var with = GameWorldBuilder.Build("enemy-abc123", Game(Brick("e1", Imp, 1, -10)), null, null, NoCharacters);
        Assert.NotEqual(without.VersionHash, with.VersionHash);
    }
    [Fact]
    public void The_preview_leaves_enemies_out()
    {
        var world = GameWorldBuilder.Build("enemy-abc123", Game(Brick("e1", Imp, 1, -10)));
        Assert.Null(world.Scenes[0].Enemies);
    }
}
