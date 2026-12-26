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
/// Machine-readable outcome of a refused or undetermined write, sent as the problem "outcome" field and the X-Ks-Outcome
/// header so clients never infer it from a status code or message.
/// </summary>
internal static class CatalogOutcomes
{
    /// <summary>The stored object changed since it was read. Keep the local draft, reload, and resolve explicitly.</summary>
    internal const string Stale = "stale";
    /// <summary>Definitely not committed (contention or a closed attempt). Retry the same request with the same key.</summary>
    internal const string Retry = "retry";
    /// <summary>Writes are fenced by the route (frozen or rotated). Stop this write and refresh routing.</summary>
    internal const string Fenced = "fenced";
    /// <summary>The commit outcome is not known. Resend the same request with the same Idempotency-Key; never start a new save.</summary>
    internal const string Unknown = "unknown";
    /// <summary>Refused at admission before any work. Back off and retry.</summary>
    internal const string Busy = "busy";
    /// <summary>The Idempotency-Key was already used for a different request.</summary>
    internal const string KeyReused = "key-reused";
    /// <summary>The Idempotency-Key's receipt has expired; the original result can no longer be recovered.</summary>
    internal const string KeyExpired = "key-expired";
    /// <summary>The composition requires an expected revision (If-Match, or If-None-Match: * to create) and none was sent.</summary>
    internal const string RevisionRequired = "revision-required";
    /// <summary>The source of a move or copy does not exist for this owner (404). Another owner's game looks the same.</summary>
    internal const string SourceMissing = "source-missing";
    /// <summary>A stored object failed verification on read (503); it is never substituted or cached.</summary>
    internal const string Integrity = "integrity";
    internal const string Header = "X-Ks-Outcome";
}

/// <summary>A write the catalog did not apply, with its machine-readable outcome.</summary>
internal sealed class CatalogRefused(string outcome, string message) : Exception(message)
{
    internal string Outcome { get; } = outcome;
}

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
    /// <summary>A page token that starts a partition query just after <paramref name="afterSort"/>, so a continuation seeks instead of rescanning.</summary>
    string SeekToken(string partition, string afterSort);
}

/// <summary>Immutable private bodies named by digest. Create-only.</summary>
internal interface IPrivateBodies
{
    Task PutAsync(string digest, byte[] data, CancellationToken ct);
    Task<byte[]?> GetAsync(string digest, int maxBytes, CancellationToken ct);
}
