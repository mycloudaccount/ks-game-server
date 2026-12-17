using System.Text.Json;
using KingdomStack.World;

namespace KingdomStack.World.Tests;

/// <summary>A player's world memory as sent by the browser.</summary>
public class WorldMemoryTests
{
    private static WorldMemoryDocument? Read(string json) => WorldMemory.Read(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Valid_facts_and_counts_are_kept()
    {
        var memory = Read("""
            { "facts": ["metGeorge", "hasMap", "hasMap", "bad name!", 7],
              "talked": { "brick-george": 2, "overworld:char-4ee809b182364e62931b170afec87e25:10.5:44": 1, "zero": 0, "bad key!": 3, "huge": 123456 },
              "extra": true }
            """)!;
        Assert.Equal(["metGeorge", "hasMap"], memory.Facts);
        Assert.Equal(2, memory.Talked["brick-george"]);
        Assert.Equal(1, memory.Talked["overworld:char-4ee809b182364e62931b170afec87e25:10.5:44"]);
        Assert.Equal(WorldMemory.MaxTalkedCount, memory.Talked["huge"]);
        Assert.False(memory.Talked.ContainsKey("zero"));
        Assert.False(memory.Talked.ContainsKey("bad key!"));
    }

    [Fact]
    public void Too_many_facts_are_cut_and_non_objects_are_refused()
    {
        var facts = string.Join(",", Enumerable.Range(0, WorldMemory.MaxFacts + 20).Select(index => $"\"fact{index}\""));
        Assert.Equal(WorldMemory.MaxFacts, Read($$"""{ "facts": [{{facts}}] }""")!.Facts.Count);
        Assert.Null(Read("[]"));
        Assert.Empty(Read("{}")!.Facts);
    }
}
