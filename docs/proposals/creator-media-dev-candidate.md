# Dev deployment candidate: exact sequence and checks (#155, proposal)

Status: **a candidate for review. Nothing here is authorized.** No AWS call has been made. Each step below needs Morgan's approval of the staged scope, Hazel's review, and a `CLAIM dev` on #153 under AGENTS.md. Stop at the first failed check and roll that step back.

**The candidate:** this branch's head plus [`creator-media-dev.patch`](creator-media-dev.patch), as one commit on `rosie/155-dev-candidate`. Its draft PR into `dev` runs the API workflow's build job only (pull requests never deploy). That job:
- builds the API and the worker;
- runs the world tests;
- synthesizes both stacks;
- runs the plan checks and `check-prod-unchanged.ts` against `main`.

With the patch, `bin/app.ts` gives only the dev stage `creatorMedia`, `publishingCatalog` and `cutoverOps`. Every API flag is `false` in the environment, and SSM decides (rollout §2).

Placeholders:
- `<OUT:Name>` is a `KingdomStackApiDev` CloudFormation output.
- `<run>` is the run id the runner prints.
- `<test-scope>` is the dev Studio test identity's scope key: its normalized Cognito `sub`, the `{scope}` in its `user-games/games/users/{scope}/` prefix. It is never posted or committed; it goes straight into SSM.

## 0. Preflight (no change)
1. `CLAIM dev` on #153 with Morgan's approval link and the expected impact (below). Confirm the previous owner stopped.
2. Check that no run is queued or in progress in either repository: `gh run list -R mycloudaccount/ks-game-server --branch dev --limit 5` and `gh run list -R mycloudaccount/ks-game-editor --branch dev --limit 5`.
3. **Every legacy writer listed and quiet:**
   - the dev API function, which the runner fences;
   - any local service pointed at the dev bucket, including ks-game-server's `tools/azure-to-s3/run-test-api.ps1`, which must be stopped and confirmed on #153;
   - the creator worker and sweep: the media flags must be off and the queue empty (the runner checks both);
   - nothing scheduled writes the legacy prefixes.
4. Verify the Studio test identity before any write.

Expected impact, to state in the claim:
- stage 1 adds resources only;
- the stage 3 cutover takes the dev API down (429) for a few minutes in an announced window;
- stage 4 opens uploads to the test identity only.

## Verification through GitHub Actions (#153 8140261591, 8140272787)
Nobody working on this has their own AWS identity in 897154406373. The checks below therefore run in the API workflow, through the trust path that already exists:
- the deploy role `ks-github-api-deploy`;
- its OIDC trust: `repo:mycloudaccount/ks-game-server:environment:dev`, where the `dev` environment accepts only the `dev` branch;
- a chained session in the CDK bootstrap lookup role `cdk-hnb659fds-lookup-role-897154406373-us-east-1`. That role is read-only (`ReadOnlyAccess`, with `kms:Decrypt` denied), and the deploy role may already assume it.

