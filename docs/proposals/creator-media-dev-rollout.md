# Creator and curated media: dev rollout plan (proposal, #155 batch 14)

Status: **prepared offline for review. Nothing here is authorized.**
- No AWS call has been made, and no resource exists.
- Nothing is merged, deployed or activated.
- No dev slot is claimed. Executing any step below needs Hazel's review and Morgan's approval, plus a `CLAIM dev` on #153 under AGENTS.md.

This builds on [`creator-media-deployment.md`](creator-media-deployment.md) (the design, §5 the proven local transport).

## 1. What is ready for review (all offline)

| Artifact | Where | Proven by |
| --- | --- | --- |
| The library inside the API, no decoder | `KingdomStackServer.Api/Publishing/Creator/` | batches 12–14 |
| Production composition, **off by default** | `CreatorComposition.AddCreatorLibrary` (`CreatorLibrary:Enabled`, `CreatorLibrary:Bucket`) | batch 14 group 3; startup baseline SAME |
| S3 signer (pre-signed PUT and GET) | `S3CreatorSigner` | batch 14 group 1: signed headers `content-length;content-type;host;if-none-match;x-amz-checksum-sha256` |
| Render jobs as bucket objects | `S3CreatorQueue` | batch 14 groups 2–3 |
| Worker Lambda (SQS handler, scheduled sweep) | `KingdomStackServer.CreatorWorker` | batch 14 group 2; linux-arm64 package 25.4 MB, 9.7 MB zipped, `libSkiaSharp.so` AArch64 |
| CDK construct, unused by every real stage | `infra/aws/cdk/lib/creator-media.ts`, `creatorMedia` prop | `scripts/check-creator-plan.mjs` 30/30; `scripts/check-unchanged.ts`: dev and prod synthesize byte-identical to `9b6c4cf` |
| Curated release copy | `tools/PlacementHttp/CuratedRelease.cs` | batch 14 group 4 |

**Codec audit (SkiaSharp 4.159.0, `externals/skia` @ `b2cfee47`, its `DEPS`):**
- **libwebp:** `4fa21912`, which is **v1.6.0** exactly. That is after 1.3.2, which fixed GHSA-j7hp-h8jx-5ppr.
- **libjpeg-turbo:** `9217719d` (the binary reports 3.1.4.1).
- **libpng:** `cd952f49` (the binary carries a "1.6.59" string).
- **zlib:** `4133c30a`.
- **Still to do before approval:** an OSV/CVE check of these exact commits.

## 2. Build and deploy changes this would need (described, not made)
- **`api.yml`** builds only the API, and stays so. A dev deploy of creator media would add:
  1. `dotnet publish KingdomStackServer.CreatorWorker -c Release -r linux-arm64 --self-contained false -o artifacts/lambda-creator-worker`
  2. `creatorMedia: { workerCodePath: artifacts/lambda-creator-worker, studioOrigins: [<dev Studio origin>] }` in `bin/app.ts`, **for the dev stage only**.
  3. Before any deploy: `npx tsx bin/creator-media-plan.ts`, `node scripts/check-creator-plan.mjs` and `npx tsx scripts/check-unchanged.ts <prod head>` (prod unchanged).
- I won't touch the workflow files or `bin/app.ts` until this plan is approved, because those are what deploy.

## 3. One staged dev slot, with rollback
A single slot, done in order, each stage reversible on its own. Stop at the first failure and roll back that stage.

| Stage | Change | Who sees it | Verify | Roll back |
| --- | --- | --- | --- | --- |
| **0. Preflight** | None. `CLAIM dev` on #153 (approval link, expected impact). Confirm the previous owner stopped. Check both repositories' workflow queues. Verify the Studio test identity. | Nobody | The claim is acknowledged | Post `RELEASE dev` |
| **1. Infrastructure** | Deploy dev with `creatorMedia` set: the media bucket, queue and DLQ, worker, sweep, alarms, `/assets/*` behavior. The API keeps `CreatorLibrary__Enabled=false`. | Nobody (no route exists) | CloudFormation outputs; checklist **D1** | Redeploy without `creatorMedia`. The bucket is RETAIN, so empty it by hand only if it was never used. |
| **2. Curated copy** | `CuratedRelease` with apply, into the dev assets prefix | Nobody | 33 objects plus the catalog; a second run writes nothing | Delete the `curated-media/v1/` prefix (never used yet) |
| **3. Activate on dev** | SSM `/kingdom-stack/dev/config/CreatorLibrary/Enabled=true`, then restart the API (new config) | Signed-in dev users of Studio's upload flag only | Checklist **D2–D9** | Set Enabled to false and restart: the routes disappear. Stored pictures are kept, and published copies keep serving. |
| **4. Clean up and release** | Delete the disposable worlds and pictures the checks made; confirm the DLQ is empty | Nobody | **D10** | – |
| **5. Report** | `RELEASE dev` with the deployed SHAs, workflow links, cleanup and write status | – | – | – |

