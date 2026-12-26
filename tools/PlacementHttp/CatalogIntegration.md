# #155 integration-acceptance corrections, batch 1 (disabled)

```sh
dotnet run -c Release --project tools/PlacementHttp -- --catalog-integration
```

## Changes

- **Machine-readable outcomes.** Every refused or undetermined catalog write carries an outcome in the problem body (`outcome`) and the `X-Ks-Outcome` header: `stale` (409, the object changed since it was read: keep the draft, reload, resolve), `retry` (409 or 503, definitely not committed: retry the same request and key), `fenced` (409, the route is frozen or rotated: stop and refresh routing; also legacy writers fenced by the injected registry), `unknown` (503, the outcome could not be established: resend the same request with the same Idempotency-Key, never start a new save), `busy` (503 from the registry admission gate), `key-reused` (422) and `key-expired` (409).
- **Durable retry identity.** An optional `Idempotency-Key` header, scoped to the authenticated owner, applies to game save, raw upload and delete and to stamp, character, sprite and particle-effect writes and deletes. The receipt (request fingerprint and result) is committed in the same transaction as the write, so a resend after a lost response, an unknown outcome or a restart returns the original result exactly once. A different request with the same key is refused. Receipts are operation rows, so they count toward the 4,096 pending-operation quota and expire after 24 hours like other receipts. The key is supplied by the composition (`CatalogSources.RequestKey`); ordinary start-up is unchanged.
- **Bounds.** Raw uploads are read with a running limit (8 MiB), so an oversized body is refused while reading instead of being buffered first. The registry gate already refuses declared lengths over 4 MiB with 413. Each private body staging or read has its own deadline (20 s) inside the request budget and reports `retry` when it runs out.

## What the checks prove (real API over HTTP)

1. Outcomes: a lost race answers 409 `stale`, a closed attempt 409 `retry`, a frozen route 409 `fenced` (games and stamps), an applied commit whose acknowledgement and resolving reads are lost 503 `unknown`. Resending with the same key recovers it with no second write. Admission refusals answer 503 `busy`.
2. Idempotency: same key and request return the original result and write once. A different request with the key answers 422 `key-reused` and writes nothing. Keys are per owner. A repeated delete replays 204. Two clients edit one stamp: the winner's response is lost, it restarts and recovers its single receipt (no 412, no second write), while the other client's stale draft is refused with 412, reloaded and resolved explicitly.
3. Bounds: one byte over 8 MiB answers 413 at the registry gate and 422 from the bounded reader without it; nothing is stored.
4. Chunk cache, authored world: three chunks of a catalog-published world are served, a cold host rebuilds identical bytes and cache headers, and neither host writes the chunk cache.
5. Mode switch: ordinary mode writes the chunk cache for a legacy-published world. After switching to the isolated registry, the host writes nothing and does not serve the unimported legacy world (404).

## Finding (held gate)

Before the extractor import and a cache reconciliation, a legacy-published world disappears from the API after the switch, while its cached chunk objects remain in the bucket and CloudFront would still serve them. The switch must come after import and reconciliation (proposal item 1).

## Still open from the #55, #56 and #57 reviews

Bounded paging and document reads for large owners (games, bundles and effects); revision-pinned sidecar reads for consumers; the name-uniqueness race; game response URLs from `GetUri`; the rename/copy handshake with the Studio owner; and published-asset pinning of effect bodies, which waits on the `assetsHash` interface confirmation.