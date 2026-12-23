using Amazon.DynamoDBv2.Model;
using KingdomStackServer.Api.Publishing;

// SDK models only. There is no AWS client or credential lookup.
internal sealed class LocalDynamo
{
    private const string Table = "placement-local";
    private readonly Dictionary<string, string> rows = new() { [CatalogWrite.Epoch] = CatalogWrite.Schema };

    // Fixture-only retention. Never recycle a publication operation ID: compact its
    // body to a refusal marker. A delayed transactional put still sees an occupied key.
    private const int OperationLimit = 4096;
    private readonly PriorityQueue<string, DateTimeOffset> deadlines = new();
    private int operations;
    private static bool Operation(string key) => key.StartsWith("draft/", StringComparison.Ordinal) ||
        key.StartsWith("receipt/", StringComparison.Ordinal);

    internal void Expire(DateTimeOffset now)
    {
        lock (rows)
        {
            while (deadlines.TryPeek(out var key, out var deadline) && deadline <= now)
            {
                deadlines.Dequeue();
                if (key.StartsWith("draft/", StringComparison.Ordinal))
                {
                    rows.Remove(key);
                    operations--;
                }
                else rows[key] = "{}";
            }
        }
    }

    private readonly HashSet<string> activeHeads = new();
    internal int PointReads, TransactionReads, ReadFaults;
    internal PublicationIndex Read() => new(key =>
    {
        var request = new GetItemRequest
        {
            TableName = Table, ConsistentRead = true, Key = new() { ["pk"] = new() { S = key } }
        };
        return Retry(() =>
        {
            lock (rows)
            {
                PointReads++;
                if (request.ConsistentRead != true || request.TableName != Table) throw new InvalidDataException();
                if (ReadFaults > 0) { ReadFaults--; throw new TimeoutException(); }
                return rows.GetValueOrDefault(request.Key["pk"].S);
            }
        });
    });

