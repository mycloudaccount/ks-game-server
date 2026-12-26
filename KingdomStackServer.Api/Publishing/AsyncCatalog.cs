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

/// <summary>Every committed mutation, in order, including tombstones. An aborted slot has no operations.</summary>
internal sealed record ChangeOp(string Key, string After);
internal sealed record ChangeEntry(long Seq, string Epoch, string CommitId, bool Aborted, IReadOnlyList<ChangeOp> Ops);

internal sealed record CatalogResult(bool Committed, string? Reason, long Seq);

internal sealed class CatalogOptions
{
    public string Table { get; init; } = "placement";
    /// <summary>Whole-request budget, inside the 30 second Lambda timeout.</summary>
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
/// Shared asynchronous access to the placement catalog. Every mutation is one transaction that checks the
/// pinned route, the caller's source and head conditions, and a per-generation sequence row, and appends a
/// replayable change entry. A transaction that cannot be proven committed is closed by racing an abort for the
/// same sequence slot, so it can never apply later. There is no fallback to legacy writes.
/// </summary>
internal sealed class AsyncCatalog(ICatalogTransport transport, CatalogOptions options)
{
    internal static string SeqKey(string generation) => $"seq/{generation}";
    internal static string ChangeKey(string generation, long seq) => $"change/{generation}/{seq:D12}";

    /// <summary>Strongly reads the routing row, pins it for this request, then pins the requested rows.</summary>
    internal async Task<PublicationIndex> ReadAsync(CancellationToken ct, params string[] keys)
    {
        var raw = await Retry(t => transport.GetAsync(CatalogWrite.Epoch, t), ct)
            ?? throw new InvalidDataException("Routing row missing.");
        Route.Parse(raw);
        var index = Index(raw);
        await index.PreloadAsync(keys, ct);
        return index;
    }

    /// <summary>One transactional read of the route and up to 99 rows, so the rows are a consistent snapshot.</summary>
    internal async Task<PublicationIndex> SnapshotAsync(CancellationToken ct, params string[] keys)
    {
        if (keys.Length > 99) throw new CatalogLimit($"A snapshot reads {keys.Length + 1} rows. The limit is 100.");
        var all = new[] { CatalogWrite.Epoch }.Concat(keys.Where(k => k != CatalogWrite.Epoch)).Distinct(StringComparer.Ordinal).ToList();
        var rows = await Retry(t => transport.SnapshotAsync(all, t), ct);
        var raw = rows.GetValueOrDefault(CatalogWrite.Epoch) ?? throw new InvalidDataException("Routing row missing.");
        Route.Parse(raw);
        var index = Index(raw);
        foreach (var (key, body) in rows) if (key != CatalogWrite.Epoch) index.Pin(key, body);
        return index;
    }

    private PublicationIndex Index(string pinnedEpoch)
    {
        var index = new PublicationIndex((key, t) => key == CatalogWrite.Epoch
            ? Task.FromResult<string?>(pinnedEpoch)
            : Retry(x => transport.GetAsync(key, x), t));
        index.Pin(CatalogWrite.Epoch, pinnedEpoch);
        return index;
    }

    /// <summary>Checks the limits with the sequence and change rows included. Call before staging any bodies.</summary>
    internal static void Admit(CatalogWrite write) =>
        Extend(write, new Route("g", 0, "writable", ""), 999_999_999_998, "00000000-0000-0000-0000-000000000000").Plan.Preflight();

    private static (CatalogWrite Plan, ChangeEntry Entry) Extend(CatalogWrite write, Route route, long? seq, string commitId)
    {
        var epoch = write.Actions.First(a => a.Key == CatalogWrite.Epoch).Expected!;
        var plan = new CatalogWrite(epoch);
        var ops = new List<ChangeOp>();
        foreach (var action in write.Actions)
        {
            if (action.Key == CatalogWrite.Epoch) continue;
            plan.Add(action.Key, action.Expected, action.Replacement);
            if (action.Replacement != null) ops.Add(new ChangeOp(action.Key, action.Replacement));
        }
        var next = (seq ?? 0) + 1;
        var entry = new ChangeEntry(next, epoch, commitId, false, ops);
        plan.Add(SeqKey(route.Generation), seq?.ToString(), next.ToString());
        plan.Add(ChangeKey(route.Generation, next), null, JsonSerializer.Serialize(entry));
        return (plan, entry);
    }

    /// <summary>
    /// Commits atomically against the pinned route. Returns false (never throws) for a lost condition or a
    /// changed route. Throws IOException when the outcome could not be established.
    /// </summary>
    internal async Task<CatalogResult> CommitAsync(PublicationIndex state, CatalogWrite write, CancellationToken ct)
    {
        var route = Route.Parse(state.Epoch);
        if (!route.Writable) return new CatalogResult(false, "route", 0);
        var commitId = Guid.NewGuid().ToString("D");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.Deadline);

