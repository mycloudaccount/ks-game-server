# Scene revision experiment for #155

Run `dotnet run -c Release --project tools/PlacementBench -- --revisions` from the server root. These are medians of three full local runs on .NET 10.0.16 with 16 logical processors. Times are milliseconds. Fixtures run in the same order each time. The first row includes first-use runtime and serialization overhead. Use the separate child process results for comparisons across fresh processes.

## Decision

Keep required coverage explicit. Require the center and exactly the requested finite returns on each side for repeating rules. Search for natural fits first, then allow bounded changes within the existing protections. Block publication with rule, anchor and reason for every unresolved obligation. Reject oversized schedules before placement. The prototype limit of 8,192 is a safety bound for this experiment, not a proposed creator limit.

Offer continued repeats outside the required range only as a separate opt-in, deterministic, natural-fit opportunity on the same grid. Skip occupied or protected sites, never grade optional sites and never count an optional placement toward a guarantee. That continuation is a proposal, unimplemented here. Preserve legacy behavior until explicit upgrade.

Freeze the reviewed plan once per immutable revision. Include normalized scene data, rule and asset versions, coverage policy, generator and format in the production key. Load once across players before revealing the scene, with loading feedback. Restore the spatial index from saved results. On a missing or invalid artifact, queue one preparation job outside chunk handling. Cancel superseded previews and verify revision identity before display or publication. Preserve the last published revision on failure.

## What blocked publication

Valley with the portal and optional tree had **584 failures in 6,666 targets**. The center at 62 failed. The next failures were 704, 896, 1088, -1157 and 2624. In 574 failed windows there was no five-column span free of beach columns within ±32. The other ten also failed the safety checks despite a beach-free span. This test does not isolate the precise reason for those ten. Three returns per side still failed at 62 and 704. With seed 81 the center succeeds, but two of seven requested sites fail. Fewer obligations cannot repair an unsafe center.

## Preparation and recovery

Suffixes count requested returns per side. All covers the finite playable extent, chunks −10,000 through 10,000. Natural uses seed 81. Portal uses Valley's original seed. Bridge repeats every 160 columns. Authored includes two required rules, optional trees, start, checkpoint, arrival, exit, hand placement, 8,192 tiles and 512 erasures. Large increases tiles to 50,000. Optional stress has 20 identical optional rules with spacing 10,000.

| Fixture | Targets | Failed | Centers failed | Open | Write | Read | Restart view | Restart total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| natural-0 | 1 | 0 | 0 | 226.69 | 6.44 | 7.57 | 343.76 | 617.51 |
| natural-3 | 7 | 2 | 0 | 19.96 | 0.74 | 1.41 | 373.96 | 645.74 |
| natural-all | 6666 | 592 | 0 | 219.96 | 12.97 | 36.73 | 403.17 | 659.29 |
| portal-0 | 1 | 1 | 1 | 13.58 | 0.96 | 1 | 352.34 | 631.1 |
| portal-3 | 7 | 2 | 1 | 10.83 | 0.94 | 1.22 | 353.88 | 618.43 |
| portal-32 | 65 | 11 | 1 | 12.94 | 0.84 | 1.13 | 365.97 | 610.36 |
| portal-all | 6666 | 584 | 1 | 87.06 | 5.9 | 21.5 | 417.23 | 687.25 |
| bridge-all | 7999 | 1965 | 1 | 369.85 | 9.04 | 23.05 | 572.21 | 806.97 |
| authored-3 | 14 | 4 | 1 | 41.31 | 4.05 | 8.96 | 429.99 | 704.18 |
| authored-all | 4471 | 755 | 1 | 164.16 | 7.86 | 27.47 | 536.58 | 780.29 |
| large-all | 4471 | 761 | 1 | 363.35 | 20.22 | 65.43 | 847.72 | 1146.31 |
| optional-stress | 0 | 0 | 0 | 139.2 | 1.33 | 0.83 | 499.43 | 745.39 |

