using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>Whether defeated enemies come back, and won fights in the journal.</summary>
public class EnemyFightTests
{
    private static StudioGame Game(string behavior) =>
        GameWorldBuilder.Read(JsonDocument.Parse($$"""
            {
              "document": { "id": "game-fight", "name": "Fight" },
              "game": { "startSceneId": "scene-fight" },
              "scenes": [ { "document": { "id": "scene-fight", "name": "Cave" }, "scene": {}, "bricks": [
                { "id": "e1", "kind": "character", "placement": { "grid": { "gx": 7, "gy": -40 }, "layerId": "details" },
                  "definitionRef": { "library": "character", "id": "enemy-imp" },
                  "state": { "characterId": "enemy-imp", "behavior": {{behavior}} } } ] } ]
            }
            """).RootElement)!;
    private static PlacedEnemy Publish(string respawn) =>
        Assert.Single(GameWorldBuilder.Build("fight-abc123", Game($$"""{ "movement": { "kind": "stand" }, "respawn": {{respawn}} }"""), null, null, new Dictionary<string, WorldCharacter>()).Scenes[0].Enemies!);
    [Fact]
    public void Coming_back_after_a_time_is_kept_within_limits()
    {
        Assert.Equal(new EnemyRespawn("after", 300), Publish("""{ "mode": "after", "seconds": 300 }""").Respawn);
        Assert.Equal(new EnemyRespawn("after", Enemies.MinRespawnSeconds), Publish("""{ "mode": "after", "seconds": 5 }""").Respawn);
        Assert.Equal(new EnemyRespawn("after", 120), Publish("""{ "mode": "after" }""").Respawn);
    }
    [Fact]
    public void Coming_back_on_return_has_no_time_and_never_is_left_out()
    {
        Assert.Equal(new EnemyRespawn("return"), Publish("""{ "mode": "return", "seconds": 99 }""").Respawn);
        Assert.Null(Publish("""{ "mode": "never" }""").Respawn);
        Assert.Null(Publish("""{ "mode": "sometimes" }""").Respawn);
    }
    [Fact]
    public void A_won_fight_is_kept_on_an_enemy_entry()
    {
        var memory = WorldMemory.Read(JsonDocument.Parse("""
            { "journal": { "entries": [ { "id": "j1", "kind": "enemy", "at": 1, "scene": "overworld", "x": 1, "y": 1, "who": { "id": "imp", "name": "Imp" }, "attacked": true, "won": true } ] } }
            """).RootElement)!;
        Assert.True(memory.Journal!.Entries[0].Won);
    }
}
