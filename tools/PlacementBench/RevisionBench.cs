using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using KingdomStack.World;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// Local measurement harness. A blocked plan can be replayed for comparison, never published.
internal static partial class RevisionBench
{
    internal sealed record Revision(SceneDefinition Scene, int? Returns, int Format = 1);
    internal sealed record Snapshot(Revision Input, TargetResult[] Targets);
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static readonly int[] FirstView = [-4, -3, -2, -1, 0, 1, 2, 3];

    private sealed class View(Revision input, PlacementPlan plan)
    {
        private readonly WorldDefinition world = new("bench", "Bench", "forest-4", "experiment-1",
            input.Scene.Id, [input.Scene]);
        public Snapshot Freeze() => new(input, plan.Results.ToArray());
        public ChunkDocument Chunk(int cx) => ChunkJson.ToDocument(
            SceneGenerator.Generate(world, input.Scene, cx, plan), world);
        public byte[] Batch() => JsonSerializer.SerializeToUtf8Bytes(FirstView.Select(Chunk).ToArray());
    }

    // Recreate the spatial index and authored reservations, without executing site searches.
    private static View Read(string file, string revision, string digest)
    {
        byte[] data = File.ReadAllBytes(file);
        if (Digest(data) != digest) throw new InvalidDataException("Artifact mismatch");
        var snapshot = JsonSerializer.Deserialize<Snapshot>(data)!;
        if (snapshot.Input.Format != 1 || Digest(JsonSerializer.SerializeToUtf8Bytes(snapshot.Input)) != revision)
            throw new InvalidDataException("Revision mismatch");
        return new(snapshot.Input, PlacementPlan.Restore(snapshot.Input.Scene, snapshot.Input.Returns, snapshot.Targets));
    }

    private static IEnumerable<(string, Revision)> Cases()
    {
        var valley = Worlds.ForgottenKingdom.FindScene("valley")! with
        {
            IntendedArea = new(0, 128, 16), HandPlaced = [],
            Rules = [TestStamps.PortalRule, TestStamps.TreeRule]
        };
        yield return ("natural-0", new(valley with { Seed = 81 }, 0));
        yield return ("natural-3", new(valley with { Seed = 81 }, 3));
        yield return ("natural-all", new(valley with { Seed = 81 }, null));
        yield return ("portal-0", new(valley, 0));
        yield return ("portal-3", new(valley, 3));
        yield return ("portal-32", new(valley, 32));
        yield return ("portal-all", new(valley, null));
        var bridge = TestStamps.BridgeRule with { Required = true, RepeatPastEdge = 160 };
        yield return ("bridge-all", new(valley with { Rules = [bridge] }, null));
        var authored = valley with
        {
            Seed = 81, IntendedArea = new(-4096, 4096, 256),
            Start = new(8, null), Checkpoints = [new(64, 53), new(-64, null)],
            Arrivals = [new("arrival-a", "Gate", 176, null)], Exits = [new("exit-a", 512, null)],
            HandPlaced = [new(TestStamps.TreeId, 206)],
            Rules = [TestStamps.PortalRule with { RepeatPastEdge = 512 }, bridge with { RepeatPastEdge = 640 }, TestStamps.TreeRule],
            Edits = new(Enumerable.Range(0, 8192).Select(i => new PlacedTile("main",
                (i / 16 - 256) * 16, i % 16 + 30, "minecraft_stone")).ToArray(),
                Enumerable.Range(0, 512).Select(i => new ErasedCell("foreground", i * 16 - 4096, 49)).ToArray(), null)
        };
        yield return ("authored-3", new(authored, 3));
        yield return ("authored-all", new(authored, null));
        yield return ("large-all", new(authored with
        {
            Edits = new(Enumerable.Range(0, 50_000).Select(i => new PlacedTile("main",
                (i / 25 - 1000) * 24, i % 25 + 25, "minecraft_stone")).ToArray(),
                authored.Edits!.Erased, null)
        }, null));
        yield return ("optional-stress", new(valley with
        {
            Rules = Enumerable.Repeat(TestStamps.TreeRule with { SameStampSpacing = 10000 }, 20).ToArray()
        }, null));
    }

