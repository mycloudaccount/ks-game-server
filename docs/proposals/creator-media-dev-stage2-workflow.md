# Stage 2 on dev through a controlled GitHub Actions workflow (#155, proposal)
Status: **proposed for review, offline. Nothing here is authorized yet.** Morgan chose this route on #153 8160452763 instead of running AWS commands himself.
- Nothing is merged, dispatched, deployed or configured.
- No IAM or trust change has been made.
- The checklist it replaces as the execution path is [`creator-media-dev-stage2.md`](creator-media-dev-stage2.md). Its fixed facts, its known risk and its pass criteria still apply.
- The human MFA roles (`CutoverOperatorRoleArn`, `CuratedReleaseRoleArn`) are unchanged. They remain the route for stage 3 and for any manual fallback.

## What is configured today, and what this adds
| | Today (checked read-only on GitHub) | Proposed here |
| --- | --- | --- |
| Repository | `mycloudaccount/ks-game-server`, **public**, default branch `main`. Its only collaborator is `mycloudaccount` (admin), the account every agent posts and pushes as. | unchanged |
| GitHub environments | `dev` and `prod`, each with a custom branch policy (`dev`, respectively `main`). **No required reviewers, and `can_admins_bypass: true`.** | `dev-stage2-plan` (branch `dev` only, no admin bypass) and `dev-stage2-release` (branch `dev` only, **required reviewer with self-review prevented**, no admin bypass) |
| GitHub OIDC in 897154406373 | the provider `token.actions.githubusercontent.com`, and `ks-github-api-deploy`, trusted for `environment:dev` and `environment:prod` | two new roles. Each trusts exactly one new environment. The provider is unchanged |
| AWS stage 2 identities | the human roles only: MFA, account principals, one hour | `KingdomStackApiDev-Stage2Plan` (read only) and `KingdomStackApiDev-Stage2Release` (create-only, under `curated/v1/`) |
| Workflow | `api.yml`: deploy; and `verify-*` as the CDK lookup role | `api.yml` choices `stage2-probe`, `stage2-plan` and `stage2-release`, dev branch only |

Notes on the GitHub capabilities:
- **Required reviewers** are available here because the repository is public.
- Each environment's `can_admins_bypass` can be set to `false`.
- **The catch:** agents act as `mycloudaccount`. With that account as the only reviewer and self-review prevented, nobody could approve. Without self-review prevented, an agent could approve its own run. **For a real human approval, the reviewer must be a GitHub account that only Morgan uses** (decision 1).

## The changes
**AWS (CDK, dev stack only; prod synthesizes byte-identical to `main`):** `infra/aws/cdk/lib/stage2-ci.ts`, wired as `stage2Ci: true` on the dev stack.

`KingdomStackApiDev-Stage2Plan`:
- **Trust:** the account's existing GitHub OIDC provider, `aud` = `sts.amazonaws.com`, `sub` exactly `repo:mycloudaccount/ks-game-server:environment:dev-stage2-plan`. Maximum session one hour; the workflow asks for 30 minutes.
- **Allow, on exact resources:** the cutover plan's reads (`CutoverRunner.PlanAsync`):
  - the legacy data and chunks prefixes (get, plus a list scoped by `s3:prefix`);
  - `cutover/*` in the backup bucket;
  - `dynamodb:GetItem` on the catalog table;
  - `lambda:GetFunctionConcurrency`;
  - `ssm:GetParameter` on the three flags;
  - the worker queue's depth;
  - `cloudformation:DescribeStacks`.

  It also gets the curated dry run's reads: get, and a prefix-scoped list, under `curated/v1/` only.
- **Explicit deny:** every write and delete, any fence change, and `sts:AssumeRole`.

`KingdomStackApiDev-Stage2Release`:
- **Trust:** as above, for `environment:dev-stage2-release`.
- **Allow:** `s3:GetObject` and `s3:PutObject` on `curated/v1/*`, `s3:ListBucket` scoped to `curated/v1/`, and `DescribeStacks`. This is the same grant as the human release role.
- **Deny:** deletes and bucket policy changes.
- The bucket policy still refuses any `curated/` PUT without `If-None-Match: *`.

Outputs `Stage2PlanRoleArn` and `Stage2ReleaseRoleArn`. The roles have fixed names, so the workflow can name its role before reading anything; the trust is the control, not the name.

