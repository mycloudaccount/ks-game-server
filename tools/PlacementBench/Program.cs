using System.Diagnostics;
using KingdomStack.World;

if (args is ["--continuation"])
{
    ContinuationBench.Run();
    return;
}

if (args is ["--session"])
{
    SessionBench.Run();
    return;
}

if (args.Length > 0)
{
    await RevisionBench.Run(args);
    return;
}

var world = Worlds.ForgottenKingdom;
var basis = world.FindScene("valley")! with { HandPlaced = [], IntendedArea = new(0, 128, 16) };
var portal = TestStamps.PortalRule;
var bridge = TestStamps.BridgeRule with { Required = true };
var house = new LibraryStamp("house", "foreground", 12, 6,
    [.. Enumerable.Range(0, 12).Select(x => new LibraryStampCell(x, 0, "minecraft_stone")),
     new(0, 5, "minecraft_stone")]);
var village = basis with { Seed = 51, Stamps = [house] };
var rule = portal with { Stamp = house.Id, RepeatPastEdge = 0 };
Console.WriteLine($"Runtime {Environment.Version}, {Environment.ProcessorCount} CPUs. Times ms, allocated bytes.");
Measure("warmup", village with { Rules = [rule, bridge, TestStamps.TreeRule] }, 16);
Measure("bridge-20480", basis with { Rules = [bridge with { RepeatPastEdge = 20480 }] });
Measure("bridge-5120", basis with { Rules = [bridge with { RepeatPastEdge = 5120 }] });
Measure("one", village with { Rules = [rule, TestStamps.TreeRule] });
Measure("returns-4096", village with { Rules = [rule with { RepeatPastEdge = 4096 }, TestStamps.TreeRule] });
Measure("portal-192", basis with { Rules = [portal, TestStamps.TreeRule] });
Measure("bridge-160", basis with { Rules = [bridge with { RepeatPastEdge = 160 }] });
Measure("over-budget-16", basis with { Rules = [portal with { RepeatPastEdge = 16 }] });
Measure("dense-20", basis with { Rules = Enumerable.Repeat(bridge with { RepeatPastEdge = 3200 }, 20).ToArray() });

Measure("max-spacing", basis with { Rules = [TestStamps.TreeRule with { AnyStampSpacing = 10000 }, TestStamps.BridgeRule] }, 32);

Measure("dense-optional", basis with
{
    Rules = Enumerable.Repeat(TestStamps.TreeRule with { SameStampSpacing = 10000 }, 20).ToArray()
}, 16);

void Measure(string label, SceneDefinition scene, int count = 256)
{
    var coords = Enumerable.Range(0, count).Select(i => i * 20000 / (count - 1) - 10000).ToArray();
    GC.Collect();
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    var clock = Stopwatch.StartNew();
    var plan = PlacementPlan.For(scene);
    var cold = clock.Elapsed.TotalMilliseconds;
    var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
    var results = plan.Results;
    Console.Write($"{label}: outcomes={results.Count} blocked={results.Count(t => t.Problem != null)} adapted={results.Count(t => t.Site?.Cost > 0)} cold={cold:F2}/{allocated}");
    if (results.Count == 1 && plan.Blocked) { Console.WriteLine(); return; }
    var fresh = scene with { };
    bytes = GC.GetAllocatedBytesForCurrentThread();
    clock.Restart();
    var first = SceneGenerator.Generate(world, fresh, 0, PlacementPlan.For(fresh));
    var firstMs = clock.Elapsed.TotalMilliseconds;
    var firstBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
    if (first.Hash != SceneGenerator.Generate(world, scene, 0, plan).Hash)
        throw new Exception("First request differs from warmed request");
    Console.Write($" first-chunk={firstMs:F2}/{firstBytes}");
    bytes = GC.GetAllocatedBytesForCurrentThread();
    clock.Restart();
    for (int i = 0; i < 10000; i++) _ = PlacementPlan.For(scene);
    double lookup = clock.Elapsed.TotalMicroseconds / 10000;
    var warmBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
    Console.Write($" warm-plan-us={lookup:F3}/{warmBytes / 10000.0:F1}");
    var hashes = new string[count];
    var times = new double[count];
    bytes = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < count; i++)
    {
        clock.Restart();
        hashes[i] = SceneGenerator.Generate(world, scene, coords[i], PlacementPlan.For(scene)).Hash;
        times[i] = clock.Elapsed.TotalMilliseconds;
    }
    long perChunk = (GC.GetAllocatedBytesForCurrentThread() - bytes) / count;
    Array.Sort(times);
    var copy = scene with { };
    clock.Restart();
    Parallel.For(0, count, i =>
    {
        int j = count - 1 - i;
        if (hashes[j] != SceneGenerator.Generate(world, copy, coords[j], PlacementPlan.For(copy)).Hash)
            throw new Exception("Chunk order affected placement");
    });
    var reverseMs = clock.Elapsed.TotalMilliseconds;
    var shuffled = Enumerable.Range(0, count).ToArray();
    new Random(155).Shuffle(shuffled);
    foreach (int j in shuffled)
        if (SceneGenerator.Generate(world, scene, coords[j], plan).Hash != hashes[j])
            throw new Exception("Shuffled replay differed");
    Console.WriteLine($" warm p50={times[count/2]:F3} p95={times[count*95/100]:F3}/{perChunk} reverse-parallel={reverseMs:F2}");
}
