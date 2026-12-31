# Read-only dev pilot · offline handoff

The disabled pilot infrastructure shipped in #95. The manual workflow was published in #96. The reset extension below is an offline candidate only. No dispatch, production setting, Cognito permission, deletion or replacement enrollment is authorized here.

## Decisions and setup before any live work

1. Morgan selects one verified existing dev operator privately. Approve operator-only email visibility and a retention policy for the directory and audit. Decide recovery custody. A lost device requires revocation and separate identity review. There is no replacement action in this workflow. Do not send subjects, email, directory contents, tokens or enrollment data through issues or actions inputs.
2. Verify the deployed dev SHA, private bucket, dev-only role policies, uncached routes and absent pilot parameters. Keep the template disabled and read-only. A normal dev merge deploys. Coordinate it separately. Never approve production deployment for a manual workflow publication.
3. Before creating OIDC roles, protect dev-admin-ops, dev-admin-activate and dev-admin-revoke in GitHub. Restrict to dev, require Morgan or an independent authorized owner, prohibit self-review and bypass, protect changes to workflow and source. Set APPROVED_SERVER_SHA to the reviewed full deployed dev SHA in all three. Set OPERATOR_SUB as an environment secret in each. Only dev-admin-ops needs EDITOR_CONTENTS_READ, a read-only credential scoped to the private editor repo. Use separate approval for every dispatch. Deny debug logging. Trust is the exact repository and environment subject with STS audience. Directory writers necessarily have access to a single shared object. Action-level separation for grant versus revoke also relies on protected code review.
4. Confirm the real hosted Admin login honors prompt=login before activation. The local provider verifies the request only. Require a fresh Admin login, user-verifying authenticator and private enrollment window. If hosted reauthentication cannot be demonstrated, hold activation. Ordinary player login does not request the prompt.

## Exact dispatch sequence after approval

Use dev-admin-ops.yml on dev. No arbitrary bucket, path, subject or script input. The version input is a decimal member version, never a user identifier. Use separate runs in this order.

- **select** seeds an empty directory only if missing and writes the hash of the selected subject to /kingdom-stack/dev/config/AdminPilot/BootstrapSubjectSha256. Wait for a fresh API host to read startup settings. With Enabled false only that verified OIDC sign-in may register. Complete an ordinary login. Verify no Admin shell, data or step-up route. A missing member stops provisioning. Never grant by email.
- **provision** expects version 0 for a new member. The tool rereads the grant at version 1. Stop on drift. Never guess a new version or export the directory.
- **upload-bundle** builds editor 95542ff4fdafb76f3f34d8010f5c4cc01e132575. SHA-256 of the sorted LF manifest is 6fb4730460c25f00dbeca9155cf081b12cb85aa96e97dfc2408e70b667c79e1f. Each entry is lowercase SHA-256, two spaces, relative name and LF. Only the four reviewed files are delivered to admin-ui/ with index last, conditional creation and exact readback. Existing different bytes stop the run.
- **enroll** at version 1 opens one 30-minute window. **activate** at version 1 requires separate dev-admin-activate approval, the pinned private bundle and an open enrollment. Only this role can write /kingdom-stack/dev/config/AdminPilot/Enabled=true. It cannot write the directory. Allow time for fresh API hosts. Confirm a normal user is denied, enroll the approved operator, require passkey verification, verify read-only access and logout. A green dispatch proves the operation only. Verify cold and warm hosts separately.
- **Rollback** via dev-admin-revoke. First revoke at the current version (1 for the initial grant), verifying removal of sessions and pending enrollment. Then disable to remove Mode, Enabled and BootstrapSubjectSha256, restoring absent-selector and disabled defaults. If revoke fails, still disable, restrict ingress, reconcile privately and recycle warm hosts under separate deployment approval. SSM changes alone do not evict warm instances. Retain the bucket and audit. Verify stale cookies cannot access the shell or data before releasing the slot.

## Offline verification

From the editor root run npm run build:admin. From the server root run dotnet run --project tools/AdminProof -c Release -- --oidc ../ks-game-editor/apps/admin/dist and dotnet run --project tools/AdminOps -c Release -- check-bundle ../ks-game-editor/apps/admin/dist. These paths need no credentials. The first uses the real sign-in and pilot composition with fake provider and storage. The second verifies the local bytes only. The protected workflow itself has not run against AWS.

## Repeatable reset for one disposable dev player and world (proposal only)

### One-time rollout

1. After exact review and owner clearance, revoke the current v1 grant, verify v2 and session denial, then disable. Confirm absent overrides and clean dev baseline. Retain the enrolled passkey. Never bypass deployment preflight.
2. With the dev claim, deploy the approved server SHA through the normal dev PR. The API adds private recovery/* PutObject only. The activation and revoke roles gain Mode write and removal respectively. Verify postflight. Keep the production hold and separately review any manual workflow publication required on main. Pin all three dev-admin environments to the actual deployed commit.
3. Reselect the same operator, provision at confirmed v2 and verify v3. Activate at v3 with separate approval. Use the retained passkey with a fresh login and step-up. No new enrollment or bundle upload. Check read-only access and ordinary-user denial.

### During mechanics testing

- Once, set RESET_PLAYER_SUB and RESET_WORLD privately in dev-admin-activate. Choose one fresh disposable player and one published world. Verify the distinct control world. Dispatch arm-reset on protected dev with the current operator grant version and independent approval. On first use, sign the player in via verified OIDC on a host with the new settings. Registration binds the player and world in the private directory. No account deletion or shared pool changes.
- During the 30-minute window, stop play, reload Admin and choose Reset progress for the designated pair. Review the fresh preview and type RESET. Every reset needs its own confirmation within two minutes. The passkey session must still be current. The original bundle may show other actions, but the server refuses them. Never retry an uncertain outcome. Reconcile any outstanding operation and its private recovery copy before continuing.
- Verify real progress in both worlds, reset the selected one, re-enter from Explorer and check a fresh start and a new save. Repeat with new progress and a fresh preview. Check stale writes stay blocked, the control world stays unchanged and the public and private baselines hold. Recovery stays encrypted for 24 hours.
- Let the window expire. Reload to confirm read-only Admin remains available. For a later session only repeat arm-reset with the same pair and current operator version. No revoke, disable, regrant or deployment between sessions. Startup settings can lag on warm hosts. Never extend an old preview. Reserve full rollback above for shutdown or an incident.