        for (var round = 0; round < options.Contention; round++)
        {
            long? seq = await ReadSeqAsync(route.Generation, deadline.Token);
            var (plan, entry) = Extend(write, route, seq, commitId);
            var request = DynamoRequests.Build(plan, options.Table, commitId);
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
            var log = new HashSet<string> { SeqKey(route.Generation), ChangeKey(route.Generation, entry.Seq) };
            if (outcome.FailedKeys.Count > 0 && outcome.FailedKeys.All(log.Contains)) continue;
            return new CatalogResult(false, "conflict", 0);
        }
        return new CatalogResult(false, "contention", 0);
    }

    private async Task<long?> ReadSeqAsync(string generation, CancellationToken ct)
    {
        var body = await Retry(t => transport.GetAsync(SeqKey(generation), t), ct);
        return body == null ? null : long.TryParse(body, out var n) && n >= 0 ? n : throw new InvalidDataException("Bad sequence row.");
    }

    private async Task<WriteOutcome> SendAsync(Amazon.DynamoDBv2.Model.TransactWriteItemsRequest request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await transport.WriteAsync(request, ct); }
            catch (CatalogTransient) when (attempt < options.Attempts) { await DelayAsync(attempt, ct); }
        }
    }

    // The outcome is unknown. Race an abort for the same sequence slot: whichever transaction commits first owns
    // the slot, and the other can never apply. The slot's entry then says which one won.
    private async Task<CatalogResult> ResolveAsync(Route route, long? seq, ChangeEntry original, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.ResolveDeadline);
        var aborted = new ChangeEntry(original.Seq, original.Epoch, Guid.NewGuid().ToString("D"), true, []);
        var abort = new CatalogWrite(original.Epoch);
        abort.Add(SeqKey(route.Generation), seq?.ToString(), original.Seq.ToString());
        abort.Add(ChangeKey(route.Generation, original.Seq), null, JsonSerializer.Serialize(aborted));
        WriteOutcome? outcome = null;
        try
        {
            outcome = await SendAsync(DynamoRequests.Build(abort, options.Table, aborted.CommitId), cts.Token);
            if (outcome.Committed) return new CatalogResult(false, "aborted", 0);
        }
        catch (Exception e) when (e is CatalogAmbiguous or CatalogTransient or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Fall through. The slot tells us what happened, if anything did.
        }
        string? body;
        try { body = await Retry(t => transport.GetAsync(ChangeKey(route.Generation, original.Seq), t), cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CatalogAmbiguous("The commit outcome could not be established before the deadline.");
        }
        if (body == null)
        {
            if (outcome?.FailedKeys.Contains(CatalogWrite.Epoch) == true) return new CatalogResult(false, "route", 0);
            throw new CatalogAmbiguous("The commit outcome could not be established.");
        }
        var winner = JsonSerializer.Deserialize<ChangeEntry>(body) ?? throw new InvalidDataException("Unreadable change entry.");
        return winner.CommitId == original.CommitId ? new CatalogResult(true, null, original.Seq) : new CatalogResult(false, "lost-race", 0);
    }

    /// <summary>Ordered replay of committed changes after a sequence number. Refuses gaps and duplicates.</summary>
    internal async Task<IReadOnlyList<ChangeEntry>> ReplayAsync(string generation, long after, int max, CancellationToken ct)
    {
        var head = await ReadSeqAsync(generation, ct) ?? 0;
        if (after < 0 || after > head) throw new InvalidDataException("Replay cursor is outside the log.");
        var result = new List<ChangeEntry>();
        var next = after + 1;
        while (next <= head && result.Count < max)
        {
            var count = (int)Math.Min(Math.Min(99, head - next + 1), max - result.Count);
            var keys = Enumerable.Range(0, count).Select(i => ChangeKey(generation, next + i)).ToList();
            var rows = await Retry(t => transport.SnapshotAsync(keys, t), ct);
            foreach (var key in keys)
            {
                var body = rows.GetValueOrDefault(key) ?? throw new InvalidDataException($"Gap in the change log at {next}.");
                var entry = JsonSerializer.Deserialize<ChangeEntry>(body) ?? throw new InvalidDataException("Unreadable change entry.");
                if (entry.Seq != next || ChangeKey(generation, entry.Seq) != key)
                    throw new InvalidDataException($"Out-of-order or duplicate sequence at {next}.");
                result.Add(entry);
                next++;
            }
        }
        return result;
    }

    /// <summary>Active worlds, newest first, from the sparse index. Never scans the table.</summary>
    internal async Task<IReadOnlyList<PublishedWorld>> ListPublishedAsync(CancellationToken ct)
    {
        var worlds = new List<PublishedWorld>();
        string? token = null;
        for (var page = 0; page < options.MaxActivePages; page++)
        {
            var current = token;
            var result = await Retry(t => transport.QueryActiveAsync(current, options.ActivePageSize, t), ct);
            foreach (var body in result.Bodies)
                if (JsonSerializer.Deserialize<HeadRow>(body)?.Active is { } active) worlds.Add(active);
            token = result.Next;
            if (token == null) return worlds.OrderByDescending(w => w.PublishedAt).ThenBy(w => w.WorldId, StringComparer.Ordinal).ToList();
        }
        throw new InvalidDataException("The active list exceeded its page bound.");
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
