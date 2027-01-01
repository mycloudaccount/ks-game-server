# Admin after the identity split

This is the follow-up to the scoped test-user reset in #100. It does not enable account removal. Keep the current dev pool, client and accounts intact. The [identity proposal](../infra/aws/identity93/README.md) creates a separate, empty prod identity stack only after independent approval. Creating that stack alone does not isolate dev users. The production API must have stopped accepting the dev issuer, client, callbacks and sessions before any dev provider deletion.

## Reuse the existing Admin flow

1. Bind the API host to a single stage, issuer, client, private directory and player store. Resolve the target by immutable subject in that directory. Reject stage or pool selection from the browser. Require a current verified operator, passkey session and grant in that same environment. Preserve ordinary player sign-in. Do not grant operator roles across environments.
2. Preserve the per-world preview in AdminRoutes and the selected operator policy from #100. For dev testing restrict targets to disposable test members. Keep the selected world version, target version, session and memory ETag in each short-lived ticket. Recheck them on admission, keep the encrypted recovery copy and conditional write, and retain the existing stale-save fence. A progress reset does not remove an account or its other worlds.
3. Keep account removal separate. Preview the exact subject, recoverable data, ownership and blocking dependencies. Refuse self, Admin, cross-stage, unknown dependencies and world owners. Require explicit confirmation bound to the preview. The existing fixture in tools/AdminProof/DirectoryFixture.cs simulates provider removal and cannot be used as a live executor.

## Invalidate sessions before cleanup

Use one durable per-subject retirement record in the isolated environment, keyed by issuer and subject, with a conditional operation ID. Record the denial before any provider or data mutation. Check it in the OIDC ticket event and cookie validation in CognitoAuthentication, on protected writes and at realtime issue and join. A stale signed cookie can still carry a valid issuer and audience. Reject it even after a restart. Do not clear the denial on a provider timeout.

Drain existing writers, upload capabilities and rooms. Recheck the dependency snapshot. Only an independently authorized worker scoped to the isolated pool may revoke provider sessions and remove the specific identity. Keep provider permissions out of the API. Record each completed step privately. An uncertain result blocks further cleanup until reconciled. Keep the old subject denied after completion. A later registration with the same email must get a new subject and inherit no role, passkey, session or save.

## Acceptance on disposable dev accounts only

Use the existing two-world controls. Verify fresh play after reset and unchanged control progress. Before removal keep an old signed-in session open. Confirm that it loses access, that an outstanding save cannot commit, and that the control player still works. Verify same-email registration as a new subject without recovered access. Keep production and actual user data outside the exercise.
