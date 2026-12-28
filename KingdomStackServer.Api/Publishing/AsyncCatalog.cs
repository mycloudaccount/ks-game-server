using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KingdomStackServer.Api.Publishing;

// #155 disabled adapter. Not registered by ordinary startup and not reachable from configuration.

/// <summary>The routing row: "{generation}/{epoch}/{mode}". Anything else fails closed.</summary>
internal sealed record Route(string Generation, long Epoch, string Mode, string Raw)
{
    internal bool Writable => Mode == "writable";

    internal static Route Parse(string raw)
    {
        var parts = raw.Split('/');
        if (parts.Length != 3 || parts[0].Length == 0 || !long.TryParse(parts[1], out var epoch) || epoch < 0
            || parts[2] is not ("frozen" or "validating" or "writable"))
            throw new InvalidDataException("Unknown routing state.");
        return new Route(parts[0], epoch, parts[2], raw);
    }
}

/// <summary>Every committed mutation, in order, including tombstones. Keys are catalog keys without the generation prefix.</summary>
internal sealed record ChangeOp(string Key, string After);
/// <param name="OperationId">The caller's stable operation. An abort records "{id}:abort".</param>
internal sealed record ChangeEntry(long Seq, string Epoch, string OperationId, bool Aborted, IReadOnlyList<ChangeOp> Ops);

internal sealed record CatalogResult(bool Committed, string? Reason, long Seq);

internal sealed class CatalogOptions
{
    public string Table { get; init; } = "placement";
    /// <summary>Whole-request budget, counted from the request's first read, inside the 30 second Lambda timeout.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>Extra budget for resolving an unknown outcome. Deadline + this stays under 30 seconds.</summary>
    public TimeSpan ResolveDeadline { get; init; } = TimeSpan.FromSeconds(3);
    public int Attempts { get; init; } = 3;
    public int Contention { get; init; } = 4;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(40);
    public Func<double> Jitter { get; init; } = Random.Shared.NextDouble;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public int ActivePageSize { get; init; } = 50;
    public int MaxActivePages { get; init; } = 200;
}

/// <summary>
/// Shared asynchronous access to the placement catalog. Every catalog row except the routing row lives under the
/// generation named by the pinned route, so an old generation can never leak into a new one. Every mutation is one
/// transaction that checks the route, the caller's conditions and a per-generation sequence row, mirrors head changes
/// into the generation's active partition and appends a replayable change entry. A transaction that cannot be proven
/// committed is closed by racing an abort for the same sequence slot. There is no fallback to legacy writes.
/// </summary>
internal sealed class AsyncCatalog(ICatalogTransport transport, CatalogOptions options)
{
    internal const string SeqKey = "seq";
    internal static string ChangeKey(long seq) => $"change/{seq:D12}";
    /// <summary>The stored row for a catalog key in a generation. The routing row is global.</summary>
    internal static string Phys(string generation, string key) => key == CatalogWrite.Epoch ? key : $"{generation}/{key}";

