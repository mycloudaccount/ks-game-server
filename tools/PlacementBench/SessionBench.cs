using System.Diagnostics;
using System.Text.Json;
using KingdomStack.World;

internal static class SessionBench
{
    internal static void Run()
    {
        Measure(false);
        Measure(true);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Measure(bool wide)
    {
        var rules = Enumerable.Range(0, wide ? 20 : 1).Select(_ => new
        {
            stamp = wide ? TestStamps.TreeId : TestStamps.PortalId, fit = wide ? "FlatBackground" : "FlatMain",
            required = !wide, sameStampSpacing = wide ? 10000 : 96, anyStampSpacing = 12,
            chance = 1, repeatPastEdge = wide ? 0 : 192,
            guaranteedRepeatsPerSide = wide ? (int?)null : 0, continueNaturally = !wide
        }).ToArray();
        var settings = JsonSerializer.SerializeToElement(new
        {
            seed = 81, placementVersion = "planned-v1",
            intendedArea = new { startX = 0, endX = 128, fadeWidth = 16 }, rules
        });
        var tiles = Enumerable.Range(0, wide ? 0 : 50000)
            .Select(i => new StudioTile("details", 512 + i / 25, -30 - i % 25, "minecraft_stone")).ToArray();
        var game = new StudioGame("game", "Game", "valley", [new StudioScene("valley", "Valley", settings, tiles)]);
        var model = GameWorldBuilder.BuildCore("world", game, new List<string>(), new Dictionary<string, StackStampSource>(),
            new Dictionary<string, WorldCharacter>(), true);
        long reservation = PlacementSession.Admit(model);
        int copies = 1;
        while (copies <= 32)
        {
            var scenes = Enumerable.Range(0, copies + 1).Select(i => model.Scenes[0] with { Id = $"s{i}" }).ToArray();
            try { PlacementSession.Admit(model with { Scenes = scenes }); }
            catch (IOException) { break; }
            copies++;
        }
        if (copies > 32) throw new InvalidOperationException("Expected bounded revision admission");
        Console.WriteLine($"estimated bytes={reservation} scenes admitted={copies} refused={copies + 1}");
        long live = GC.GetTotalMemory(true);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var host = new PlacementSession("test", game.Id, "world");
        var info = host.Prepare("test", game, new Dictionary<string, StackStampSource>(),
            new Dictionary<string, WorldCharacter>());
        if (info.Issues.Count != 0) throw new InvalidOperationException(info.Issues[0].Message);
        var prep = sw.Elapsed.TotalMilliseconds;
        var preview = Enumerable.Range(-4, 8).Select(cx => host.PreviewChunk("test", info.Revision, "valley", cx)).ToArray();
        double entry = sw.Elapsed.TotalMilliseconds;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        host.Publish("test", info.Revision);
        var samples = new List<double>();
        foreach (int x in Enumerable.Range(4, 48).Concat(Enumerable.Range(-4, 56).Reverse()))
        {
            sw.Restart();
            var bytes = host.PublishedChunk("test", info.Revision, "valley", x);
            samples.Add(sw.Elapsed.TotalMilliseconds);
            if (x < 4 && !bytes.AsSpan().SequenceEqual(preview[x + 4]))
                throw new InvalidDataException("Mismatch after eviction");
        }
        long retained = GC.GetTotalMemory(true) - live;
        if (host.BuildCount != 1) throw new InvalidOperationException("Streaming rebuilt the plan");
        Console.WriteLine($"{(wide ? "wide" : "50k")} prepare={prep:F2} entry={entry:F2} allocated={allocated} retained~={retained} p95={samples.Order().ElementAt(98):F2} max={samples.Max():F2}");
        GC.KeepAlive(host);
        GC.KeepAlive(game);
    }
}
