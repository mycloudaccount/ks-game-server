# Placement catalog import and rollback review (#155)

## Review checklist

The isolated harness uses synthetic owners, fake SDK transport and disposable local files. Normal startup and shared environments have no new registration. From the server checkout with .NET 10 and dependencies already restored, run the following.

```sh
dotnet run --project tools/PlacementHttp -c Release --no-restore -- --cutover
dotnet run --project tools/PlacementHttp -c Release --no-restore
dotnet test KingdomStack.World.Tests -c Release --no-restore
```

The first command runs only the rehearsal. The second includes the rehearsal, two-worker tests, quota cycles and prior placement cases. The parent starts a separate dotnet process and uses a fresh directory under the system temporary directory. It removes the directory on exit.

### Ready for local code review

- [x] [LocalDynamo](LocalDynamo.cs) and [FakePublication](FakePublication.cs) build SDK requests for point and transactional reads, atomic writes and immutable objects. [OfflineTransport](OfflineTransport.cs) uses a conditional PutItem request for root changes. A local lock serializes these models. No client, credential lookup, provisioned table or bucket participates.
- [x] Each mutation compares the exact pinned root, increasing epoch and writable mode. Tickets and private draft fingerprints include the epoch. [CutoverChecks](CutoverChecks.cs) interrupts requests immediately before commit, rotates through a freeze and resumes them. Source writes and deletes, publication, removal, draft creation, promotion, cancellation and both resolutions reject stale requests. The eight legacy methods below are blocked with explicit registry injection. A simulated unconditional object write succeeds before revocation and fails after it, including a queued request.
- [x] Read a legacy release through the fake legacy reader and freeze its artifact. Import a normalized snapshot including another owner with the same game ID, a deleted source, an active head and immutable versions. Compare sorted inventory digests before and after copying. Reject corrupt bytes, interrupted staging and stale root swaps. Verify owner denials and byte-identical historical chunks through fresh HTTP hosts before enabling writes.
- [x] Reverse the first switch while read-only. After reopening, a separate process saves an edit, closes a second operation and publishes with a lost acknowledgement. Restore checksummed files in the parent. Verify the revision, both receipts and an identical retry with no mutation. Refuse a damaged checkpoint and preserve the prior image on a failed file replacement.
- [x] Reconstruct the net changes between two frozen snapshots on an independent baseline. Reject baseline drift and require the reconstructed digest to match the new inventory before rollback. Verify the new head, edits, old URLs and new URL again after restart, expiry and frozen garbage collection.

### Remaining engineering before any activation

- [ ] This rehearsal starts from normalized synthetic data. Implement and review extraction from real legacy formats, complete owner and reference mapping, paged restart journals, and a durable ordered delta log for longer windows. The local copy starts over after interruption. Each import checks time at page boundaries. The offline rollback target understands the catalog format.
- [ ] The checkpoint file has one writer at a time. It tests process replacement and failure before file replacement. Concurrent processes, power loss, real conditional error handling, durable multi-worker routing, audit and backup recovery need separate proof. The activation guard stays closed.
- [ ] Complete the inventory of direct writers and pin or fence any additional dependencies. Verify actual identity boundaries, storage quotas and a safe grace interval for reclamation. Local same-tab recovery does not establish cross-device recovery.

### Requires separate approval