Open measures a loopback HTTP POST of pre-serialized normalized input to an already started Kestrel host through placement, eight generated chunk documents, response transfer and client decode. Write separately freezes, serializes, hashes and writes local JSON. Read includes local file read, digest and revision checks, deserialization and rebuilding reservation buckets without fit search. Restart view measures the first eight-chunk request on a new host using that file. Restart total includes process launch through exit. The OS file cache may be warm. Blocked results are replayed solely for measurement. No live publishing, browser rendering, cloud storage, production controller or remote network latency is included.

## Streaming

| Fixture | Sequential p95 | Reverse p95 | Random p95 | Eight warm p95 | Eight cold max |
|---|---:|---:|---:|---:|---:|
| natural-0 | 2.66 | 2.42 | 2.32 | 3.46 | 7.72 |
| natural-3 | 2.52 | 2.75 | 2.34 | 3.61 | 5.91 |
| natural-all | 1.91 | 1.99 | 2.11 | 5.36 | 41.39 |
| portal-0 | 1.91 | 1.81 | 1.84 | 2.62 | 4.99 |
| portal-3 | 1.07 | 1.24 | 1.23 | 1.88 | 4.4 |
| portal-32 | 1.07 | 0.92 | 0.91 | 1.99 | 5 |
| portal-all | 0.97 | 0.88 | 1.07 | 4.53 | 21.54 |
| bridge-all | 0.87 | 0.92 | 0.87 | 4.31 | 29.34 |
| authored-3 | 4.3 | 4.33 | 4.26 | 9.44 | 19 |
| authored-all | 4.01 | 4.56 | 4.5 | 8.56 | 29.73 |
| large-all | 16.17 | 16.44 | 15.9 | 37.29 | 129.57 |
| optional-stress | 19.54 | 17.56 | 17.41 | 38.23 | 36.53 |

Per-request timings include loopback HTTP. Each order used 48 samples (16 for optional stress), with both extrema in random access. Eight clients requested different chunks concurrently after eviction, sharing one restore. Cold max is the slowest client per trial, then the median across trials. Warm batches then reused the plan. Independent builds matched byte for byte. The first view matched after replay and restart. Chunk hashes matched preview in each access order. Counters detected no streaming rebuilds.

The slowest open was 371 ms and the slowest process round trip was 1,154 ms, inside the suggested five-second preparation window locally. The largest miss reached 133.46 ms and optional stress reached 47.58 ms for warm concurrent p95. Preload before play and profile indexing authored edits and optional work before rollout. These results do not establish smooth frame delivery.

A simulated marker edit canceled an active bridge build in 0.39–0.44 ms. Four pending edits were canceled inside the debounce interval. Only the latest preview was accepted, 503–529 ms after the last edit including 150 ms debounce and eight serialized chunks. This was an in-process simulation.

## Storage and managed memory

| Fixture | Input bytes | Snapshot bytes including input | Allocated bytes | Approx. retained bytes |
|---|---:|---:|---:|---:|
| natural-0 | 983 | 1102 | 14256 | 3328 |
| natural-3 | 983 | 1758 | 16648 | 4024 |
| natural-all | 986 | 750053 | 6540568 | 2633200 |
| portal-0 | 985 | 1134 | 10968 | 2688 |
| portal-3 | 985 | 1763 | 16664 | 4552 |
| portal-32 | 986 | 8278 | 79472 | 29672 |
| portal-all | 988 | 746894 | 6530544 | 2632264 |
| bridge-all | 810 | 1774666 | 13481648 | 5202208 |
| authored-3 | 498532 | 500406 | 3118056 | 1184848 |
| authored-all | 498535 | 1220310 | 9743920 | 3784768 |
| large-all | 2973377 | 3698279 | 25078080 | 9645424 |
| optional-stress | 4278 | 4301 | 26112 | 6704 |

Allocation measures the reading thread. Retained is the approximate managed heap change across forced collections while keeping the restored view live. Neither measures peak process memory. The local format assumes trusted artifacts. Validate provenance and bounds before adopting persistence beyond this experiment.
