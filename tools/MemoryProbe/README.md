# Player memory checks

Run `dotnet run --project tools/MemoryProbe` from the server root. The probe hosts the API's memory routes on a random loopback port with disposable identities, ephemeral Data Protection keys and conditional in-memory storage. It does not load the normal server configuration. The test-only player header is implemented only in this executable.

To exercise the same routes from Explorer, build this project, then run the following from the editor root with Edge installed.

```sh
node tools/save-integrity/two-tabs.mjs /path/to/MemoryProbe/bin/Debug/net10.0/MemoryProbe.dll
node tools/save-integrity/quick-exit.mjs /path/to/MemoryProbe/bin/Debug/net10.0/MemoryProbe.dll
node tools/save-integrity/account-isolation.mjs
```

## Two-tab checks

The two-tab fixture runs Explorer's WorldMemory module in Edge. One tab's PUT waits while a second tab commits. It checks both orders, concurrent checkpoint changes, resets, older clients, draft download and account/world isolation. The server probe also interleaves writes between reading a blob and conditionally replacing it.

## Storage review gate

Run `dotnet run --project tools/MemoryProbe -- --content-etags` separately. The default test store gives every write a new ETag. The extra mode derives equality from the bytes only, using SHA-256 as a deterministic stand-in. It makes no live S3 calls and does not predict literal ETag values.

The test holds a conditional progress upload after it reads a blob. Another request resets the journal, then the held PUT resumes. A fourth case goes from empty to populated to empty again. Every reset should cause the held PUT to return 412 and leave the reset intact. The command exits nonzero if a stale write succeeds. On the metadata-only implementation the changed-body control passes and the identical bound reset, identical legacy reset and ABA cases fail. With the storage revision, all four must change the stored bytes and ETag. Only the control changes the public state. The probe also checks for a fresh independent UUID on every successful upload, including legacy writes.

The data bucket is imported in `infra/aws/cdk/lib/api-stack.ts`. Its live encryption configuration was not inspected. [AWS documents how ETags depend on content and encryption](https://docs.aws.amazon.com/AmazonS3/latest/API/API_Object.html). Metadata is insufficient to guarantee a different ETag on each write.

## Contract and deployment order

Writer audit — The `MapPlayerMemory` registration in `WorldEndpoints` routes the legacy and bound full and place PUTs through the same conditional upload in `PlayerMemoryEndpoints.Handle`. Reset uses the full route. `AzureBlobProxyService.PlayerMemoryBlob` resolves the only production path for `world-memory/{worldId}.json`. Preferences and message state use separate files. No other writer to this path was found in the server repository.

The stored JSON has one additional top-level field, `_storageRevision`. Each upload attempt serializes a fresh server UUID alongside the gameplay fields. This changes the bytes even for repeated identical writes. `WorldMemory.Read` selects gameplay fields only, so caller values are ignored and GET omits the UUID. Old blobs need no migration. Their first successful write adds the field. Keep the conditional ETag checks and application revisions in metadata. Clients can reuse a write ID, so it cannot substitute for the storage UUID.

1. After clearance, upgrade the API first. Never split write traffic across old and new servers. Older writers can drop the field and restore the race. Pause all four memory PUT routes at ingress, drain outstanding writes and retire old instances including any automatic fallback targets. Verify the serving version on every target before reopening writes to the upgraded pool. For a disposable dev check after approval, repeat the reset cases against the configured bucket with isolated keys and verify changed ETags, stale 412s and preserved resets before wider rollout. All instances need the same ASP.NET Data Protection key ring and application name. On AWS the existing DataProtection SSM path provides this. Verify forwarding of the X-Memory-* headers and both bound paths through the dev proxy before releasing the client.
2. A signed-in GET of `/api/worlds/{id}/memory` returns the existing JSON with X-Memory-Owner (URI-escaped identity ID), X-Memory-Binding (12-hour protected owner and world binding) and X-Memory-Revision plus X-Memory-Progress and X-Memory-Position. Treat bindings as transient. Never log or persist them.
3. PUT the existing bodies to `/api/worlds/{id}/bound-memory` or its `/place` child. Send the binding and all three revisions, plus a fresh UUID in X-Memory-Write. X-Memory-Mode is `place` on the position route and `progress`, `both` or `reset` on the full route. Track progress and position independently. A position reply does not acknowledge journal changes that the tab has never loaded. Wrong or expired bindings get 403. Non-overlapping changes can commit against fresh storage preconditions. An incompatible change or exhausted conditional attempts return 412. Pause writes and offer the verified player a read-only local draft for download before explicitly discarding it to reload. Never retry through legacy endpoints.
4. Old clients keep their routes and limitations. The initial revision is the existing ETag or "empty" for a missing blob. Subsequent writes store memoryrevision, progressrevision and positionrevision in blob metadata. A missing field falls back to the original revision. A place write carries the current journal and checkpoints forward. Full writes advance the progress revision. A journal-only change keeps the latest position. A combined update also keeps the stored position if it advanced. Reset and legacy full writes invalidate outstanding positions as well. The storage path and public JSON schema stay unchanged. Position saves preserve the rest of the document.
5. To roll back Explorer, keep the upgraded API serving both contracts. If the API must roll back, pause and drain memory PUTs first. Keep them disabled until every writer runs a compatible build with this protection. A pre-bound server also lacks the required startup headers and routes, so revert Explorer and drain bound clients before reverting that far. Preserve the stored documents.