- [ ] AWS access, resource or policy changes, real data inventory, migration rehearsal against shared storage, and live writer revocation. No cloud fallback.
- [ ] Hardware-backed desktop and physical device measurements under the [editor plan](https://github.com/mycloudaccount/ks-game-editor/blob/b450830717ba136bcb9799b365f0801bdc4adce6/tools/placement155.preflight.md).
- [ ] Any shared environment claim, merge, deployment, writable window or production action.

## Proposed operating procedure for a future review

## Bound the input and preserve the original

1. Freeze a copy of the legacy namespace and keep the original read-only. Record its root pointer, reader build and a sorted manifest of owner scope, exact key, revision or absence, size and SHA-256. Include game saves, referenced libraries and sidecars, owner-to-world mappings, active heads, historical versions, visibility, deletions and all artifacts reachable from old URLs. Never generate new IDs or replan a legacy release.
2. For the first rehearsal allow at most 32 worlds, 2,048 objects, 128 MiB total and ten minutes including retries. Read at most 64 objects per page. Abort on a repeated cursor, changed source, missing reference, owner collision, unsupported format, corrupt bytes or excess budget. Report counts and the failing category without payloads. An oversized inventory requires another review. Never expose a partial subset.
3. Stage a new generation under the manifest digest. Copy verified immutable bytes, then sources, mappings and versions, then heads. Use create-if-absent and compare the full existing value on retry. Journal the last verified page. Allow one restart against the same frozen manifest within the budget. Check the actual serialized transaction size and action count including conditions (4 MiB and 100 actions). Reject an indivisible record that cannot fit. Keep private drafts outside public indexes.
4. Compare a second complete inventory with the frozen input. On both cold workers check owner reads and denials, list membership, version and chunk bytes, unpublished denials and every previous public URL. Require an exact match and zero unresolved operations. Switch a single routing record conditionally from the captured generation and epoch to the verified generation with a fresh epoch. Keep writes disabled for verification.

## Fence every writer

| Surface reviewed | Required guard before activation |
| --- | --- |
| AssetsController UploadUserGameAsset, SaveGame and DeleteGame via AzureBlobProxyService | Cover multipart uploads, JSON, autosave, rename, copy and delete. Require expected source revision or explicit absence. Keep deletion revisions. Check both keys for a move. |
| Stamp and character saves, deletes and sprite writes | Fence each library revision and all sidecars. Include any referenced effect or shared content writer, or pin its immutable version. Block mutable aliases. |
| WorldEndpoints publish and unpublish, WorldRegistry and ConditionalRegistry | Compare owner mapping, source and dependency revisions, prior head, visibility, operation receipt and epoch in the same commit. Keep immutable history and respect tombstones. |
| PlacementDrafts and recovery | Bind handle to owner, world, edit epoch and expected source. Promote or close exactly once. Private saves cannot mint a ticket. Reject old generation tickets even on a warm worker. |
| Other processes | Stop old API instances, local test servers, importers, administrative tools, retries, background repair and garbage collection. Remove direct mutation access to the old namespace. An application flag cannot fence a writer that bypasses the catalog. |

Use a monotonic generation epoch and mode (frozen, validating, writable) checked **inside** each mutation transaction. Freeze admission, drain in-flight calls for at most 60 seconds and reconcile ambiguous receipts. Stop if any path or process is unaccounted for. Hold a stale worker immediately before commit, rotate the epoch and release it. Require rejection from every path, including direct legacy storage. Repeat after rollback. Invalidate caches by generation. Readers stay on the last verified root throughout staging.

## Rollback and exit criteria

Before the switch, abandon staging on any failure. After the switch, while still read-only, compare-and-swap the captured routing record back to the original root with a **new** epoch. Never reuse an earlier epoch. Reopen cold readers and repeat the complete comparison. A failed conditional swap or unexpected write leaves the system fenced for investigation. Require a successful rollback drill before considering any writable window.

After accepting new writes, a pointer reversal alone could lose edits or resurrect an unpublished world. Keep a durable ordered change log and immutable post-switch objects. Freeze again, reconcile receipts and replay the bounded delta into a separate copy of the original under the same limits. Verify all versions, private saves, visibility and URLs before a conditional switch. If the previous format cannot represent any change, stay read-only and repair forward. Never discard private or planned data to fit the previous schema.

## Local retention and capacity

The harness admits at most 8,192 catalog rows per checked image, including 4,096 recovery slots. It limits copies to 32 heads, 2,048 objects and 128 MiB of object and row bodies. Full capacity refuses new operations. Drafts lose promotion authority at ten minutes. On writable catalog activity after 24 hours, expired draft rows are removed and publication receipts become occupied refusal markers. At 1,024 markers or a full catalog with markers, the fixture rotates the writable epoch under lock before removing them. This also invalidates outstanding tickets. Two complete receipt cycles verify capacity returns and delayed transactions fail. Clients should resolve uncertain operations within the 12-hour browser window.

A frozen sweep keeps bytes referenced by any live row, including historical versions, pending drafts and private saves. Independent rollback files own their bytes. The rehearsal runs the sweep twice and verifies all three URLs afterwards. No live cleanup or cutover is authorized.