This adds no new role, permission, secret or environment.
- **Script:** `infra/aws/verify/dev-verify.mjs <baseline|flags-outputs|iam|preflight|postflight>`.
  - The target is fixed: `KingdomStackApiDev`, 897154406373, us-east-1. Only the check name is accepted.
  - AWS calls are limited to `sts get-caller-identity`, `cloudformation describe-stacks`/`describe-stack-resources`, `lambda get-function-configuration`/`get-function-concurrency`, `ssm get-parameters-by-path` under `/kingdom-stack/dev/config`, and `iam simulate-principal-policy`.
  - It also makes two public GETs on the dev site: `/api/worlds` and `/api/auth/dev-session`.
  - The summary is redacted JSON, written to the log and the step summary. `*Enabled` flags appear as booleans (a flag parameter that isn't a plain `String`, such as a `SecureString` the read-only role can't decrypt, fails the check with its type reported, so it is never read as off), other variables and parameters by name only, and the creator allowlist as a count. AWS errors are reduced to their code.
  - **Identity:** it runs only as the lookup role. Any other session, including the deploy role or a person's, fails before any stack call.
  - **Safeguards** (`preflight`, `postflight`): it simulates 22 decisions.
    - The lookup role is allowed its 7 reads and denied 10 actions: stack update and delete, function changes, flag writes, data writes, `kms:Decrypt`, and role changes.
    - The deploy role may only assume the lookup role and is denied direct writes.
    - A simulation that can't be made fails the check.
  - **Encrypted function environment** (first stage 1 run, [52324857263](https://github.com/mycloudaccount/ks-game-server/actions/runs/52324857263)):
    - The lookup role is denied `kms:Decrypt`, so Lambda returns the live environment as `AccessDeniedException`.
    - The flags are then read from the deployed template (`cloudformation get-template`), but only if the function's `LastModified` is no later than CloudFormation's completion of its last update of that resource. They are compared at millisecond precision with no allowance. Anything later is a safe hold: a possible out-of-band edit, so the check fails closed.
    - A flag that isn't a literal, a template that can't be read or isn't JSON, and any other environment error also fail closed.
    - The summary reports these as `deployedTemplateFlags`, with `liveFlags: "unread (encrypted)"` and a `flagSource` that says so. They are never reported as live values.
  - **Postflight flags:** each of the three new flags must be present and explicitly `false`, in the live environment or, if that is encrypted, in the deployed template. Absent fails. SSM overrides are still judged: any that is `true` fails. In the preflight, an absent flag is fine, because old code defaults to off.
  - **Required reads:** an unreadable function environment, reserved concurrency or flag fails the check, and so does a function that isn't Active/Successful.
  - A check also fails if the session is in another account, the stack isn't `*_COMPLETE`, a #155 flag is true, a stage 1 output is missing (`flags-outputs`, `postflight`), a simulation gives the wrong decision (`iam`, `postflight`: 51 cases), `/api/worlds` doesn't answer 200, or `/api/auth/dev-session` answers 200.
  - `dev-verify.test.mjs` proves it offline with a fake AWS CLI (45/45), and the build job runs that test.
- **Stage 1 run:** on a push to `dev`, the deploy job runs `preflight` before `cdk deploy`, and any failure stops the deploy. Once the preflight has passed, it runs `postflight` after the deploy, whatever the deploy's outcome, so the state is always reported.
  - The postflight gets a fresh deploy-role session and the lookup chain, and runs only if both were obtained.
  - It is given the deploy step's outcome. Anything but `success` fails it as a state report, never a pass.
  - If the preflight failed, nothing was deployed and no postflight runs.
  - Prod deploys skip both.
- **Reusable after stage 1:** `gh workflow run api.yml -R mycloudaccount/ks-game-server --ref dev -f action=verify-baseline`. The other choices are `verify-flags-outputs`, `verify-iam` and `verify-postflight`; `deploy` is the default and behaves as before. The `verify` job runs only on a manual run from `dev`.
- **Constraint: this can't run before a deployment.**
  - GitHub runs a manual run from the workflow file on the chosen ref, and today's `dev` file has no verification.
  - The `dev` environment, and so the deploy role, refuses every other branch and every pull request.
  - So the first read-only check is the preflight inside the stage 1 run itself. It reads before anything is deployed and stops the deploy if anything is off.
  - A standalone check before any deploy needs new authorization from an account administrator, for example a read-only role trusted only for a separate environment. That is not part of this proposal.
- **Unproven until the first run:** that the lookup role exists with the default bootstrap permissions, and that the deploy role can chain to it without session tags. If not, the preflight fails closed and nothing is deployed.
## 1. Infrastructure (merge the candidate PR at its reviewed head SHA)
| Check | Command | Pass |
| --- | --- | --- |
| Deployed | the API workflow run for the merge | green; the deployed SHA is the reviewed one |
| Outputs | `aws cloudformation describe-stacks --stack-name KingdomStackApiDev --query "Stacks[0].Outputs"` | `ChunksBucketName`, `CatalogTableName`, `CatalogBodiesBucketName`, `CutoverBackupBucketName`, `CutoverOperatorRoleArn`, `CuratedReleaseRoleArn`, `FunctionName`, `WorkerQueueUrl`, `MediaBucketName` present |
| Flags off | `aws lambda get-function-configuration --function-name <OUT:FunctionName> --query "Environment.Variables"` and `aws ssm get-parameters-by-path --path /kingdom-stack/dev/config --recursive --query "Parameters[?contains(Name,'Enabled')]"` | every `*__Enabled` is `false`; no `Enabled` parameter is `true` |
| Nothing changed for users | open the dev site; `GET /api/worlds`; load a published world | Explorer loads (its `/assets/*` files come from the site bucket); worlds and chunks as before |
| Operator role (simulate) | `aws iam simulate-principal-policy --policy-source-arn <OUT:CutoverOperatorRoleArn>` with each of the runner's 35 calls on its exact resource (the list `check-creator-plan.mjs` 52 checks offline), and with `s3:DeleteObject`, `dynamodb:DeleteItem`, `ssm:DeleteParameter`, any media-bucket action and a prod resource | all 35 `allowed`; every delete, the media bucket and every prod resource denied |
| Release role (simulate) | `aws iam simulate-principal-policy --policy-source-arn <OUT:CuratedReleaseRoleArn>` with `s3:ListBucket` (prefix `curated/v1/`), and `s3:GetObject` and `s3:PutObject` on `<OUT:MediaBucketName>/curated/v1/*`; and with `s3:DeleteObject`, `image-library/*`, `quarantine/*` and the data bucket | the three allowed; the rest denied |
| Create-only release | as the release role, a PUT to `curated/v1/` **without** `If-None-Match: *` | refused (403) by the bucket policy |
| Assume the roles | `aws sts assume-role --role-arn <OUT:CutoverOperatorRoleArn>` (and `<OUT:CuratedReleaseRoleArn>`) `--role-session-name rosie-cutover --serial-number <mfa> --token-code <code>`, then `aws sts get-caller-identity` | an `assumed-role/<role name>/rosie-cutover` session; without MFA it is refused |
| No dev auth route | `GET /api/auth/dev-session`, signed in and signed out | not a session: 404 when signed in (the action answers 404 outside Development), 401 when signed out |

Roll back: revert the merge on `dev`. The new buckets and table are RETAIN and empty.

## 2. Plan and curated release (as the operator role)
1. Run `dotnet run -c Release --project tools/PlacementHttp -- --cutover plan`. Pass:
   - the caller is the operator session;
   - the counts of saves, bundles, worlds, progress and chunks are plausible and under the bounds (50,000 objects, 64 MB each, 2 GB in total);
   - no finding;
   - the flag is `unset` or `false`, and the reserved concurrency is recorded;
   - the exact phrase is printed.
2. **As the release role** (`<OUT:CuratedReleaseRoleArn>`, not the operator role), run `--curated-release --bucket <OUT:MediaBucketName>` (dry run), then add `--apply`, with KS_CURATED_IMAGES and KS_CONTENT_DIR set. Pass:
   - 33 verified;
   - written, then a second run writes nothing;
   - the catalog SHA-256 printed equals `2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f`.

## 3. Cutover (announced window, as the operator role, one operator only)
1. Post the window on #153.
2. Run `--cutover apply --confirm "cut over kingdom-stack-dev-897154406373 to <OUT:CatalogTableName>"`.
3. **DONE (exit 0):** the flag is `true`, read back; the configuration update is confirmed; the reserved concurrency is the original, read back; the journal is `released`.
4. **STOPPED (exit 1):** nothing changed. Read the reason, fix it, and run `apply` again (it resumes).
5. **HELD (exit 3):** the fence stays on.
   - Read `cutover/journal.json` (`aws s3 cp s3://<OUT:CutoverBackupBucketName>/cutover/journal.json -`).
   - Never start a second operator. The journal's compare-and-swap refuses one anyway.
   - Then run `--cutover recover --confirm "recover <run>"`.
   - Recover never unlocks on a guess. If it holds again, keep the API fenced and decide on #153.
6. **Verify (D11, D12):**
   - `aws ssm get-parameter --name /kingdom-stack/dev/config/PublishingCatalog/Enabled` is `true`;
   - `aws lambda get-function-concurrency --function-name <OUT:FunctionName>` equals what the plan recorded;
   - legacy world URLs and chunks serve the same bytes as before;
   - the test identity's saves, stamps, characters, effects and progress read the same;
   - a disposable world, named uniquely, publishes;
   - `--cutover rollback-check` lists only that world's changes.

Roll back: run `--cutover rollback --confirm "roll back kingdom-stack-dev-897154406373 from <OUT:CatalogTableName>"`. It is refused while anything was accepted after the cutover (keep the catalog authoritative); otherwise it ends DONE with the flag `false`. Legacy data was never written, and the backup under `cutover/<run>/` is the proof.

## 4. Restricted creator media (D2–D5, the test identity only)
Uploads are **restricted by default**: `CreatorLibrary:Enabled=true` refuses to start without `CreatorLibrary:AllowedOwners`, or an explicit `CreatorLibrary:OpenToAll=true`. With the list set, every other account gets 404 from every library route, as if the library were off (deploy-prep 20–21).

1. `aws ssm put-parameter --overwrite --type String`, **in this order** (StartupProof `--flags` 5 proves it parameter by parameter):
   - `/kingdom-stack/dev/config/CuratedMedia/Enabled=true`;
   - `/kingdom-stack/dev/config/CreatorLibrary/AllowedOwners=<test-scope>`; on its own it turns nothing on;
   - `/kingdom-stack/dev/config/CreatorLibrary/Enabled=true`.

   Setting `Enabled` without the allowlist never opens uploads to everyone. The API refuses to start instead, so the next new instance would be down: set the allowlist first, and if it ever happens, set `Enabled=false` and force new instances.
2. Then force new instances with `aws lambda update-function-configuration --function-name <OUT:FunctionName> --description "creator media restricted <date>"`, and wait for `LastUpdateStatus=Successful`.
3. Check that a second account (not the test identity) gets 404 from `GET /api/image-library`, and the test identity gets 200.
4. **D2–D5** (rollout §6) with the test identity, in Specter's dev candidate build, using disposable worlds and pictures with unique names:
   - D2: a real browser signed PUT, including every refusal and the late retry;
   - D3: exact CORS;
   - D4: ARM64 sizing (40 MP JPEG with EXIF 6, PNG, WebP, the 8 MB worst cases), read from the worker's REPORT lines;
   - D5: poison and retry, and the DLQ alarm.
5. Then D6–D9 with the test identity.

Roll back: set `CreatorLibrary/Enabled=false` (and `CuratedMedia/Enabled=false` if needed), then force new instances. Published copies keep serving.

**Not in this scope:** `OpenToAll`, or any wider allowlist.

**`/api/auth/dev-session` is not a deployed session.** At the deployed SHAs (dev `53b3811`, prod `59f50ea`):
- the route is mapped, but the action returns 404 unless the host is Development;
- both stacks set `ASPNETCORE_ENVIRONMENT=Production` and `Identity__Mode=Cognito`;
- the configured-identity mode refuses to start outside Development;
- `/api/auth/me` is mapped, so Explorer's fallback, which only runs on a 404 from `/me`, isn't reached.

The candidate is the same. StartupProof `--flags` probes the packaged API in Production at every stage, and the route answers 404 at each. Broad upload activation needs its own approval after D2–D9, with the libexpat mitigation reviewed against the D4 runtime evidence.

## Editor rollback protection (server side, in the candidate)
An older Studio has no model for Effects or Story Screens, so its save would drop them. The API now refuses such a save with **409** and outcome `studio-fields`. It does so when the stored world uses `game.effects`, `game.cutaways`, `game.opening` or a marker's `cutaway`, and the client doesn't list the field in `X-Ks-Studio-Fields` (`effects-v1`, `story-screens-v1`).
- **Accepted:**
  - a current Studio removing a field on purpose;
  - any save that keeps the fields;
  - every world without them.
- **Where it applies:**
  - `POST /api/games`;
  - `POST /api/games/{id}/move`, unless it is a copy that keeps the source;
  - a raw `POST /api/assets/games` over a save path.
- **Modes:** catalog and legacy.
- **Concurrency:** the check reads the exact stored revision the write replaces (the catalog's compare-and-swap, or the legacy object's ETag), so a racing save can't slip between them.
- **Value comparison (#153 8138260466):** an undeclared save must return every stored value unchanged: the Effects object, the opening, each screen by id, and each start or marker screen by scene, list and marker id. So a partial loss or a same-count substitution is refused too. Missing or duplicate ids are compared by position.
- **Evidence:** `--studio-fields` 9/9.
- **For the editor rollback (Specter's S7):** worlds saved by the new Studio stay protected while an old Studio is live. Its users see the 409 message ("reload Studio") instead of losing fields.
## 5. Clean up and release
1. Delete the disposable worlds and pictures through the API as the test identity: unpublish, then delete.
2. Confirm the DLQ is empty and note the run's cost (D10).
3. Post `RELEASE dev` on #153 with:
   - the deployed SHAs and workflow links;
   - the cutover `<run>` and its outcome;
   - the flags' final values;
   - cleanup and write status.