    private static async Task<WebApplication> Host(Func<View> current, Func<byte[], byte[]>? prepare = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        if (prepare != null)
            app.MapPost("/open", async (HttpRequest req) =>
            {
                using var buffer = new MemoryStream();
                await req.Body.CopyToAsync(buffer);
                return Results.Bytes(prepare(buffer.ToArray()), "application/json");
            });
        app.MapGet("/view", () => Results.Bytes(current().Batch(), "application/json"));
        app.MapGet("/chunk/{cx:int}", (int cx) => Results.Bytes(
            JsonSerializer.SerializeToUtf8Bytes(current().Chunk(cx)), "application/json"));
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app) => new()
    {
        BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60)
    };

    private static async Task<string> ViewHash(HttpClient client)
    {
        byte[] data = await client.GetByteArrayAsync("/view");
        if (JsonSerializer.Deserialize<ChunkDocument[]>(data)!.Length != 8) throw new InvalidDataException();
        return Digest(data);
    }

    private static async Task<double> Sample(HttpClient client, int cx, string expected)
    {
        long start = Stopwatch.GetTimestamp();
        var chunk = await client.GetFromJsonAsync<ChunkDocument>($"/chunk/{cx}");
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (chunk?.Hash != expected || chunk.Cx != cx) throw new InvalidDataException("Replay mismatch");
        return ms;
    }

    private static double P95(double[] samples) => samples.Order().ElementAt((int)Math.Ceiling(samples.Length * .95) - 1);

    private static async Task Measure(string name, Revision input, string file)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(input);
        string revision = Digest(body);
        View? preview = null;
        int builds = 0;
        byte[] Prepare(byte[] bytes)
        {
            if (Digest(bytes) != revision) throw new InvalidDataException();
            var fresh = JsonSerializer.Deserialize<Revision>(bytes)!;
            builds++;
            preview = new(fresh, new PlacementPlan(fresh.Scene, returnsPerSide: fresh.Returns));
            return preview.Batch();
        }

        int loads = 0;
        string digest = "";
        Lazy<View> Cache() => new(() =>
        {
            Interlocked.Increment(ref loads);
            return Read(file, revision, digest);
        });
        var cache = Cache();
        bool published = false;
        await using var app = await Host(() => published ? cache.Value : preview!, Prepare);
        using var client = Client(app);
        var timer = Stopwatch.StartNew();
        using var response = await client.PostAsync("/open", new ByteArrayContent(body));
        response.EnsureSuccessStatusCode();
        var first = await response.Content.ReadAsByteArrayAsync();
        var decoded = JsonSerializer.Deserialize<ChunkDocument[]>(first)!;
        double open = timer.Elapsed.TotalMilliseconds;
        if (decoded.Length != FirstView.Length) throw new InvalidDataException();
        string expected = Digest(first);
        timer.Restart();
        var snapshot = preview!.Freeze();
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        digest = Digest(data);
        File.WriteAllBytes(file, data);
        double write = timer.Elapsed.TotalMilliseconds;
        if (!data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(
            new Snapshot(input, new PlacementPlan(input.Scene, returnsPerSide: input.Returns).Results.ToArray()))))
            throw new InvalidDataException("Independent plan changed");

        int blocked = snapshot.Targets.Count(t => t.Problem != null);
        if (name == "portal-all" && (blocked != 584 || snapshot.Targets.Length != 6666))
            throw new InvalidDataException("Portal benchmark baseline changed");
        Console.WriteLine($"{name} targets={snapshot.Targets.Length} blocked={blocked} centerBlocked={snapshot.Targets.Count(t => t.Problem != null && t.Anchor >= input.Scene.IntendedArea!.StartX && t.Anchor < input.Scene.IntendedArea.EndX)} open={open:F2} write={write:F2} inputBytes={body.Length} snapshotBytes={data.Length}");
        if (name == "portal-all")
        {
            int noDrySpan = snapshot.Targets.Count(t => t.Problem != null &&
                !Enumerable.Range(Math.Max(-640000, t.Anchor - 32), 65)
                    .Where(x => x + 4 <= 640063)
                    .Any(x => Enumerable.Range(x, 5).All(i => !ForestGenerator.IsBeach(input.Scene.Seed, i))));
            Console.WriteLine($"  failures with no dry five-column span in search window: {noDrySpan}");
            foreach (var group in snapshot.Targets.Where(t => t.Problem != null).GroupBy(t => t.Problem))
                Console.WriteLine($"  {group.Count()} {group.Key}");
            Console.WriteLine($"  first blocked anchors: {string.Join(",", snapshot.Targets.Where(t => t.Problem != null).Take(6).Select(t => t.Anchor))}");
        }
        long live = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        timer.Restart();
        var restored = cache.Value;
        double read = timer.Elapsed.TotalMilliseconds;
        long loadBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long retained = GC.GetTotalMemory(true) - live;
        published = true;
        if (await ViewHash(client) != expected) throw new InvalidDataException("Preview/publish mismatch");
        int count = name == "optional-stress" ? 16 : 48;
        var coords = Enumerable.Range(-count / 2, count).ToArray();
        var random = new Random(155);
        var distant = Enumerable.Range(0, count).Select(_ => random.Next(-10000, 10001)).ToArray();
        distant[0] = -10000;
        distant[1] = 10000;
        var hashes = coords.Concat(distant).Distinct().ToDictionary(x => x, x => preview.Chunk(x).Hash);
        async Task<double> Series(IEnumerable<int> order)
        {
            var samples = new List<double>();
            foreach (int x in order) samples.Add(await Sample(client, x, hashes[x]));
            return P95(samples.ToArray());
        }
        double seq = await Series(coords);
        double reverse = await Series(coords.Reverse());
        double scattered = await Series(distant);
        if (loads != 1 || builds != 1) throw new InvalidOperationException("Streaming rebuilt plan");
        cache = Cache(); // Force one shared cache miss for the next eight players.
        var players = Enumerable.Range(0, 8).Select(_ => Client(app)).ToArray();
        try
        {
            var cold = await Task.WhenAll(players.Select((c, i) => Sample(c, distant[i], hashes[distant[i]])));
            var warm = new List<double>();
            for (int n = 0; n < count; n += 8)
                warm.AddRange(await Task.WhenAll(players.Select((c, i) => Sample(c, distant[n + i], hashes[distant[n + i]]))));
            if (loads != 2 || builds != 1) throw new InvalidOperationException("Duplicate rebuild");
            Console.WriteLine($"  read={read:F2} allocated={loadBytes} retained~={retained} sequential={seq:F2} reverse={reverse:F2} random={scattered:F2} miss8max={cold.Max():F2} warm8={P95(warm.ToArray()):F2}");
        }
        finally { foreach (var c in players) c.Dispose(); }
        GC.KeepAlive(restored);
        await app.StopAsync();
        await Restart(file, revision, digest, expected);
        GC.KeepAlive(preview);
        GC.KeepAlive(snapshot);
        GC.KeepAlive(data);
        GC.KeepAlive(first);
    }
    private static async Task Restart(string file, string revision, string digest, string expected)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(RevisionBench).Assembly.Location, "--reload", file, revision, digest, expected })
            info.ArgumentList.Add(arg);
        var timer = Stopwatch.StartNew();
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        Console.Write(await output);
        Console.Error.Write(await error);
        if (child.ExitCode != 0) throw new InvalidOperationException("Fresh-process verification failed");
        Console.WriteLine($"  fresh-process-total={timer.Elapsed.TotalMilliseconds:F2}");
    }

    private static async Task Edits(Revision original)
    {
        // Model five rapid marker moves. Only the latest revision may enter the preview.
        int revision = 0, builds = 0, accepted = 0;
        using var old = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Update(int x, CancellationToken token)
        {
            int mine = Interlocked.Increment(ref revision);
            var scene = original.Scene with { Start = new(x, null) };
            try
            {
                await Task.Delay(150, token);
                Interlocked.Increment(ref builds);
                var view = await Task.Run(() =>
                {
                    started.TrySetResult();
                    return new View(original with { Scene = scene }, new PlacementPlan(scene, cancellation: token));
                }, token);
                var data = view.Batch();
                if (!token.IsCancellationRequested && mine == Volatile.Read(ref revision))
                {
                    if (data.Length == 0) throw new InvalidDataException();
                    Interlocked.Increment(ref accepted);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        var stale = Update(8, old.Token);
        await started.Task;
        await Task.Delay(15);
        var timer = Stopwatch.StartNew();
        old.Cancel();
        await stale;
        double cancel = timer.Elapsed.TotalMilliseconds;
        var burst = new List<Task>();
        using var pending = new CancellationTokenSource();
        for (int i = 0; i < 4; i++)
        {
            burst.Add(Update(10 + i, pending.Token));
            await Task.Delay(15);
        }
        pending.Cancel();
        timer.Restart();
        burst.Add(Update(64, default));
        await Task.WhenAll(burst);
        if (builds != 2 || accepted != 1) throw new InvalidOperationException("Stale preview");
        Console.WriteLine($"edits: cancel={cancel:F2} last-edit-to-eight-chunks={timer.Elapsed.TotalMilliseconds:F2} started={builds} accepted={accepted}");
    }

    internal static async Task Run(string[] args)
    {
        if (args is ["--verify-hint"])
        {
            await VerifyHint();
            return;
        }
        if (args is ["--verify-active"])
        {
            VerifyActive();
            return;
        }
        if (args is ["--compare"])
        {
            ComparePaths();
            return;
        }
        if (args is ["--reload", var file, var revision, var digest, var expected])
        {
            var cached = new Lazy<View>(() => Read(file, revision, digest));
            await using var app = await Host(() => cached.Value);
            using var client = Client(app);
            var timer = Stopwatch.StartNew();
            if (await ViewHash(client) != expected) throw new InvalidDataException("Restart parity");
            Console.WriteLine($"  fresh-process-first-view={timer.Elapsed.TotalMilliseconds:F2}");
            await app.StopAsync();
            return;
        }
        if (args is not ["--revisions"]) throw new ArgumentException("Expected --revisions");
        Console.WriteLine($"Runtime {Environment.Version}, CPUs={Environment.ProcessorCount}. Milliseconds and bytes.");
        string temp = Path.GetTempFileName();
        try
        {
            foreach (var (name, input) in Cases()) await Measure(name, input, temp);
            await Edits(Cases().Single(c => c.Item1 == "bridge-all").Item2);
        }
        finally { File.Delete(temp); }
    }
}
