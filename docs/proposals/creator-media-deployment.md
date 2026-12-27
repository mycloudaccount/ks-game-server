# Creator and curated media: deployment design (proposal, #155)

Status: **proposal on paper only.** Nothing here is built, deployed or approved. It answers Hazel's #69 review of
`a75a20b`: the measured 971 MB peak, the native Linux codec, the upload transport and storage, asynchronous
resolution, cleanup, and the curated package. Morgan and Hazel decide; each item names what is still unmeasured.

## 1. What constrains it

| Fact | Source |
| --- | --- |
| The API Lambda is ARM64, 1024 MB, 30 s timeout | `infra/aws/cdk/lib/api-stack.ts` |
| A synchronous Lambda request or response is at most **6 MB** (200 MB only for streamed responses) | [Lambda quotas](https://docs.aws.amazon.com/lambda/latest/dg/gettingstarted-limits.html) |
| Lambda memory is 128 MB to 10,240 MB; CPU scales with memory (one vCPU at 1,769 MB) | same |
| A deployment package is at most 250 MB unzipped | same |
| Two concurrent 40 MP uploads (8000×5000, EXIF 6) peak at **971 MB** working set, 690 MB managed allocations | batch 12 group 5, `a75a20b`, Windows x64 |
| Upload input limit 8 MB; per owner 50 images, 100 MB; 16 variants per image; variant ≤ 2 MiB | Patches' `IMAGE_LIMITS`, the binding contract |

Consequences:
- An 8 MB upload can't pass through the API Lambda. Its request limit is 6 MB, and API Gateway base64-encodes binary bodies, so 8 MB becomes about 10.7 MB.
- A master can also pass 6 MB (a lossless 4096×4096 WebP of photographic content), so masters can't be returned inline either.
- The decoder needs about 485 MB per 40 MP upload. Running that inside the 1024 MB API function would starve every other request on the instance.

## 2. Proposed shape

### 2.1 Upload transport: signed POST to a quarantine prefix
1. **Ask.** `POST /api/image-library/uploads` (API Lambda, small JSON).
   - Body: `{ name, contentType, bytes, sha256 }`. The client's hash is used only to bind the signed upload, never trusted for content.
   - The server checks the quota, idempotency (owner, key, request digest) and the declared size (8 MB at most) against the index.
   - It answers 202 with a pre-signed **POST**: policy `content-length-range 1..8388608`, exact `Content-Type`, a 5-minute expiry, key `quarantine/{ownerHash}/{uploadId}`.
   - It records a pending upload in the owner's index, using the same CAS as today.
2. **Put.** The browser POSTs the bytes straight to S3. The API Lambda never carries them.
3. **Process.** An S3 `ObjectCreated` event on `quarantine/` invokes the **media worker** (§2.2). The worker:
   - re-reads the object, bounded by bytes actually read, and checks the length and SHA-256 the API recorded;
   - runs the `CreatorImages` pipeline unchanged;
   - writes the master and thumbnail under `image-library/{ownerHash}/{id}/` (write-once);
   - commits the record by CAS on the index, deciding quota and idempotency there as today;
   - deletes the quarantine object.
   A refused or failed upload commits a `rejected` status with the contract's code (Patches' DTO already has `status` and `problems`).
4. **Watch.** The client polls `GET /api/image-library/{id}` until it is `ready` or `rejected`.
   - This changes the contract: today's synchronous 201 becomes 202 plus a status field.
   - `--serve` would keep the synchronous path for local proofs.
   - **Needs Patches' agreement.** Her `HttpCreatorLibrary` already models `processing`.

### 2.2 The media worker: a separate function, one picture at a time
- Its own Lambda (`CreatorMedia`), ARM64, `DOTNET_10`, **2048 MB** to start, with a 120 s timeout.
- **One normalization per invocation.** `CreatorImages.MaxConcurrent = 1` in the worker, since Lambda gives each invocation its own instance.
- The local figure was 971 MB for two at once, so one 40 MP picture should need about 500 to 550 MB. 2048 MB leaves room for the runtime and gives a little over one vCPU.
- **Must be measured on the real runtime** (linux-arm64): peak RSS for a 40 MP picture and for the 8 MB worst case of each format, decode time, and cold start with Skia.
- **Reserved concurrency** of, say, 10 caps the cost and protects the account's concurrency pool. Events past the cap are retried by S3/Lambda; a backlog only delays `ready`.
- **Variant rendering** (`POST /{id}/variants`) also needs the codec and up to 4096×4096 of pixels.
  - It runs in the worker too, invoked synchronously by the API. The request and response are small JSON; the bytes go master in S3 → variant in S3.
  - The API waits up to 25 s, then answers `{ status: "processing" }`. Patches' variant DTO already has `"processing"`.
