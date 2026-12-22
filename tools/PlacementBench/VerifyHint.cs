using System.Diagnostics;
using System.Text.Json;
using KingdomStack.World;

internal static partial class RevisionBench
{
    // Local experiment. One predicted destination per revision. Demand never queues behind a
    // mismatched hint at this layer. Existing placement page locks still apply.
    private sealed class Hint(PlacementPlan.Prepared revision)
    {
        private readonly object gate = new();
        private Task<byte[]>? fill;
        private int destination;
        private int fills;
        public int Fills => Volatile.Read(ref fills);

        public bool Start(int x)
        {
            if (x is < -10000 or > 10000) return false;
            lock (gate)
            {
                if (fill != null)
                {
                    if (destination == x && !fill.IsFaulted && !fill.IsCanceled) return true;
                    if (!fill.IsCompleted) return false;
                }
                destination = x;
                fill = Task.Run(() =>
                {
                    Interlocked.Increment(ref fills);
                    return Generate(x);
                });
                return true;
            }
        }

        public byte[] Generate(int x) => JsonSerializer.SerializeToUtf8Bytes(revision.Chunk(x));

        public Task<byte[]> Request(int x)
        {
            lock (gate)
                if (destination == x && fill != null) return fill;
            return Task.FromResult(Generate(x));
        }
    }

    private static async Task VerifyHint()
    {
        var scene = Cases().Single(c => c.Item1 == "optional-stress").Item2.Scene;
        var world = new WorldDefinition("bench", "Bench", "forest-4", "experiment-1", scene.Id, [scene]);
        var revision = new PlacementPlan.Prepared(world, scene.Id);
        var hint = new Hint(revision);
        if (hint.Start(10001)) throw new InvalidDataException();
        _ = hint.Generate(0);
        var jumps = Enumerable.Range(1, 24).Select(i => (i % 2 == 0 ? -1 : 1) * ((i + 1) / 2) * 750).ToArray();
        var expected = new Dictionary<int, byte[]>();
        var before = new PlacementPlan(scene);
        foreach (int x in jumps)
            expected[x] = JsonSerializer.SerializeToUtf8Bytes(ChunkJson.ToDocument(
                SceneGenerator.Generate(world, scene, x, before), world));

        foreach (var mode in new[] { "cold", "eight-direct", "eight-join", "eight-lead", "wrong-hint", "late-single" })
        {
            int initial = hint.Fills, calls = 0;
            var samples = new List<double>();
            var revisits = new List<double>();
            var leads = new List<double>();
            var ready = new List<double>();
            int largest = 0;
            foreach (int x in jumps)
            {
                int count = mode.StartsWith("eight") ? 8 : 1;
                bool predicted = mode is "eight-join" or "eight-lead" or "wrong-hint";
                int target = mode == "wrong-hint" ? -x + 300 : x;
                var start = Stopwatch.StartNew();
                Task<byte[]>? work = null;
                if (predicted)
                {
                    if (!hint.Start(target)) throw new InvalidDataException("Hint unexpectedly rejected");
                    work = hint.Request(target);
                    if (mode == "eight-lead") await Task.Delay(100);
                    leads.Add(start.Elapsed.TotalMilliseconds);
                }
                var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<(double Ms, byte[] Body)> Client()
                {
                    await go.Task;
                    byte[] result;
                    if (mode is "eight-join" or "eight-lead")
                    {
                        if (!hint.Start(x)) throw new InvalidDataException("Could not share");
                        result = await hint.Request(x);
                    }
                    else
                    {
                        Interlocked.Increment(ref calls);
                        result = mode == "wrong-hint" ? await hint.Request(x) : hint.Generate(x);
                    }
                    return (start.Elapsed.TotalMilliseconds, result);
                }
                var clients = Enumerable.Range(0, count).Select(_ => Client()).ToArray();
                double release = start.Elapsed.TotalMilliseconds;
                go.SetResult();
                var batch = await Task.WhenAll(clients);
                samples.Add(batch.Max(c => c.Ms) - release);
                ready.Add(batch.Max(c => c.Ms));
                if (batch.Any(c => !expected[x].AsSpan().SequenceEqual(c.Body)))
                    throw new InvalidDataException("Wrong destination");
                if (work != null) largest = Math.Max(largest, (await work).Length);
                start.Restart();
                var revisit = predicted ? await hint.Request(x) : hint.Generate(x);
                revisits.Add(start.Elapsed.TotalMilliseconds);
                if (!expected[x].AsSpan().SequenceEqual(revisit)) throw new InvalidDataException("Revisit mismatch");
            }
            int fills = hint.Fills - initial;
            if (fills != (mode is "eight-join" or "eight-lead" or "wrong-hint" ? jumps.Length : 0))
                throw new InvalidDataException("Duplicate fills");
            static string Stats(List<double> values) => values.Count == 0 ? "-" :
                $"{values.Order().ElementAt(22):F2}/{values.Max():F2}";
            Console.WriteLine($"{mode} demand={Stats(samples)} revisit={Stats(revisits)} total={Stats(ready)} lead={Stats(leads)} direct={calls} fills={fills} maxBytes={largest}");
        }
    }
}
