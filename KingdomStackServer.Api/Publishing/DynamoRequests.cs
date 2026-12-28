using System.Text;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2.Model;

namespace KingdomStackServer.Api.Publishing;

// The single place that turns a CatalogWrite into SDK requests. LocalDynamo (tools) executes these exact
// requests, so the checks exercise what the adapter would send.
//
// Table shape (single on-demand table): partition key "pk", sort key "sk", string attribute "body".
// Ordinary rows use sk "-". The active-world list for a generation is one base-table partition
// "{generation}/active" with the world ID as sort key, so it is read with a strongly consistent Query.
internal static partial class DynamoRequests
{
    internal const string NoSort = "-";
    private const int MaxActions = 100, MaxItemBytes = 400 * 1024, MaxTransactionBytes = 4 * 1024 * 1024, MaxPk = 2048, MaxSk = 1024;

    [GeneratedRegex("^([^/]+)/active/(.+)$")] private static partial Regex ActiveKey();
    // Per-owner listings: "{generation}/listing/{owner id}/{path}" is partition "{generation}/listing/{owner id}", sort key path.
    [GeneratedRegex("^([^/]+/listing/[^/]+)/(.+)$")] private static partial Regex ListingKey();

    internal static (string Pk, string Sk) Split(string key)
    {
        var match = ActiveKey().Match(key);
        if (match.Success) return ($"{match.Groups[1].Value}/active", match.Groups[2].Value);
        match = ListingKey().Match(key);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : (key, NoSort);
    }

    internal static Dictionary<string, AttributeValue> KeyOf(string key)
    {
        var (pk, sk) = Split(key);
        return new() { ["pk"] = new() { S = pk }, ["sk"] = new() { S = sk } };
    }

    /// <summary>The catalog key a table key addresses.</summary>
    internal static string Logical(IReadOnlyDictionary<string, AttributeValue> key) =>
        !key.TryGetValue("sk", out var sk) || sk.S == NoSort ? key["pk"].S : key["pk"].S + "/" + sk.S;

    internal static string ActivePartition(string generation) => generation + "/active";

    internal static TransactWriteItemsRequest Build(CatalogWrite plan, string table, string? clientRequestToken = null)
    {
        plan.Preflight();
        var request = new TransactWriteItemsRequest { TransactItems = [], ClientRequestToken = clientRequestToken };
        foreach (var change in plan.Actions)
        {
            var attributes = KeyOf(change.Key);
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
                    TableName = table, Item = attributes, ConditionExpression = condition,
                    ExpressionAttributeNames = names, ExpressionAttributeValues = values
                } });
            }
            else request.TransactItems.Add(new() { ConditionCheck = new ConditionCheck
            {
                TableName = table, Key = attributes, ConditionExpression = condition,
                ExpressionAttributeNames = names, ExpressionAttributeValues = values
            } });
        }
        Measure(request);
        return request;
    }

    /// <summary>
    /// Limits measured on the serialized request: at most 100 actions, 400 KiB per item (attribute names and
    /// values, so key and sort attributes count), key length bounds, and 4 MiB per transaction with each
    /// replaced item charged for both its old and new image.
    /// </summary>
    internal static long Measure(TransactWriteItemsRequest request)
    {
        if (request.TransactItems.Count > MaxActions)
            throw new CatalogLimit($"Planned publication needs {request.TransactItems.Count} distinct actions. One atomic transaction allows {MaxActions}.");
        long total = 0;
        foreach (var item in request.TransactItems)
        {
            var attributes = item.Put?.Item ?? item.ConditionCheck!.Key;
            long size = 0;
            foreach (var (name, value) in attributes) size += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value.S);
            if (Encoding.UTF8.GetByteCount(attributes["pk"].S) > MaxPk || Encoding.UTF8.GetByteCount(attributes["sk"].S) > MaxSk)
                throw new CatalogLimit("A catalog key exceeds DynamoDB partition or sort key limits.");
            var values = item.Put != null ? item.Put.ExpressionAttributeValues : item.ConditionCheck!.ExpressionAttributeValues;
            var old = values == null ? 0 : Encoding.UTF8.GetByteCount(values[":expected"].S) + size - Encoding.UTF8.GetByteCount(attributes.GetValueOrDefault("body")?.S ?? "");
            if (size > MaxItemBytes || old > MaxItemBytes)
                throw new CatalogLimit("A metadata item exceeds the 400 KiB DynamoDB item limit.");
            total += size + old;
        }
        if (total > MaxTransactionBytes)
            throw new CatalogLimit($"Transaction metadata requires {total} bytes, above 4 MiB. No partial publication.");
        return total;
    }

    internal static GetItemRequest Get(string table, string key) => new()
    {
        TableName = table, ConsistentRead = true, Key = KeyOf(key)
    };

    internal static TransactGetItemsRequest Snapshot(string table, IReadOnlyList<string> keys)
    {
        if (keys.Count > MaxActions || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count) throw new InvalidDataException("Bad snapshot key set.");
        return new TransactGetItemsRequest
        {
            TransactItems = keys.Select(k => new TransactGetItem { Get = new Get { TableName = table, Key = KeyOf(k) } }).ToList()
        };
    }
}
