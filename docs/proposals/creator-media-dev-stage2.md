# Stage 2 on dev: execution and approval checklist (#155, proposal)
Status: **prepared offline for approval. Nothing here is authorized yet.**
**Execution route:** Morgan chose the controlled GitHub Actions workflow (#153 8160452763). See [`creator-media-dev-stage2-workflow.md`](creator-media-dev-stage2-workflow.md). The manual steps below are the human-MFA fallback; their facts, risk and pass criteria apply to the workflow too.
- Stage 1 is deployed: `dev` `dfc029f`, run [52348428566](https://github.com/mycloudaccount/ks-game-server/actions/runs/52348428566).
- Accepted on #153 8158976382; Specter's signed-in smoke passed on #153 8159319140.
- Stage 2 has two parts:
  - **2a**, the read-only cutover plan;
  - **2b**, the curated release, which writes create-only objects under `curated/v1/` in the media bucket.
- Stage 2 does **not** cut over (that's stage 3), flip a flag, migrate data, activate uploads or touch the editor or prod.

## Decisions needed before stage 2
1. **Who operates (blocking).**
   - Both steps must run as MFA sessions of the stack's own roles. The runner refuses any other caller (`CutoverRunner.cs:182`).
   - Both role trusts allow only principals of 897154406373 **with MFA**, for at most one hour.
   - No agent has an identity in 897154406373. The only AWS profiles on this machine are Morgan's personal ones, and the one these checks found is in 911167899811. Agents may not use another person's session (AGENTS.md).
   - **Option A (proposed):** Morgan runs the commands below himself, with his own MFA identity in 897154406373, and an agent watches and reports.
   - **Option B:** an account administrator issues an MFA-capable identity in 897154406373 to the operating agent. That is a new authorization.
2. **Approve 2b.** It writes 34 create-only objects to the media bucket: 9 curated pictures, 24 curated sounds and, last, the catalog JSON.
   - They stay unused while `CuratedMedia` is off.
   - They can't be overwritten: the bucket refuses any `curated/` PUT without `If-None-Match: *`.
   - They are not deleted on rollback. They are inert and versioned by content.
3. **Decide on the missing-key risk below.** It is likely to stop both steps on their first read.
4. **Where it runs:** a machine with the following:
   - this repository at `dev` `dfc029f`;
   - .NET 10;
   - the 9 #156 PNGs, from ks-game-editor `51af7f9`, `docs/concept-art/scene-environments`;
   - a ks-content checkout at `22ce432`.

## Known risk: reading a missing key as these roles (found offline, not yet proven)
- Both steps first read keys that don't exist yet:
  - the plan reads `cutover/journal.json` in the new, empty backup bucket;
  - the release reads every `curated/v1/...` key to skip what's already there.
- `S3BlobStore` treats only **404** as "absent".
- S3 answers a GET of a missing key with 404 only if the caller has `s3:ListBucket` on the bucket, and with **403** otherwise ([GetObject, Permissions](https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObject.html)).
- Both roles have `s3:ListBucket` **only under an `s3:prefix` condition** (`cutover-ops.ts:69`, `creator-media.ts:153`). A GET request carries no `s3:prefix`, so that conditional grant very likely doesn't count, and S3 answers 403.
- Effect:
  - the plan or the release throws on its first read, before any write;
  - so it fails safe, but stage 2 can't complete.
- The same applies later to the API's own conditional media-bucket list grant (`creator-media.ts:125`) in stage 4.
- **Read-only probe, the first step in each session (0.5):** `aws s3api head-object --bucket <bucket> --key <absent key>`.
  - 404: no issue.
  - 403: the risk is real. Stop.
- **Proposed fix (not made; it needs review, and a dev deploy because it touches the API's storage code):**
  - In `S3BlobStore`, when a read answers 403, list exactly that key (`ListObjectsV2`, `Prefix` = the key, `MaxKeys` = 1).
  - The prefix-conditioned grant covers that list. If the listing succeeds without the key, the key is absent.
  - If the listing is denied, or shows the key, the 403 is rethrown.
  - No IAM change, and a real denial is never masked.
- The alternative, an unconditioned `s3:ListBucket`, would widen what the roles can list (the media bucket also holds user uploads), so I don't propose it.

## Fixed facts (from the stage 1 outputs)
| Output | Value |
| --- | --- |
| Data bucket (legacy) | `kingdom-stack-dev-897154406373` |
| `CatalogTableName` | `KingdomStackApiDev-PublishingCatalogTable588B223D-DFL64K1YE45` |
| `CatalogBodiesBucketName` | `kingdomstackapidev-publishingcatalogbodiesf68469ab-lhbdawqizoz9` |
| `CutoverBackupBucketName` | `kingdomstackapidev-cutoveropsbackupfbfc4108-nkago3bnlcwx` |
| `CutoverOperatorRoleArn` | `arn:aws:iam::897154406373:role/KingdomStackApiDev-CutoverOpsOperatorRole42F493B1-yuCFD9jZQxVC` |
| `CuratedReleaseRoleArn` | `arn:aws:iam::897154406373:role/KingdomStackApiDev-CreatorMediaCuratedReleaseRoleE8-SvZJtal36Xea` |
| `MediaBucketName` | `kingdomstackapidev-creatormedia6e0f61f3-sdd8yrdcxqln` |
| `FunctionName` | `KingdomStackApiDev-ApiF70053CD-WCdVzt6yJMd7` |
| `ChunksBucketName` | `kingdomstackapidev-chunks64cc92bb-dixwfg75wat1` |
| Curated catalog SHA-256 | `2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f` (checked offline against `curated-media-v1.json`) |

I checked offline that these names satisfy the runner's scope guards (`CutoverTarget.ScopeProblems`):
- the `kingdomstackapidev-` bucket prefix;
- the `KingdomStackApiDev-` table and function prefix;
- the operator role pattern;
- no `prod` anywhere;
- a backup bucket of its own.

The stage 3 confirmation phrase will be exactly `cut over kingdom-stack-dev-897154406373 to KingdomStackApiDev-PublishingCatalogTable588B223D-DFL64K1YE45`.

## 0. Before starting (read-only, by the agent)
| # | Check | How | Pass |
| --- | --- | --- | --- |
| 0.1 | One dev owner | `CLAIM dev` on #153 with the approval link; both repositories' queues idle | no other claim; nothing queued or running |
| 0.2 | Stage 1 state unchanged | `gh workflow run api.yml -R mycloudaccount/ks-game-server --ref dev -f action=verify-postflight`, then read its step summary | PASS: 9 outputs, three flags literal `false` (template evidence), no SSM overrides, 22/22 and 51/51 simulations |
| 0.3 | No other legacy writer | Confirm on #153 that no local service points at the dev bucket (ks-game-server `tools/azure-to-s3/run-test-api.ps1` stopped) and nothing scheduled writes it | confirmed by each agent; the runner also checks media flags off and the worker queue empty |
| 0.5 | Missing-key reads work (see Known risk) | In each role's session, before its step: `aws s3api head-object --bucket kingdomstackapidev-cutoveropsbackupfbfc4108-nkago3bnlcwx --key cutover/journal.json` (operator) and `aws s3api head-object --bucket kingdomstackapidev-creatormedia6e0f61f3-sdd8yrdcxqln --key curated/v1/curated-media-v1.json` (release) | 404 Not Found. 403 means stop: the fix above is needed first |
| 0.4 | Inputs present | `Get-FileHash` on `tools/PlacementHttp/curated/curated-media-v1.json`; 9 PNGs in `KS_CURATED_IMAGES`; `KS_CONTENT_DIR\sounds` at `22ce432` | SHA as above; the dry run (2b.1) reports 33 verified |

## 2a. Cutover plan (read only, as the operator role)
1. **Get the session.** The operator assumes the role:
   ```
   aws sts assume-role --role-arn arn:aws:iam::897154406373:role/KingdomStackApiDev-CutoverOpsOperatorRole42F493B1-yuCFD9jZQxVC --role-session-name stage2-plan --serial-number <operator MFA ARN> --token-code <code> --duration-seconds 3600
   ```
   Export the three returned values as `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and `AWS_SESSION_TOKEN`, and set `AWS_REGION=us-east-1`. Then `aws sts get-caller-identity`.
   - **Pass:** `arn:aws:sts::897154406373:assumed-role/KingdomStackApiDev-CutoverOpsOperatorRole42F493B1-yuCFD9jZQxVC/stage2-plan`.
   - **Also check:** the same command without `--serial-number`/`--token-code` is refused (AccessDenied).
2. **Run the plan.** From the repository root, run `dotnet run -c Release --project tools/PlacementHttp -- --cutover plan`. It makes no writes. **Pass, all of:**
   - exit 0, with no `REFUSED` or finding lines;
   - the caller is the operator session;
   - the journal is absent (no earlier run);
   - the flag is `unset` or `false`, and the reserved concurrency is recorded (today: unreserved);
   - the quiescence check passes: media flags off and worker queue empty;
   - the inventory (saves, stamps, characters, effects, preferences, worlds, chunks) is plausible and under the bounds: 50,000 objects, 64 MB each, 2 GB in total;
   - it prints exactly the phrase above.
   - **Stop and report** on any `REFUSED`, finding or unexpected count. Nothing has changed at that point.
3. Post the plan's output on #155, with the counts. Keep user ids and keys out of it. It goes on #153 as the stage 3 input.

## 2b. Curated release (as the release role; not the operator)
1. **Get the session.** Use the same assume-role command with `arn:aws:iam::897154406373:role/KingdomStackApiDev-CreatorMediaCuratedReleaseRoleE8-SvZJtal36Xea` and `--role-session-name stage2-curated`. Then `aws sts get-caller-identity`.
   - **Pass:** `assumed-role/KingdomStackApiDev-CreatorMediaCuratedReleaseRoleE8-SvZJtal36Xea/stage2-curated`.
2. **Dry run.** Set `AWS_REGION=us-east-1`, `KS_CURATED_IMAGES=<9 PNGs>` and `KS_CONTENT_DIR=<ks-content@22ce432>`, then run `dotnet run -c Release --project tools/PlacementHttp -- --curated-release --bucket kingdomstackapidev-creatormedia6e0f61f3-sdd8yrdcxqln`.
   - **Pass:** `verified 33, written 0`, no `PROBLEM` lines, and `catalog SHA-256 ... 2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f`.
3. **Apply.** Run the same command with `--apply` added.
   - **Pass:** `verified 33, written 33` (or `already there` making up the rest), no `PROBLEM` lines, exit 0. The catalog JSON is written last and isn't counted.
4. **Idempotence.** Run the apply again.
   - **Pass:** `written 0, already there 33`.
5. **Create-only enforced.** Try `aws s3api put-object --bucket kingdomstackapidev-creatormedia6e0f61f3-sdd8yrdcxqln --key curated/v1/probe --body <any small file>` without `If-None-Match`.
   - **Pass:** AccessDenied (403) from the bucket policy, and no object is written.
6. Clear the session variables.

**Stop and report** on any `PROBLEM`, a SHA mismatch or an unexpected write count. A partial release is safe to rerun: create-only writes skip what's already there.

## After stage 2 (read-only)
- Run `verify-postflight` again (as in 0.2). **Pass:** unchanged. Stage 2 changes no flag, function or IAM.
- Post `RELEASE dev` on #153 with:
  - the plan's counts and phrase;
  - the curated release's verified, written and SHA lines;
  - the session role names (no keys);
  - confirmation that nothing else was written.

## Rollback
- 2a writes nothing.
- 2b's objects are inert while `CuratedMedia` is off. Nothing reads `curated/v1/` until stage 4 sets `CuratedMedia/Enabled=true`.
- They are not deleted: the release role is denied deletes, and the bucket keeps versions.

## Stage 3 readiness (not part of this approval)
Stage 3 needs a separate approval and an announced window (the dev API answers 429 for a few minutes). It needs:
- the 2a plan with no findings;
- the journal absent;
- one operator only;
- the exact phrase.

The procedure, including the HELD, `recover` and `rollback` handling, is `creator-media-dev-candidate.md` §3.
