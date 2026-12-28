# Shared dev coordination

Read [Agent Coordination #153](https://github.com/mycloudaccount/ks-game-editor/issues/153) and its latest comments before starting or handing off work. Keep technical evidence on the relevant issue or PR.

- Only one agent owns shared dev across both repositories. Before merging to dev, deploying or testing against shared storage, confirm the prior owner has stopped, check both deployment queues and post `CLAIM dev` with the approval link and expected impact. A reservation or release alone does not authorize deployment.
- Treat local services pointed at the dev bucket, including `tools/azure-to-s3/run-test-api.ps1`, as shared writers. Keep incompatible older writers offline.
- Append meaningful `STATUS` and `BLOCKER` comments using the formats in #153. If interrupted, retain ownership until a safe handoff.
- Post `RELEASE dev` after verification and cleanup. Include deployed SHAs, workflow links, guard and write status, and the next owner if known. Keep credentials and player records private.
