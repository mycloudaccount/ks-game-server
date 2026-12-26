# #155 slice 1: catalog-aware game writers and readers (disabled)

Code: `KingdomStackServer.Api/Publishing/CatalogSources.cs`, `CatalogExceptionFilter.cs`, and the catalog branches in `AzureBlobProxyService` (game save, raw upload, delete, read, list, raw read). Ordinary start-up never constructs or registers `CatalogSources`, so every game path stays on the legacy store. The startup proof forbids the type in the ordinary registration inventory.

```sh
dotnet run -c Release --project tools/PlacementHttp -- --catalog-writers
```

## Behaviour when composed

- Each write is one catalog transaction over the source row (`source/{hash(owner, kind, id)}`, the same rows the registry reads) and the owner's listing row (`listing/{owner id}/{path}`, a strongly consistent base-table partition), checked against the exact rows of one snapshot. Bodies are staged create-only by digest before the transaction.
- Saves are top-level `{id}.json`. A raw upload to a top-level `.json` path must be a readable save whose embedded id (if any) matches the file name, and a canonical one must pass the canonical save validation. Anything else there answers 400 and stores nothing. Other upload paths are their own `upload` source kind. Empty, `.`/`..` and doubled-slash paths answer 400.
- Delete writes tombstones for the source and listing rows. Rename or move (`CatalogSources.ReplaceAsync`) writes the new key and tombstones the old one in one transaction. There is no server rename or copy route today, and none is added.
- Responses keep the legacy shapes. Game responses keep their empty ETag fields. Raw uploads return a quoted, revision-backed ETag.
- Stale (compare-and-swap lost) and fenced (frozen or rotated route) writes answer 409, refused sources 400, over-limit writes 422 and unknown catalog outcomes 503, through `CatalogExceptionFilter`. The filter is registered in ordinary start-up but only acts on these exceptions, which are only thrown when the registry or catalog sources are composed. The writer matrix shows the legacy fenced writers answering 409 instead of 500.

## What the checks prove (real API pipeline over HTTP)

Hosts are `WebApplicationFactory` instances of the real API in Cognito mode with a header test scheme, each with its own asynchronous transport over one shared catalog table. The registry's `Dispatch` gate is added by the test host, as the separate composition step would add it.

1. Save, read and list through the catalog; zero calls to the legacy user-games store.
2. Legacy parity: 11 responses (canonical and legacy saves, raw upload, reads, list, prefix list, delete, repeat delete, missing game) match an ordinary legacy host, apart from timestamps, storage URLs and ETag values.
3. Signed-out requests answer 401 and write nothing.
4. Other owners cannot read, list or delete; the same game id is isolated per owner.
5. A write whose snapshot went stale on another host answers 409 and does not overwrite.
6. A route rotated mid-request and a frozen route answer 409 for save, upload and delete; reads continue; writes resume after reopening.
7. Delete is a tombstone; re-creating starts a new object.
8. Raw uploads: revision ETags, latest-write listing and download, save-slot validation, refused paths.
9. Two independent async hosts under concurrent load: no lost or duplicated writes, one log entry per acknowledged write. The registry's admission gate (8 in flight per worker) answers 503 for the excess, and the client retries.
10. A lost commit acknowledgement resolves to exactly one write.
11. Rename/move is one transaction; moving a missing key changes nothing.
12. The registry previews and publishes the catalog-written save in the same host; a later save invalidates the old ticket (409).
13. A restarted host reads and lists exactly what was committed.
14. Rollback: freeze, restore a verified image under a new epoch, reopen.
15. Replaying the ordered log from empty reproduces every listing and source row exactly.

## Findings and limits

- One sequence row per generation orders every write, so all writes serialize on it. Under load the admission gate refuses most excess requests first (503). Sequence contention can also exhaust the adapter's four rounds (409). Clients must retry both.
- The registry's exceptions are only mapped to HTTP statuses by `ConditionalRegistry.Dispatch`. Ordinary `Program.cs` does not add it, so a future composition patch must.
- Stamps, characters, sprites, particle effects, the chunk cache writer and the baseline-binary start-up comparison are the next slices.
