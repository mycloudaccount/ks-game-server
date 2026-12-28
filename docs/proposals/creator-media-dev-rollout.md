# Creator and curated media: dev rollout plan (proposal, #155 batch 14)

Status: **prepared offline for review. Nothing here is authorized.**
- No AWS call has been made, and no resource exists.
- Nothing is merged, deployed or activated, and the dev patch in §3 is not applied.
- No dev slot is claimed. Executing any step below needs Hazel's review and Morgan's approval, plus a `CLAIM dev` on #153 under AGENTS.md.

This builds on [`creator-media-deployment.md`](creator-media-deployment.md) (the design, §5 the proven local transport). The second pass on this plan answers [Hazel's #71 review](https://github.com/mycloudaccount/ks-game-server/pull/71#issuecomment-8131118586); its proofs are `--deploy-prep` (22 checks) and StartupProof `--flags` (4 checks). The third pass answers [her review of `feffd32`](https://github.com/mycloudaccount/ks-game-server/pull/71#issuecomment-8132070247): the cutover runner (`--cutover`, proven by `--cutover-checks`, 8 checks) and the codec exclusion (`--codec-safety`, 6 checks).

## 1. What is ready for review (all offline)

| Artifact | Where | Proven by |
| --- | --- | --- |
| The verified catalog registry's production composition, **off by default** | `Publishing/CatalogComposition.cs` (`PublishingCatalog:Enabled`, `Table`, `PrivateBucket`); `CatalogPlacementObjects` | deploy-prep 1–9; startup baseline SAME |
| Curated library from its released S3 prefix, **off by default** | `Publishing/CuratedComposition.cs` (`CuratedMedia:Enabled`, `Bucket`, `Prefix`, `CatalogSha256`); `S3CuratedFiles` | deploy-prep 10–12 |
| The creator library inside the API, no decoder, **off by default** | `Publishing/Creator/` (`CreatorLibrary:Enabled`, `Bucket`, `QueueUrl`) | batches 12–14; deploy-prep 13–22 |
| Durable render jobs and the real global backlog | `CreatorLibraryAsync` (render lease, attempts, sweep), `SqsCreatorBacklog` | deploy-prep 13–18 |
| Worker Lambda (SQS handler, scheduled sweep) | `KingdomStackServer.CreatorWorker` | batch 14 group 2; deploy-prep 17 |
| CDK constructs, unused by every real stage | `lib/creator-media.ts`, `lib/publishing-catalog.ts`; `creatorMedia`, `publishingCatalog` props | `check-creator-plan.mjs` 42/42; `check-unchanged.ts` (dev and prod byte-identical to `9b6c4cf`, `34c380c` and `origin/dev`) |
| `/assets/` routing that can't take Explorer's files | `api-stack.ts`: `/assets/????????????????/*` | `check-assets-path.mjs` 8/8 on a real Explorer + Studio build |
| The dev deployment patch (**not applied**) | [`creator-media-dev.patch`](creator-media-dev.patch) | `git apply --check`; `check-prod-unchanged.ts` (§3) |
| Curated release command (dry run by default) | PlacementHttp `--curated-release --bucket <b> [--apply]` | batch 14 group 4; deploy-prep 10 |
| **Cutover runner** (journaled; backup, bootstrap, import, fence, flag, recover, rollback; dry run by default) | PlacementHttp `--cutover`; `CutoverRunner.cs`, `CutoverAws.cs` | `--cutover-checks` 7/7 on isolated stores, including a failure at every boundary and a crash with restart at each phase |
| **Cutover boundary:** the versioned RETAIN backup bucket and the MFA-only operator role, bound to the stack's resources | `lib/cutover-ops.ts`, `cutoverOps` prop (dev patch only) | `check-creator-plan.mjs` 42–51 |
| **Codec exclusion:** no XML or XMP reaches Skia | `Publishing/Creator/CreatorMetadata.cs`, called by `CreatorImages.Normalize` | `--codec-safety` 6/6; batch 12 fixture matrix unchanged |

## 2. Flags, precedence and rollback

Each part has its own flag. The CDK sets every flag to `"false"` in the function's environment. Activation sets the SSM parameter `/kingdom-stack/dev/config/{Section}/Enabled`.

| Section | Needs | Enabled without what it needs |
| --- | --- | --- |
| `PublishingCatalog` | its table and private bodies bucket | startup refuses |
| `CuratedMedia` | `PublishingCatalog`; a versioned prefix (`curated/v1/`) and the catalog's SHA-256 | startup refuses |
| `CreatorLibrary` | `PublishingCatalog` and `CuratedMedia` (the registry refuses every media reference without media); its bucket and queue URL | startup refuses |

There is no flag-only path. Without the verified registry, the ordinary publish ignores Story Screens entirely, so an upload that could be picked and saved would be silently left out of the published world. The creator and curated flags therefore refuse to start without it (deploy-prep 20).

**Precedence, proven with the packaged API and the real SSM provider against a local stand-in endpoint** (StartupProof `--flags`):
1. Environment false and no SSM parameter: everything is off.
2. Environment false and SSM true: SSM wins. Everything is on, and with its storage unreachable the catalog fails closed (503).
3. Environment true and SSM false: SSM wins. Setting the parameter to false is the rollback, whatever the environment says.
4. SSM unreachable: the API doesn't start. It never falls back to the environment's values.

**A flag change reaches Lambda only on new instances.** SSM is read at cold start. After changing a parameter, force new instances with a configuration update that changes nothing else (for example the function's description). That is part of the reviewed step. Without it, warm instances keep the old value until they are recycled.

**What a rollback keeps** (deploy-prep 8, 9, 22):
- Creator library off: its routes are gone, already published revisions (manifest and creator variants) still read, and the world stays published. Stored pictures are kept.
- Catalog off (back to ordinary mode): every legacy URL serves the same bytes. Progress saved while the catalog was active is kept, since progress isn't in the catalog. The legacy games, worlds and chunk stores are byte-identical to the backup, because the catalog never writes them. A world first published through the catalog isn't in the legacy store and comes back when the catalog is re-activated.

## 3. Build and deploy changes (the patch, not applied)

[`creator-media-dev.patch`](creator-media-dev.patch) changes two files. They are what deploys, so the patch stays a file until approval:
- **`bin/app.ts`, dev stage only:**
  - `creatorMedia` (the worker code path `artifacts/lambda-creator-worker`, the dev Studio origin, and the curated release `curated/v1/` pinned to `2cb0ae51…9b3f`);
  - `publishingCatalog: true`.
- **`api.yml`:**
  - publishes the worker on every run (both stacks synthesize from `bin/app.ts`);
  - uploads and downloads it as its own artifact;
  - adds two gates: the plan checks, and `scripts/check-prod-unchanged.ts` against `main`.

**`check-prod-unchanged.ts <base>`** synthesizes the real app from the working tree and from a base revision (a temporary worktree), and requires the prod template to be byte-identical. The dev difference is summarized by resource type. Run on this branch with the patch applied:
- prod is unchanged;
- dev adds the creator-media and catalog resources.

## 4. One staged dev slot, with rollback
A single slot, done in order, each stage reversible on its own. Stop at the first failure and roll back that stage.

| Stage | Change | Who sees it | Verify | Roll back |
| --- | --- | --- | --- | --- |
| **0. Preflight** | None. `CLAIM dev` on #153 (approval link, expected impact). Confirm the previous owner stopped. Check both repositories' workflow queues. Verify the Studio test identity. | Nobody | The claim is acknowledged | `RELEASE dev` |
| **1. Infrastructure** | Merge the reviewed patch to `dev`; the API workflow deploys the media bucket, queue and DLQ, worker, sweep, alarms, catalog table and bodies bucket, and the `/assets/{version}/*` behavior. Every flag stays false. | Nobody (no route, no reader) | CloudFormation outputs; checklist **D1** | Revert the patch on `dev` (redeploy). The buckets and table are RETAIN; empty them by hand only if never used. |
| **2. Cutover plan** | `--cutover plan` (read only): scope and caller, inventory of every legacy store, import findings, route and flag state, the confirmation phrase | Nobody | No finding; the phrase noted | – |
| **3. Curated release** | `--curated-release --bucket <media bucket>`, dry run, then `--apply` | Nobody | 33 files plus the catalog; a second run writes nothing | `curated/v1/` is never read until stage 6 |
| **4. Cutover (maintenance window, a few minutes)** | As the stack's `CutoverOperatorRoleArn` (MFA), `--cutover apply --confirm "cut over kingdom-stack-dev-897154406373 to <table>"`. Every resource comes from the stack's outputs. Refused if the catalog is already on, an earlier run is unfinished, the media flags are on or the worker queue isn't empty. Each phase is journaled (`cutover/journal.json`, compare-and-swap) before it acts: <ol><li>**fencing:** the original reserved concurrency and flag recorded</li><li>**fenced:** reserved concurrency 0, read back (no invocation runs, warm instances included), then a 35 s drain</li><li>snapshot (sizes bounded from the listing before any read), create-only verified backup, create-only bootstrap, import and verify, then a re-list comparing sizes, content, types, metadata and ETags (any drift stops)</li><li>the cutover record</li><li>**flag:** SSM `PublishingCatalog/Enabled=true`, read back</li><li>**recycled:** a confirmed configuration update, so every later invocation is a new instance</li><li>**releasing/released:** the exact original reserved concurrency restored and read back</li></ol> | **Every API user: the API answers 429 while fenced** (dev only; announce it) | Checklist **D11**, **D12** | A definite failure before the flag stops safely: the flag reads back unchanged, the concurrency is restored, phase released. Anything ambiguous (cancellation, a write of unknown outcome, a failed read-back or restore, a lost journal swap) **holds** with the fence on and the reason journaled. Then `--cutover recover --confirm "recover <run>"` finishes or stops from the journal and the real state. |
| **5. Verify on dev** | Legacy URLs, saves, bundles and progress; a disposable world publishes | Signed-in dev users | **D12** | §2: `--cutover rollback` (below) |
| **6. Activate media** | SSM `CuratedMedia/Enabled=true` and `CreatorLibrary/Enabled=true`, then new instances | Studio's upload flag users on dev | Checklist **D2–D9** | SSM false and new instances. Published copies keep serving; stored pictures are kept. |
| **7. Clean up** | Delete the disposable worlds and pictures the checks made; confirm the DLQ is empty | Nobody | **D10** | – |
| **8. Report** | `RELEASE dev` with deployed SHAs, workflow links, cleanup and write status | – | – | – |

**Catalog rollback** (`--cutover rollback-check`, then `--cutover rollback --confirm "roll back kingdom-stack-dev-897154406373 from <table>"`): the check lists every catalog change accepted after the recorded cutover. Rollback runs under the fence and is **refused while any exists**, because those saves and publishes live only in the catalog and ordinary mode would hide them. In that case the catalog stays authoritative and problems are fixed forward. With none, it sets the flag false, forces new instances and releases the fence. Legacy data was never changed (the backup is the proof), and nothing is ever deleted.

**Hard stop:** prod is untouched in every stage. The patch gives only the dev stage `creatorMedia` and `publishingCatalog`, and `check-prod-unchanged.ts` is the gate.

## 5. Storage and activation safeguards
- **Media bucket:**
  - versioned;
  - `RemovalPolicy.RETAIN`;
  - `image-library/` never expires, and its old versions are kept 30 days;
  - `quarantine/` and `jobs/` expire after 1 day.
- **Curated release:**
  - lives at `curated/v1/` in the media bucket;
  - written once by an operator role through `--curated-release`;
  - the API may only read it (s3:GetObject on `curated/*`), and the worker and sweep have no access.
  - The API is pinned to the release by its prefix and its catalog's SHA-256. A catalog that hashes differently refuses the whole release, and a replaced file is refused alone (deploy-prep 11).
  - A new library version gets a new prefix, never an overwrite.
- **Catalog storage:**
  - the table has point-in-time recovery and deletion protection, and is RETAIN;
  - the bodies bucket is versioned and RETAIN, and nothing expires in it;
  - the API may get, query, put and condition-check rows, and read and create bodies under `private/revisions/*`. It can't delete, update or scan (check-creator-plan 39–40).
- **Writes are write-once where it matters:**
  - quarantine PUTs carry `If-None-Match: *`;
  - masters, thumbnails, variants and bodies are written create-only;
  - the indexes change only by compare-and-swap.
- **Fail closed:**
  - With the catalog's storage down, every catalog route answers 503 with the retry outcome. Nothing falls back to the legacy stores (deploy-prep 2, 7).
  - A table without its routing row answers 503.
  - A worker backlog that can't be measured counts as full (deploy-prep 18).
- **Render jobs are durable:**
  - the pending framing is committed before its job, so a failed enqueue still answers 202;
  - an attempt takes a 2-minute render lease;
  - the sweep re-queues framings whose job, event or attempt was lost (at most 8 per library per sweep);
  - a stale attempt commits nothing;
  - after 3 attempts the framing fails once with `render-failed` (deploy-prep 13–16).
  - Master and job reads check the object's size first and are bounded to it (deploy-prep 17).
- **Global backlog:** the worker queue's real depth (messages waiting, in flight and delayed), read at most every 10 s per instance, bounds every owner's new uploads and framings. The API may only call `sqs:GetQueueAttributes` on that queue.

## 6. Checklist only a disposable dev deployment can answer (needs the approval above)
| # | What | How | Pass |
| --- | --- | --- | --- |
| D1 | Infrastructure as planned | CloudFormation template = the plan; IAM simulator for the API, worker and sweep roles; S3 Block Public Access; queue redrive | The same 42 properties as `check-creator-plan.mjs` |
| D2 | **S3 enforces the signed PUT, from a real browser** | From the dev Studio origin with the test identity, using `fetch(url, { method: "PUT", headers, body })`. The browser sets `Content-Length` itself from the body; the page never sends it. Then: an 8 MB + 1 body; the wrong `Content-Type`; the wrong `x-amz-checksum-sha256`; `If-None-Match` missing or changed; a second PUT (412); an expired URL. Finally a **late retry**: the upload is ready and its quarantined object deleted, then the old URL is PUT again inside its lifetime. | Each wrong request is refused by S3 itself and nothing reaches the worker. The late retry recreates the object (the key is absent, so `If-None-Match: *` passes); the worker leaves the ready upload alone and deletes the object (proven locally, deploy-prep 19) |
| D3 | **CORS, exactly** | Preflight and request from the dev Studio origin and from an unlisted origin | Allowed origin only; methods PUT and GET only; request headers exactly `content-type`, `x-amz-checksum-sha256`, `if-none-match`; no `Access-Control-Allow-Credentials`; no cookies sent |
| D4 | **ARM64 runtime sizing** | Worker at 2048 MB: a 40 MP JPEG (EXIF 6), PNG, WebP; and the 8 MB worst case of each | Max Memory Used under 80% of the setting; duration under 50% of the timeout; cold start recorded. Adjust `workerMemoryMb` from the numbers. |
| D5 | Poison and retry | A malformed job object; a transient failure (throttled S3) | Malformed acknowledged; transient retried; after 5 receives in the DLQ, and the DLQ alarm fires |
| D6 | Sweep | An upload asked for and never sent; one sent with the event discarded; a framing whose job object is deleted before its event | Expired; re-processed; re-queued after the render lease and rendered |
| D7 | Full signed-in Studio | Upload → wait → pick → save → reopen → publish | As Specter's local proof (23/23), on dev |
| D8 | Full signed-in Explorer and devices | Play the published world on desktop, iOS and Android; load Explorer itself | The creator picture is visible, sounds and effects play, progress is kept; Explorer's own `/assets/*` files load from the site bucket |
| D9 | Isolation and retention | A second test account; delete the source; rollback; unpublish | As local batches 12 and 13 |
| D10 | Cleanup and cost | Delete the disposable worlds and pictures; check the S3, SQS, DynamoDB and Lambda usage of the run | No objects left outside retention; DLQ empty; cost noted |
| D11 | Catalog import on dev | Stage 4 against the real dev data | No blocking finding; verification clean; a re-run writes nothing; the legacy prefixes unchanged (compare with the backup) |
| D12 | Catalog activation and rollback on dev | Stage 6, then SSM false and back | Legacy world URLs and chunks byte-identical; saves and progress as before; rollback leaves legacy data equal to the backup |

## 7. Security audit of the shipped code (OSV, 2026-12-27)
I queried OSV (`api.osv.dev/v1/query`) by commit for every external that SkiaSharp 4.159.0's Skia (`mono/skia` `b2cfee47`) pins, and by version for the NuGet packages. I also ran `dotnet list package --vulnerable --include-transitive`. Script: `%TEMP%\rosie-osv.ps1`; the commits are from Skia's `DEPS`.

| Component (commit) | OSV | In our use |
| --- | --- | --- |
| libwebp `4fa21912` (v1.6.0) | none | Decodes uploads, encodes every master and variant. Note: OSV's commit index didn't reproduce CVE-2023-4863 for the parent of its fix, so for libwebp the commit check is inconclusive. The version (1.6.0, after 1.3.2's fix) stands. |
| libjpeg-turbo `9217719d` | **OSV-2026-1068**: unknown read in `jpeg_abort`, crash stack `tj3Compress8` (TurboJPEG compression fuzzer); fixed in `76b7feab` | Skia uses the libjpeg API, not TurboJPEG, and we never encode JPEG with Skia (masters and variants are WebP). Not reachable as far as the stack shows; it stays until SkiaSharp updates. |
| libexpat `bbdb35e8` | **6 CVEs** (2026-137951, -137992, -139881, -141595, -141596, -154165): DoS and memory errors on crafted XML with DTDs | **Excluded before decode** (third pass). No patched build exists: 4.159.0 is the newest SkiaSharp on NuGet, and upstream Skia's own expat pin (`6154446f`) has 38 OSV entries, including these six. Skia feeds expat only XML it finds in its input: SVG, which the sniff refuses, and XMP in a picture. `CreatorMetadata` rebuilds every upload's container from an allowlist that keeps nothing able to carry XML (JPEG XMP, extended XMP, MPF, other APPn and COM, and anything after EOI; PNG text, iTXt, caBX and gain-map chunks; WebP XMP and unknown chunks). Any XML marker left in a kept part (Exif, ICC, eXIf, EXIF) refuses the picture, and so do more than 4096 parts or 2 MB of kept metadata. `--codec-safety`: hostile files with a DTD shaped like the advisories normalize to exactly the clean file's master; Skia is handed no XML in any decode; all 30 manifest fixtures keep their verdict; 14,000 mutated files never crash the walker. |
| FreeType `0a0221a1` | 2 CVEs (2026-50811, -95512): fonts | We never load a font. Not reachable from our code. |
| libpng `cd952f49`, zlib `4133c30a`, HarfBuzz `35f656a1`, Wuffs `e3f919cc`, Brotli `db24a98a`, Skia `b2cfee47` | none | – |
| SkiaSharp and NativeAssets 4.159.0, Lambda packages, AWSSDK.S3, AWSSDK.DynamoDBv2 (NuGet) | none | – |
| Worker transitive packages (through the API reference): System.Security.Cryptography.Pkcs 10.0.7 (GHSA-846f-f764-76mx), System.Security.Cryptography.Xml 10.0.7 (GHSA-cvvh-rhrc-wg4q), Microsoft.OpenApi 2.4.1 (GHSA-v5pm-xwqc-g5wc) | high | **Fixed in the worker:** pinned to 10.0.16, 10.0.16 and 2.7.5; `dotnet list package --vulnerable` is clean for it |
| API: Microsoft.OpenApi 2.4.1 through Swashbuckle (GHSA-v5pm-xwqc-g5wc) | high | **Pre-existing on `dev` and prod**, not introduced here. Swagger is mapped in Development only. Fixing it changes the prod-bound API's dependencies, so it needs its own reviewed change. |

## 8. The signed-header contract (for Patches' adapter)
An ask answers `target: { method: "PUT", url, headers, expiresAt }`. The browser must send **exactly** `headers`, with the bytes as the body, and nothing else that S3 signs:
- `Content-Type`: the declared type (`image/png`, `image/jpeg` or `image/webp`);
- `x-amz-checksum-sha256`: the base64 (not hex) SHA-256 of the body;
- `If-None-Match`: `*`.

The URL also signs `content-length` and `host`. The browser sets both itself from the body and the URL; the page must not set them. Accept exactly these three header names (case-insensitive) with exactly these values. Refuse a target with any other header, or a different method, rather than passing arbitrary headers through. The local `--serve-async` stand-in sends the first two headers only. Its PUT already refuses a second write (412), so the adapter should accept a target with or without `If-None-Match: *` and send it when given.

## 9. Proposed approval scope (for Morgan, after Hazel's review)
One dev slot, in this order, each step separately confirmed on #153:
1. **Stage 1:** merge the reviewed `creator-media-dev.patch` to `dev`. The API workflow deploys the media, catalog and cutover resources with every flag false. Prod is untouched (`check-prod-unchanged.ts` in the workflow).
2. **Stages 2–5:** as the stack's operator role:
   - `--cutover plan`;
   - the curated release;
   - `--cutover apply` in an announced maintenance window;
   - verification (D11, D12).
3. **Stage 6, only after the runtime checks pass:** D2–D5, with the dedicated Studio test identity and disposable worlds. Then the media flags, for the upload-flag users only.
4. Clean up and `RELEASE dev`.

Not in scope: prod, any deletion, a TTL change, and arbitrary uploads before D2–D5.

## 10. Still open
- **The cutover runner's AWS side is unexercised:** `CutoverAws.cs` (CloudFormation outputs, STS, Lambda concurrency and configuration, SSM, SQS depth, DynamoDB Scan) has only been compiled; the runner logic is proven on isolated stores.
- **`lambda:UpdateFunctionConfiguration` can't be narrowed by IAM to the description.** The operator role could change the API's environment too. The runner only sends a description; the session is MFA-only and lasts one hour.
- **Metadata exclusion is a mitigation.** The native libexpat advisories remain in the bundled library. The worker stays isolated (no API route, no catalog access), and no arbitrary-upload activation happens before the runtime checks (D2–D5).
- **Measurements:** real S3 signing enforcement (D2), CORS (D3), ARM64 runtime numbers (D4), device smoke tests (D8).
- **Bounded retention of receipts and drafts (not done, on purpose).** The local table drops them after 24 hours; DynamoDB keeps them until a TTL attribute is set. Correctness doesn't depend on either. Adding the attribute safely needs care: a write's DynamoDB idempotency token covers the whole request, so an expiry time computed per attempt would make a retry fail with `IdempotentParameterMismatch`. The expiry must come from the row itself (a draft's `Expires`, a receipt's commit time) and be added in `DynamoRequests.Build`, with `timeToLiveAttribute` on the table. That's a small reviewed change for after the first dev cutover, when real row counts are known.
- **Scheduling and alarms:** who runs the bootstrap, import and curated release, and where the alarms notify.
