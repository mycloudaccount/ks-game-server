# #155 paired traversal and active revision verification

**Recommendation** Keep the bounded index in review. The largest observed waits in this follow-up coincided with first-use WebGL work on all paths. A planner-specific frame regression is unconfirmed. The earlier 1.33 s incident lacked a GPU trace, so its cause remains open. Profile shader readiness with real assets and a physical phone before integration. Evaluate bounded prefetch for distant jumps separately. No new creator limits or live behavior changes.

## Browser controls

Disposable loopback harness on editor fad892bcc583c5e298e4bc277227056bbd5730e5, [same traversal protocol](OptimizationResults.md). Synthetic textures and character, actual Explorer stream and terrain meshes, Edge D3D11 on a desktop at 390×844. Each run used the same 20 optional rules with spacing 10k, 128 tiles/s out and back, and 100 ms proxy delay. Seven entry fetches then the same 13 chunks (4 through 10, then 2 down to −3). All 12 traversals crossed 14 boundaries. No sampled player or camera gaps, missing surrounding meshes or mid-play covers.

Randomized initial order rotated across three matched blocks for balanced positions. Each traversal used a fresh page context in one browser. Three controls then restarted the browser and local server separately for each path. Legacy is the public generator, planned the previous unindexed prototype, indexed the bounded page prototype. The server prepared the scene before play. Chunk zero was warmed before entry.

Edge DevTools trace categories included toplevel, devtools.timeline, gpu and blink.user_timing. The frame gap is between Explorer updates. Main and GPU columns show the longest overlapping renderer and GPU process tasks during the worst gap, plus the overlapping WebGL GetProgramiv call. Durations overlap and must not be added. GPU process time does not measure hardware utilization. Fetch is the slowest browser fetch through body read (also nearest-rank p95 with 13 samples). Server and proxy times are for that same coordinate. Proxy measures arrival through artificial delay before sending and includes server time. Browser time also includes scheduling, interception, transfer and callback delivery. Times in ms.

| Block | Path | Frame p95 | Worst | Frames >50 | Main | GPU | GetProgramiv | Chunk | Fetch | Server | Proxy |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | planned | 17.3 | 360.8 | 3 | 360.36 | 317.97 | 318.52 | 7 | 509.5 | 32.13 | 140 |
| 1 | legacy | 17.2 | 45.2 | 0 | 44.95 | 9.83 | 10.29 | 10 | 154.1 | 21.15 | 125 |
| 1 | indexed | 17.4 | 28.5 | 0 | 28.51 | 7.24 | 7.37 | 10 | 140.9 | 5.6 | 123 |
| 2 | legacy | 17.3 | 28.3 | 0 | 27.97 | 4.93 | 5.31 | 4 | 152.3 | 14.87 | 128 |
| 2 | indexed | 17.3 | 29.8 | 0 | 29.44 | 8.3 | 8.63 | 10 | 138 | 10.73 | 122 |
| 2 | planned | 17.3 | 34.5 | 0 | 34.36 | 5.74 | 6.12 | -1 | 172.4 | 33.15 | 145 |
| 3 | indexed | 17.3 | 27 | 0 | 27.02 | 8.63 | 9.2 | 9 | 135.4 | 4.4 | 117 |
| 3 | planned | 17.3 | 36.3 | 0 | 36.04 | 7.58 | 7.95 | -2 | 175.8 | 32.83 | 146 |
| 3 | legacy | 17.3 | 33.3 | 0 | 33.06 | 9.66 | 10.08 | -1 | 147.6 | 6.64 | 123 |
| restart | indexed | 17.4 | 222.1 | 3 | 221.64 | 196.41 | 196.49 | 7 | 320.9 | 0.79 | 104 |
| restart | legacy | 17.3 | 229.4 | 3 | 228.67 | 201.47 | 200.84 | 7 | 318.1 | 4.33 | 114 |
| restart | planned | 17.4 | 248.1 | 3 | 247.69 | 213.87 | 214.25 | 7 | 334.4 | 20.52 | 135 |

Only the first traversal of each fresh browser exceeded 50 ms per frame. Each restart hit a long WebGL program query about one second into travel, overlapping a command-buffer wait. Chunk 7 had the slowest observed fetch in each restart. Those server requests completed in 0.79–20.52 ms. The controls implicate browser first-use costs, without proving that every stall has that cause. Browser data is local observation from disposable instrumentation, outside the server benchmark CLI.

## Server and memory controls

Run `dotnet run -c Release --project tools/PlacementBench -- --verify-active` three times. Each run warms both capture paths and retains the same four distinct source worlds with 50k authored tiles each. Each prepared revision renders chunk zero. The prior full-copy control retains a deserialized graph, canonical version and plan. The new capture copies the edit containers and shares only immutable sealed leaves composed of strings and integers. Other nested data stays privately copied. Tests mutate source lists after capture and verify exact canonical version and chunk output across multiple scenes.

| Active revisions | Full copy, median bytes | Shared leaves, median bytes |
|---|---:|---:|
| 1 | 9,511,888 | 2,946,528 |
| 4 | 38,023,200 | 11,762,000 |

About 69% less **additional managed memory** with inputs still resident. Forced-GC deltas exclude input graphs and are sensitive to runtime pools. Shared leaves remain live if the source is released, so these figures cannot be used as total process memory or admission budgets. Retain per-revision ownership and enforce aggregate memory limits before integration.

The optional workload alternated positive and negative jumps in steps of 600 chunks on each side for 32 disjoint windows, then immediately repeated each request. Server document construction only. Every cold and repeat document matched the previous planner byte for byte after serialization. Each run ended at 96 pages and 6,684 candidates.

| Run | Cold p95 ms | Cold worst | Repeat p95 | Repeat worst |
|---|---:|---:|---:|---:|
| 1 | 49.64 | 52.52 | 8.42 | 13.93 |
| 2 | 29.33 | 32.92 | 1.66 | 10.48 |
| 3 | 34.46 | 34.87 | 11.40 | 12.44 |

Cold distant fills remain measurable. These are sequential tests and do not bound queueing behind concurrent misses.