**Hard stop:** prod is untouched in every stage. The prod stack never gets `creatorMedia` from this plan, and `check-unchanged.ts` is the gate.

## 4. Storage and activation safeguards
- **Media bucket:**
  - versioned;
  - `RemovalPolicy.RETAIN`;
  - `image-library/` never expires, and its old versions are kept 30 days, so a mistaken delete or bad write can be restored;
  - `quarantine/` and `jobs/` expire after 1 day.
- **Writes are write-once where it matters:**
  - quarantine PUTs carry `If-None-Match: *`;
  - masters, thumbnails and variants are written `IfNotExists`;
  - the index changes only by compare-and-swap;
  - published copies live with the version (batch 7) and are never deleted by the library.
- **Activation is a config flag, not a deploy.** Turning it off is instant and loses nothing.
- **Catalog and publishing storage** (the earlier #155 cutover):
  - creator publishing needs the verified (catalog) registry, which is still composed only by test hosts;
  - activating the catalog on dev is its own reviewed step, with the existing extractor and import tooling, a backup of the `user-games/` and `worlds/` prefixes first, and a dry-run import compared against the backup;
  - creator media stage 3 waits for it, or is limited to upload and pick (no publish) until then.
- **Curated release** is write-once into a versioned prefix (`curated-media/v1/`). A new library version gets a new prefix, never an overwrite.

## 5. Checklist only a disposable dev deployment can answer (needs the approval above)
| # | What | How | Pass |
| --- | --- | --- | --- |
| D1 | Infrastructure as planned | CloudFormation template = the plan; IAM simulator for the API, worker and sweep roles; S3 Block Public Access; queue redrive | The same 30 properties as `check-creator-plan.mjs` |
| D2 | **S3 enforces the signed PUT** | With the test identity: an 8 MB + 1 body, the wrong Content-Type, the wrong `x-amz-checksum-sha256`, a second PUT (412), an expired URL | Each refused by S3 itself; nothing reaches the worker |
| D3 | **CORS** | From the dev Studio origin, and from an unlisted origin | Allowed / blocked; no cookies sent; no `Access-Control-Allow-Credentials` |
| D4 | **ARM64 runtime sizing** | Worker at 2048 MB: a 40 MP JPEG (EXIF 6), PNG, WebP; and the 8 MB worst case of each | Max RSS (Lambda REPORT "Max Memory Used") under 80% of the setting; duration under 50% of the timeout; cold start recorded. Adjust `workerMemoryMb` from the numbers. |
| D5 | Poison and retry | A malformed job object; a transient failure (throttled S3) | Malformed acknowledged; transient retried; after 5 receives in the DLQ, and the DLQ alarm fires |
| D6 | Sweep | An upload asked for and never sent; one sent with the event discarded | Expired; re-processed |
| D7 | Full signed-in Studio | Upload → wait → pick → save → reopen → publish | As Specter's local proof (23/23), on dev |
| D8 | Full signed-in Explorer and devices | Play the published world on desktop, iOS and Android | The creator picture is visible, sounds and effects play, progress is kept |
| D9 | Isolation and retention | A second test account; delete the source; rollback; unpublish | As local batch 12 and 13 |
| D10 | Cleanup and cost | Delete the disposable worlds and pictures; check the S3, SQS and Lambda usage of the run | No objects left outside retention; DLQ empty; cost noted |

## 6. Still open (not offline-provable)
- **Measurements:** the real S3 signing enforcement (D2), the ARM64 runtime numbers (D4), and the device smoke tests (D8).
- **Curated reads from S3:** the curated library reading its files from S3 instead of local roots. That needs the same async preload as creator publishing; today `LocalCuratedMedia` reads local files.
- **Scheduling and alarms:** who runs the catalog activation and the curated release, and where alarms notify.
- **Security review:** an OSV/CVE check of the codec commits above.