**Runner** (`tools/PlacementHttp`):
- `--cutover plan` also accepts a session of the stack's own `Stage2PlanRoleArn` output. Apply, rollback, recover and rollback-check still require the human operator role.
- With `KS_CUTOVER_REDACT=1`, findings print only their code, because this repository's Actions logs are public and a finding names an owner's scope key.

**Workflow (`api.yml`):** the existing manual-run choice input gains `stage2-probe`, `stage2-plan` and `stage2-release`. There is no free-form input.
- **`stage2-read`** (environment `dev-stage2-plan`, `refs/heads/dev` only):
  1. Prove both stage 2 environments are protected, before any AWS session (`stage2-environments.mjs`).
  2. Build the tools, and fetch the curated inputs at pinned commits: ks-content `22ce432` (public) and ks-game-editor `51af7f9` (private, with a read-only token).
  3. Assume `Stage2Plan` for 30 minutes.
  4. Run the **missing-key probe first** (`stage2-probe.mjs plan`).
  5. Then either the redacted `--cutover plan` or the curated **dry run**, which must report `verified 33, written 0`.
- **`stage2-release`** (needs `stage2-read`; environment `dev-stage2-release`): **GitHub holds it until a required reviewer approves.**
  1. The same environment check and inputs.
  2. Assume `Stage2Release`.
  3. Run the probe (`stage2-probe.mjs release`).
  4. Run `--curated-release --apply`; it must print the pinned catalog SHA.
  5. Rerun it; it must print `written 0, already there 33`.
  6. A PUT without `If-None-Match` must be refused with `AccessDenied`.
- The two stage 2 jobs never run on a push, a pull request, `main`, or any branch but `dev`. They share the workflow's concurrency group, so they queue behind any deploy.

**Post-deploy verification:** the gated deploy's postflight now also requires the two outputs, and simulates the new roles: 11 allowed reads and 11 denied writes for the plan role, and 4 allowed and 5 denied cases for the release role. That makes 82 simulations in total.

## Offline evidence (this branch)
- CDK: `tsc` clean; plan checks **67/67** (10 new).
  - Each role trusts exactly its one environment's `sub` through the existing provider (no wildcard) for one hour, under its fixed name.
  - The human roles keep MFA-only trust and trust no workflow.
  - The plan role is read only, on exact resources, with only prefix-scoped lists, explicit denies, and no media access outside `curated/v1/`.
  - The release role can only create under `curated/v1/`.
  - Nothing names prod.
- Prod: `check-prod-unchanged` **PASS** (byte-identical to `main`).
- `--cutover-checks` **7/7**:
  - the plan role runs `plan`;
  - it is refused `apply`, `rollback`, `recover` and `rollback-check`;
  - it is refused without the stack's own output, and so is a prod-named or foreign-account plan-role output, or one equal to the operator role;
  - redaction keeps only a finding's code.
- `stage2-probe.test.mjs` **11/11**:
  - 404 passes;
  - **403 is a safe stop** ("not proof of absence");
  - a present key is reported;
  - the wrong role, another account and any other answer stop;
  - usage is refused;
  - only `get-caller-identity`, `describe-stacks` and `head-object` are called.
- `stage2-environments.test.mjs` **12/12**: these all stop the run:
  - a missing environment, which GitHub would create unprotected;
  - admin bypass;
  - no, wildcard or tag branch policy;
  - all branches allowed;
  - no reviewer, or self-review allowed.
- `dev-verify.test.mjs` **57/57**, with 82 simulations.

