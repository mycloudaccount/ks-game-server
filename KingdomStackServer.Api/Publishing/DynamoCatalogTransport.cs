using System.Security.Cryptography;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace KingdomStackServer.Api.Publishing;

// #155 disabled adapter over the AWS SDK. Nothing constructs these in ordinary startup. A later, separately
// reviewed dev-only composition patch would. Tests drive them with a fake SDK client and no network.

internal sealed class DynamoCatalogTransport(IAmazonDynamoDB client, CatalogOptions options) : ICatalogTransport
{
    private static readonly HashSet<string> Throttled = new(StringComparer.Ordinal)
    {
        "ProvisionedThroughputExceededException", "ThrottlingException", "RequestLimitExceeded", "ThrottlingError",
        "ProvisionedThroughputExceeded", "TransactionConflict", "TransactionInProgressException", "TransactionConflictException"
    };

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await client.GetItemAsync(DynamoRequests.Get(options.Table, key), ct);
            return response.Item is { Count: > 0 } item && item.TryGetValue("body", out var body) ? body.S : null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw Classify(e, write: false); }
    }

    public async Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        try
        {
            var response = await client.TransactGetItemsAsync(DynamoRequests.Snapshot(options.Table, keys), ct);
            var result = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (var i = 0; i < keys.Count; i++)
            {
                var item = response.Responses[i].Item;
                result[keys[i]] = item is { Count: > 0 } && item.TryGetValue("body", out var body) ? body.S : null;
            }
            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw Classify(e, write: false); }
    }

    public async Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct)
    {
        try
        {
            await client.TransactWriteItemsAsync(request, ct);
            return new WriteOutcome(true, []);
        }
        catch (TransactionCanceledException cancelled)
        {
            var reasons = cancelled.CancellationReasons ?? [];
            if (reasons.Any(r => r.Code != null && Throttled.Contains(r.Code)))
                throw new CatalogTransient("Catalog transaction conflicted or was throttled.", cancelled);
            var failed = new List<string>();
            for (var i = 0; i < reasons.Count && i < request.TransactItems.Count; i++)
            {
                if (reasons[i].Code == "ConditionalCheckFailed") failed.Add(KeyOf(request.TransactItems[i]));
                else if (reasons[i].Code is not (null or "None"))
                    throw new InvalidOperationException($"Catalog transaction was rejected: {reasons[i].Code}.");
            }
            if (failed.Count == 0) throw new CatalogAmbiguous("Transaction cancelled without a condition failure.", cancelled);
            return new WriteOutcome(false, failed);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw Classify(e, write: true); }
    }

    public async Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct)
    {
        var page = await QueryPartitionAsync(DynamoRequests.ActivePartition(generation), token, size, ct);
        return new ActivePage(page.Rows.Select(r => r.Body).ToList(), page.Next);
    }

    public async Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct)
    {
        try
        {
            var request = new QueryRequest
            {
                TableName = options.Table,
                KeyConditionExpression = "#pk = :partition",
                ExpressionAttributeNames = new() { ["#pk"] = "pk" },
                ExpressionAttributeValues = new() { [":partition"] = new() { S = partition } },
                ConsistentRead = true,
                Limit = size,
                ExclusiveStartKey = Decode(token),
            };
            var response = await client.QueryAsync(request, ct);
            var rows = response.Items.Select(item => (item["sk"].S, item["body"].S)).ToList();
            return new PartitionPage(rows, response.LastEvaluatedKey is { Count: > 0 } last ? Encode(last) : null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw Classify(e, write: false); }
    }

    public string SeekToken(string partition, string afterSort) =>
        Encode(new Dictionary<string, AttributeValue> { ["pk"] = new() { S = partition }, ["sk"] = new() { S = afterSort } });
    private static string KeyOf(TransactWriteItem item) => DynamoRequests.Logical(item.Put?.Item ?? item.ConditionCheck!.Key);

    private static string Encode(Dictionary<string, AttributeValue> key) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\n', key.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.S))));

    private static Dictionary<string, AttributeValue>? Decode(string? token)
    {
        if (token == null) return null;
        var key = new Dictionary<string, AttributeValue>();
        foreach (var line in Encoding.UTF8.GetString(Convert.FromBase64String(token)).Split('\n'))
        {
            var at = line.IndexOf('=');
            if (at <= 0) throw new InvalidDataException("Bad page token.");
            key[line[..at]] = new() { S = line[(at + 1)..] };
        }
        return key;
    }

    /// <summary>Throttling is retryable. Timeouts and 5xx after a write was sent leave the outcome unknown.</summary>
    internal static Exception Classify(Exception e, bool write)
    {
        switch (e)
        {
            case CatalogTransient or CatalogAmbiguous or InvalidOperationException or InvalidDataException:
                return e;
            case AmazonServiceException service when service.ErrorCode != null && Throttled.Contains(service.ErrorCode):
                return new CatalogTransient("Catalog request was throttled.", e);
            case AmazonServiceException service when (int)service.StatusCode >= 500:
                return write ? new CatalogAmbiguous("Catalog write failed after it was sent.", e) : new CatalogTransient("Catalog read failed.", e);
            case AmazonServiceException:
                return new InvalidOperationException("Catalog request was rejected: " + e.Message, e);
            default:
                // Timeouts, cancellation by the SDK and dropped connections.
                return write ? new CatalogAmbiguous("Catalog write outcome is unknown.", e) : new CatalogTransient("Catalog read failed.", e);
        }
    }
}

internal sealed class S3PrivateBodies(IAmazonS3 client, string bucket) : IPrivateBodies
{
    private const string Prefix = "private/revisions/";

    public async Task PutAsync(string digest, byte[] data, CancellationToken ct)
    {
        if (Convert.ToHexString(SHA256.HashData(data)) != digest) throw new InvalidDataException("Body does not match its digest.");
        using var stream = new MemoryStream(data, writable: false);
        try
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket, Key = Prefix + digest, InputStream = stream, IfNoneMatch = "*",
            }, ct);
        }
        catch (AmazonS3Exception e) when ((int)e.StatusCode is 412 or 409)
        {
            // Already stored. Names are digests, so verify the bytes instead of trusting the name.
            var existing = await GetAsync(digest, data.Length, ct);
            if (existing == null || !existing.AsSpan().SequenceEqual(data)) throw new InvalidDataException("Stored body differs from its digest.");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw e is AmazonServiceException { StatusCode: < System.Net.HttpStatusCode.InternalServerError } and not AmazonS3Exception
                ? e : new CatalogAmbiguous("Private body write outcome is unknown.", e);
        }
    }

    public async Task<byte[]?> GetAsync(string digest, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = Prefix + digest }, ct);
            if (response.ContentLength > maxBytes) throw new InvalidDataException("Body is larger than its budget.");
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await response.ResponseStream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > maxBytes) throw new InvalidDataException("Body is larger than its budget.");
                buffer.Write(chunk, 0, read);
            }
            var data = buffer.ToArray();
            if (Convert.ToHexString(SHA256.HashData(data)) != digest) throw new InvalidDataException("Stored body differs from its digest.");
            return data;
        }
        catch (AmazonS3Exception e) when ((int)e.StatusCode == 404) { return null; }
        catch (Exception e) when (e is not (OperationCanceledException or InvalidDataException))
        {
            throw new CatalogTransient("Private body read failed.", e);
        }
    }
}
