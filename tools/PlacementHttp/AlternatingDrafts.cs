using System.Diagnostics;
using System.Text.Json;
using KingdomStackServer.Api.Publishing;

internal static partial class RegistryChecks
{
    private static async Task CheckReads(FakePublication storage, HttpClient guest, string url)
    {
        var db = storage.db;
        int start = db.PointReads;
        var bytes = await guest.GetByteArrayAsync(url);
        if (db.PointReads - start != 1) throw new InvalidDataException("Expected one committed read");
        for (int i = 0; i < 2000; i++)
            RevisionSources.Write(storage, $"unrelated-{i}", "save", "game", null, [1]);
        start = db.PointReads;
        for (int i = 0; i < 20; i++)
            if (!Enumerable.SequenceEqual(bytes, await guest.GetByteArrayAsync(url))) throw new InvalidDataException();
        if (db.PointReads - start != 20) throw new InvalidDataException("Catalog read growth");
        db.ReadFaults = 3;
        await Reply(guest.GetAsync(url), 503);
        db.ReadFaults = 2;
        if (!Enumerable.SequenceEqual(bytes, await guest.GetByteArrayAsync(url)) || db.ReadFaults != 0)
            throw new InvalidDataException("Transient metadata recovery");
        var raw = new CatalogWrite();
        raw.Add("raw", null, "{ \"b\":2, \"a\":1 }");
        if (!storage.Commit(raw)) throw new InvalidDataException();
        var state = storage.Read();
        _ = state.Get<Dictionary<string, int>>("raw");
        var update = new CatalogWrite();
        state.Put(update, "raw", new { a = 3 });
        if (!storage.Commit(update)) throw new InvalidDataException("CAS body reserialized");
        Console.WriteLine("PASS exact CAS, transient GetItem and one read/chunk before and after 2000 unrelated owners");
    }

    private static async Task MeasureAlternating(FakePublication storage, ConditionalRegistry[] workers,
        HttpClient a, HttpClient b, JsonElement edited, JsonElement undo,
        Func<HttpClient, JsonElement, long, int, string, Task<JsonElement>> pan)
    {
        var saved = await Reply(a.PostAsJsonAsync(Root + "/preview-chunks",
            new { gameId = "game", sceneId = "valley", cx = new[] { 0 } }));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        storage.BeforeCommit = () =>
        {
            entered.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
        };
        var publisher = Reply(b.PostAsJsonAsync(Root + "/publish", new
        {
            gameId = "game", operationId = "concurrent", placementTicket = saved.GetProperty("placementTicket")
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            int builds = workers.Sum(w => w.Builds);
            storage.ObjectFaults = 3;
            await pan(a, edited, 5, 503, "valley");
            storage.ObjectFaults = 2;
            int initial = workers.Sum(w => w.DraftRestores);
            var samples = new List<double>();
            var expected = new string?[2];
            int snapshots = storage.db.TransactionReads;
            for (int i = 0; i < 84; i++)
            {
                int handle = i % 2;
                var client = i % 4 < 2 ? a : b;
                var start = Stopwatch.GetTimestamp();
                var result = await pan(client, handle == 0 ? edited : undo, 5 + handle, 200, "valley");
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                var bytes = result.GetProperty("chunks").GetRawText();
                expected[handle] ??= bytes;
                if (bytes != expected[handle]) throw new InvalidDataException("Draft changed");
            }
            if (expected[0] == expected[1] || publisher.IsCompleted || storage.ObjectFaults != 0 ||
                storage.db.TransactionReads - snapshots != 84 || workers.Sum(w => w.Builds) != builds ||
                workers.Sum(w => w.DraftRestores) - initial != 4) throw new InvalidDataException("Draft reuse");
            var warm = samples.Skip(4).Order().ToArray();
            Console.WriteLine($"PASS publisher held at commit, 2 handles x 2 workers, 0 builds, 4 restores, " +
                $"cold ms [{string.Join(", ", samples.Take(4).Select(n => n.ToString("F2")))}], " +
                $"warm n=80 median={(warm[39] + warm[40]) / 2:F2} p95={warm[75]:F2} max={warm[^1]:F2}");
        }
        finally
        {
            resume.Set();
            await publisher;
        }
    }
}
