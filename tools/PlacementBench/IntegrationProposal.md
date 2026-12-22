# #155 final local proof and integration proposal

## Proposed minimum contract for a future integration

**Decision requested.** Keep the immutable plan. Approve explicit per-rule guarantees and a separate natural-repeat option for the next opt-in generator version. Authorize a later gated pilot only after device and service checks. Leave existing scenes on their current generator. No production path is enabled by this experiment.

1. **Creator meaning.** Every upgraded required rule requests its center and a finite count per side on the rule’s existing interval. Zero means center only. Nonzero counts require a positive interval and all footprints inside the supported extent. Beyond those slots an independent, default-off option permits natural-fit repeats on the same grid. Optional offers never grade terrain or substitute for failures. Protect authored tiles, erasures, suppression, markers and reserved sites. Preview reports rule, side, occurrence, anchor and reason for each blocked obligation. Block publication on any unresolved guarantee. Reject invalid schedules explicitly before work. Never trim them to fit a cache. Existing prototype limits require separate product review.
2. **One revision.** Resolve access first. Key by authorized owner, world and scene, full digest of canonical normalized inputs including referenced assets, generator and rule semantics, coverage settings and artifact schema. Preserve legacy version bytes and URLs. An upgraded generator needs its own namespace. Every change creates a new immutable key. Debounce previews, cancel stale builders and compare the current revision before display or publication. Opening or panning cannot mutate the plan.
3. **Prepare and publish.** One preparation operation yields revision identity, readiness, diagnostics and a server-owned artifact of ordered reservations and terrain changes. Rebuild spatial buckets on verified load. Preview and publish consume that identical artifact. Publish verifies the expected revision, permissions and zero blocked obligations before atomically switching the published pointer. Use existing chunk document shape. Resolve by published revision or authorized preview and coordinate. Do not trust a client-supplied plan or use a truncated URL hash for authorization.
4. **Admission.** Reserve bytes before loading. As an initial pilot policy, use at most 25% of the configured worker memory limit for all plans, active builds, page caches, in-flight buffers and hints combined. Charge measured resident bytes plus temporary headroom, enforce process limits separately and calibrate from peak RSS on the target worker. The previous 2.95 MB incremental result excludes live inputs. Keep at most 96 pages and 32,768 retained candidates per plan. Allow one speculative destination per active revision and at most two speculative fills per worker, subject to the byte budget. Pin active readers, evict idle entries by recency and expire abandoned previews. If insufficient, drop speculation first and queue preparation outside play or return retryable busy. No creator restriction follows from these numbers.
5. **Demand and recovery.** Share one in-flight result per authorized revision and coordinate. Individual cancellation detaches a waiter. Drop obsolete queued hints and discard completions for retired revisions. Give demand priority. Forecast only an explicit known destination with enough lead time. Do not predict arbitrary panning. Verify trusted manifest, size, digest, schema, counts, extents and protected placement bounds before accepting an artifact. On corruption or eviction, remove failed entries and coalesce recovery from a verified artifact outside the chunk handler. Preserve the last published revision and resident playable buffer. Never serve another revision as a substitute. Gate entry with honest progress, hold movement at the last safe boundary on exhaustion, and provide retry for persistent failure. Never display the scene loader mid-play.
6. **Rendering.** Before revealing the scene, have the engine prepare the finite material variants needed by the actual assets on the current graphics context. Use asynchronous readiness where available and a bounded fallback on unsupported devices. Key readiness to renderer settings, context and material versions. Invalidate on context loss. Never ship captured shader source as a production asset. The first playable view and its neighbors must be built before reveal.

## Real terrain materials before traversal

Disposable local harness, editor fad892bcc583c5e298e4bc277227056bbd5730e5, indexed server 33dd725f69ab25d7da75ea18fc431594f8a7c808. [Earlier paired protocol](VerificationResults.md). Used the actual Explorer terrain asset loader and a read-only Blender bundle containing the six basic tiles (SHA-256 EA63FDB621DDD371F243E2639CF5F4B9A04F80319691838DF3DF4EA79E3944F3). Character was a placeholder. No production asset equivalence or device claim.

One discovery run recorded the six WebGL link calls first encountered during traversal after nine startup programs. In a fresh Edge process per trial on AMD D3D11, replayed those shader sources and attribute bindings in the same context before scripted travel, polled KHR_parallel_shader_compile and verified link success. Deleted temporary programs. The engine still linked its own programs during play. Controls skipped replay. Only the harness used recorded source. This measures a known workload and driver reuse. It does not implement an entry screen or predict unseen variants.

Three ordered pairs, 390×844, optional stress fixture, 100 ms proxy delay, 14 crossings and 13 mid-play requests each. Frame time is the interval between Explorer updates. All times ms. Prelink is extra work before movement, excluding normal entry and the harness wait. Query is the GetProgramiv duration overlapping the worst frame. Fetch is the maximum browser request through body read.