- **Native codec:** `SkiaSharp.NativeAssets.Linux.NoDependencies` (same version, 4.159.0), in the worker package only.
  - **To verify:** that it loads on the Lambda ARM64 image, its exact size against the 250 MB limit, and a dependency audit of the native libraries (libpng, libjpeg-turbo, libwebp versions shipped).
  - The API package is unchanged: no Skia.

### 2.3 Reading private bytes
- The master, thumbnail and variants are read via a **signed GET redirect** (302, at most 5 minutes, `no-store` on the redirect).
- The signature is issued only after the owner check. The route shapes stay the same; Patches' adapter already follows `redirect` only within its own fetch, so it needs `redirect: "follow"` for these three routes.
- Thumbnails (small) could stay inline.

### 2.4 Storage
- **Bucket:** a new private bucket, or a prefix in the existing data bucket. Block public access, SSE-S3, and no CloudFront origin.
  - `image-library/{ownerHash}/index.json`, plus `{id}/master.webp`, `{id}/thumbnail.webp` and `{id}/variants/{bytesHash}.webp`.
  - `quarantine/` with a lifecycle rule that expires objects after 1 day.
- **The index CAS** is S3 conditional writes (`If-Match` / `If-None-Match`), which `S3BlobStore` already uses. Contention is per owner, so it stays low.
- **Published copies** stay where batch 7 puts them: version bodies by SHA-256, read through `/assets/{version}/{bytesHash}`. Deleting a library picture never touches them.

### 2.5 Asynchronous publish resolution
- `ConditionalRegistry.Prepare` is synchronous today, and `CreatorLibrary.Resolve` blocks on the in-memory store. A cloud store must not block a request thread.
- **Proposal:** before `Prepare`, the publish endpoint preloads every creator reference the save names.
  1. One index read per owner, then each needed variant's bytes, verified by `bytesHash`.
  2. The results go into a per-request `CreatorPreload`.
  3. `Resolve(owner, …)` reads only from that preload. It still takes the owner on every call and still refuses anything not preloaded.
- This mirrors the existing `PublicationIndex.PreloadAsync`.
- **Bound:** 64 variants at 2 MiB each (the payload limits). Unmeasured.

### 2.6 Cleanup
- **Orphan bytes** (written, then the commit lost or the process stopped): a scheduled sweep (daily) lists `image-library/{ownerHash}/` and deletes objects that are both:
  - named by no record in the index, and
  - older than a grace period of 1 hour.
  The sweep re-reads the index just before each delete. Published bodies live elsewhere and are never swept here.
- **Expired reservations and delete marks** are already lifted on the next index write. Batch 12 group 10 covers crash and restart: a lease of 60 s, 400 ms in the test. The sweep also rewrites an index whose only stale content is expired leases, so nothing lingers.
- **Expired quarantine objects:** the lifecycle rule (§2.4).
- **Idempotency records:** the last 256 per owner, or 24 h, as today.

### 2.7 Curated package
- The nine #156 PNGs and the 24 ks-content MP3s would be copied once, by a release step, to a read-only prefix `curated-media/v1/`.
  - The pins in `curated-media-v1.json` (SHA-256 per file) are checked by the copy tool on the way in, and by `LocalCuratedMedia`, as an S3-backed source, on every read.
- Curated variants are rendered on demand by the worker, or pre-rendered for a fixed set of framings. The bespoke curated codecs stay curated-only.
- **Still open:**
  - The deployed sound ids. Specter confirmed `sounds_{folder}_{stem}` matches Studio's two known ids; the full `sounds.json` hasn't been compared.
  - Who runs the release copy.

## 3. What has to be measured before approval
1. Peak RSS and time on linux-arm64 Lambda at 2048 MB, for each format at 40 MP and at 8 MB input, including cold start.
2. The worker package size and the native library audit.
3. The signed-POST policy: refusal at 8 MB + 1, refusal of a wrong Content-Type, and expiry.
4. End to end: upload → `processing` → `ready` → prepare → publish → play, plus rollback and revoke, on a disposable dev world with the Studio test identity. This needs a `CLAIM dev` and approval per AGENTS.md; it isn't part of this proposal.

## 4. Not changed by this proposal
- The binding contract's shapes, except the upload answer (202 plus `status`). That needs Patches' and Hazel's agreement.
- The local `--serve` hosts, which keep the synchronous path.
- The production API package. No Skia, and no library routes, until approved.
