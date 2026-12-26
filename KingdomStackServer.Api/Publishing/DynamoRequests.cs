using System.Text.Json;
using Amazon.DynamoDBv2.Model;

namespace KingdomStackServer.Api.Publishing;

// The single place that turns a CatalogWrite into SDK requests. LocalDynamo (tools) executes these exact
// requests, so the checks exercise what the adapter would send.
internal static class DynamoRequests
{
    internal const string ActiveIndex = "active-heads";

    internal static TransactWriteItemsRequest Build(CatalogWrite plan, string table, string? clientRequestToken = null)
    {
        plan.Preflight();
        var request = new TransactWriteItemsRequest { TransactItems = [], ClientRequestToken = clientRequestToken };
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
                AddListing(change.Key, body, attributes);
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
        return request;
    }

    // Active heads carry sparse index attributes so the world list is a Query, never a scan, and it
    // changes in the same transaction as the head. A tombstoned head has no attributes and leaves the index.
    private static void AddListing(string key, string body, Dictionary<string, AttributeValue> item)
    {
        if (!key.StartsWith("head/", StringComparison.Ordinal)) return;
        var head = JsonSerializer.Deserialize<HeadRow>(body) ?? throw new InvalidDataException("Unreadable head row.");
        if (head.Active is not { } active) return;
        item["lpk"] = new() { S = "active" };
        item["lsk"] = new() { S = active.PublishedAt.UtcDateTime.ToString("O") + "#" + active.WorldId };
    }

    internal static GetItemRequest Get(string table, string key) => new()
    {
        TableName = table, ConsistentRead = true, Key = new() { ["pk"] = new() { S = key } }
    };

    internal static TransactGetItemsRequest Snapshot(string table, IReadOnlyList<string> keys)
    {
        if (keys.Count > 100 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count) throw new InvalidDataException("Bad snapshot key set.");
        return new TransactGetItemsRequest
        {
            TransactItems = keys.Select(k => new TransactGetItem
            {
                Get = new Get { TableName = table, Key = new() { ["pk"] = new() { S = k } } }
            }).ToList()
        };
    }
}
