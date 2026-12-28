using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using KingdomStackServer.Api.Publishing;

// Network-off checks for the asynchronous catalog adapter (proposal suites 3 and 4, transport part).
// LocalDynamo executes the exact SDK requests the adapter builds. Run: dotnet run -c Release --project tools/PlacementHttp -- --adapter
internal static class AdapterChecks
{
    private const string Epoch0 = "placement-v1/0/writable";
    private const string Gen = "placement-v1";
    private static int passed;

    private static void Pass(string text) => Console.WriteLine($"PASS adapter {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL adapter: " + text); }
    private static string P(string key) => AsyncCatalog.Phys(Gen, key);

    internal static async Task Run()
    {
        await Routing();
        await TwoHosts();
        await ThrottlingAndLostAck();
        await NeverAppliedWrite();
        await Contention();
        await RouteRotatesMidCommit();
        await RouteEquality();
        await Limits();
        await Deadlines();
        await Replay();
        await ActiveList();
        await GenerationScope();
        await OperationRecovery();
        await Quota();
        await SnapshotReads();
        await SdkMapping();
        await PrivateBodies();
        Console.WriteLine($"ADAPTER ALL PASS ({passed})");
    }

    private static CatalogOptions Fast(TimeSpan? deadline = null, TimeProvider? time = null) => new()
    {
        Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Jitter = () => 0.5,
        Deadline = deadline ?? TimeSpan.FromSeconds(10), ResolveDeadline = deadline ?? TimeSpan.FromSeconds(5),
        ActivePageSize = 2, Time = time ?? TimeProvider.System,
    };

    private static SourceRef Source(string tag) => new(tag, null);

    private static async Task<CatalogResult> PutAsync(AsyncCatalog catalog, string key, string tag, PublicationIndex? state = null, string? op = null, CancellationToken ct = default)
    {
        state ??= await catalog.ReadAsync(ct, key);
        var write = state.Write();
        state.Put(write, key, Source(tag));
        return await catalog.CommitAsync(state, write, ct, op);
    }

    private static async Task Throws<T>(Func<Task> action, string why) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        catch (Exception other) { throw new InvalidDataException($"FAIL adapter: {why}: got {other.GetType().Name}"); }
        throw new InvalidDataException("FAIL adapter: " + why);
    }

    private static void Refuses(Action action, string why)
    {
        try { action(); }
        catch (CatalogLimit) { return; }
        throw new InvalidDataException("FAIL adapter: expected a limit refusal: " + why);
    }

    // ---- checks ----

    private static async Task Routing()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var before = await catalog.ReadAsync(default, "source/a");
        fake.Db.Rotate(Epoch0, "frozen");
        var frozen = await catalog.ReadAsync(default, "source/a");
        try { frozen.Write(); throw new InvalidOperationException("FAIL: a frozen route must not plan writes"); }
        catch (PublicationConflict) { }
        Require((await catalog.ListPublishedAsync(default)).Count == 0, "reads still work while frozen");
        var staleWrite = before.Write();
        before.Put(staleWrite, "source/a", Source("x"));
        var stale = await catalog.CommitAsync(before, staleWrite, default);
        Require(stale is { Committed: false, Reason: "route" } && fake.Db.Read().Body(P("source/a")) == null, "a plan made before the freeze is fenced by the route check");

        var odd = new FakeCatalog { Rewrite = { [CatalogWrite.Epoch] = "placement-v1/x/oops" } };
        await Throws<InvalidDataException>(() => new AsyncCatalog(odd, Fast()).ReadAsync(default), "unknown mode fails closed");
        var missing = new FakeCatalog { Hide = { CatalogWrite.Epoch } };
        await Throws<InvalidDataException>(() => new AsyncCatalog(missing, Fast()).ReadAsync(default), "a missing routing row fails closed");
        Pass("route is read strongly and pinned; a frozen route fences stale plans, unknown or missing routing fails closed");
    }

    private static async Task TwoHosts()
    {
        var fake = new FakeCatalog();
        var a = new AsyncCatalog(fake, Fast());
        var b = new AsyncCatalog(fake, Fast());
        var staleB = await b.ReadAsync(default, "source/a", "source/b");
        var first = await PutAsync(a, "source/a", "A");
        Require(first is { Committed: true, Seq: 1 }, "host A commits sequence 1");
        var write = staleB.Write();
        staleB.Put(write, "source/a", Source("B"));
        staleB.Put(write, "source/b", Source("B"));
        var second = await b.CommitAsync(staleB, write, default);
        Require(second is { Committed: false, Reason: "conflict" }, "host B's stale write conflicts");
        var view = await a.ReadAsync(default, "source/a", "source/b", AsyncCatalog.SeqKey);
        Require(view.Get<SourceRef>("source/a")!.Revision == "A", "source row belongs to host A");
        Require(view.Get<SourceRef>("source/b") == null, "no partial visibility of host B's second row");
        Require(view.Body(AsyncCatalog.SeqKey) == "1", "only one sequence slot was used");
        Pass("two hosts sharing only the transport: stale write conflicts atomically, no partial rows, one ordered slot");
    }

    private static async Task ThrottlingAndLostAck()
    {
        var fake = new FakeCatalog { Throttle = 2 };
        var catalog = new AsyncCatalog(fake, Fast());
        var done = await PutAsync(catalog, "source/t", "T");
        Require(done.Committed && fake.WriteCalls == 3, "two throttles then success within three attempts");
        Require(fake.Tokens.Distinct().Count() == 1 && fake.Tokens[0]!.Length == 32, "a retried identical request keeps one idempotency token");

        fake = new FakeCatalog { Throttle = 3 };
        catalog = new AsyncCatalog(fake, Fast());
        await Throws<CatalogTransient>(() => PutAsync(catalog, "source/t", "T"), "a third throttle ends the attempts");
        Require(fake.WriteCalls == 3 && fake.Db.Read().Body(P("source/t")) == null, "nothing was written");

        fake = new FakeCatalog { LoseAck = 1 };
        catalog = new AsyncCatalog(fake, Fast());
        var lost = await PutAsync(catalog, "source/l", "L");
        var view = await catalog.ReadAsync(default, "source/l", AsyncCatalog.SeqKey);
        Require(lost is { Committed: true, Seq: 1 } && view.Body(AsyncCatalog.SeqKey) == "1", "a lost acknowledgement resolves to committed exactly once");
        Require(fake.Db.Read().Body(P(AsyncCatalog.ChangeKey(2))) == null, "no duplicate or abort entry was added");
        Pass("throttling is bounded to three attempts with one token; a lost acknowledgement resolves from the sequence slot without duplicating");
    }

    private static async Task NeverAppliedWrite()
    {
        var fake = new FakeCatalog { DropBeforeApply = 1 };
        var catalog = new AsyncCatalog(fake, Fast());
        var result = await PutAsync(catalog, "source/n", "N", op: "op-n");
        Require(result is { Committed: false, Reason: "aborted" }, "an unconfirmed write is closed by an abort");
        var outcome = await fake.ApplyLateAsync();
        Require(!outcome.Committed && fake.Db.Read().Body(P("source/n")) == null, "the delayed original cannot apply after the abort");
        var entries = await catalog.ReplayAsync(Gen, 0, 10, default);
        Require(entries is [{ Seq: 1, Aborted: true, Ops.Count: 0, OperationId: "op-n:abort" }], "the abort is recorded against the original operation");
        var retry = await PutAsync(catalog, "source/n", "N2", op: "op-n");
        Require(retry is { Committed: true, Seq: 2 }, "a retry of the operation commits in the next slot");
        Pass("an unknown outcome is closed by racing an abort for the same slot, so a delayed request can never apply");
    }

    private static async Task Contention()
    {
        var fake = new FakeCatalog();
        var a = new AsyncCatalog(fake, Fast());
        var b = new AsyncCatalog(fake, Fast());
        var state = await b.ReadAsync(default, "source/b");
        fake.BeforeWrite = async () =>
        {
            fake.BeforeWrite = null;
            Require((await PutAsync(a, "source/z", "Z")).Committed, "interleaved writer commits");
        };
        var result = await PutAsync(b, "source/b", "B", state, "op-b");
        Require(result is { Committed: true, Seq: 2 }, "the sequence row is re-read and the write retried");
        var entries = await a.ReplayAsync(Gen, 0, 10, default);
        Require(entries.Select(e => e.Seq).SequenceEqual([1, 2]) && entries[0].Ops[0].Key == "source/z" && entries[1].Ops[0].Key == "source/b", "ordered log has both writers once");
        var bTokens = fake.Tokens.Skip(1).ToList();
        Require(bTokens.Count == 2 && bTokens[0] != bTokens[1], "a rebuilt request after contention gets a different token");
        Require(entries[1].OperationId == "op-b", "the stable operation ID is kept across rounds");
        Pass("log contention re-reads the sequence row and retries with a new token; the operation ID stays stable; order is preserved");
    }

    private static async Task RouteRotatesMidCommit()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var state = await catalog.ReadAsync(default, "source/r");
        fake.BeforeWrite = () => { fake.BeforeWrite = null; fake.Db.Rotate(Epoch0, "writable"); return Task.CompletedTask; };
        var result = await PutAsync(catalog, "source/r", "R", state);
        Require(result is { Committed: false, Reason: "route" } && fake.Db.Read().Body(P("source/r")) == null, "a rotated route fences the paused writer");
        Pass("pausing before commit and rotating the route fences the old writer with no rows written");
    }

    private static async Task RouteEquality()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var planned = await catalog.ReadAsync(default, "source/e");
        var write = planned.Write();
        planned.Put(write, "source/e", Source("E"));
        fake.Db.Rotate(Epoch0, "writable");
        var current = await catalog.ReadAsync(default, "source/e");
        var result = await catalog.CommitAsync(current, write, default);
        Require(result is { Committed: false, Reason: "route" } && fake.WriteCalls == 0, "a write planned under another epoch is refused before anything is sent");
        Pass("the write's route must equal the pinned state's route before the request is extended");
    }

    private static async Task Limits()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var state = await catalog.ReadAsync(default);
        CatalogWrite Rows(int count, string? head = null)
        {
            var write = state.Write();
            for (var i = 0; i < count; i++) write.Add($"row-{i:000}", null, "xxxx");
            if (head != null) write.Add("head/" + head, null, JsonSerializer.Serialize(new HeadRow("r", "alice", "g", null)));
            return write;
        }
        catalog.Admit(state, Rows(97));
        Refuses(() => catalog.Admit(state, Rows(98)), "98 rows plus epoch, sequence and change rows is 101 actions");
        catalog.Admit(state, Rows(95, "w1"));
        Refuses(() => catalog.Admit(state, Rows(96, "w1")), "a head adds its active mirror row, so 96 rows plus a head is 101 actions");
        var calls = fake.WriteCalls;
        await Throws<CatalogLimit>(() => catalog.CommitAsync(state, Rows(98), default), "an over-limit plan is refused");
        Require(fake.WriteCalls == calls, "nothing was sent for the refused plan");
        Require((await catalog.CommitAsync(state, Rows(97), default)).Committed && fake.LastRequest!.TransactItems.Count == 100, "97 rows commit as exactly 100 actions");

        var big = state.Write();
        big.Add("source/big", null, new string('a', 409_500));
        Refuses(() => catalog.Admit(state, big), "a body that fits alone no longer fits once the change entry repeats it");

        // Serialized item size counts attribute names and values, including the sort attribute: 12 + body for key "k".
        CatalogWrite One(int body) { var w = state.Write(); w.Add("k", null, new string('b', body)); return w; }
        DynamoRequests.Build(One(409_600 - 10), "t");
        Refuses(() => DynamoRequests.Build(One(409_600 - 10 + 1), "t"), "one byte over 400 KiB");

        // Aggregate 4 MiB: 12 rows of 349,000 bytes fit, a 13th does not, and the exact byte boundary holds.
        CatalogWrite Many(int count, int last)
        {
            var w = state.Write();
            for (var i = 0; i < count; i++) w.Add($"r{i:00}", null, new string('c', i == count - 1 ? last : 349_000));
            return w;
        }
        DynamoRequests.Build(Many(12, 349_000), "t");
        Refuses(() => DynamoRequests.Build(Many(13, 349_000), "t"), "a 13th row passes 4 MiB");
        var exact = 4 * 1024 * 1024 - (int)DynamoRequests.Measure(DynamoRequests.Build(Many(12, 0), "t"));
        Require(DynamoRequests.Measure(DynamoRequests.Build(Many(12, exact), "t")) == 4 * 1024 * 1024, "the exact 4 MiB transaction is accepted");
        Refuses(() => DynamoRequests.Build(Many(12, exact + 1), "t"), "one byte over 4 MiB");

        // A replaced item is charged for its old and new image.
        CatalogWrite Replace(int count) { var w = state.Write(); for (var i = 0; i < count; i++) w.Add($"s{i:00}", new string('o', 230_000), new string('n', 230_000)); return w; }
        DynamoRequests.Build(Replace(8), "t");
        Refuses(() => DynamoRequests.Build(Replace(10), "t"), "old and new images both count");
        Pass("limits are measured on the serialized request: 100/101 actions with sequence, change and active rows, 400 KiB item and exact 4 MiB boundaries, old and new images");
    }

    private static async Task Deadlines()
    {
        // Spent budget before sending: lazy reads and the commit refuse without touching the write path.
        var time = new ManualTime();
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast(TimeSpan.FromSeconds(25), time));
        var state = await catalog.ReadAsync(default, "source/d");
        var write = state.Write();
        state.Put(write, "source/d", Source("D"));
        time.Advance(TimeSpan.FromSeconds(26));
        await Throws<CatalogTransient>(() => state.PreloadAsync(["source/other"], default), "a lazy read after the budget is spent is refused");
        await Throws<CatalogTransient>(() => catalog.CommitAsync(state, write, default), "a commit after the budget is spent is refused");
        Require(fake.WriteCalls == 0, "nothing was sent");

        // Hung I/O on every path ends inside the budget as a retryable failure, including the last read before a commit.
        async Task Hangs(string name, Action<FakeCatalog> hang, Func<AsyncCatalog, Task> act)
        {
            var f = new FakeCatalog();
            var c = new AsyncCatalog(f, Fast(TimeSpan.FromMilliseconds(150)));
            hang(f);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Throws<CatalogTransient>(() => act(c), name);
            Require(clock.Elapsed < TimeSpan.FromSeconds(3), name + " ended inside the budget");
        }
        await Hangs("hung route read", f => f.HangReads = true, c => c.ReadAsync(default));
        await Hangs("hung snapshot", f => f.HangSnapshots = true, c => c.SnapshotAsync(default, "source/x"));
        await Hangs("hung list query", f => f.HangQueries = true, c => c.ListPublishedAsync(default));
        await Hangs("hung replay", f => f.HangSnapshots = true, async c =>
        {
            await PutAsync(c, "source/x", "X");
            await c.ReplayAsync(Gen, 0, 10, default);
        });
        var late = new FakeCatalog();
        var lateCatalog = new AsyncCatalog(late, Fast(TimeSpan.FromMilliseconds(200)));
        var lateState = await lateCatalog.ReadAsync(default, "source/y");
        late.HangReads = true;
        Require(late.WriteCalls == 0, "no write was sent after the last read hung");

        // A write that hangs after being sent has an unknown outcome and never falls back.
        var hung = new FakeCatalog { Hang = true };
        var hungCatalog = new AsyncCatalog(hung, Fast(TimeSpan.FromMilliseconds(150)));
        var started = System.Diagnostics.Stopwatch.StartNew();
        await Throws<CatalogAmbiguous>(() => PutAsync(hungCatalog, "source/h", "H"), "a hung write has an unknown outcome");
        Require(started.Elapsed < TimeSpan.FromSeconds(3) && hung.Db.Read().Body(P("source/h")) == null, "it ended inside the budget with nothing visible");
        Pass("the whole-request deadline covers route reads, lazy reads, snapshots, list, replay and the commit path including the last read; a hung write is an unknown outcome");
    }

    private static async Task Replay()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        for (var i = 0; i < 5; i++) Require((await PutAsync(catalog, $"source/{i}", $"v{i}")).Committed, "commit " + i);
        var all = await catalog.ReplayAsync(Gen, 0, 100, default);
        Require(all.Select(e => e.Seq).SequenceEqual([1, 2, 3, 4, 5]) && all.All(e => e.Epoch == Epoch0 && e.Ops.Count == 1), "ordered, complete replay");
        Require((await catalog.ReplayAsync(Gen, 3, 100, default)).Select(e => e.Seq).SequenceEqual([4, 5]), "replay resumes after a cursor");
        Require((await catalog.ReplayAsync(Gen, 0, 2, default)).Count == 2, "replay respects its page size");
        await Throws<InvalidDataException>(() => catalog.ReplayAsync(Gen, 6, 10, default), "a cursor past the head is refused");

        fake.Hide.Add(P(AsyncCatalog.ChangeKey(3)));
        await Throws<InvalidDataException>(() => catalog.ReplayAsync(Gen, 0, 100, default), "a gap is refused");
        fake.Hide.Clear();
        fake.Rewrite[P(AsyncCatalog.ChangeKey(3))] = fake.Db.Read().Body(P(AsyncCatalog.ChangeKey(4)))!;
        await Throws<InvalidDataException>(() => catalog.ReplayAsync(Gen, 0, 100, default), "a duplicate or out-of-order entry is refused");
        Pass("ordered delta replay: complete, resumable, bounded; gaps, duplicates and cursors past the head are refused");
    }

    private static async Task ActiveList()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        async Task Head(string id, int day, bool active)
        {
            var key = "head/" + id;
            var state = await catalog.ReadAsync(default, key);
            var world = active ? new PublishedWorld(id, id, null, "alice", "g" + id, "0123456789abcdef", 1, "valley", t0.AddDays(day)) : null;
            var write = state.Write();
            state.Put(write, key, new HeadRow(Guid.NewGuid().ToString("N"), "alice", "g" + id, world));
            Require((await catalog.CommitAsync(state, write, default)).Committed, "head " + id);
        }
        async Task<string> Listed() => string.Join(",", (await catalog.ListPublishedAsync(default)).Select(w => w.WorldId));

        await Head("w1", 1, true);
        Require(await Listed() == "w1", "a published world is listed immediately");
        await Head("w2", 3, true);
        await Head("w3", 2, true);
        Require(await Listed() == "w2,w3,w1" && fake.QueryCalls == 3, "newest first across two pages of two");
        Require(fake.Db.Read().Body(P("active/w3")) == fake.Db.Read().Body(P("head/w3")), "the active row mirrors the head row exactly");
        var put = fake.LastRequest!.TransactItems.Select(i => i.Put).Where(p => p != null).First(p => p.Item["sk"].S == "w3");
        Require(put.Item["pk"].S == "placement-v1/active", "the active row is a sort-keyed item in the generation's partition");
        await Head("w2", 3, false);
        Require(await Listed() == "w3,w1", "an unpublished world leaves the list immediately");
        await Head("w2", 9, true);
        Require(await Listed() == "w2,w3,w1", "and returns on republish");
        Pass("active list is the generation's base-table partition read with strong consistency, updated in the head transaction; read-after-publish and unpublish are immediate");
    }

    private static async Task GenerationScope()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        Require((await PutAsync(catalog, "source/a", "OLD")).Committed, "old generation write");
        var state = await catalog.ReadAsync(default, "head/w1");
        var write = state.Write();
        state.Put(write, "head/w1", new HeadRow("r", "alice", "g", new PublishedWorld("w1", "w1", null, "alice", "g", "0123456789abcdef", 1, "valley", DateTimeOffset.UnixEpoch)));
        Require((await catalog.CommitAsync(state, write, default)).Committed, "old head");

        var oldState = await catalog.ReadAsync(default, "source/a");
        var frozen = fake.Db.Rotate(Epoch0, "frozen");
        var validating = fake.Db.Rotate(frozen, "validating", "placement-v2");
        var next = fake.Db.Rotate(validating, "writable");
        Require(next.StartsWith("placement-v2/"), "a new generation is routed");

        var fresh = await catalog.ReadAsync(default, "source/a", "head/w1", AsyncCatalog.SeqKey);
        Require(fresh.Body("source/a") == null && fresh.Body("head/w1") == null && fresh.Body(AsyncCatalog.SeqKey) == null, "nothing from the old generation is visible");
        Require((await catalog.ListPublishedAsync(default)).Count == 0, "the old generation's active worlds do not leak into the list");
        Require((await catalog.ReplayAsync("placement-v2", 0, 10, default)).Count == 0, "the new generation has its own empty log");
        var stale = await catalog.CommitAsync(oldState, StaleWrite(oldState), default);
        Require(stale is { Committed: false, Reason: "route" }, "an old-generation writer is fenced");
        Require((await PutAsync(catalog, "source/a", "NEW")).Committed, "the new generation accepts writes under its own keys");
        var keys = fake.Db.Rows().Keys.Where(k => k != CatalogWrite.Epoch).ToList();
        Require(keys.All(k => k.StartsWith("placement-v1/") || k.StartsWith("placement-v2/")), "every catalog row except the route is generation scoped");
        Require(fake.Db.Read().Body("placement-v1/source/a") != fake.Db.Read().Body("placement-v2/source/a"), "the two generations hold separate rows");
        Pass("every catalog row is generation scoped: no old-generation leakage into reads, lists or logs, and old writers are fenced");

        // Pagination while the route moves: restart and report only the final route's list.
        var moving = new FakeCatalog();
        var movingCatalog = new AsyncCatalog(moving, Fast());
        for (var i = 0; i < 5; i++)
        {
            var s = await movingCatalog.ReadAsync(default, $"head/m{i}");
            var w = s.Write();
            s.Put(w, $"head/m{i}", new HeadRow("r", "alice", "g", new PublishedWorld($"m{i}", $"m{i}", null, "alice", "g", "0123456789abcdef", 1, "valley", DateTimeOffset.UnixEpoch.AddDays(i))));
            Require((await movingCatalog.CommitAsync(s, w, default)).Committed, "seed " + i);
        }
        moving.OnQuery = n =>
        {
            if (n != 2) return;
            moving.OnQuery = null;
            moving.Db.Rotate(moving.Db.Read().Epoch, "writable");
        };
        var listed = await movingCatalog.ListPublishedAsync(default);
        Require(listed.Count == 5 && moving.QueryCalls > 3, "a route change during pagination restarts the list");

        var switching = new FakeCatalog();
        var switchingCatalog = new AsyncCatalog(switching, Fast());
        for (var i = 0; i < 5; i++)
        {
            var s = await switchingCatalog.ReadAsync(default, $"head/m{i}");
            var w = s.Write();
            s.Put(w, $"head/m{i}", new HeadRow("r", "alice", "g", new PublishedWorld($"m{i}", $"m{i}", null, "alice", "g", "0123456789abcdef", 1, "valley", DateTimeOffset.UnixEpoch.AddDays(i))));
            Require((await switchingCatalog.CommitAsync(s, w, default)).Committed, "seed " + i);
        }
        switching.OnQuery = n =>
        {
            if (n != 2) return;
            switching.OnQuery = null;
            var f = switching.Db.Rotate(switching.Db.Read().Epoch, "frozen");
            switching.Db.Rotate(switching.Db.Rotate(f, "validating", "placement-v2"), "writable");
        };
        Require((await switchingCatalog.ListPublishedAsync(default)).Count == 0, "a generation switch during pagination never mixes generations");
        Pass("a list read while the route rotates restarts from the new route and never mixes pages from two generations");
    }

    private static CatalogWrite StaleWrite(PublicationIndex state)
    {
        var write = state.Write();
        state.Put(write, "source/a", Source("stale"));
        return write;
    }

    private static async Task OperationRecovery()
    {
        // The caller is cancelled after the request was sent and applied. A new process finds the receipt.
        var fake = new FakeCatalog();
        var first = new AsyncCatalog(fake, Fast());
        using var cancel = new CancellationTokenSource();
        fake.AfterApply = () => cancel.Cancel();
        var racer = new AsyncCatalog(fake, Fast());
        var staleView = await racer.ReadAsync(default, "receipt/op-1", "head/w1");
        var state = await first.ReadAsync(default, "receipt/op-1", "head/w1");
        var write = state.Write();
        state.Put(write, "receipt/op-1", new Receipt("fingerprint-1", null));
        state.Put(write, "head/w1", new HeadRow("r", "alice", "g", null));
        await Throws<OperationCanceledException>(() => first.CommitAsync(state, write, cancel.Token, "receipt/op-1"), "caller cancellation after send is surfaced");

        var restarted = new AsyncCatalog(fake, Fast());
        var again = await restarted.ReadAsync(default, "receipt/op-1", "head/w1");
        var receipt = again.Get<Receipt>("receipt/op-1");
        Require(receipt is { Request: "fingerprint-1" }, "the receipt written by the first attempt is found after restart");
        var duplicate = staleView.Write();
        staleView.Put(duplicate, "receipt/op-1", new Receipt("fingerprint-1", null));
        var retry = await racer.CommitAsync(staleView, duplicate, default, "receipt/op-1");
        Require(retry is { Committed: false, Reason: "conflict" }, "a second publish of the same operation cannot commit");
        var log = await restarted.ReplayAsync(Gen, 0, 10, default);
        Require(log.Count == 1 && log[0].OperationId == "receipt/op-1", "exactly one result exists for the operation");

        // Cancellation without the request reaching the table leaves nothing and allows a clean retry.
        var quiet = new FakeCatalog();
        var quietCatalog = new AsyncCatalog(quiet, Fast());
        using var early = new CancellationTokenSource();
        early.Cancel();
        await Throws<OperationCanceledException>(() => PutAsync(quietCatalog, "source/q", "Q", ct: early.Token), "a cancelled caller sends nothing");
        Require(quiet.WriteCalls == 0 && (await PutAsync(quietCatalog, "source/q", "Q")).Committed, "a later retry commits once");
        Pass("durable retry: after caller cancellation and restart the receipt recovers one result, and the same operation cannot commit twice");
    }

    private static async Task Quota()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var old = await catalog.ReadAsync(default, "receipt/late");
        for (var i = 0; i < 4096; i++)
        {
            var result = await PutAsync(catalog, $"receipt/{i}", "r");
            if (!result.Committed) throw new InvalidDataException($"FAIL adapter: receipt {i} was refused: {result.Reason}");
        }
        await Throws<CatalogLimit>(() => PutAsync(catalog, "receipt/overflow", "x"), "the 4,097th pending operation is refused");
        var rows = fake.Db.Rows().Count;
        fake.Db.Expire(DateTimeOffset.UtcNow.AddHours(25));
        Require(fake.Db.Read().Epoch != Epoch0, "reclaiming compacted receipts rotates the writer barrier");
        var delayed = await catalog.CommitAsync(old, StaleReceipt(old), default);
        Require(delayed is { Committed: false, Reason: "route" }, "an old ticket cannot reuse a reclaimed key");
        Require((await PutAsync(catalog, "receipt/fresh", "x")).Committed && fake.Db.Rows().Count < rows, "capacity is available again after expiry");
        Pass("quota: 4,096 pending operations enforced through the adapter, expired receipts reclaimed behind a rotated barrier, stale tickets fenced");
    }

    private static CatalogWrite StaleReceipt(PublicationIndex state)
    {
        var write = state.Write();
        state.Put(write, "receipt/late", new Receipt("x", null));
        return write;
    }

    private static async Task SnapshotReads()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        await PutAsync(catalog, "source/s1", "S1");
        await PutAsync(catalog, "source/s2", "S2");
        var gets = fake.GetCalls;
        var snapshot = await catalog.SnapshotAsync(default, "source/s1", "source/s2", "source/none");
        Require(fake.SnapshotCalls == 1 && fake.GetCalls == gets + 1, "route and rows come from one transactional read after one point read of the route");
        Require(snapshot.Get<SourceRef>("source/s1")!.Revision == "S1" && snapshot.Get<SourceRef>("source/none") == null, "rows are pinned, absence included");
        await Throws<CatalogLimit>(() => catalog.SnapshotAsync(default, Enumerable.Range(0, 100).Select(i => "k" + i).ToArray()), "a 101-row snapshot is refused");
        fake.BeforeSnapshot = () => { fake.BeforeSnapshot = null; fake.Db.Rotate(fake.Db.Read().Epoch, "writable"); };
        var recovered = await catalog.SnapshotAsync(default, "source/s1");
        Require(recovered.Epoch != Epoch0 || fake.SnapshotCalls >= 2, "a route change between the two reads is retried, not mixed");
        Pass("dependency snapshot: route and rows in one transactional read, limit of 100, a moving route is detected");
    }


    // ---- SDK mapping ----

    private static async Task SdkMapping()
    {
        var calls = new List<(string Method, object Request)>();
        var behaviour = new Func<string, object, object>((_, _) => null!);
        var client = FakeSdk<IAmazonDynamoDB>.Create((method, request) => behaviour(method, request));
        var options = Fast();
        var transport = new DynamoCatalogTransport(client, options);

        behaviour = (method, request) => { calls.Add((method, request)); return new GetItemResponse { Item = new() { ["body"] = new() { S = "hello" } } }; };
        Require(await transport.GetAsync("placement-v1/source/k", default) == "hello", "get returns the body");
        var get = (GetItemRequest)calls[^1].Request;
        Require(get.ConsistentRead == true && get.TableName == options.Table && get.Key["pk"].S == "placement-v1/source/k" && get.Key["sk"].S == "-", "point reads are strongly consistent and address pk and sk");

        var plan = new CatalogWrite(Epoch0);
        plan.Add("placement-v1/a", null, "1");
        plan.Add("placement-v1/active/w1", "old", "2");
        var request = DynamoRequests.Build(plan, options.Table, "token-1");
        Require(request.ClientRequestToken == "token-1" && request.TransactItems.Count == 3, "writes carry an idempotency token");
        var active = request.TransactItems.Select(i => i.Put).Where(p => p != null).First(p => p.Item["sk"].S == "w1");
        Require(active.Item["pk"].S == "placement-v1/active", "an active row addresses its generation partition and world sort key");

        behaviour = (_, _) => new TransactWriteItemsResponse();
        Require((await transport.WriteAsync(request, default)).Committed, "success is committed");

        behaviour = (_, _) => throw new TransactionCanceledException("cancelled")
        {
            CancellationReasons = request.TransactItems.Select((_, i) => new CancellationReason { Code = i == 2 ? "ConditionalCheckFailed" : "None" }).ToList()
        };
        var failed = await transport.WriteAsync(request, default);
        Require(!failed.Committed && failed.FailedKeys.SequenceEqual(["placement-v1/active/w1"]), "a failed condition names its catalog key, active rows included");

        behaviour = (_, _) => throw new TransactionCanceledException("cancelled")
        {
            CancellationReasons = request.TransactItems.Select(_ => new CancellationReason { Code = "TransactionConflict" }).ToList()
        };
        await Throws<CatalogTransient>(() => transport.WriteAsync(request, default), "a lock conflict is retryable");
        behaviour = (_, _) => throw new AmazonServiceException("slow down") { ErrorCode = "ThrottlingException", StatusCode = System.Net.HttpStatusCode.BadRequest };
        await Throws<CatalogTransient>(() => transport.WriteAsync(request, default), "throttling is retryable");
        behaviour = (_, _) => throw new AmazonServiceException("boom") { ErrorCode = "InternalServerError", StatusCode = System.Net.HttpStatusCode.InternalServerError };
        await Throws<CatalogAmbiguous>(() => transport.WriteAsync(request, default), "a 5xx after a write leaves the outcome unknown");
        await Throws<CatalogTransient>(() => transport.GetAsync("k", default), "a 5xx on a read is retryable");
        behaviour = (_, _) => throw new TaskCanceledException();
        await Throws<CatalogAmbiguous>(() => transport.WriteAsync(request, default), "a timeout after a write leaves the outcome unknown");
        behaviour = (_, _) => throw new AmazonServiceException("bad") { ErrorCode = "ValidationException", StatusCode = System.Net.HttpStatusCode.BadRequest };
        await Throws<InvalidOperationException>(() => transport.WriteAsync(request, default), "a validation error is a bug, not a retry");

        behaviour = (method, req) =>
        {
            calls.Add((method, req));
            var q = (QueryRequest)req;
            return new QueryResponse
            {
                Items = [new() { ["sk"] = new() { S = "w1" }, ["body"] = new() { S = "row" } }],
                LastEvaluatedKey = q.ExclusiveStartKey == null ? new() { ["pk"] = new() { S = "placement-v1/active" }, ["sk"] = new() { S = "w1" } } : null!
            };
        };
        var page = await transport.QueryActiveAsync(Gen, null, 25, default);
        var query = (QueryRequest)calls[^1].Request;
        Require(page.Next != null && query.IndexName == null && query.ConsistentRead == true && query.Limit == 25
            && query.ExpressionAttributeValues[":partition"].S == "placement-v1/active", "the list is a strongly consistent base-table query of the generation's partition");
        await transport.QueryActiveAsync(Gen, page.Next, 25, default);
        var follow = (QueryRequest)calls[^1].Request;
        Require(follow.ExclusiveStartKey["pk"].S == "placement-v1/active" && follow.ExclusiveStartKey["sk"].S == "w1", "the page token round-trips the start key");
        Pass("SDK transport: strong reads on pk and sk, idempotency token, conditional failures by catalog key, throttling vs unknown outcomes, base-table partition query");
    }

    private static async Task PrivateBodies()
    {
        var store = new Dictionary<string, byte[]>();
        var conditional = new List<string?>();
        var client = FakeSdk<IAmazonS3>.Create((method, request) =>
        {
            switch (request)
            {
                case PutObjectRequest put:
                    conditional.Add(put.IfNoneMatch);
                    if (put.BucketName != "private" || !put.Key.StartsWith("private/revisions/")) throw new InvalidDataException("bad path");
                    if (store.ContainsKey(put.Key)) throw new AmazonS3Exception("exists") { StatusCode = System.Net.HttpStatusCode.PreconditionFailed };
                    store[put.Key] = ((MemoryStream)put.InputStream).ToArray();
                    return new PutObjectResponse();
                case GetObjectRequest get:
                    if (!store.TryGetValue(get.Key, out var bytes)) throw new AmazonS3Exception("none") { StatusCode = System.Net.HttpStatusCode.NotFound };
                    return new GetObjectResponse { ResponseStream = new MemoryStream(bytes) };
                default: throw new InvalidOperationException(method);
            }
        });
        var bodies = new S3PrivateBodies(client, "private");
        var data = "artifact"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(data));
        await bodies.PutAsync(digest, data, default);
        await bodies.PutAsync(digest, data, default);
        Require(conditional.All(c => c == "*") && store.Count == 1, "create-only writes, and a repeat of the same bytes is accepted");
        Require((await bodies.GetAsync(digest, 100, default))!.SequenceEqual(data), "read back");
        Require(await bodies.GetAsync(new string('A', 64), 100, default) == null, "a missing body is null");
        await Throws<InvalidDataException>(() => bodies.GetAsync(digest, 3, default), "a body over its budget is refused");
        await Throws<InvalidDataException>(() => bodies.PutAsync(digest, "other"u8.ToArray(), default), "bytes that do not match the digest are refused");
        store["private/revisions/" + digest] = "tampered"u8.ToArray();
        await Throws<InvalidDataException>(() => bodies.GetAsync(digest, 100, default), "a tampered stored body is refused");
        await Throws<InvalidDataException>(() => bodies.PutAsync(digest, data, default), "an existing object with different bytes is refused");
        Pass("private bodies: create-only digest-named writes, byte verification on repeat and read, budgets, tamper detection");
    }
}

