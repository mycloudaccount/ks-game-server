# Conditional publication review for #155

The HTTP harness injects a private adapter into WorldRegistry and installs its request admission middleware. The normal application never constructs this adapter. There is no environment switch, production storage client, migration job or change to live records. The existing unconditional publication path remains in service with its existing limitations. Do not mix it with verified reads or writes.

Run the [local checks](README.md) and `dotnet run -c Release --project tools/PlacementBench -- --session` from the server root. The new tests use two loopback Kestrel hosts, separate caches and credentials, and one disposable in-memory backend that serializes independent catalog snapshots. A separate read-only S3 test double exercises the original registry.

## Proposed storage contract

1. The trusted save service creates immutable objects and assigns a fresh revision for every save, even for repeated bytes. The authoritative catalog identifies the saved document and each referenced stamp and character by normalized owner scope, kind and ID. The verified preview route accepts saved settings only. The owner comes from the same user context as publication. Ephemeral test tickets deliberately share a name identifier and differ in the Cognito subject.
2. Preview validates lengths, content hashes and embedded IDs. It issues a ticket covering the owner, game, world, schema, generation and source references. Panning can reuse an unchanged draft. Publication reopens and verifies the actual inputs even for a cached ticket. Tickets confer no authority. A stale generation forces another preview.
3. Stage and read back the frozen world and plans under their full content digest. Bind the compact URL version to the full world digest, placement and chunk formats, world ID, artifact hash and length. Reject a conflicting binding. Public reads require committed membership before cache lookup. Never infer membership from the presence of a stored version.
4. One conditional catalog write installs the membership, head and unique owner/game mapping together. All source writers must participate. The fake serializes only backend primitives across workers. Two publishers reaching the same generation produce one success and one conflict. A failed write leaves the previous head intact. After an ambiguous acknowledgement, read the authoritative owner status and version before retrying. The test loses the acknowledgement after commit, observes the new head from the other worker and rejects a stale replay.
5. Unpublish conditionally removes the head. The stable game mapping and historical URLs survive. This is public history, so removal of sensitive content would require separate revocation and cache invalidation. Import historical URLs only from independently verified publication records with matching bytes. The test models one trusted import and confirms exact output after a corrupt cold read and retry. No automatic fallback to legacy version objects.

For production, prefer a transactional catalog with conditions on all referenced source revisions, unique mapping, expected head and version binding. A single atomic envelope is viable only if it includes every participating writer. The proof uses one global generation, so unrelated updates can invalidate previews. Separate unconditional object writes, a local lock or checking object metadata before writing leave a race. Require immutable storage permissions, authoritative versioned source reads, bounded asynchronous I/O, an operation ID for ambiguous retries, and audited migration and rollback before switching readers. Fence legacy writers during cutover. Reclaim unreachable staging objects only after a grace period and rechecking committed references and pending operations. Preserve old formats and generators for every retained URL.

## Capacity and local results

Eight hot or cold historical readers returned exact A while C normalization was paused with B active. Cold A restored once. Eight held response writes kept their permits until completion, the ninth got 503 and a later retry succeeded. The process reservation pool is 512 MiB. Each worker reserves 160 MiB for three 32 MiB revision slots and 64 MiB for preparation. Requests reserve 40 MiB each through response completion. One worker allows eight requests, two allow four total. A third worker is refused to preserve request capacity.

The adapter limits combined saved inputs to 4 MiB, each artifact to 8 MiB and the catalog to 1 MiB and 2,048 versions. The fake caps blob storage at 128 MiB. Exceeding the input cap returned 503 while an older public URL remained readable.

| Normalized scene | Estimated bytes for one revision | Repeated scenes admitted / refused | Approx. retained bytes | Traversal p95 ms |
|---|---:|---:|---:|---:|
| 50,000 authored tiles | 13,916,160 | 2 / 3 | 12,490,712 | 2.02 |
| 20 wide rules | 5,308,416 | 7 / 8 | 834,560 | 2.65 |

One local Release run. Repeated scenes test the estimator on normalized models, independently of serialized input caps. The continuation matrix returned matching digests. Cold batches of eight took 43.71 ms for one continuing rule, 39.87 ms for the blocked preview and 85.85 ms for the publishable mixed scene. Keep the [earlier ranges](README.md) for comparison.

These reservations do not enforce an RSS ceiling. Verify peak memory including deserialization, serialization and slow clients, cancellation, latency under sustained concurrency, actual store consistency and cross-process failure recovery on separately authorized infrastructure. Device gates include tracing the previous long frame and measuring frame times, asset loading and traversal with real scenes. Merge, remote validation, device work and deployment remain on hold.
