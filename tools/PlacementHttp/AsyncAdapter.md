# #155 asynchronous catalog adapter (disabled, offline)

Code: `KingdomStackServer.Api/Publishing/{AsyncCatalog,CatalogTransport,DynamoRequests,DynamoCatalogTransport}.cs`. Nothing constructs these in ordinary startup, and no setting turns them on. A later, separately reviewed dev-only composition patch must wire them.

Run the checks (no network, fake SDK clients):

```sh
dotnet run -c Release --project tools/PlacementHttp -- --adapter
```

## Table shape

One on-demand table with partition key `pk`, sort key `sk` and string attribute `body`. Ordinary rows use `sk = "-"`. The routing row `writer-epoch` is the only global row. Every other row is stored as `{generation}/{key}`, where the generation comes from the pinned route (`{generation}/{epoch}/{mode}`). Old and new generations therefore never see each other's rows, lists or logs.

The active-world list of a generation is the base-table partition `{generation}/active` with the world ID as sort key. Each active row is a byte-for-byte mirror of the head row and is written in the same transaction as the head, so the list is read with a strongly consistent Query. No secondary index and no scans.

## What the adapter does

- **Route.** `ReadAsync` reads the routing row strongly and pins it. `{generation}/{epoch}/{mode}` with an unknown mode, or a missing row, fails closed. The write's route must equal the pinned state's route. A plan made before a freeze or rotation is fenced by the epoch condition in the transaction.
- **One transaction per mutation.** The caller's rows, the active mirror rows for any head change, the epoch check, a per-generation sequence row (`seq`) and an appended change entry (`change/{n}`) commit together. Limits are measured on the serialized SDK request: at most 100 actions, 400 KiB per item (attribute names and values, including `pk`/`sk`), key length bounds, and 4 MiB per transaction with replaced items charged for old and new images. `AsyncCatalog.Admit` runs the same measurement before any body is staged.
- **Operation identity.** The caller passes a stable operation ID (for example the receipt key). It is stored in the change entry. The SDK `ClientRequestToken` is a separate value derived from the exact request bytes: a retried identical request keeps its token, a request rebuilt after sequence contention gets a new one. A restarted caller finds its receipt row and recovers one result. The same operation cannot commit twice because its receipt row is created with an absence condition.
- **Retries and deadline.** Reads and throttled writes retry up to three attempts with jittered backoff. One budget (25 seconds from the request's first read, plus 3 seconds to resolve an unknown outcome) covers route reads, lazy reads, snapshots, the list, replay and the commit path including the last read before a send. A spent budget fails with a retryable error before anything is sent. There is no fallback to legacy storage.
- **Unknown outcomes.** If a write may or may not have applied, the adapter races an abort (`{operationId}:abort`) for the same sequence slot. Whichever transaction commits first owns the slot, so a delayed original can never apply. The slot's entry says which one won.
- **Contention.** If only the sequence or change rows lost, the sequence is re-read and the plan retried (up to four rounds). Any other failed condition is a conflict. A failed epoch condition is a route change.
- **Ordered replay.** `ReplayAsync` returns committed entries in order. Aborted slots appear with no operations. Gaps, duplicate or out-of-order entries and cursors past the head are refused. Deletes are tombstone writes in this table design, so they are logged like any other put.
- **List.** `ListPublishedAsync` reads the pinned generation's partition page by page, then re-reads the route. If the route moved, the list restarts from the new route, so pages from two generations are never mixed.
- **Snapshots.** `SnapshotAsync` reads the route and up to 99 rows in one transactional read, and retries if the route moved between the point read that chose the generation and the snapshot.
- **SDK transport.** `DynamoCatalogTransport` maps `TransactionCanceledException` reasons to conditional failures by catalog key. Throttling and lock conflicts are retryable. Timeouts and 5xx after a write was sent leave the outcome unknown. `S3PrivateBodies` does create-only digest-named writes, verifies bytes on repeat and read, and enforces a size budget.

## Not done in this change

- No registration, no `ConditionalRegistry` or controller rewrite. The sync `IPlacementObjects` path is unchanged. `PublicationIndex` gained an async preload path and a start timestamp (existing behaviour unchanged).
- No two-host HTTP matrix over the real API routes, no packaged normal-startup comparison, no writer matrix for legacy entry points. Those are the next suites.
- No CDK change. The table needs the `pk`/`sk` key schema above. Pre-existing heads would need mirror rows in the active partition before cutover (importer work).
- A change entry repeats the written bodies, so the replacement bodies of one transaction are effectively bounded by one 400 KiB item. Rows are references to private bodies, so this is expected to be ample. Larger plans are refused before staging.
- `AWSSDK.DynamoDBv2` 4.0.0 is a package reference of the API project. Hazel accepted it for the disabled checkpoint if ordinary packaged boot shows no registration or ambient cloud calls. That proof is part of the startup suite and is not in this change yet.