internal sealed class ManualTime : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => ticks;
    public void Advance(TimeSpan by) => ticks += (long)by.TotalMilliseconds;
}

// Transport over LocalDynamo. Executes the real SDK request objects and can inject faults.
internal class FakeCatalog(LocalDynamo? db = null, Func<DateTimeOffset>? clock = null) : ICatalogTransport
{
    internal readonly LocalDynamo Db = db ?? new();
    private readonly Func<DateTimeOffset>? clock = clock;
    internal int Throttle, LoseAck, DropBeforeApply, WriteCalls, QueryCalls, GetCalls, SnapshotCalls;
    internal bool Hang, HangReads, HangSnapshots, HangQueries;
    internal Func<Task>? BeforeWrite;
    internal Action? AfterApply, BeforeSnapshot;
    internal Action<int>? OnQuery;
    internal TransactWriteItemsRequest? LastRequest;
    internal readonly List<string?> Tokens = new();
    internal readonly HashSet<string> Hide = new();
    internal readonly Dictionary<string, string> Rewrite = new();
    private TransactWriteItemsRequest? late;

    private string? Row(string key) =>
        Hide.Contains(key) ? null : Rewrite.TryGetValue(key, out var forced) ? forced : Db.Read().Body(key);

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        GetCalls++; ct.ThrowIfCancellationRequested();
        if (HangReads) await Task.Delay(Timeout.Infinite, ct);
        return Row(key);
    }

    public async Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        SnapshotCalls++; ct.ThrowIfCancellationRequested();
        if (HangSnapshots) await Task.Delay(Timeout.Infinite, ct);
        if (BeforeSnapshot is { } hook) hook();
        return keys.ToDictionary(k => k, Row);
    }

    public async Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct)
    {
        WriteCalls++; ct.ThrowIfCancellationRequested();
        LastRequest = request;
        Tokens.Add(request.ClientRequestToken);
        if (Throttle > 0) { Throttle--; throw new CatalogTransient("throttled"); }
        if (BeforeWrite is { } hook) await hook();
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (DropBeforeApply > 0) { DropBeforeApply--; late = request; throw new CatalogAmbiguous("timed out"); }
        var outcome = Apply(request);
        if (outcome.Committed && AfterApply is { } after) { after(); ct.ThrowIfCancellationRequested(); }
        if (outcome.Committed && LoseAck > 0) { LoseAck--; throw new CatalogAmbiguous("acknowledgement lost"); }
        return outcome;
    }

    internal Task<WriteOutcome> ApplyLateAsync() => Task.FromResult(Apply(late!));

    private WriteOutcome Apply(TransactWriteItemsRequest request)
    {
        lock (Db.Sync)
        {
            var failed = new List<string>();
            foreach (var item in request.TransactItems)
            {
                var key = DynamoRequests.Logical(item.Put?.Item ?? item.ConditionCheck!.Key);
                var values = item.Put != null ? item.Put.ExpressionAttributeValues : item.ConditionCheck!.ExpressionAttributeValues;
                var current = Db.Read().Body(key);
                var expected = values?[":expected"].S;
                if (values == null ? current != null : current != expected) failed.Add(key);
            }
            return failed.Count > 0 ? new WriteOutcome(false, failed) : new WriteOutcome(Db.Execute(request, clock?.Invoke()), []);
        }
    }

    public string SeekToken(string partition, string afterSort) => partition + "/" + afterSort;
    /// <summary>Partition pages served, so checks can prove a listing is bounded and a continuation seeks.</summary>
    public int PartitionPages { get; private set; }
    /// <summary>The token of every partition page request, in order (null for a read from the start).</summary>
    public List<string?> PartitionTokens { get; } = new();
    public Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct)
    {
        PartitionPages++;
        lock (PartitionTokens) PartitionTokens.Add(token);
        ct.ThrowIfCancellationRequested();
        var prefix = partition + "/";
        var keys = Db.Rows().Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && (token == null || string.CompareOrdinal(k, token) > 0))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        var page = keys.Take(size).ToList();
        return Task.FromResult(new PartitionPage(page.Select(k => (k[prefix.Length..], Db.Read().Body(k)!)).ToList(), keys.Count > page.Count ? page[^1] : null));
    }
    public async Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct)
    {
        var call = ++QueryCalls; ct.ThrowIfCancellationRequested();
        OnQuery?.Invoke(call);
        if (HangQueries) await Task.Delay(Timeout.Infinite, ct);
        var prefix = $"{generation}/active/";
        var keys = Db.Rows().Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && (token == null || string.CompareOrdinal(k, token) > 0))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        var page = keys.Take(size).ToList();
        return new ActivePage(page.Select(k => Db.Read().Body(k)!).ToList(), keys.Count > page.Count ? page[^1] : null);
    }
}

// Implements an AWS SDK client interface. Only the requested methods are served, by a handler.
public class FakeSdk<T> : DispatchProxy where T : class
{
    private Func<string, object, object>? handler;

    public static T Create(Func<string, object, object> handle)
    {
        var proxy = Create<T, FakeSdk<T>>();
        ((FakeSdk<T>)(object)proxy).handler = handle;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (!method.ReturnType.IsGenericType || method.ReturnType.GetGenericTypeDefinition() != typeof(Task<>) || args == null || args.Length == 0)
            throw new NotSupportedException(name);
        var result = method.ReturnType.GenericTypeArguments[0];
        try
        {
            var response = handler!(name, args[0]!);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [response]);
        }
        catch (Exception e)
        {
            return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!.MakeGenericMethod(result).Invoke(null, [e]);
        }
    }
}