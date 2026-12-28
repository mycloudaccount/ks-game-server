# #155 isolated optimization results

**Keep the experiment in review.** Nearby server time improved substantially. Wide-spacing cold jumps, snapshot memory and browser stalls still need work. No generator activation, persistent contract, creator limit or change to published versions.

## Server

Run `dotnet run -c Release --project tools/PlacementBench -- --compare`. Three local processes, same order. See [fixtures](RevisionResults.md). Legacy is the existing public generator. Planned is the previous planner. Indexed adds a private JSON snapshot with one canonical world version calculation and bounded natural-fit pages for wide spacing. Legacy is a performance comparison. Document equivalence is checked against planned.

Milliseconds for generation through JSON serialization. Nearby covers 32 chunks forward and back, distant covers 32 seeded random requests. Medians across runs except worst is the largest individual sample. Setup includes capture and planning where applicable. First includes first-use costs, particularly the first legacy row. Allocations are bytes per request on the calling thread. Retained is approximate managed heap growth in bytes after forced collection, excluding the caller's input, subject to runtime pooling and initialization. No peak RSS measurement.

| Fixture | Path | Setup | First | Nearby p95 | Worst | Alloc | Distant p95 | Worst | Alloc | Retained |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| authored-all | legacy | 0.01 | 432.12 | 23.46 | 37.67 | 646140 | 116.15 | 159.81 | 4223665 | 2091768 |
| authored-all | planned | 783.41 | 14.88 | 7.77 | 13.96 | 642551 | 7.82 | 8.73 | 645273 | 2493456 |
| authored-all | indexed | 574.51 | 1.9 | 1.33 | 7.24 | 141723 | 1.35 | 1.55 | 144691 | 4203168 |
| large-all | legacy | 0 | 37.73 | 40.53 | 46.84 | 3121393 | 80.65 | 89.58 | 6697754 | 7341432 |
| large-all | planned | 357.51 | 35.04 | 38.37 | 49.29 | 3116970 | 39.18 | 46.39 | 3119960 | 2540080 |
| large-all | indexed | 724.25 | 0.99 | 1.16 | 3.22 | 140093 | 1.6 | 4.72 | 143612 | 9512800 |
| optional-stress | legacy | 0 | 13.35 | 16.73 | 20.3 | 4179792 | 16.27 | 17.07 | 4183726 | 1360 |
| optional-stress | planned | 0.92 | 46.31 | 53.63 | 66.9 | 4638421 | 56.18 | 65.38 | 4649787 | 1856 |
| optional-stress | indexed | 1.07 | 48.52 | 1.75 | 2.91 | 271993 | 50.35 | 55.21 | 4690435 | 491944 |

The 50k snapshot adds roughly 7 MB over the previous plan while the source is still held. Prefer owning one validated deserialized revision at load and budget resident bytes across revisions before any integration. The optional fixture held 96 pages and 6,912 candidates after scattered access. Pages are 512 columns, bounded to 96 pages and 32,768 retained candidates per plan. FIFO eviction removes reuse only. Oversized pages bypass storage. Cold page creation is serialized per plan and can delay other readers. Profile cold and concurrent distant access before adoption. No external lookup uses a short version string as authorization or artifact identity.

## Explorer

Disposable harness using editor fad892bcc583c5e298e4bc277227056bbd5730e5 and the [previous protocol](https://github.com/mycloudaccount/ks-game-editor/issues/155#issuecomment-7958154377). Desktop 1280×720 and phone-sized 390×844, headless Edge D3D11, fixture textures and placeholder character. Scripted 128 tiles/s, eight seconds out and back. Seven startup requests excluded. Each of the 18 client traversals made 13 further requests, so nearest-rank chunk p95 equals worst. Browser fetch includes transfer through body read. Frame is the time between Explorer updates. Mid-play response delay is 100 ms except for large. Two-client rows ran together. Each path used the same fixture and chunk stream. The indexed plan was built before entry and chunk zero warmed during version discovery. Compare within this session because machine timing differed from the previous report.

| Fixture | Path | Client | Frame p95 ms | Worst ms | Frames >50 ms | Chunk p95 / worst ms | Min buffered | Incomplete three-chunk views |
|---|---|---|---:|---:|---:|---:|---:|---:|
| large-all | legacy | desktop | 34.9 | 47.2 | 0 | 111.5 | 7 | 0 |
| large-all | planned | desktop | 35.5 | 44.2 | 0 | 119.8 | 7 | 0 |
| large-all | indexed | desktop | 34.1 | 42.7 | 0 | 59.7 | 7 | 0 |
| optional-stress | indexed | phone | 41.5 | 1328.7 | 4 | 1416.7 | 5 | 4 |
| optional-stress | planned | phone | 41.3 | 113.6 | 3 | 252.4 | 7 | 0 |
| optional-stress | legacy | phone | 39.7 | 109.7 | 2 | 232.8 | 7 | 0 |
| authored-all | legacy | desktop pair | 35.8 | 44 | 0 | 178 | 7 | 0 |
| authored-all | legacy | phone pair | 35.7 | 47.6 | 0 | 191.1 | 7 | 0 |
| authored-all | indexed | desktop pair | 34.4 | 42 | 0 | 177.7 | 7 | 0 |
| authored-all | indexed | phone pair | 34.4 | 44.8 | 0 | 172.1 | 7 | 0 |
| authored-all | planned | desktop pair | 36.4 | 46.6 | 0 | 189.4 | 7 | 0 |
| authored-all | planned | phone pair | 34.7 | 44.8 | 0 | 187.1 | 7 | 0 |
| optional-stress | legacy | phone | 36.9 | 110.7 | 2 | 248.7 | 7 | 0 |
| optional-stress | planned | phone | 40.5 | 113.6 | 3 | 308.3 | 7 | 0 |
| optional-stress | indexed | phone | 37.7 | 117.7 | 3 | 241.6 | 7 | 0 |
| optional-stress | planned | phone | 38.3 | 137.8 | 2 | 260.2 | 7 | 0 |
| optional-stress | indexed | phone | 37.1 | 106.4 | 3 | 228 | 7 | 0 |
| optional-stress | legacy | phone | 38 | 125.6 | 2 | 257.9 | 7 | 0 |

No sampled missing player chunk, camera-span mesh gap or mid-play cover. The first indexed optional traversal had a 1,328.7 ms frame, four updates with incomplete surrounding views and only 13 observed boundary changes versus 14 elsewhere. Treat this as a potential regression. Do not infer phone smoothness from viewport size or mesh presence.

Three further optional phone viewport traces (indexed, legacy, indexed) produced frame p95/worst of 35.2/574.5, 35.3/94.4 and 34.8/84.3 ms. Chunk p95/worst was 705, 225.3 and 205 ms. The first trace briefly lacked a neighboring mesh. For its 705 ms chunk at x-index 5 the server measured 1.72 ms and the local proxy measured 118 ms through its artificial delay before sending. Browser scheduling, interception, transport and rendering remain unisolated. Capture browser main-thread and GPU traces with real assets before rollout.

## Safety and scope

Tests compare full serialized documents including versions, priorities as reflected in winners, actual winner suppression, protected edits, negative coordinates, seams, extent edges, eviction and concurrent reads. Changing rules, marker locations or stamp cells changes a newly captured version while the old capture stays stable. Capture requires stable validated inputs. Keep plans isolated by authorized owner and complete immutable identity. Before persistence, verify trusted manifest, digest, schema and input bounds, pin active revisions and release idle references under a global memory budget. This prototype is local only.
