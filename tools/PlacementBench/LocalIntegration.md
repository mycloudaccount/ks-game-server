# #155 local server integration, first slice

This is a review boundary in the server library. `PlacementSession` is internal and lives in one process. It does not register routes, persist a new world, or activate Studio or Explorer. The existing preview route receives settings without all placed tiles and actor routes. Its old builder and the legacy publisher therefore reject explicit opt-ins until a full-input adapter exists. Draft storage is unchanged.

## Input contract

To opt in, set `placementVersion` on the scene's generation settings. Example for a required rule:

```json
{
  "placementVersion": "planned-v1",
  "seed": 81,
  "intendedArea": { "startX": 0, "endX": 128, "fadeWidth": 16 },
  "rules": [{
    "stamp": "portal", "fit": "FlatMain", "required": true,
    "sameStampSpacing": 96, "anyStampSpacing": 12, "chance": 1,
    "repeatPastEdge": 192, "guaranteedRepeatsPerSide": 0,
    "continueNaturally": false
  }]
}
```

Required rules explicitly specify zero or more returns per side. The center is always an obligation. Positive counts and natural continuation require a positive validated interval. Continuation is off by default. It tries exact exterior anchors beyond the finite range, skips unsuitable locations and never grades. Independent opportunistic rules use the existing chance, edge range and spacing selection on natural ground. Repeated references to a library stamp must agree on layer. Authored paths are protected conservatively across the full horizontal patrol span. Marker and edit protection remains column-based. Without opt-in the new fields are omitted from normalized legacy definitions, retaining golden version hashes. Mixed worlds retain legacy generation for unmodified scenes.

## Lifecycle and bounds

- Allocate a session per authorized owner/game/world using trusted identity. Supply the complete Studio game and its resolved stamp and character libraries to Prepare. Identity within that scope includes the placement schema, chunk format and full canonical digest of the normalized world. A change anywhere in that world invalidates the draft. Normalization runs on edits, never per chunk.
- Preview returns warnings and unresolved obligations, including scene, zero-based rule index, side, occurrence and anchor. Invalid inputs and over-budget schedules fail before publication. The local planner refuses schedules over 8,192 targets per scene and never truncates. This is a prototype resource bound, pending production admission measurements.
- Publish verifies the exact active draft and swaps a single in-memory pointer only after all scenes pass. Published readers retain their revision during a concurrent change. Failed or stale attempts preserve the old pointer. Discarding a draft leaves publication intact. There is no durable pointer or restart recovery in this slice.
- Demand and explicit destination requests share work within a revision. Eight slots, 1 MiB total retained serialized chunk payload, at most one speculative task per revision. Faults remove entries for retry. Eviction preserves the plan. Returned bytes are defensive copies. These limits exclude temporary buffers, requests, source data and placement indexes. Process-wide admission, cross-worker sharing and persistent recovery still need a separate adapter.

## Local evidence

Run `dotnet test KingdomStack.World.Tests -c Release` and `dotnet run -c Release --project tools/PlacementBench -- --session` from the server root.

225 Release tests passed including legacy golden output, mixed worlds, complete serialized chunk parity after eviction, markers and patrols, authored edits, conflicts, scope isolation, concurrent requests, failed fills and publication, cancellation and invalidation. Three fresh Release runs, 50k first each time. Entry includes normalization, plan creation and eight serialized preview chunks. Then the same revision is published locally and 104 requests travel forward and back. Each run asserts one plan build and compares the eight regenerated documents after eviction.

| Fixture | Prepare ms | Entry ms | Published p95 ms | Worst ms | Entry thread allocated MB | Approx. managed delta MB |
|---|---:|---:|---:|---:|---:|---:|
| 50,000 authored tiles | 237–319 | 283–386 | 1.37–1.78 | 19.36 | 27.1–27.3 | 12.77–12.85 |
| 20 optional rules, spacing 10,000 | 1.38–2.58 | 85–99 | 2.17–2.84 | 7.04 | 7.29 | 0.83 |

Managed deltas use forced collections with the input alive, excluding original input memory and including runtime startup noise. No HTTP, browser, network, physical device or remote deployment is involved. No conclusion on Studio panning or physical phone frame delivery. The previous 1.33 s outlier remains unexplained. See [prior rendering evidence and remaining gates](IntegrationProposal.md). Coordinate with #154 before any shared editor change.
