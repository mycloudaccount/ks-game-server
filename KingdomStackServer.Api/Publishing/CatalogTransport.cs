using Amazon.DynamoDBv2.Model;

namespace KingdomStackServer.Api.Publishing;

// #155 disabled adapter. Nothing here is registered by ordinary startup.

/// <summary>The request was definitely not applied (throttled, lock conflict). Safe to retry within the budget.</summary>
internal sealed class CatalogTransient(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The outcome is unknown (timeout, dropped connection after send). Resolve before reporting anything.</summary>
internal sealed class CatalogAmbiguous(string message, Exception? inner = null) : IOException(message, inner);

/// <param name="Committed">True when the whole transaction applied.</param>
/// <param name="FailedKeys">Keys whose conditions failed. Empty when committed.</param>
internal sealed record WriteOutcome(bool Committed, IReadOnlyList<string> FailedKeys);

/// <summary>One page of active heads. Bodies are HeadRow JSON.</summary>
internal sealed record ActivePage(IReadOnlyList<string> Bodies, string? Next);

/// <summary>One page of a partition: sort keys with their bodies.</summary>
internal sealed record PartitionPage(IReadOnlyList<(string Sort, string Body)> Rows, string? Next);

/// <summary>A write the catalog refuses to accept as a source (unclassified or malformed input). Maps to 400.</summary>
internal sealed class SourceRejected(string message) : Exception(message);

/// <summary>
/// Asynchronous catalog access. Implementations map their own faults onto CatalogTransient and CatalogAmbiguous.
/// All reads are strongly consistent. Writes are one atomic transaction.
/// </summary>
internal interface ICatalogTransport
{
    Task<string?> GetAsync(string key, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string?>> SnapshotAsync(IReadOnlyList<string> keys, CancellationToken ct);
    Task<WriteOutcome> WriteAsync(TransactWriteItemsRequest request, CancellationToken ct);
    /// <summary>One strongly consistent page of a generation's active partition.</summary>
    Task<ActivePage> QueryActiveAsync(string generation, string? token, int size, CancellationToken ct);

    /// <summary>One strongly consistent page of any base-table partition, as (sort key, body) pairs in sort order.</summary>
    Task<PartitionPage> QueryPartitionAsync(string partition, string? token, int size, CancellationToken ct);
}

/// <summary>Immutable private bodies named by digest. Create-only.</summary>
internal interface IPrivateBodies
{
    Task PutAsync(string digest, byte[] data, CancellationToken ct);
    Task<byte[]?> GetAsync(string digest, int maxBytes, CancellationToken ct);
}
