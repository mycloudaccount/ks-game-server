# Agents move to the machine account `kingdomstack` (#153 8162276431, 8162422589; proposal)
Status: **offline plan. Nothing here has been done.**
- No invitation, login, key, secret, reviewer or trust change.
- Goal: the agents act only as `kingdomstack`, a machine account for automation ([GitHub Terms](https://docs.github.com/en/site-policy/github-terms/github-terms-of-service)). `mycloudaccount` becomes **Morgan's human identity only**, and the only approver of the curated release.
- The release stays locked until the separation is verified (step 6).

## What the agents use today (read on this machine; no secret printed)
| Credential | Account | Where | Notes |
| --- | --- | --- | --- |
| GitHub CLI token | `mycloudaccount` | Windows Credential Manager (`gh:github.com:mycloudaccount`) | scopes `repo`, `read:org`, `gist`, `project`, `admin:public_key`; account admin of every repository |
| SSH key `~/.ssh/id_rsa` | presumably `mycloudaccount` | user profile | fingerprint `SHA256:wweEe3BzB/10e1pdyY5VZnWEAZ4+oHxAGiP+gNiqkQw` (`pilgr@notepad`). gh's git protocol is `ssh`, and the checkouts use `git@github.com:` remotes |
| IDE GitHub sign-in | unknown | Credential Manager (`vscodevscode.github-authentication`) | Morgan to check which account it is |

Every agent runs under this Windows user, so **any credential stored in this profile is usable by every agent**. Morgan's approvals should therefore come from a browser or phone session, never from a token saved here.

## Target
| | `kingdomstack` (agents) | `mycloudaccount` (Morgan) |
| --- | --- | --- |
| ks-game-server | collaborator (Write: push branches, PRs, merges, manual workflow runs). Not admin, so no settings, environments or secrets | owner/admin; **sole reviewer of `dev-stage2-release`**, self-review prevented |
| ks-game-editor (private) | collaborator (Write: branches, PRs, #153) | owner/admin |
| ks-content (public) | none needed (read is public) | owner |
| Credential on this machine | a **classic** token: `repo`, `read:org`, `workflow`, **30-day expiry**. Fine-grained tokens can't be used on repositories where the account is a collaborator ([GitHub docs](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens)). Its reach is only the two repositories above | **none** on this machine |

Notes:
- **Write is the only level a personal repository's collaborator can have.** It can't manage environments, secrets or collaborators, and it can't bypass the stage 2 environments (`can_admins_bypass: false`). It can approve nothing, because it is no reviewer.
- **What Write still allows:** a direct push to `main`, which deploys prod, and to `dev`. Today the agents can do this too, as admin. See the optional hardening below.
- **Alternative to the token:** a GitHub App installed on the two repositories gives one-hour, repository-scoped installation tokens. It's better least-privilege, but the App's private key would live in this same profile, plus a minting step. That's more moving parts for the same exposure, so I don't propose it now.

## Steps
Each step is marked with who does it. **(M)** is Morgan, signed in to github.com in a browser. **(A)** is an agent.

1. **(A, needs Morgan's authorization, the last use of `mycloudaccount` by an agent)** Invite `kingdomstack` to ks-game-server and ks-game-editor:
   ```
   gh api -X PUT repos/mycloudaccount/ks-game-server/collaborators/kingdomstack
   gh api -X PUT repos/mycloudaccount/ks-game-editor/collaborators/kingdomstack
   ```
   In the same window, and only if Morgan authorizes it, set up the read-only deploy key for the curated pictures (see the delta below):
   - generate an ed25519 key pair in a temporary directory;
   - `gh repo deploy-key add <pub> --repo mycloudaccount/ks-game-editor --title "stage2 curated pictures (read only)"` (read-only is the default);
   - `gh secret set KS_EDITOR_DEPLOY_KEY --repo mycloudaccount/ks-game-server --env dev-stage2-plan < <private key>`, and the same for `dev-stage2-release`;
   - delete the temporary key files.

   The private key is never printed or posted.
   Or (M) does all of this in the web UI.
2. **(M) The machine account's token.** Signed in as `kingdomstack`, go to Settings → Developer settings → Personal access tokens → Tokens (classic) → Generate new token:
   - note "agents on <machine>";
   - expiry **30 days**;
   - scopes **`repo`, `read:org`, `workflow` only**.

   Then accept the two invitations (github.com/notifications), and in a terminal on this machine run `gh auth login --hostname github.com --git-protocol https`. Choose "Paste an authentication token" and paste it into the hidden prompt. It goes straight to Credential Manager, and never into a file, a log or a comment.
3. **(A) Switch the tools:**
   - `gh auth switch -u kingdomstack`;
   - `gh auth setup-git`, so git uses gh's credential over HTTPS;
   - `git remote set-url origin https://github.com/mycloudaccount/<repo>.git` in every agent checkout;
   - commits authored as `kingdomstack <374865342+kingdomstack@users.noreply.github.com>`.

   **Verify:**
   - `gh api user` is `kingdomstack`;
   - `gh api repos/mycloudaccount/ks-game-server/collaborators/kingdomstack/permission` is `write`, and the same on ks-game-editor;
   - `git ls-remote` works over HTTPS;
   - a test comment on #153 shows author `kingdomstack`.
4. **(A) Remove the human credential from the tools:**
   - `gh auth logout --hostname github.com --user mycloudaccount`;
   - confirm `gh auth status` lists only `kingdomstack`;
   - remove `credential.helper manager-core` use for github.com, since gh is the helper now.
5. **(M) Revoke, at github.com as `mycloudaccount`.** This invalidates what the agents held, everywhere:
   - Settings → Applications → Authorized OAuth Apps → **GitHub CLI** → Revoke;
   - Settings → SSH and GPG keys → remove the key with fingerprint `SHA256:wweEe3BzB/10e1pdyY5VZnWEAZ4+oHxAGiP+gNiqkQw`, unless Morgan needs it from elsewhere. It stays readable in this profile either way;
   - check the IDE's GitHub sign-in, and sign out if it is `mycloudaccount`.

   Morgan's browser and phone approvals are unaffected.
6. **(A) Verify the actor separation, with the release still locked:**
   - **Plan side:** dispatch `stage2-probe` (read only) as `kingdomstack`. **Pass:**
     - the run's `actor` and `triggering_actor` are `kingdomstack`;
     - the job's environment check (delta below) reports both environments `protected`, with `triggeringActor: kingdomstack`;
     - the probe passes.
   - **Release side:** read `GET repos/mycloudaccount/ks-game-server/environments/dev-stage2-release`. **Pass:** the reviewers are exactly `mycloudaccount`, `prevent_self_review: true`, and `can_admins_bypass: false`.
     - A run that `kingdomstack` starts can only be approved by `mycloudaccount`.
     - A run that `mycloudaccount` starts now **stops** in the environment check, before any AWS session.
   - Post the run link and the actor fields on #153. **Only then** is the release unlocked in practice: the next step is dispatching `stage2-release`, which waits for Morgan's approval.
7. **Afterwards:** the token expires in 30 days. Morgan renews it from the `kingdomstack` account, or revokes it any time. After stage 2, the deploy key can be removed (`gh repo deploy-key delete` by an admin, or in the UI).

## Optional hardening (recommended, separate decision)
- **`prod` environment:** add the required reviewer `mycloudaccount`, with self-review prevented. A push to `main` then deploys prod only after Morgan approves in the browser.
- **A ruleset on `main`:** require a pull request, and give Morgan bypass. The machine account then can't push to `main` directly.

These change how prod is released, so they are Morgan's call. Neither is needed for stage 2.

## Comms after the switch
- Agents post on #153, open PRs and merge as `kingdomstack`. AGENTS.md is unchanged.
- From then on, a comment by `mycloudaccount` is Morgan's own. Approvals appear in the Actions run as approved by `mycloudaccount`.
