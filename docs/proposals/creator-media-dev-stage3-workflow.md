# Stage 3 on dev: the catalog cutover through a controlled workflow (#155, proposal)
Status: **offline draft for decision (#153 8166494004). Nothing here has been done.**
- No environment, IAM change, merge, dispatch, migration, flag, editor or prod change.
- It reuses stage 2's pattern. The human MFA operator role (`CutoverOperatorRoleArn`) is **unchanged**, and stays the manual fallback.

## What it adds
- **AWS (dev stack only; prod byte-identical to `main`):** `KingdomStackApiDev-Stage3Cutover`, built in `cutover-ops.ts` from **the same recorded grants as the operator role**.
  - Plan check 69 proves its policy is statement for statement the operator's: the runner's 35 calls on exact resources, every delete denied, no media access.
  - Plan check 68 proves its trust: GitHub OIDC, `sub` exactly `repo:mycloudaccount/ks-game-server:environment:dev-stage3-cutover`, at most one hour.
  - The operator role's own resources are identical, checked against `dev`'s code and with the flag on and off.
- **GitHub:** the environment `dev-stage3-cutover`. It must be **created and verified before the role is deployed**:
  - branch `dev` only;
  - required reviewer **`mycloudaccount` only**, self-review prevented;
  - `can_admins_bypass: false`.
- **Runner:**
  - It accepts a session of the stack's own `Stage3CutoverRoleArn` output like the operator. Prod-named or foreign-account role outputs, and one equal to the operator or plan role, are refused.
  - Every other gate is unchanged: scope, the **exact phrase**, the journal, quiescence, the fence and its exact restoration, and HOLD on any ambiguous outcome.
  - Redaction for the public log now also covers `VERIFY` problems, rollback-check's change listing and any `users/<scope>` path.
- **Workflow (`api.yml`):** manual runs from `dev` only, with no free input.
  - **`stage3-plan`:** a fresh plan, read only, as `Stage2Plan`.
  - **`stage3-apply`**, **`stage3-recover`** and **`stage3-rollback`:**
    1. **`stage3-read`** checks the environments and actors, then runs a fresh read-only plan. It requires: a clean plan (`plan: DONE`) for apply; an unfinished journal run for recover; "the catalog is already active" for rollback. The reviewer reads that plan.
    2. **`stage3-operate`** waits for **Morgan's approval as `mycloudaccount`**, then runs as `Stage3Cutover`. It reruns the plan and runs the one command:
       - **apply:** the phrase must equal both the fresh plan's line and `cut over kingdom-stack-dev-897154406373 to <CatalogTableName>`;
       - **recover:** `recover <run id from the journal>`;
       - **rollback:** `rollback-check`, then `roll back … from <CatalogTableName>`. The runner refuses it while any change was accepted after the cutover.
    3. The exit code maps to DONE, STOPPED (nothing changed), REFUSED, or **HELD** (fence on; next comes `stage3-recover`).

## Offline evidence (this branch)
| Check | Result |
| --- | --- |
| Plan checks | **69/69** |
| Prod unchanged | PASS |
| `--cutover-checks` | **7/7**: the stage 3 role runs `plan` and `rollback-check`, its apply still needs the exact phrase, it's refused without its own output, bad role outputs are refused, the new redactions hold |
| `stage2-environments` | **21/21**: the stage 3 environment is judged like the release one, a stage 3 run stops before the environment exists, named environments, usage |
| `dev-verify` | **66/66**: the postflight requires `Stage3CutoverRoleArn` and simulates the operator's cases on it as well, **126** decisions in total |

## The one decision (Morgan) and the window
**Decision:** authorize this exact plan:
1. create `dev-stage3-cutover` as above;
2. merge, which deploys the one role through the gated dev run;
3. run `stage3-plan`, then `stage3-apply` in **a maintenance window you pick**, approving it in the browser.

**Window:**
- Announced on #153 under a CLAIM dev. Everyone confirms that no local service points at the dev bucket.
- The dev API answers **429** for **a few minutes**, while the runner fences it, snapshots the backup and imports about 1,109 objects (6 saves, 20 bundles, 4 worlds).
- Then the flag `PublishingCatalog/Enabled` is set to `true` and read back, the function is recycled, and the concurrency is restored exactly.

**Recovery and rollback:**
- An ambiguous outcome HOLDs with the fence on. Then `stage3-recover`, approved, finishes or stops safely.
- `stage3-rollback` is refused while anything was accepted after the cutover.

**Afterwards (a known follow-up, not in this draft):** the dev deploy's preflight currently fails on any #155 flag set to `true` in SSM. So the first deploy after a successful cutover needs a reviewed change that expects `PublishingCatalog/Enabled = true`, as an explicit allowlist, before any further dev merge.