| Pair | Mode | Prelink | Frame p95 | Worst | Frames >50 | Query | Fetch |
|---|---|---:|---:|---:|---:|---:|---:|
| 1 | warm | 394.8 | 17.2 | 41.7 | 0 | 8.27 | 140.5 |
| 1 | cold | 0.0 | 17.3 | 355.2 | 3 | 266.61 | 456.2 |
| 2 | cold | 0.1 | 17.5 | 390.9 | 3 | 336.02 | 519.2 |
| 2 | warm | 362.7 | 17.6 | 54.8 | 1 | 11.7 | 163.2 |
| 3 | warm | 468.4 | 17.3 | 50.7 | 1 | 10.11 | 158.5 |
| 3 | cold | 0.0 | 17.8 | 349.1 | 3 | 295.97 | 444.6 |

No sampled missing player chunks, camera gaps, incomplete surrounding views or mid-play loader. Prelink cut the worst stalls substantially. Two warmed runs still had one frame above 50 ms. The earlier untraced 1.33 s frame remains unexplained. No end-to-end five-second entry claim.

## Bounded distant destination

Run `dotnet run -c Release --project tools/PlacementBench -- --verify-hint` twice. Benchmark-only helper, one predicted serialized chunk for one private revision. Repeated requests share a task. A different speculative target is rejected while busy. Direct demand for a different target bypasses the hint but still shares the page lock. Twenty-four alternating distant jumps per mode, 750 chunks apart per side. Each immediate revisit and each client response was byte-compared with the previous planner. Local generation and serialization only, excluding network and rendering. Numbers are p95 / worst ms across jumps, using the last client to finish per jump.

| Mode | Demand run 1 | Demand run 2 | Revisit run 1 | Revisit run 2 |
|---|---:|---:|---:|---:|
| First single, cold pages | 114.20 / 116.55 | 109.78 / 113.38 | 9.93 / 10.77 | 8.56 / 13.93 |
| Eight direct | 40.75 / 41.10 | 31.94 / 32.06 | 1.52 / 3.51 | 1.20 / 1.30 |
| Eight joining at demand | 32.99 / 34.86 | 30.95 / 36.37 | 0.01 / 0.02 | <0.01 / <0.01 |
| Eight with advance hint | 0.05 / 0.06 | 0.06 / 1.86 | <0.01 / <0.01 | <0.01 / <0.01 |
| Wrong hint, one demand | 49.59 / 50.35 | 45.99 / 47.38 | 1.27 / 1.65 | 1.57 / 2.83 |
| Late single, cold pages | 26.83 / 31.17 | 30.15 / 34.61 | 1.39 / 1.50 | 1.25 / 1.70 |

Direct batches generated 192 documents per run. Joined batches generated 24, with at most 36,409 bytes of serialized payload in the hint slot. An intended 100 ms advance gave about 110 ms actual lead at p95. Total p95 from hint to last client was 110.27 and 110.82 ms. Never insert a delay to manufacture lead time. Joining mainly saves work. Incorrect hints waste compute and can slow demand. Fixed order and runtime warmup affect the first single measurement, so use the late single as an additional cold-page control. There is no proof of multi-worker coalescing.

## Required checks before rollout

No physical test handset or authorized remote service was available for this proof. Stop at review. For a separately authorized pilot:

- Pin builds, full bundle and avatar hashes. Use a physical supported low-memory Android Chrome device and iPhone Safari plus desktop control. Record OS, browser, GPU, thermal state, DPR and network. Test real characters, water, animated tiles, decorations and actual material settings. Compare cold and warm with parallel compilation available and disabled. Include context loss and restoration.
- Per device and condition, randomize five fresh-process pairs with and without engine prewarm. Measure launch to first controllable frame including preparation. Repeat the 8-second route at 128 tiles/s from x=8 to 488 and back, then normal movement, teleport, revisit and scene change. Capture frame p95/max, frames over 50 ms, main-thread and GPU timing, fetch spans, mesh coverage, memory and loader state. Repeat with 100 ms additional RTT and 1% loss on an isolated network.
- Against isolated authorized workers, run one and eight clients on the same and divergent destinations. Compare no hint, immediate join, 100 ms real lead, wrong and canceled hints. Repeat the 24 jumps after eviction, restart and under the worker budget. Inject stale revisions, corrupt artifacts, cross-owner lookups, cancellation and timeouts. Verify one fill per worker/key, bounded queues, no data leakage, stale delivery or partial publication, and release of idle memory.
- Require legacy golden hashes, protected content and seam tests, exact preview/publish parity and diagnostic coverage. Require zero mid-play loaders, missing camera terrain or full-plan rebuilds. Treat roughly five seconds entry as a UX target. Hold on repeatable first-use stalls, worse frame tails against paired controls or admission overruns. Disable the pilot for new sessions on failure and keep the prior published pointer recoverable.
