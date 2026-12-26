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

    internal static async Task Run()
    {
        await Routing();
        await TwoHosts();
        await ThrottlingAndLostAck();
        await NeverAppliedWrite();
        await Contention();
        await RouteRotatesMidCommit();
        await Limits();
        await Deadline();
        await Replay();
        await ActiveList();
        await SdkMapping();
        await PrivateBodies();
        Console.WriteLine($"ADAPTER ALL PASS ({passed})");
    }

    private static CatalogOptions Fast(TimeSpan? deadline = null) => new()
    {
        Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Jitter = () => 0.5,
        Deadline = deadline ?? TimeSpan.FromSeconds(10), ResolveDeadline = deadline ?? TimeSpan.FromSeconds(5),
    };

    private static SourceRef Source(string tag) => new(tag, null);

    private static async Task<CatalogResult> PutAsync(AsyncCatalog catalog, string key, string tag, PublicationIndex? state = null)
    {
        state ??= await catalog.ReadAsync(default, key);
        var write = state.Write();
        state.Put(write, key, Source(tag));
        return await catalog.CommitAsync(state, write, default);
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
        var stale = await PutAsyncFrozen(catalog, before);
        Require(stale is { Committed: false, Reason: "route" } && fake.Db.Read().Body("source/a") == null, "a plan made before the freeze is fenced by the route check");

        var odd = new FakeCatalog { Rewrite = { [CatalogWrite.Epoch] = "placement-v1/x/oops" } };
        try { await new AsyncCatalog(odd, Fast()).ReadAsync(default); throw new InvalidOperationException("FAIL"); }
        catch (InvalidDataException) { }
        var missing = new FakeCatalog { Hide = { CatalogWrite.Epoch } };
        try { await new AsyncCatalog(missing, Fast()).ReadAsync(default); throw new InvalidOperationException("FAIL"); }
        catch (InvalidDataException) { }
        Pass("route is read strongly and pinned; frozen state refuses writes, unknown or missing routing fails closed");
    }

    private static Task<CatalogResult> PutAsyncFrozen(AsyncCatalog catalog, PublicationIndex state)
    {
        var write = state.Write();
        write.Add("source/a", null, "x");
        return catalog.CommitAsync(state, write, default);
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
        var view = await a.ReadAsync(default, "source/a", "source/b", AsyncCatalog.SeqKey(Gen));
        Require(view.Get<SourceRef>("source/a")!.Revision == "A", "source row belongs to host A");
        Require(view.Get<SourceRef>("source/b") == null, "no partial visibility of host B's second row");
        Require(view.Body(AsyncCatalog.SeqKey(Gen)) == "1", "only one sequence slot was used");
        Pass("two hosts sharing only the transport: stale write conflicts atomically, no partial rows, one ordered slot");
    }

    private static async Task ThrottlingAndLostAck()
    {
        var fake = new FakeCatalog { Throttle = 2 };
        var catalog = new AsyncCatalog(fake, Fast());
        var done = await PutAsync(catalog, "source/t", "T");
        Require(done.Committed && fake.WriteCalls == 3, "two throttles then success within three attempts");

        fake = new FakeCatalog { Throttle = 3 };
        catalog = new AsyncCatalog(fake, Fast());
        try { await PutAsync(catalog, "source/t", "T"); throw new InvalidOperationException("FAIL"); }
        catch (CatalogTransient) { }
        Require(fake.WriteCalls == 3 && fake.Db.Read().Body("source/t") == null, "the third throttle ends the attempts with nothing written");

        fake = new FakeCatalog { LoseAck = 1 };
        catalog = new AsyncCatalog(fake, Fast());
        var lost = await PutAsync(catalog, "source/l", "L");
        var view = await catalog.ReadAsync(default, "source/l", AsyncCatalog.SeqKey(Gen));
        Require(lost is { Committed: true, Seq: 1 } && view.Body(AsyncCatalog.SeqKey(Gen)) == "1", "a lost acknowledgement resolves to committed exactly once");
        Require(fake.Db.Read().Body(AsyncCatalog.ChangeKey(Gen, 2)) == null, "no duplicate or abort entry was added");
        Pass("throttling is bounded to three attempts; a lost acknowledgement resolves from the sequence slot without duplicating");
    }

    private static async Task NeverAppliedWrite()
    {
        var fake = new FakeCatalog { DropBeforeApply = 1 };
        var catalog = new AsyncCatalog(fake, Fast());
        var result = await PutAsync(catalog, "source/n", "N");
        Require(result is { Committed: false, Reason: "aborted" }, "an unconfirmed write is closed by an abort");
        var outcome = await fake.ApplyLateAsync();
        Require(!outcome.Committed && fake.Db.Read().Body("source/n") == null, "the delayed original cannot apply after the abort");
        var entries = await catalog.ReplayAsync(Gen, 0, 10, default);
        Require(entries is [{ Seq: 1, Aborted: true, Ops.Count: 0 }], "the abort is recorded in the ordered log");
        var retry = await PutAsync(catalog, "source/n", "N2");
        Require(retry is { Committed: true, Seq: 2 }, "a retry commits in the next slot");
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
        var result = await PutAsync(b, "source/b", "B", state);
        Require(result is { Committed: true, Seq: 2 }, "the sequence row is re-read and the write retried");
        var entries = await a.ReplayAsync(Gen, 0, 10, default);
        Require(entries.Select(e => e.Seq).SequenceEqual([1, 2]) && entries[0].Ops[0].Key == "source/z" && entries[1].Ops[0].Key == "source/b", "ordered log has both writers once");
        Pass("log contention re-reads the sequence row and retries, without duplicating or reordering changes");
    }

    private static async Task RouteRotatesMidCommit()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var state = await catalog.ReadAsync(default, "source/r");
        fake.BeforeWrite = () => { fake.BeforeWrite = null; fake.Db.Rotate(Epoch0, "writable"); return Task.CompletedTask; };
        var result = await PutAsync(catalog, "source/r", "R", state);
        Require(result is { Committed: false, Reason: "route" } && fake.Db.Read().Body("source/r") == null, "a rotated route fences the paused writer");
        Pass("pausing before commit and rotating the route fences the old writer with no rows written");
    }

    private static async Task Limits()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(fake, Fast());
        var state = await catalog.ReadAsync(default);
        CatalogWrite Rows(int count, int size = 4)
        {
            var write = state.Write();
            for (var i = 0; i < count; i++) write.Add($"row-{i:000}", null, new string('x', size));
            return write;
        }
        AsyncCatalog.Admit(Rows(97));
        Refuses(() => AsyncCatalog.Admit(Rows(98)), "98 rows plus epoch, sequence and change rows is 101 actions");
        var calls = fake.WriteCalls;
        try { await catalog.CommitAsync(state, Rows(98), default); throw new InvalidOperationException("FAIL"); }
        catch (CatalogLimit) { }
        Require(fake.WriteCalls == calls, "an over-limit plan is refused before anything is sent");
        Require((await catalog.CommitAsync(state, Rows(97), default)).Committed, "97 rows is the largest plan that commits");
        Require(fake.LastRequest!.TransactItems.Count == 100, "the serialized request has exactly 100 actions");

        var big = state.Write();
        big.Add("source/big", null, new string('a', 409_500));
        big.Preflight();
        Refuses(() => AsyncCatalog.Admit(big), "a body that fits alone no longer fits once the change entry repeats it");
        Pass("limits include the sequence and change rows: 97 rows commit as 100 actions, 98 and the item-size boundary are refused before staging");
    }

    private static void Refuses(Action action, string why)
    {
        try { action(); }
        catch (CatalogLimit) { return; }
        throw new InvalidDataException("FAIL adapter: expected a limit refusal: " + why);
    }

    private static async Task Deadline()
    {
        var fake = new FakeCatalog { Hang = true };
        var catalog = new AsyncCatalog(fake, Fast(TimeSpan.FromMilliseconds(150)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { await PutAsync(catalog, "source/h", "H"); throw new InvalidOperationException("FAIL"); }
        catch (CatalogAmbiguous) { }
        Require(clock.Elapsed < TimeSpan.FromSeconds(3) && fake.Db.Read().Body("source/h") == null, "a hanging catalog ends inside the budget and reports an unknown outcome");
        Pass("a hung transport is cancelled at the deadline and surfaces an unknown outcome, never a legacy fallback");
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
        try { await catalog.ReplayAsync(Gen, 6, 10, default); throw new InvalidOperationException("FAIL"); } catch (InvalidDataException) { }

        fake.Hide.Add(AsyncCatalog.ChangeKey(Gen, 3));
        try { await catalog.ReplayAsync(Gen, 0, 100, default); throw new InvalidOperationException("FAIL"); } catch (InvalidDataException) { }
        fake.Hide.Clear();
        var four = fake.Db.Read().Body(AsyncCatalog.ChangeKey(Gen, 4))!;
        fake.Rewrite[AsyncCatalog.ChangeKey(Gen, 3)] = four;
        try { await catalog.ReplayAsync(Gen, 0, 100, default); throw new InvalidOperationException("FAIL"); } catch (InvalidDataException) { }
        Pass("ordered delta replay: complete, resumable, bounded; gaps, duplicates and cursors past the head are refused");
    }

    private static async Task ActiveList()
    {
        var fake = new FakeCatalog();
        var catalog = new AsyncCatalog(new FakeCatalogWithPage(fake, 2), new CatalogOptions
        {
            Table = LocalDynamo.TableName, ActivePageSize = 2, BaseDelay = TimeSpan.FromMilliseconds(1), Jitter = () => 0.5
        });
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
        await Head("w1", 1, true);
        await Head("w2", 3, true);
        await Head("w3", 2, true);
        var listed = await catalog.ListPublishedAsync(default);
        Require(listed.Select(w => w.WorldId).SequenceEqual(["w2", "w3", "w1"]) && fake.QueryCalls == 2, "newest first across two pages of two");
        var item = fake.LastRequest!.TransactItems.Select(i => i.Put).Where(p => p != null).First(p => p.Item["pk"].S == "head/w3");
        Require(item.Item["lpk"].S == "active" && item.Item["lsk"].S.EndsWith("#w3"), "an active head carries its index attributes in the same transaction");
        await Head("w2", 3, false);
        Require(fake.LastRequest!.TransactItems.Select(i => i.Put).Where(p => p != null).First(p => p.Item["pk"].S == "head/w2").Item.ContainsKey("lpk") == false, "a tombstoned head carries none");
        Require((await catalog.ListPublishedAsync(default)).Select(w => w.WorldId).SequenceEqual(["w3", "w1"]), "the tombstoned head leaves the list");
        Pass("active world list is a paged index query updated with the head transaction, never a scan");
    }

    // ---- SDK mapping ----

    private static async Task SdkMapping()
    {
        var calls = new List<(string Method, object Request)>();
        var behaviour = new Func<string, object, object>((method, request) => { calls.Add((method, request)); return null!; });
        var client = FakeSdk<IAmazonDynamoDB>.Create((method, request) => behaviour(method, request));
        var options = Fast();
        var transport = new DynamoCatalogTransport(client, options);

        behaviour = (method, request) => { calls.Add((method, request)); return new GetItemResponse { Item = new() { ["body"] = new() { S = "hello" } } }; };
        Require(await transport.GetAsync("k", default) == "hello", "get returns the body");
        var get = (GetItemRequest)calls[^1].Request;
        Require(get.ConsistentRead == true && get.TableName == options.Table && get.Key["pk"].S == "k", "point reads are strongly consistent on the configured table");

        var plan = new CatalogWrite(Epoch0);
        plan.Add("a", null, "1");
        plan.Add("b", "old", "2");
        var request = DynamoRequests.Build(plan, options.Table, "token-1");
        Require(request.ClientRequestToken == "token-1" && request.TransactItems.Count == 3, "writes carry an idempotency token");

        behaviour = (_, _) => new TransactWriteItemsResponse();
        Require((await transport.WriteAsync(request, default)).Committed, "success is committed");

        behaviour = (_, _) => throw new TransactionCanceledException("cancelled")
        {
            CancellationReasons = request.TransactItems.Select((_, i) => new CancellationReason { Code = i == 2 ? "ConditionalCheckFailed" : "None" }).ToList()
        };
        var failed = await transport.WriteAsync(request, default);
        Require(!failed.Committed && failed.FailedKeys.SequenceEqual(["b"]), "a failed condition names its key");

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
                Items = [new() { ["body"] = new() { S = "row" } }],
                LastEvaluatedKey = q.ExclusiveStartKey == null ? new() { ["pk"] = new() { S = "head/w1" }, ["lpk"] = new() { S = "active" }, ["lsk"] = new() { S = "s" } } : null!
            };
        };
        var page = await transport.QueryActiveAsync(null, 25, default);
        var query = (QueryRequest)calls[^1].Request;
        Require(page.Next != null && query.IndexName == DynamoRequests.ActiveIndex && query.ScanIndexForward == false && query.Limit == 25, "the list is an index query");
        await transport.QueryActiveAsync(page.Next, 25, default);
        var follow = (QueryRequest)calls[^1].Request;
        Require(follow.ExclusiveStartKey["pk"].S == "head/w1" && follow.ExclusiveStartKey["lsk"].S == "s", "the page token round-trips the start key");
        Pass("SDK transport: strong reads, idempotency token, conditional failures by key, throttling vs unknown outcomes, index query paging");
    }

    private static async Task Throws<T>(Func<Task> action, string why) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        catch (Exception other) { throw new InvalidDataException($"FAIL adapter: {why}: got {other.GetType().Name}"); }
        throw new InvalidDataException("FAIL adapter: " + why);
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

