# #155 integration-acceptance corrections, batch 2 (disabled)

```sh
dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch2
```

## Changes

- **Recorded no-op receipts.** A delete that finds nothing commits its Idempotency-Key receipt too ("false"), so replaying that key after the id is re-created answers 404 again instead of deleting the new object. Games and all bundle kinds.
- **Client expected revision for games.** Catalog mode returns the game revision as the `ETag` response header on read and save (bodies unchanged). `If-Match` makes a save or delete conditional on that revision, and `If-None-Match: *` makes a save create-only. The expected revision is part of the request fingerprint. A draft loaded before a competing save and submitted after it answers 409 `stale` and never overwrites. A strict composition (`CatalogSources.RequireRevision`) answers 428 `revision-required` for an unconditional overwrite of an existing game. It is off by default so legacy clients keep working; new catalog-mode clients should send revisions.
- **Atomic unique names.** Stamps and characters claim a per-owner, case-insensitive name row (`name/...`) in the same transaction as the bundle. Renames and deletes release the old name. The controllers' name check is now one point read of that row.
- **Bounded listing.** Bundle listing rows carry a list summary (the document without its definition or effect payload), so list pages and filters read no documents. The partition read is bounded by the page limit and the request deadline, as before.
- **Revision-pinned sidecar reads.** Sidecar files carry the bundle revision in their ETag. `?rev=` pins a read to the revision a consumer holds; a superseded pin answers 409 `stale` instead of returning a file of another revision. The pin accepts the ETag exactly as asset responses publish it (`"v2-..."`, optionally weak).
- **Catalog upload URL.** Raw uploads in catalog mode return an empty `blobUrl` instead of a legacy store URL that would not resolve the committed bytes. Studio does not read it.

## What the checks prove (real API over HTTP)

1. No-op deletes replay as 404 after the id is re-created, for games and particle effects.
2. A stale draft (loaded before, submitted after a competing save) answers 409 `stale`, also on a resend with the same key, and never overwrites. After reload it saves. A stale delete is refused. The strict composition answers 428, accepts creates, and refuses `If-None-Match: *` on an existing game.
3. Two hosts racing for one stamp name give one 201 and one 409. Exactly one stamp holds the name. Rename and delete release names for reuse.
4. 250 stamps page as 200 + 50 without repeats or gaps, tag and search filters see every stamp, and neither the listing nor the name check reads a single document.
5. A read pinned to the ETag a consumer holds succeeds while current, answers 409 `stale` after another host replaces the sprites, and reads pinned to the current revision return a matching sheet and manifest.
6. After the 24-hour receipt window, resending a key answers 409 `key-expired` and writes nothing. The committed object stays readable.
7. Catalog uploads return an empty `blobUrl`.

## Still open

The rename/copy handshake with the Studio owner (Patches); published-asset pinning of effect and image bodies, which waits on the `assetsHash` interface confirmation; legacy-world import and cache reconciliation before any mode switch (hard gate); and the server round-trip of Patches' additive Story Screen fields (next).