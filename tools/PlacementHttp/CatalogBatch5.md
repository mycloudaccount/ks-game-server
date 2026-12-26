# #155 batch 5: atomic move/copy of a game (`POST /api/games/{fromId}/move`)

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch5` (8 checks, offline, no cloud).

This is the route proposed on #153. Hazel accepted it under the #59 review, and Patches confirmed it for Studio's client
rules in `moveMachine.ts`.

## Request

`POST /api/games/{fromId}/move` takes this body:

```json
{ "toGameId": "story", "name": "Story", "document": { … }, "keepSource": false }
```

`game` (the legacy payload) is accepted instead of `document`. The body is the document as it should be stored at the
destination: its embedded id and name are the destination's, and they are checked exactly as `POST /api/games` checks
them (shared `PrepareSave`). The headers are:

- `Idempotency-Key` (required). Studio sends `[A-Za-z0-9_-]{8,128}`. The server accepts any non-blank key up to 200
  characters.
- `If-Match: "<source revision>"` (required).
- `If-None-Match: *` (the destination must not exist, which is always enforced).

## Behaviour (`CatalogSources.MoveAsync`)

One catalog transaction reads the source and destination rows in the same snapshot. It writes the destination and,
unless `keepSource`, tombstones the source. The checks:
- the source must still be at the If-Match revision (409 `stale`);
- the destination must not exist (409 `stale`);
- the key and If-Match are required (428 `revision-required`);
- exactly one of `document` and `game` (400); a legacy `game` payload must embed the destination id and name (400);
- a copy (`keepSource`) condition-checks the source rows in its transaction, so a concurrent source edit makes it 409.

The response carries the destination's `ETag`.

The receipt fingerprint covers both paths, `keepSource`, the exact payload digest, its metadata and the source
revision. A resend with the same key, on any host, returns the original body and ETag and writes nothing. The same key
for a different request answers 422 `key-reused`.

A missing source answers 404 `source-missing`. It is recorded as a definite no-op receipt, so the same key keeps
answering 404 after the id is created. Keys are owner-scoped, so another owner's game answers byte-for-byte like a
missing one.

Publication rows are not touched, so a world published from the source keeps serving under its existing link.

The legacy (S3) composition has no atomic move. There the route answers 501 before any storage call.

## Startup

This adds one route. The baseline comparison now takes a reviewed list of expected differences,
`tools/StartupInventory/expected-changes.txt`, which holds exactly `routes => POST api/games/{fromId}/move`. Any other
difference fails the comparison, and so does a missing listed one. Registrations, probes and storage calls are
unchanged.

## Checks

1. **Move and replay.**
   - The move is one transaction: the destination holds the sent document, the source is gone, and the listing shows
     only the destination.
   - The response ETag equals the destination's.
   - A resend on another host returns the identical body and ETag and writes nothing.
   - The same key with `keepSource` or the payload changed answers 422.
2. **Copy.** With `keepSource`, the source keeps its revision and the copy's ETag is returned.
3. **Refusals.**
   - A stale source revision and an existing destination answer 409.
   - No key or no If-Match answers 428.
   - An embedded id or name that is not the destination's, or a move onto itself, answers 400.
   - None of these stores anything.
4. **Missing and privacy.**
   - A missing source answers 404 `source-missing`, and replaying its key after the id is created still answers 404.
   - Another owner's game answers exactly like a missing one and is untouched.
5. **Race.** Two moves of one source race across two hosts. Exactly one commits, the other answers 409, and no second
   copy is left.
6. **#62 review edges.**
   - A body with both `document` and `game` answers 400.
   - A moved legacy payload must embed the destination id and name, or it answers 400. An ordinary save keeps its looser rule.
   - A valid legacy copy succeeds.
   - A copy whose source is edited between its read and its commit answers 409 and writes no copy. The copy's transaction condition-checks the source rows. With that check removed, this check fails (200), which I confirmed locally.
7. **Published link.** After the move, the world published from the source serves the same world document and chunk
   bytes.
8. **Legacy.** The route answers 501 and writes nothing.