// Transport over LocalDynamo. Executes the real SDK request objects and can inject faults.
internal class FakeCatalog : ICatalogTransport
{
    internal readonly LocalDynamo Db = new();
    internal int Throttle, LoseAck, DropBeforeApply, WriteCalls, QueryCalls;
    internal bool Hang;
    internal Func<Task>? BeforeWrite;
    internal TransactWriteItemsRequest? LastRequest;
    internal readonly HashSet<string> Hide = new();
    internal readonly Dictionary<string, string> Rewrite = new();
    private TransactWriteItemsRequest? late;

    private string? Row(string key) =>
        Hide.Contains(key) ? null : Rewrite.TryGetValue(key, out var forced) ? forced : Db.Read().Body(key);

    public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Row(key));

    public Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(k => k, Row));

    public async Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct)
    {
        WriteCalls++;
        LastRequest = request;
        if (Throttle > 0) { Throttle--; throw new CatalogTransient("throttled"); }
        if (BeforeWrite is { } hook) await hook();
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (DropBeforeApply > 0) { DropBeforeApply--; late = request; throw new CatalogAmbiguous("timed out"); }
        var outcome = Apply(request);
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
                var key = (item.Put?.Item ?? item.ConditionCheck!.Key)["pk"].S;
                var values = item.Put != null ? item.Put.ExpressionAttributeValues : item.ConditionCheck!.ExpressionAttributeValues;
                var current = Db.Read().Body(key);
                var expected = values?[":expected"].S;
                if (values == null ? current != null : current != expected) failed.Add(key);
            }
            return failed.Count > 0 ? new WriteOutcome(false, failed) : new WriteOutcome(Db.Execute(request), []);
        }
    }

    public virtual Task<ActivePage> QueryActiveAsync(string? token, int size, CancellationToken ct)
    {
        QueryCalls++;
        var offset = token == null ? 0 : int.Parse(token);
        var all = Db.ListPublished();
        var page = all.Skip(offset).Take(size).Select(w => JsonSerializer.Serialize(new HeadRow("r", w.OwnerKey, w.GameId, w))).ToList();
        return Task.FromResult(new ActivePage(page, offset + size < all.Count ? (offset + size).ToString() : null));
    }
}

internal sealed class FakeCatalogWithPage(FakeCatalog inner, int pageSize) : ICatalogTransport
{
    public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);
    public Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct) => inner.SnapshotAsync(keys, ct);
    public Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct) => inner.WriteAsync(request, ct);
    public Task<ActivePage> QueryActiveAsync(string? token, int size, CancellationToken ct) => inner.QueryActiveAsync(token, Math.Min(size, pageSize), ct);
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