    internal static T Retry<T>(Func<T> read)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return read(); }
            catch (TimeoutException) when (attempt < 3) { }
            catch (TimeoutException e) { throw new IOException("Read attempts exhausted", e); }
        }
    }

    internal PublicationIndex Snapshot(string[] keys)
    {
        if (keys.Length > 100 || keys.Distinct().Count() != keys.Length) throw new InvalidDataException();
        var request = new TransactGetItemsRequest
        {
            TransactItems = keys.Select(k => new TransactGetItem
            {
                Get = new Get { TableName = Table, Key = new() { ["pk"] = new() { S = k } } }
            }).ToList()
        };
        lock (rows)
        {
            TransactionReads++;
            var copy = request.TransactItems.Select(i => i.Get.Key["pk"].S)
                .ToDictionary(k => k, k => rows.GetValueOrDefault(k));
            return new(k => copy[k]);
        }
    }

    internal IReadOnlyList<PublishedWorld> ListPublished()
    {
        lock (rows) return activeHeads.Select(k => Read().Get<HeadRow>(k)!.Active!)
            .OrderByDescending(h => h.PublishedAt).ToArray();
    }

    internal static TransactWriteItemsRequest Build(CatalogWrite plan)
    {
        plan.Preflight();
        var request = new TransactWriteItemsRequest { TransactItems = [] };
        foreach (var change in plan.Actions)
        {
            var attributes = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = change.Key } };
            var absent = change.Expected == null;
            var condition = absent ? "attribute_not_exists(#pk)" : "#body = :expected";
            var names = absent ? new Dictionary<string, string> { ["#pk"] = "pk" }
                : new Dictionary<string, string> { ["#body"] = "body" };
            var values = absent ? null : new Dictionary<string, AttributeValue> { [":expected"] = new() { S = change.Expected } };
            if (change.Replacement is { } body)
            {
                attributes.Add("body", new() { S = body });
                request.TransactItems.Add(new() { Put = new Put
                {
                    TableName = Table, Item = attributes, ConditionExpression = condition,
                    ExpressionAttributeNames = names, ExpressionAttributeValues = values
                } });
            }
            else request.TransactItems.Add(new() { ConditionCheck = new ConditionCheck
            {
                TableName = Table, Key = attributes, ConditionExpression = condition,
                ExpressionAttributeNames = names, ExpressionAttributeValues = values
            } });
        }
        return request;
    }

    // Execute the actual request's expressions, not a second copy of the change plan.
    internal bool Execute(TransactWriteItemsRequest request, DateTimeOffset? clock = null)
    {
        lock (rows)
        {
            var targets = new HashSet<string>();
            var staged = new Dictionary<string, string>();
            foreach (var item in request.TransactItems)
            {
                var put = item.Put;
                var check = item.ConditionCheck;
                var key = (put?.Item ?? check!.Key)["pk"].S;
                if ((put == null) == (check == null) || (put?.TableName ?? check!.TableName) != Table ||
                    !targets.Add(key)) throw new InvalidDataException("Invalid transaction");
                var names = put?.ExpressionAttributeNames ?? check!.ExpressionAttributeNames;
                var values = put?.ExpressionAttributeValues ?? check?.ExpressionAttributeValues;
                bool matches = (put?.ConditionExpression ?? check!.ConditionExpression) switch
                {
                    "attribute_not_exists(#pk)" when names["#pk"] == "pk" && values == null => !rows.ContainsKey(key),
                    "#body = :expected" when names["#body"] == "body" => rows.GetValueOrDefault(key) == values![":expected"].S,
                    _ => throw new InvalidDataException("Unsupported condition")
                };
                if (!matches) return false;
                if (put != null) staged.Add(key, put.Item["body"].S);
            }
            var added = staged.Keys.Where(k => Operation(k) && !rows.ContainsKey(k)).ToArray();
            if (operations + added.Length > OperationLimit) throw new CatalogLimit("Local recovery catalog is full.");
            foreach (var key in added)
            {
                operations++;
                deadlines.Enqueue(key, (clock ?? DateTimeOffset.UtcNow).AddHours(24));
            }
            foreach (var (key, body) in staged)
            {
                rows[key] = body;
                if (!key.StartsWith("head/", StringComparison.Ordinal)) continue;
                if (System.Text.Json.JsonSerializer.Deserialize<HeadRow>(body)!.Active == null) activeHeads.Remove(key);
                else activeHeads.Add(key);
            }
            return true;
        }
    }

    internal static void CheckLimits()
    {
        var plan = new CatalogWrite();
        for (int i = 0; i < 99; i++) plan.Add("key-" + i, "prior");
        plan.Add("key-1", "prior");
        if (Build(plan).TransactItems.Count != 100) throw new InvalidDataException();
        try { plan.Add("key-1", "prior", "next"); throw new InvalidDataException(); }
        catch (InvalidOperationException) { }
        plan.Add("overflow", "old");
        try { Build(plan); throw new InvalidDataException(); }
        catch (CatalogLimit) { }
        var heavy = new CatalogWrite();
        for (int i = 0; i < 10; i++) heavy.Add($"row-{i}", new string('é', 200000));
        Build(heavy);
        heavy.Add("too-big", new string('é', 200000));
        try { Build(heavy); throw new InvalidDataException(); }
        catch (CatalogLimit) { }

        var db = new LocalDynamo();
        var now = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < OperationLimit; i += 64)
        {
            var batch = new CatalogWrite();
            for (var j = 0; j < 64; j++) batch.Add($"draft/{i+j}", null, "open");
            if (!db.Execute(Build(batch), now)) throw new InvalidDataException();
        }
        var extra = new CatalogWrite();
        extra.Add("receipt/late", null, "closed");
        db.Expire(now.AddHours(23));
        try { db.Execute(Build(extra), now); throw new InvalidDataException(); }
        catch (CatalogLimit) { }
        db.Expire(now.AddHours(24));
        if (!db.Execute(Build(extra), now.AddHours(24))) throw new InvalidDataException();
        db.Expire(now.AddHours(48));
        if (db.Execute(Build(extra)) || db.rows["receipt/late"] != "{}") throw new InvalidDataException();
        Console.WriteLine("PASS 4096 operation ceiling, draft reclamation and compacted receipt fence");

        var create = new CatalogWrite();
        create.Add("source", null, "A");
        if (!db.Execute(Build(create)) || db.Execute(Build(create))) throw new InvalidDataException();
        var stale = new CatalogWrite();
        stale.Add("another", null, "B");
        stale.Add("source", "stale", "C");
        if (db.Execute(Build(stale))) throw new InvalidDataException();
        var retry = new CatalogWrite();
        retry.Add("another", null, "B");
        retry.Add("source", "A");
        if (!db.Execute(Build(retry))) throw new InvalidDataException();
        Console.WriteLine("PASS SDK conditions, distinct actions 100/101, UTF-8 metadata 4 MiB, no partial writes");
    }
}
