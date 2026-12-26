# #155 asynchronous catalog adapter (disabled, offline)

Code: `KingdomStackServer.Api/Publishing/{AsyncCatalog,CatalogTransport,DynamoRequests,DynamoCatalogTransport}.cs`. Nothing constructs these in ordinary startup, and no setting turns them on. A later, separately reviewed dev-only composition patch must wire them.

Run the checks (no network, fake SDK clients):

```sh
dotnet run -c Release --project tools/PlacementHttp -- --adapter
```

## What it does

- **Route.** `ReadAsync` reads the routing row strongly and pins it for the request. `{generation}/{epoch}/{mode}` with an unknown mode, or a missing row, fails closed. A writable route is required to plan or commit a write (existing `CatalogWrite` rule). A plan made before a freeze or rotation is fenced by the epoch condition in the transaction.
- **One transaction per mutation.** The caller's source, head, link, receipt and listing rows go in with the epoch check, a per-generation sequence row (`seq/{generation}`) and an appended change entry (`change/{generation}/{n}`). Limits (100 actions, 400 KiB per item, 4 MiB) are checked with those two extra rows. `AsyncCatalog.Admit` does the same check before any body is staged.
- **Request construction is shared.** `DynamoRequests.Build` is the only builder. `LocalDynamo.Build` in the harness now calls it, so the checks execute the same SDK objects. Each write carries `ClientRequestToken` (the commit ID).
- **Retries.** Reads and throttled writes retry up to three attempts with jittered backoff inside a 25 second budget (plus 3 seconds to resolve an unknown outcome, under the 30 second Lambda limit). A request is never retried against legacy storage.
- **Unknown outcomes.** If a write may or may not have applied, the adapter races an abort for the same sequence slot. Whichever transaction commits first owns the slot, so a delayed original can never apply later. The slot's entry says which one won.
- **Contention.** If only the sequence or change rows lost, the sequence is re-read and the same plan is retried (up to four rounds). Any other failed condition is a conflict, and a failed epoch condition is a route change.
- **Ordered replay.** `ReplayAsync` returns committed entries in order. Aborted slots appear with no operations. Gaps, duplicate or out-of-order entries and cursors past the head are refused. Deletes are tombstone writes in this table design (for example a head with no active world), so they are logged like any other put.
- **Active list.** Active heads carry sparse index attributes (`lpk`, `lsk`) written in the same transaction as the head, so listing is a paged index Query and never a scan. A tombstoned head leaves the index.
- **SDK transport.** `DynamoCatalogTransport` maps `TransactionCanceledException` reasons to conditional failures by key. Throttling and lock conflicts are retryable. Timeouts and 5xx after a write was sent leave the outcome unknown. `S3PrivateBodies` does create-only digest-named writes, verifies bytes on repeat and on read, and enforces a size budget.

## Not done in this change

- No registration, no `ConditionalRegistry` or controller rewrite. The sync `IPlacementObjects` path is unchanged. `PublicationIndex` gained an async preload path (existing behaviour unchanged).
- No two-host HTTP matrix over the real API routes, no packaged normal-startup comparison, no writer matrix for legacy entry points. Those are the next suites.
- The table needs a sparse global secondary index (`active-heads`: partition `lpk`, sort `lsk`) and the key schema in `DynamoRequests`. No CDK change is made here.
- A commit's change entry repeats the written bodies, so the total of replacement bodies in one transaction is effectively bounded by one 400 KiB item. Rows are references to private bodies, so this is expected to be ample. The limit check rejects anything larger before staging.
- `AWSSDK.DynamoDBv2` 4.0.0 is now a package reference of the API project (same version the harness used). It adds a library to the package but no code runs from it.
