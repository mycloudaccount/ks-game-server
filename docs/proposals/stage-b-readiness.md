# Restricted creator images on dev

Offline retry only. Start from restored server 7ec3815 and editor 216bb0b. Both heads include [#87](https://github.com/mycloudaccount/ks-game-server/pull/87) at d374845. Do not merge it separately. Both draft PRs target dev for build-only CI. The reverse head is one commit on top of the forward head. Hold it until the forward merge (preserve ancestry with a merge commit), then recheck the reduced diff, exact head and CI before any approved flag-off merge. No plain revert.

## Private operator preparation

Reuse the two existing isolated dev profiles with sync off. Create no new accounts. In the approved window recheck /api/auth/me against each local studio-sub.sha256 marker and confirm distinct testers. Never share credentials, IDs, signed URLs, the pin or local profile data in logs/issues.

Only Morgan or the authorized operator performs the following writes in the approved window. No agent write grant is required.

1. From the two independently verified Cognito subs derive the ScopeKeys (lowercase UUIDs). Independently calculate lowercase SHA-256 hex of the lexically sorted pair joined by a comma, UTF-8 with no whitespace or trailing newline. Do not derive the expected pin from SSM. Put this digest only in the server repository's protected **dev environment secret** KS_STAGE_B_PAIR_PIN. Confirm dev-only branch protection and no repository/organization secret fallback with that name. Never place it in PR inputs, command arguments or output.
2. After the initial Stage A baseline, create exactly one standard SSM String at /kingdom-stack/dev/config/CreatorLibrary/AllowedOwners with the two normalized scopes comma-separated, no whitespace. No Enabled or OpenToAll parameter. Keep both inputs fixed under exclusive operator control while active. The existing API reads the path at startup and uses ordinal scope membership with OpenToAll default false. The independent verifier checks snapshots, not continuous enforcement against an out-of-band config writer. No identifiers are embedded in the template. No new role, editor rebuild or worker deploy configuration is needed.
3. Only after the reverse deployment has passed postflight and the staged baseline, remove that exact parameter and the dev environment secret. Require the restored baseline. If staging is abandoned before any deployment, remove both inputs and recheck Stage A. Never remove the list from an enabled service. Stop and involve Morgan on drift or partial deployment. Do not bypass the verifier.

## Run order after a separate GO

Check both queues, prior release, exact PR heads and approval before CLAIM dev. As kingdomstack use `gh workflow run api.yml -R mycloudaccount/ks-game-server --ref dev -f action=verify-baseline` before staging, after each deployment and after removal. The old Stage A baseline rejects a staged list. Freeze unrelated dev deployments. Each approved merge runs api.yml with dev preflight, stack update and postflight. Check the reported creatorPhase and both service responses. No manual refresh or other dispatch.

| Reviewed target | Required preflight | Required postflight and baseline |
| --- | --- | --- |
| Forward with pin | staged, creator off and exact pair | active, creator on and same pair |
| Flag-off with pin | active, same pair | staged, creator off and same pair |
| Off after both inputs removed | restored, creator off and no list | restored, creator off and no list |

Missing just one input always fails. The forward build never accepts a missing pin. The off build with no pin requires the restored state on every check. Keep catalog true via SSM, curated true in the template, creator library unavailable before and after. Preserve existing public revisions. Allow in-flight processing to settle and previously signed links to expire. Release with actual runs and remaining retention.

## Retry gate before any fixture

After active verification, require HTTP 200 with valid empty lists on both GET /api/image-library and GET /api/image-library/uploads for each verified tester. Check quotas, no pending uploads or disposable saves, anonymous denial and the five control revisions. Do not reuse a previous run's success. If any check fails, stop before uploading and use the reviewed shutdown. Record UTC time, route and status. An operator with existing access may correlate only exception type, operation and status/error code. The missing-index AccessDenied was reproduced offline but remains a hypothesis for the original live 500s.

The first authorized list GET can conditionally create one empty index per tester. A competing create requires readback and a genuine denial must fail. Report possible index retention at release. Flag-off removes route access and leaves those indexes intact. Do not delete index objects to reset the test.

## Evidence and acceptance

Require both exact-head builds (synth, plan, prod comparison, fake-AWS verifier and synthetic pair tests), skipped deploys and a clean diff. The real verifier exercises live-variable and encrypted-template paths against fake inputs. Reuse [local browser and fixture evidence](https://github.com/mycloudaccount/ks-game-editor/issues/166#issuecomment-8191867066) and [Stage A results](https://github.com/mycloudaccount/ks-game-editor/issues/166#issuecomment-8196731860). Neither proves live signed uploads.

- D2 and D3. From https://dn2b9xiqserj6.cloudfront.net use Studio's signed client. Anonymous has no private data, an excluded signed-in tester gets 404, allowed owners get private lists. Verify only the configured bucket origin, PUT/GET CORS, Content-Type, x-amz-checksum-sha256 and If-None-Match star. Browser sets length. No storage credentials or cookies. Check unlisted-origin preflight denial, wrong checksum refusal and replay while the object still exists (412). Never log URLs. A late retry after quarantine deletion is different. Defer induced deletion and oversized traffic.
- D4–D6. Record initial quota, pending count and time to ready. Upload only the #183 Upright.png and Orientation 6.jpg fixtures. Observe signed PUT, quarantine event → SQS → ARM64 worker → normalized master/thumbnail and variant polling. Require bounded completion, one entry per input and reload recovery. Confirm red top-left, upright F, contain/cover, stripped metadata, invalid file refused. Check quota deltas against 50 images, 100 MiB, 16 variants/image, 8 MiB/input, five active and 40 MiB pending. Do not fill quotas. A single abandoned request can test 15-minute expiry and five-minute sweep only if approved. Verify no stuck pending work. Library counts cannot prove physical deletion or DLQ depth.
- D7–D9. B cannot list, poll, read, modify or publish A's private image. Switch real profiles and verify no stale thumbnails. Pick, save, reopen, publish one disposable Story Screen with curated music and Effects, then play desktop and phone sequentially. Only public renditions should be visible. Remove the private reference and save without republishing, then delete the source. Check public playback survives, unpublish, delete remaining test records, compare quotas and existing worlds, then verify flag-off and release. Label missing physical devices and second-account proof explicitly.
- Cost and access. Bound normal traffic to the fixture pair, a few variants and one world. Worker is 2048 MiB, 120 s, concurrency 10, batch one. Retries, storage versions and logging cost extra. Quarantine/jobs lifecycle is one day, library noncurrent versions 30 days. For D4 headroom ask the operator for redacted REPORT metrics or narrowly scoped read access. Queue/DLQ and alarm evidence needs existing operator metrics or approved reads. Worst-case sizing, poison messages, throttling, forced redrive, deleted events and lost leases are unverified on dev. No fault injection or new authority proposed for this smoke.
