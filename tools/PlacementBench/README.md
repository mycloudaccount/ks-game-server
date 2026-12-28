# Scene placement prototype · editor issue 155

Review only. The public generator still uses its existing placements. Only the test and benchmark assemblies exercise the internal plan through the existing chunk generator. No version, schema, preview or publication changes. A successful plan is not yet a publish authorization.

## Reproduce

From the server repository root, with .NET 10 available, run

```sh
dotnet test KingdomStack.World.Tests -c Release
dotnet run --project tools/PlacementBench -c Release
```

No credentials or storage are needed. Run the benchmark outside a debugger, without concurrent builds. It exits with an error on a different hash. Plan construction covers all target anchors in chunks −10,000 through 10,000. After a warmup the harness measures a fresh scene snapshot, then a first chunk using another fresh snapshot, 10,000 cached plan lookups and a sweep with a warm plan. It repeats those coordinates in reverse parallel order against another cold snapshot and seeded shuffled order on the original. A sweep samples 256 coordinates including both extremes, except max-spacing (32) and dense-optional (16). The automated tests separately check adjacent seam cells.

Cold here means an uncached scene in a running process. First chunk includes planning plus chunk generation. Warm chunks are regenerated each time. Byte figures measure managed allocations on the calling thread, not retained heap or peak process memory. Timings exclude HTTP, JSON transport, storage, rendering and Lambda startup.

## Local observations

One Windows Release run, .NET 10.0.16, 16 logical processors. Values are milliseconds unless specified. MB uses decimal units. The fixtures use [0,128) and the Valley scene with manual stamps removed. Houses use seed 51 and a 12×6 synthetic non-colliding facade fitted to Main. The other rows use seed 2024. Dense rows deliberately stress repeated built-in rules.

| Fixture | Targets | Blocked | Cold plan | Plan MB | First chunk | Warm chunk p95 | Bytes/warm chunk |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Single house plus optional tree | 1 | 0 | 1.21 | 0.017 | 1.86 | 1.05 | 40,925 |
| Bridge every 20,480 | 63 | 26 | 52.95 | 0.38 | 35.05 | 1.37 | 36,619 |
| Bridge every 5,120 | 249 | 79 | 105.43 | 1.65 | 89.56 | 1.06 | 37,760 |
| House every 4,096 | 313 | 32 | 85.54 | 1.58 | 85.15 | 0.74 | 40,863 |
| Portal every 192 | 6,666 | 584 | 345.46 | 11.52 | 317.29 | 0.86 | 38,093 |
| Bridge every 160 | 7,999 | 1,965 | 1,127.60 | 45.24 | 1,026.27 | 0.24 | 34,140 |
| 20 bridge rules | 7,980 | 7,668 | 237.99 | 8.28 | 214.47 | 0.39 | 34,930 |
| Two optional rules at max any spacing | 0 | 0 | 0.33 | 0.002 | 3.33 | 5.66 | 534,813 |
| 20 optional tree rules at max same spacing | 0 | 0 | 0.06 | 0.002 | 41.11 | 64.27 | 4,253,043 |

Warm plan lookup averaged 0.023–0.185 microseconds per measured case and zero measured allocations. Three earlier process runs measured 963–1,359 ms and 45–48 MB cold for the 7,999 bridge case. A 16-tile portal interval failed the 8,192-target preflight in 0.09 ms in the table run. It produces one explicit budget diagnostic and no partial required plan. The ceiling limits target count only. It cannot bound optional spacing work.

## Decision requested before integration

- Do not enable global repeats on request paths. Even a cached plan helps only if callers reuse the same immutable scene instance. A new deserialization or preview edit gives a cold plan. Treat 8,192 as a prototype rejection threshold. Only the single-target fixture consistently fits a proposed interactive cold budget of 25 ms and 1 MB here. Do not infer a safe cutoff from one machine. For another local slice, benchmark planning at publish time with compact indexed snapshots and bounded preview windows, including identical results at window boundaries. Test optional candidate indexing separately.
- Blocking every unsafe return across the entire streamed extent makes even the example portal unpublishable after opt-in. Keep the approved strict rule until review. Consider explicit finite return counts or a creator-defined extent for new scenes. Preserve legacy behavior and avoid silent omissions.
- The prototype reserves complete columns for authored edits and a two-column margin on each side of markers. Suppression blocks relocation in the matching required window. It rejects tall solid Main structures, unsupported deck shapes and ambiguous background fit overrides. It supports dry Main grading only. Explicit path masks, doorway/support metadata, actual playability checks, manual content parity and diagnostics in Studio still need agreement. Missing authored inputs must prevent activation.
- Check snapshot identity and invalidation, scene version selection, per-scene migration, history and protection contracts before exposing this to preview or publish. No Explorer placement implementation is needed.
