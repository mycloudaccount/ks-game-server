# #155 slice 3: particle effects, chunk cache fence, baseline start-up (disabled)

```sh
dotnet run -c Release --project tools/PlacementHttp -- --catalog-slice3
dotnet run -c Release --project tools/StartupProof -- --writers
powershell -NoProfile -File tools/StartupInventory/compare-baseline.ps1
```

## Changes

- **Particle effects.** In catalog mode, foot-trail and landing-impact effects are single-document catalog bundles (`effect-footTrail`, `effect-landingImpact`). Worlds do not read effects today, so there is no registry source row, but every revision is in the ordered log for a later published-assets pin. With the registry injected but no catalog sources, legacy effect writes now hit the same `RequireLegacyWriter` fence as every other source writer (409), instead of writing the legacy store.
- **Chunk cache writer.** When the isolated registry is injected, `GET /chunks/...` still generates and serves the chunk with the same bytes and headers, but no longer stores it in the chunk bucket, built-in worlds included. Ordinary start-up still writes the cache.
- **Baseline start-up.** `tools/StartupInventory` uses only public API types, so the same source builds against any commit. `compare-baseline.ps1` builds a baseline commit (default `d3d68a5`, the reviewed #52 head) in a temporary worktree of this repository, publishes both APIs and compares the in-process route and registration inventories, nine in-process probes, the same probes against both published packages over loopback, and storage calls. The worktree and published output are removed afterwards.

## What the checks prove

- Slice 3 over HTTP (4 checks): 20 effect responses match an ordinary legacy host. In catalog mode, effects go only through the catalog and every revision is logged. 401 signed out, 404 for other owners. A frozen route answers 409 for every effect write. Built-in chunks are byte- and header-identical to an ordinary host for three coordinates; the ordinary host writes three cache objects and the fenced host none.
- Writer matrix (4 checks): control proves the effect and chunk rows are exercised. With the registry injected, every fenced row writes nothing, now including particle effects and the chunk cache. Still active by design and outside placement inputs: preferences, client messages and player memory.
- Baseline comparison: identical 65 routes, 272 registrations, in-process probes and packaged probes, and zero storage calls, between `d3d68a5` and this head.

## Carried to the integration acceptance gate (from the #55 and #56 reviews)

Durable client retry identity and machine-readable outcomes; atomic rename/copy handshake with the Studio owner; legacy URLs in game responses; bounded bundle paging and body reads for large owners; revision-pinned sidecar reads for consumers; name-uniqueness race on stamps and characters.
