# #155 legacy extractor (disabled, offline)

Separate .NET tool for item 1 of the [integration proposal](../PlacementHttp/IntegrationProposal.md). It is not referenced by the API, so it never ships in the Lambda package. It has no startup hook, no HTTP endpoint and no ambient target selection.

## Status

- Implemented: key classification, paginated inventory with caps, drift and resume rules, semantic verification, and digest staging against an abstract target.
- Not implemented on purpose: a real S3 transport. `inventory`, `stage` and `verify` refuse to run until a transport and a signed-off dev manifest are separately approved. The source interface (`IExtractSource`) only has list and read operations.

```sh
dotnet run -c Release --project tools/LegacyExtract -- check
```

The check suite uses in-memory buckets and fake identities. It needs no network and no credentials.

## Key layout it expects (bucket-relative)

| Keys | Kind |
| --- | --- |
| `user-games/games/users/{scope}/saves/{game}.json` | Save (canonical `ks.game` or legacy envelope) |
| other keys under `.../saves/` | Upload, tracked separately |
| `game-assets/stacks/users/{scope}/stack-stamps/{id}/{definition.json,preview.png}` | Stack stamp bundle |
| `game-assets/characters/users/{scope}/characters/{id}/{definition.json,thumbnail.png,sprites.png,sprites.json}` | Character bundle |
| `worlds/published/{world}.json`, `worlds/versions/{hash}.json`, `worlds/games/{owner}/{game}.json` | Head, version, game link |
| `chunks/{version}/{scene}/{cx}.json` (separate chunks bucket) | Chunk |

Any other key under an allowed prefix is a blocking finding. Prefixes outside the dev manifest are never listed.

## Stop conditions

Refusals (the run ends): unsigned or incomplete manifest, account/region/bucket mismatch, caps (32 heads, 2,048 objects, 8,192 metadata rows, 128 MiB, ten minutes, one restart), cursor loop, unordered pages, ETag or size change while reading, second-pass drift, resume against a different manifest or a changed last page.

Blocking findings (the manifest is produced but cannot be staged): unclassifiable keys, duplicate normalized IDs, id or owner mismatches, unsupported or unparseable saves, partial bundles, cross-owner references, world hash mismatch, orphan heads, ambiguous game links, and chunks with unknown provenance, stale bytes or no compatible generator.

Informational: uploads, recorded sprite absence, unpublished game links, historical versions kept as history, heads without a game link.

## Known limits

- Embedded owner evidence is checked only in `ownerKey`, `owner` or `scope` fields when present.
- Chunk comparison needs a `ChunkReference` that regenerates expected bytes. The real generator is not wired in, so against real data every chunk currently stops the run until one is supplied.
- `NamespaceReady` is true only for the five exact approved roots, no scope restriction and `FullNamespaceReconciliation = true` in the signed-off manifest. It describes staging input only and is never an activation or cutover claim. Overlapping prefixes are refused.
- Every listed row (classified or not) spends the object and byte caps. One time budget covers listing, the second pass, semantic verification, staging and resume. Re-reads must match size, ETag/version, bytes, content type and metadata.
- Stage recomputes the digest over generation, dev manifest, entries and findings, re-runs verification against the source, and never trusts caller-supplied findings.
