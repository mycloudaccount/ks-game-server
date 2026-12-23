# Placement catalog import and rollback review (#155)

Proposal for a disposable, offline rehearsal with two local workers and synthetic owners only. No migration runner or live adapter is registered. The current fixture checks single imports, restore, source guards and conditional commits. Its constant schema check cannot retire a running writer by itself.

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

The local host limits recovery metadata to 4,096 rows. Ten-minute draft handles stop authorizing promotion. At 24 hours from insertion, on subsequent catalog activity, draft rows are removed and publication receipts become permanent occupied keys for that host. Full capacity rejects new operations. The in-memory blob store ends with the process. A durable adapter still needs reviewed quotas, an epoch barrier before reclaiming refusal markers and a reachability sweep protecting all current, historical, recovery and rollback roots. No live cleanup or cutover is authorized by this design.
