using System.Diagnostics;
using System.Text.Json;
using KingdomStack.World;

internal static partial class RevisionBench
{
    private static void ComparePaths()
    {
        foreach (var (name, input) in Cases().Where(c => c.Item1 is "large-all" or "optional-stress" or "authored-all"))
        {
            foreach (var path in new[] { "legacy", "planned", "indexed" })
                Profile(name, input.Scene, path);
        }
    }

    private static void Profile(string name, SceneDefinition scene, string path)
    {
        var world = new WorldDefinition("bench", "Bench", "forest-4", "experiment-1", scene.Id, [scene]);
        var timer = new Stopwatch();
        long live = GC.GetTotalMemory(true);
        timer.Start();
        var plan = path == "planned" ? new PlacementPlan(scene) : null;
        var prepared = path == "indexed" ? new PlacementPlan.Prepared(world, scene.Id) : null;
        var setup = timer.Elapsed.TotalMilliseconds;
        byte[] Request(int x) => JsonSerializer.SerializeToUtf8Bytes(prepared?.Chunk(x) ??
            ChunkJson.ToDocument(SceneGenerator.Generate(world, scene, x, plan), world));
        timer.Restart();
        _ = Request(0);
        var cold = timer.Elapsed.TotalMilliseconds;
        for (int n = -3; n < 5; n++) _ = Request(n);
        var route = Enumerable.Range(-3, 32).ToArray();
        var random = new Random(155);
        var scattered = Enumerable.Range(0, 32).Select(_ => random.Next(-10000, 10001)).ToArray();
        string Measure(IEnumerable<int> coords)
        {
            var samples = new List<double>();
            long start = GC.GetAllocatedBytesForCurrentThread();
            foreach (var x in coords)
            {
                timer.Restart();
                _ = Request(x);
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            long bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / samples.Count;
            samples.Sort();
            return $"{samples[(int)Math.Ceiling(samples.Count * .95) - 1]:F2}/{samples[^1]:F2}/{bytes}";
        }
        var near = Measure(route.Concat(route.Reverse()));
        var far = Measure(scattered);
        var retained = GC.GetTotalMemory(true) - live;
        Console.WriteLine($"{name} {path} setup={setup:F2} first={cold:F2} near={near} far={far} retained~={retained} pages={prepared?.PageCount} candidates={prepared?.CandidateCount}");
        GC.KeepAlive(plan);
        GC.KeepAlive(prepared);
    }
}