    /// <summary>Strongly reads the routing row, pins it for this request, then pins the requested rows.</summary>
    internal async Task<PublicationIndex> ReadAsync(CancellationToken ct, params string[] keys)
    {
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            var raw = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token)
                ?? throw new InvalidDataException("Routing row missing.");
            var index = Index(Route.Parse(raw), started);
            await index.PreloadAsync(keys, scope.Token);
            return index;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    /// <summary>One transactional read of the route and up to 99 rows, so the rows are a consistent snapshot.</summary>
    internal async Task<PublicationIndex> SnapshotAsync(CancellationToken ct, params string[] keys)
    {
        var rowCount = keys.Count(k => k != CatalogWrite.Epoch);
        if (rowCount > 99) throw new CatalogLimit($"A snapshot reads {rowCount + 1} rows. The limit is 100.");
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            // The route is part of the same transaction, but its generation decides the other keys. Read it first
            // as a point, then snapshot route and rows together and require that the route did not move.
            for (var round = 0; round < options.Contention; round++)
            {
                var first = Route.Parse(await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token)
                    ?? throw new InvalidDataException("Routing row missing."));
                var all = new List<string> { CatalogWrite.Epoch };
                // Callers may list the routing row themselves; it is read once.
                all.AddRange(keys.Where(k => k != CatalogWrite.Epoch).Select(k => Phys(first.Generation, k)).Distinct(StringComparer.Ordinal));
                var rows = await Retry(t => transport.SnapshotAsync(all, t), scope.Token);
                var raw = rows.GetValueOrDefault(CatalogWrite.Epoch) ?? throw new InvalidDataException("Routing row missing.");
                if (raw != first.Raw) continue;
                var index = Index(first, started);
                foreach (var key in keys) index.Pin(key, rows.GetValueOrDefault(Phys(first.Generation, key)));
                return index;
            }
            throw new CatalogTransient("The route kept changing during the snapshot.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    private PublicationIndex Index(Route route, long started)
    {
        var index = new PublicationIndex(async (key, ct) =>
        {
            if (key == CatalogWrite.Epoch) return route.Raw;
            using var scope = Scope(ct, started);
            try { return await Retry(t => transport.GetAsync(Phys(route.Generation, key), t), scope.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new CatalogTransient("The request deadline was exceeded.");
            }
        })
        { Started = started };
        index.Pin(CatalogWrite.Epoch, route.Raw);
        return index;
    }

    /// <summary>A linked token that ends when the request's whole budget is spent.</summary>
    private CancellationTokenSource Scope(CancellationToken ct, long started)
    {
        var remaining = options.Deadline - options.Time.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero) throw new CatalogTransient("The request deadline was exhausted.");
        var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scope.CancelAfter(remaining);
        return scope;
    }

    /// <summary>
    /// Checks the serialized request limits with every extra row included (sequence, change entry, active
    /// mirror, key and sort attributes). Call before staging any bodies.
    /// </summary>
    internal void Admit(PublicationIndex state, CatalogWrite write)
    {
        var route = Route.Parse(state.Epoch);
        var (plan, entry) = Extend(write, route, 999_999_999_998, "admit");
        DynamoRequests.Build(plan, options.Table, Token(plan, entry));
    }

    private static (CatalogWrite Plan, ChangeEntry Entry) Extend(CatalogWrite write, Route route, long? seq, string operationId)
    {
        var epoch = write.Actions.First(a => a.Key == CatalogWrite.Epoch).Expected!;
        var plan = new CatalogWrite(epoch);
        var ops = new List<ChangeOp>();
        foreach (var action in write.Actions)
        {
            if (action.Key == CatalogWrite.Epoch) continue;
            plan.Add(Phys(route.Generation, action.Key), action.Expected, action.Replacement);
            if (action.Replacement == null) continue;
            ops.Add(new ChangeOp(action.Key, action.Replacement));
            // The active partition mirrors the head row exactly, in the same transaction.
            if (action.Key.StartsWith("head/", StringComparison.Ordinal))
                plan.Add(Phys(route.Generation, "active/" + action.Key["head/".Length..]), action.Expected, action.Replacement);
        }
        var next = (seq ?? 0) + 1;
        var entry = new ChangeEntry(next, epoch, operationId, false, ops);
        plan.Add(Phys(route.Generation, SeqKey), seq?.ToString(), next.ToString());
        plan.Add(Phys(route.Generation, ChangeKey(next)), null, JsonSerializer.Serialize(entry));
        return (plan, entry);
    }

    // The SDK idempotency token. Identical request bytes give an identical token; a rebuilt request does not.
    private static string Token(CatalogWrite plan, ChangeEntry entry)
    {
        var text = new StringBuilder();
        foreach (var a in plan.Actions.OrderBy(a => a.Key, StringComparer.Ordinal))
            text.Append(a.Key).Append('\u001f').Append(a.Expected).Append('\u001f').Append(a.Replacement).Append('\u001e');
        text.Append(entry.OperationId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    /// <summary>
    /// Commits atomically against the pinned route. Returns false (never throws) for a lost condition or a
    /// changed route. Throws IOException when the outcome could not be established.
    /// <paramref name="operationId"/> is the caller's stable operation (for example the receipt key). It is stored in
    /// the change entry so a retry that finds its receipt, or the same request, recovers one result.
    /// </summary>
    internal async Task<CatalogResult> CommitAsync(PublicationIndex state, CatalogWrite write, CancellationToken ct, string? operationId = null)
    {
        var route = Route.Parse(state.Epoch);
        if (!route.Writable) return new CatalogResult(false, "route", 0);
        if (write.Actions.First(a => a.Key == CatalogWrite.Epoch).Expected != state.Epoch) return new CatalogResult(false, "route", 0);
        operationId ??= Guid.NewGuid().ToString("D");
        using var deadline = Scope(ct, state.Started);

        for (var round = 0; round < options.Contention; round++)
        {
            long? seq = await ReadSeqAsync(route.Generation, deadline.Token, ct);
            var (plan, entry) = Extend(write, route, seq, operationId);
            var request = DynamoRequests.Build(plan, options.Table, Token(plan, entry));
            WriteOutcome outcome;
            try
            {
                outcome = await SendAsync(request, deadline.Token);
            }
            catch (Exception e) when (e is CatalogAmbiguous || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return await ResolveAsync(route, seq, entry, ct);
            }
            if (outcome.Committed) return new CatalogResult(true, null, entry.Seq);
            if (outcome.FailedKeys.Contains(CatalogWrite.Epoch)) return new CatalogResult(false, "route", 0);
            var log = new HashSet<string> { Phys(route.Generation, SeqKey), Phys(route.Generation, ChangeKey(entry.Seq)) };
            if (outcome.FailedKeys.Count > 0 && outcome.FailedKeys.All(log.Contains)) continue;
            return new CatalogResult(false, "conflict", 0);
        }
        return new CatalogResult(false, "contention", 0);
    }

    private async Task<long?> ReadSeqAsync(string generation, CancellationToken token, CancellationToken ct)
    {
        try
        {
            var body = await Retry(t => transport.GetAsync(Phys(generation, SeqKey), t), token);
            return body == null ? null : long.TryParse(body, out var n) && n >= 0 ? n : throw new InvalidDataException("Bad sequence row.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded before anything was sent.");
        }
    }

    private async Task<WriteOutcome> SendAsync(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await transport.WriteAsync(request, ct); }
            catch (CatalogTransient) when (attempt < options.Attempts) { await DelayAsync(attempt, ct); }
        }
    }

    // The outcome is unknown. Race an abort for the same sequence slot: whichever transaction commits first owns the
    // slot, and the other can never apply. The slot's entry then says which one won.
    private async Task<CatalogResult> ResolveAsync(Route route, long? seq, ChangeEntry original, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.ResolveDeadline);
        var aborted = new ChangeEntry(original.Seq, original.Epoch, original.OperationId + ":abort", true, []);
        var abort = new CatalogWrite(original.Epoch);
        abort.Add(Phys(route.Generation, SeqKey), seq?.ToString(), original.Seq.ToString());
        abort.Add(Phys(route.Generation, ChangeKey(original.Seq)), null, JsonSerializer.Serialize(aborted));
        WriteOutcome? outcome = null;
        try
        {
            outcome = await SendAsync(DynamoRequests.Build(abort, options.Table, Token(abort, aborted)), cts.Token);
            if (outcome.Committed) return new CatalogResult(false, "aborted", 0);
        }
        catch (Exception e) when (e is CatalogAmbiguous or CatalogTransient or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Fall through. The slot tells us what happened, if anything did.
        }
        string? body;
        try { body = await Retry(t => transport.GetAsync(Phys(route.Generation, ChangeKey(original.Seq)), t), cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogAmbiguous("The commit outcome could not be established before the deadline.");
        }
        if (body == null)
        {
            if (outcome?.FailedKeys.Contains(CatalogWrite.Epoch) == true) return new CatalogResult(false, "route", 0);
            throw new CatalogAmbiguous("The commit outcome could not be established.");
        }
        return body == JsonSerializer.Serialize(original) ? new CatalogResult(true, null, original.Seq) : new CatalogResult(false, "lost-race", 0);
    }

    /// <summary>Ordered replay of committed changes after a sequence number. Refuses gaps and duplicates.</summary>
    internal async Task<IReadOnlyList<ChangeEntry>> ReplayAsync(string generation, long after, int max, CancellationToken ct)
    {
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            var head = await ReadSeqAsync(generation, scope.Token, ct) ?? 0;
            if (after < 0 || after > head) throw new InvalidDataException("Replay cursor is outside the log.");
            var result = new List<ChangeEntry>();
            var next = after + 1;
            while (next <= head && result.Count < max)
            {
                var count = (int)Math.Min(Math.Min(99, head - next + 1), max - result.Count);
                var keys = Enumerable.Range(0, count).Select(i => Phys(generation, ChangeKey(next + i))).ToList();
                var rows = await Retry(t => transport.SnapshotAsync(keys, t), scope.Token);
                foreach (var key in keys)
                {
                    var body = rows.GetValueOrDefault(key) ?? throw new InvalidDataException($"Gap in the change log at {next}.");
                    var entry = JsonSerializer.Deserialize<ChangeEntry>(body) ?? throw new InvalidDataException("Unreadable change entry.");
                    if (entry.Seq != next || Phys(generation, ChangeKey(entry.Seq)) != key)
                        throw new InvalidDataException($"Out-of-order or duplicate sequence at {next}.");
                    result.Add(entry);
                    next++;
                }
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    /// <summary>
    /// Active worlds of the current generation, newest first, from its strongly consistent base-table partition.
    /// The route is re-read after the last page. If it moved, the list is read again from the start.
    /// </summary>
    internal async Task<IReadOnlyList<PublishedWorld>> ListPublishedAsync(CancellationToken ct)
    {
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            for (var round = 0; round < options.Contention; round++)
            {
                var raw = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token) ?? throw new InvalidDataException("Routing row missing.");
                var route = Route.Parse(raw);
                var worlds = new List<PublishedWorld>();
                string? token = null;
                var pages = 0;
                do
                {
                    if (++pages > options.MaxActivePages) throw new InvalidDataException("The active list exceeded its page bound.");
                    var current = token;
                    var page = await Retry(t => transport.QueryActiveAsync(route.Generation, current, options.ActivePageSize, t), scope.Token);
                    foreach (var body in page.Bodies)
                        if (JsonSerializer.Deserialize<HeadRow>(body)?.Active is { } active) worlds.Add(active);
                    token = page.Next;
                }
                while (token != null);
                var after = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token);
                if (after == raw) return worlds.OrderByDescending(w => w.PublishedAt).ThenBy(w => w.WorldId, StringComparer.Ordinal).ToList();
            }
            throw new CatalogTransient("The route kept changing while the list was read.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    /// <summary>
    /// Every row of a logical partition (for example "listing/{owner id}") in the pinned generation, as (sort key, body)
    /// in sort order. Strongly consistent; the route is re-read after the last page and the read restarts if it moved.
    /// </summary>
    internal async Task<IReadOnlyList<(string Sort, string Body)>> ListPartitionAsync(string partition, CancellationToken ct)
    {
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            for (var round = 0; round < options.Contention; round++)
            {
                var raw = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token) ?? throw new InvalidDataException("Routing row missing.");
                var route = Route.Parse(raw);
                var rows = new List<(string, string)>();
                string? token = null;
                var pages = 0;
                do
                {
                    if (++pages > options.MaxActivePages)
                        throw new CatalogLimit($"The listing has more than {options.MaxActivePages * options.ActivePageSize} rows; it is not read past that bound.");
                    var current = token;
                    var page = await Retry(t => transport.QueryPartitionAsync(Phys(route.Generation, partition), current, options.ActivePageSize, t), scope.Token);
                    rows.AddRange(page.Rows);
                    token = page.Next;
                }
                while (token != null);
                if (await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token) == raw) return rows;
            }
            throw new CatalogTransient("The route kept changing while the partition was read.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    /// <summary>
    /// Pages of a logical partition starting just after <paramref name="afterSort"/> (a seek, not a rescan), in sort order,
    /// until <paramref name="enough"/> says the rows read so far suffice or <paramref name="maxPages"/> pages were read.
    /// Strongly consistent per page; the route is re-read after the last page and the read restarts if it moved. Returns
    /// the rows and whether the partition has rows after the last one returned.
    /// </summary>
    internal async Task<(IReadOnlyList<(string Sort, string Body)> Rows, bool More, int Pages)> PagePartitionAsync(
        string partition, string? afterSort, int maxPages, Func<IReadOnlyList<(string Sort, string Body)>, bool> enough, CancellationToken ct)
    {
        var started = options.Time.GetTimestamp();
        using var scope = Scope(ct, started);
        try
        {
            for (var round = 0; round < options.Contention; round++)
            {
                var raw = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token) ?? throw new InvalidDataException("Routing row missing.");
                var route = Route.Parse(raw);
                var phys = Phys(route.Generation, partition);
                var rows = new List<(string, string)>();
                var token = afterSort is null ? null : transport.SeekToken(phys, afterSort);
                var pages = 0;
                do
                {
                    pages++;
                    var current = token;
                    var page = await Retry(t => transport.QueryPartitionAsync(phys, current, options.ActivePageSize, t), scope.Token);
                    rows.AddRange(page.Rows);
                    token = page.Next;
                }
                while (token != null && pages < maxPages && !enough(rows));
                if (await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), scope.Token) == raw) return (rows, token != null, pages);
            }
            throw new CatalogTransient("The route kept changing while the partition was read.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogTransient("The request deadline was exceeded.");
        }
    }

    // Reads are idempotent, so a transient failure or an unknown outcome is simply retried within the budget.
    private async Task<T> Retry<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await call(ct); }
            catch (Exception e) when (e is CatalogTransient or CatalogAmbiguous && attempt < options.Attempts)
            {
                await DelayAsync(attempt, ct);
            }
        }
    }

    private Task DelayAsync(int attempt, CancellationToken ct)
    {
        var scale = Math.Pow(2, attempt - 1) * (0.5 + options.Jitter());
        return Task.Delay(TimeSpan.FromMilliseconds(options.BaseDelay.TotalMilliseconds * scale), options.Time, ct);
    }
}
