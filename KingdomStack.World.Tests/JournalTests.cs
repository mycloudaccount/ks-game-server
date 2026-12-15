using System.Text.Json;
using KingdomStack.World;
namespace KingdomStack.World.Tests;
/// <summary>The journal saved with a player's world memory.</summary>
public class JournalTests
{
    private static WorldMemoryDocument? Read(string json) => WorldMemory.Read(JsonDocument.Parse(json).RootElement);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Sample = """
        { "facts": ["metGeorge"], "talked": { "brick-george": 1 },
          "journal": {
            "base": { "facts": ["oldFact"], "talked": { "brick-old": 3 } },
            "entries": [
              { "id": "j2", "kind": "enemy", "at": 2000, "endedAt": 2500, "scene": "overworld", "sceneName": "Overworld", "x": 9.5, "y": 40,
                "who": { "id": "imp-near", "name": "Imp" }, "attacked": true, "steps": [ { "by": "npc", "text": "ignored" } ] },
              { "id": "j1", "kind": "conversation", "at": 1000, "scene": "overworld", "sceneName": "Overworld", "x": 8.5, "y": 40,
                "who": { "id": "brick-george", "name": "george" },
                "steps": [ { "by": "npc", "text": "Hello!" }, { "by": "player", "text": "Hi." }, { "by": "narrator", "text": "dropped" } ],
                "facts": [ { "fact": "metGeorge", "set": true }, { "fact": "bad name!", "set": true } ] },
              { "id": "j1", "kind": "conversation", "at": 3000, "scene": "overworld", "x": 1, "y": 1, "who": { "id": "dup", "name": "dup" } },
              { "id": "j3", "kind": "dance", "at": 4000, "scene": "overworld", "x": 1, "y": 1, "who": { "id": "x", "name": "x" } },
              { "id": "j4", "kind": "enemy", "at": 5000, "scene": "Bad Scene", "x": 1, "y": 1, "who": { "id": "x", "name": "x" } }
            ] } }
        """;
    [Fact]
    public void Valid_entries_are_kept_in_time_order()
    {
        var journal = Read(Sample)!.Journal!;
        Assert.Equal(["oldFact"], journal.Base.Facts);
        Assert.Equal(3, journal.Base.Talked["brick-old"]);
        Assert.Equal(["j1", "j2"], journal.Entries.Select(entry => entry.Id));
        var conversation = journal.Entries[0];
        Assert.Equal([new JournalStep("npc", "Hello!"), new JournalStep("player", "Hi.")], conversation.Steps);
        Assert.Equal([new NpcFactEffect("metGeorge", true)], conversation.Facts);
        Assert.Null(conversation.Attacked);
        var enemy = journal.Entries[1];
        Assert.True(enemy.Attacked);
        Assert.Null(enemy.Steps);
        Assert.Equal(2500, enemy.EndedAt);
    }
    [Fact]
    public void Long_texts_and_too_many_entries_are_cut()
    {
        var longText = new string('a', 400);
        var entries = string.Join(",", Enumerable.Range(0, WorldMemory.MaxEntries + 10).Select(index =>
            $$"""{ "id": "e{{index}}", "kind": "conversation", "at": {{index}}, "scene": "s", "x": 0, "y": 0, "who": { "id": "n", "name": "{{longText}}" }, "steps": [ { "by": "npc", "text": "{{longText}}" } ] }"""));
        var journal = Read($$"""{ "journal": { "entries": [{{entries}}] } }""")!.Journal!;
        Assert.Equal(WorldMemory.MaxEntries, journal.Entries.Count);
        Assert.Equal(WorldMemory.MaxNameLength, journal.Entries[0].Who.Name.Length);
        Assert.Equal(WorldMemory.MaxStepLength, journal.Entries[0].Steps![0].Text.Length);
    }
    [Fact]
    public void It_is_saved_back_in_the_shape_explorer_reads()
    {
        var json = JsonSerializer.Serialize(Read(Sample), Web);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("metGeorge", root.GetProperty("facts")[0].GetString());
        var first = root.GetProperty("journal").GetProperty("entries")[0];
        Assert.Equal("conversation", first.GetProperty("kind").GetString());
        Assert.Equal("george", first.GetProperty("who").GetProperty("name").GetString());
        Assert.False(first.TryGetProperty("attacked", out _));
        Assert.False(first.TryGetProperty("endedAt", out _));
        // Read again, it is the same.
        Assert.Equal(json, JsonSerializer.Serialize(WorldMemory.Read(root), Web));
    }
    [Fact]
    public void Memory_without_a_journal_has_none()
    {
        var memory = Read("""{ "facts": ["a"], "talked": {} }""")!;
        Assert.Null(memory.Journal);
        Assert.DoesNotContain("journal", JsonSerializer.Serialize(memory, Web));
    }
    [Theory]
    [InlineData("""{ "scene": "overworld", "x": 265.256, "y": 41 }""", true)]
    [InlineData("""{ "scene": "Bad Scene", "x": 1, "y": 41 }""", false)]
    [InlineData("""{ "scene": "overworld", "x": 1, "y": 500 }""", false)]
    [InlineData("""{ "scene": "overworld", "x": 1 }""", false)]
    [InlineData("\"overworld\"", false)]
    public void The_last_place_is_kept_when_it_is_in_the_world(string place, bool kept)
    {
        var memory = Read($$"""{ "facts": [], "talked": {}, "place": {{place}} }""")!;
        Assert.Equal(kept ? new WorldPlace("overworld", 265.26, 41) : null, memory.Place);
    }
    [Fact]
    public void A_place_on_its_own_is_read_and_kept_with_the_rest_of_the_memory()
    {
        var place = WorldMemory.ReadPlaceOnly(JsonDocument.Parse("""{ "scene": "overworld", "x": 12.346, "y": 40 }""").RootElement);
        Assert.Equal(new WorldPlace("overworld", 12.35, 40), place);
        Assert.Null(WorldMemory.ReadPlaceOnly(JsonDocument.Parse("""{ "scene": "overworld" }""").RootElement));
        var memory = Read(Sample)! with { Place = place };
        var again = WorldMemory.Read(JsonDocument.Parse(JsonSerializer.Serialize(memory, Web)).RootElement)!;
        Assert.Equal(place, again.Place);
        Assert.Equal(2, again.Journal!.Entries.Count);
    }
}