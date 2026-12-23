using Amazon.DynamoDBv2.Model;
using KingdomStackServer.Api.Publishing;

// SDK models only. There is no AWS client or credential lookup.
internal sealed class LocalDynamo
{
    private const string Table = "placement-local";
    private readonly Dictionary<string, string> rows = new() { [CatalogWrite.Epoch] = CatalogWrite.Schema };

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
    internal bool Execute(TransactWriteItemsRequest request)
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