## Decisions for Morgan
> **Superseded (#153 8162276431, 8162422589):** the reviewer is `mycloudaccount`, Morgan's human identity, while the agents move to the machine account `kingdomstack`. The pictures come in through a read-only **deploy key** (`KS_EDITOR_DEPLOY_KEY`) instead of a token. See [`agent-identity-handoff.md`](agent-identity-handoff.md). The text below is kept for the record.
1. **The reviewer.** Add a GitHub account that only Morgan uses as a collaborator, and make it the sole required reviewer of `dev-stage2-release`, with self-review prevented. Approving is then one tap in GitHub (web or mobile) after reading the dry run. The alternative is `mycloudaccount` without self-review prevented, but then the gate is procedural only and an agent could approve. I don't recommend it.
2. **The private pictures.** The 9 PNGs live in the private ks-game-editor repository. Choose one:
   - **(a), recommended:** a fine-grained token, `contents: read` on ks-game-editor only, with a short expiry, stored as the secret `KS_EDITOR_READ_TOKEN` in both stage 2 environments only;
   - **(b):** publish the 9 pinned files in a public repository. They become public on dev once `CuratedMedia` is on anyway, but that is a content decision.
3. **Approve the IAM addition:** the two roles above, deployed by the gated dev deploy.

## Run sequence (each step with its approval)
1. **Review:** this branch's exact head, with green CI and deploy skipped.
2. **GitHub configuration, first (Morgan, or an agent he authorizes).** This must happen **before** the roles exist: a job naming a missing environment makes GitHub create it unprotected, and its token would then satisfy the role's trust from any branch.
   ```
   gh api -X PUT repos/mycloudaccount/ks-game-server/environments/dev-stage2-plan --input - <<< '{"can_admins_bypass":false,"deployment_branch_policy":{"protected_branches":false,"custom_branch_policies":true}}'
   gh api -X POST repos/mycloudaccount/ks-game-server/environments/dev-stage2-plan/deployment-branch-policies -f name=dev -f type=branch
   gh api -X PUT repos/mycloudaccount/ks-game-server/environments/dev-stage2-release --input - <<< '{"can_admins_bypass":false,"prevent_self_review":true,"reviewers":[{"type":"User","id":<Morgan reviewer user id>}],"deployment_branch_policy":{"protected_branches":false,"custom_branch_policies":true}}'
   gh api -X POST repos/mycloudaccount/ks-game-server/environments/dev-stage2-release/deployment-branch-policies -f name=dev -f type=branch
   gh secret set KS_EDITOR_READ_TOKEN --repo mycloudaccount/ks-game-server --env dev-stage2-plan     # decision 2a, both environments
   gh secret set KS_EDITOR_READ_TOKEN --repo mycloudaccount/ks-game-server --env dev-stage2-release
   ```
   Then confirm with `node infra/aws/verify/stage2-environments.mjs`, which reads GitHub only. **Pass:** both `protected`.
3. **Deploy the roles (CLAIM dev).** Merge the reviewed head to `dev`. The gated run follows: preflight, `cdk deploy`, then the postflight, now including the 2 new outputs and the 82 simulations. Stop on any failed gate.
4. **Probe:** `gh workflow run api.yml -R mycloudaccount/ks-game-server --ref dev -f action=stage2-probe`.
   - **Pass:** both keys `404 absent`.
   - **A 403 is a safe stop.** Then the isolated fix below is proposed for review, and stage 2 waits.
5. **Plan:** `-f action=stage2-plan`.
   - **Pass:** the probe passes; the plan exits 0 with no `REFUSED` or `FINDING` lines; the caller is the `Stage2Plan` session; the flag is unset or false; the inventory is within bounds; it prints the stage 3 phrase.
   - Findings appear as codes only. Post the counts on #155.
6. **Curated release:** `-f action=stage2-release`.
   - `stage2-read` runs the probe and the dry run (`verified 33, written 0`), then GitHub asks the reviewer.
   - **Morgan reads the dry run and approves `dev-stage2-release`.** This is the only interruption.
   - `stage2-release` then runs the probe, the apply (with the pinned SHA), the rerun that writes nothing, and the create-only refusal.
7. **After:** `-f action=verify-postflight`. **Pass:** unchanged (no flag, function or IAM change). Then `RELEASE dev`.

Stage 2 writes only the 34 curated objects (33 files and the catalog, last).
- No flag, migration, cutover, editor or prod change.
- Rollback: the objects are inert while `CuratedMedia` is off, and they are never deleted. The roles can be removed by reverting the CDK change; it's a gated deploy.

## The isolated fix, only if the probe shows 403 (not made)
**Behavior:** in `S3BlobStore`, when a read answers 403, list exactly that key (`ListObjectsV2`, `Prefix` = key, `MaxKeys` = 1), which the existing prefix-scoped grant allows.
- If the listing succeeds and doesn't contain the key, the key is absent.
- If the listing is denied, or shows the key, the 403 is rethrown.

**Cost:** no IAM change and no broad `s3:ListBucket`. It touches the API's storage code, so it needs its own review and a gated dev deploy.

## Not in this proposal
- Stage 3 (the cutover's writes stay the human MFA operator's).
- Any flag change, the editor, prod.
- A general AWS runner.
