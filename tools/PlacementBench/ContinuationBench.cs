using System.Diagnostics;
using System.Security.Cryptography;
using KingdomStack.World;

internal static class ContinuationBench
{
    internal static void Run()
    {
        foreach (var (required, mixed) in new[] { (1, false), (20, false), (1, true) })
        {
            var repeat = TestStamps.PortalRule with
            {
                GuaranteedRepeatsPerSide = 0, ContinueNaturally = true,
                RepeatPastEdge = SceneGenerationSettings.MinRepeat, SameStampSpacing = 10000
            };
            var rules = Enumerable.Repeat(repeat, required).Concat(Enumerable.Repeat(
                TestStamps.TreeRule with { SameStampSpacing = 10000 }, mixed ? 19 : 0)).ToArray();
            var scene = Worlds.ForgottenKingdom.FindScene("valley")! with
            {
                PlacementVersion = PlacementPlan.Version, Seed = 81, HandPlaced = [],
                IntendedArea = new(0, 128, 16), Rules = rules
            };
            var world = new WorldDefinition("test", "Test", "forest-4", "v1", scene.Id, [scene]);
            var version = world.VersionHash;
            var plan = new PlacementPlan(scene);
            byte[] Request(int x) => ChunkJson.Serialize(SceneGenerator.Generate(world, scene, x, plan), world, version);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var timer = Stopwatch.StartNew();
            var clients = Enumerable.Range(0, 8).Select(i => Task.Run(() => Request(i - 4))).ToArray();
            Task.WaitAll(clients);
            double cold = timer.Elapsed.TotalMilliseconds;
            var times = new List<double>();
            var route = Enumerable.Range(-24, 48).ToArray();
            var originals = new Dictionary<int, byte[]>();
            foreach (int x in route.Concat(route.Reverse()))
            {
                timer.Restart();
                byte[] bytes = Request(x);
                times.Add(timer.Elapsed.TotalMilliseconds);
                if (!originals.TryAdd(x, bytes) && !originals[x].AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("Revisit mismatch");
                digest.AppendData(bytes);
            }
            for (int i = 0; i < 8; i++)
                if (!clients[i].Result.AsSpan().SequenceEqual(originals[i - 4]))
                    throw new InvalidDataException("Cold concurrent mismatch");
            foreach (int x in new[] { -10000, -9999, -513, -512, 511, 512, 9999, 10000 })
                digest.AppendData(Request(x));
            string actual = Convert.ToHexString(digest.GetHashAndReset());
            // Original direct-window output from ee3328d, including both extent edges.
            string baseline = mixed ? "5E8A40CE2BDCFC6A1E88AE8C33515001326482F0FAC08AEFCA568207126DD7FC"
                : required == 20 ? "489FEE9AD78E85516A4C292AF05ECDB387BF170E7DC91CC2BADB94236FF151EA"
                : "DC1A8B0A1700CCF75D441DA70BDEB8E56CDE9570390EE2D0A5F9A52F6FB32D3C";
            if (actual != baseline || plan.Blocked != (required == 20))
                throw new InvalidDataException("Continuation changed the baseline");
            Console.WriteLine($"required={required} mixed={mixed} blocked={plan.Blocked} cold8={cold:F2} p95={times.Order().ElementAt(91):F2} worst={times.Max():F2} digest={actual}");
        }
    }
}
