using System.Diagnostics;
using System.Text.Json;
using KingdomStack.World;

internal static partial class RevisionBench
{
    private static void VerifyActive()
    {
        var source = Cases().Single(c => c.Item1 == "large-all").Item2.Scene;
        WorldDefinition Revision(int seed)
        {
            var scene = source with { Seed = seed };
            return new("bench", "Bench", "forest-4", "experiment-1", scene.Id, [scene]);
        }
        // Warm serializer and generator outside retained heap deltas.
        _ = new PlacementPlan.Prepared(Revision(80), source.Id).Chunk(0);
        var worlds = Enumerable.Range(81, 4).Select(i =>
            JsonSerializer.Deserialize<WorldDefinition>(JsonSerializer.SerializeToUtf8Bytes(Revision(i)))!).ToArray();
        _ = CapturePrior(worlds[0]);
        foreach (int count in new[] { 1, 4 })
        {
            MeasureActive(worlds, count, true);
            MeasureActive(worlds, count, false);
        }
        GC.KeepAlive(worlds);

        var stress = Cases().Single(c => c.Item1 == "optional-stress").Item2.Scene;
        var world = new WorldDefinition("bench", "Bench", "forest-4", "experiment-1", stress.Id, [stress]);
        var indexed = new PlacementPlan.Prepared(world, stress.Id);
        var previous = new PlacementPlan(stress);
        var cold = new List<double>();
        var hit = new List<double>();
        var timer = new Stopwatch();
        _ = indexed.Chunk(0);
        for (int n = 1; n <= 32; n++)
        {
            // Move further than the entire 20k-column search window each time.
            int x = (n % 2 == 0 ? -1 : 1) * ((n + 1) / 2) * 600;
            timer.Restart();
            var first = indexed.Chunk(x);
            cold.Add(timer.Elapsed.TotalMilliseconds);
            timer.Restart();
            var again = indexed.Chunk(x);
            hit.Add(timer.Elapsed.TotalMilliseconds);
            var expected = ChunkJson.ToDocument(SceneGenerator.Generate(world, stress, x, previous), world);
            var json = JsonSerializer.Serialize(expected);
            if (JsonSerializer.Serialize(first) != json || JsonSerializer.Serialize(again) != json)
                throw new InvalidDataException("Cold or warm output changed");
        }
        Console.WriteLine($"distant cold p95/max={cold.Order().ElementAt(30):F2}/{cold.Max():F2} immediate p95/max={hit.Order().ElementAt(30):F2}/{hit.Max():F2} pages={indexed.PageCount} candidates={indexed.CandidateCount}");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static object CapturePrior(WorldDefinition world)
    {
        // Reproduce the prior capture and keep the same graph, version and plan alive.
        var copy = JsonSerializer.Deserialize<WorldDefinition>(JsonSerializer.SerializeToUtf8Bytes(world))!;
        var scene = copy.Scenes[0];
        var plan = new PlacementPlan(scene);
        var version = copy.VersionHash;
        _ = ChunkJson.ToDocument(SceneGenerator.Generate(copy, scene, 0, plan), copy, version);
        return (copy, version, plan);
    }

    private static void MeasureActive(WorldDefinition[] inputs, int count, bool fullCopy)
    {
        var active = new object[count];
        long before = GC.GetTotalMemory(true);
        for (int i = 0; i < count; i++)
        {
            var world = inputs[i];
            if (fullCopy)
            {
                active[i] = CapturePrior(world);
            }
            else
            {
                var prepared = new PlacementPlan.Prepared(world, world.StartingScene);
                _ = prepared.Chunk(0);
                active[i] = prepared;
            }
        }
        long delta = GC.GetTotalMemory(true) - before;
        Console.WriteLine($"active={count} fullCopy={fullCopy} extraBytes~={delta}");
        GC.KeepAlive(active);
    }
}
