# #155 local publication and streaming review

The [scoped transaction and draft checkpoint](ScopedTransactions.md) supersedes the previous global catalog proof.

The [offline cutover checklist](Cutover.md) covers writer fencing, persisted recovery and rollback.

See the [disabled integration proposal](IntegrationProposal.md) for the remaining code, local acceptance tests, permissions, cost assumptions and approval sequence.

## Run the evidence

From the server root on .NET 10:

```sh
dotnet test KingdomStack.World.Tests -c Release
dotnet run -c Release --project tools/PlacementHttp
dotnet run -c Release --project tools/PlacementBench -- --continuation
```

227 world tests passed. The second command runs real Kestrel on an ephemeral loopback port with temporary directories, ephemeral ASP.NET bearer tickets and no cloud storage. It starts three successive hosts over the same files. The isolated API mapper is only registered by the harness. Production registration, credentials and remote services are untouched.

See [the conditional registry proof](RegistryProof.md) for the separate two-worker exercise against the API routes.

## Contract and controls

Each local host holds an exclusive writer handle for one owner, game and world. The storage side supplies a canonical Studio document, saved characters and stack-stamp catalog as one atomic input. A fresh save token prevents stale writes even when the same bytes are saved again. This models a consistent local read. A production adapter still needs its own transaction or conditional update covering the saved game and referenced libraries.

- Authenticated owner POSTs under `/api/worlds/placement` prepare a full saved revision, preview a scene chunk, publish the exact draft or roll back to a previously published version if the current head matches. Private replies are no-store. The client cannot supply a plan. The test checks anonymous rejection, wrong-owner denial, stale save rejection and an actual canonical enemy brick whose patrol crosses a required center. Changing to stand removes the conflict. A server-side stamp change alters the version.
- Public world details use the existing Explorer metadata projection. Public `/chunks/{version}/{scene}/{cx}.json` resolves only committed versions. The harness checks preview bytes, reads across a publish and previously unseen A coordinates after B is live. Publishing C forces historical slot turnover. A and B still match their exact versions. No URL redirects to newer bytes.
- A local revision artifact contains the normalized world and ordered results. Files are flushed before same-directory replacement. Replacing one catalog commits membership and the head together. The loader checks size, trusted catalog digest, identity, generator/schema key, target schedule and blocked status before use. Cold loads restore the reservation index without fit search. The harness forces a failed catalog write after the plan write, verifies the orphan stays private, corrupts and restores a historical artifact, checks stale rollback rejection and verifies rollback across a second restart.
- This is process-restart evidence on one trusted local filesystem. No distributed writer, malicious-storage, sudden power-loss or remote latency claim. A corrupt file fails closed. Operator repair of a damaged catalog or head may be required. The test exercises controlled storage faults and host recreation, not an OS crash.

## Local admission

The archive retains published versions on disk and refuses new publication at the local budget instead of silently expiring URLs. Per world it budgets 128 MiB of plan files, 8 MiB per artifact, 2,048 versions, 1 MiB catalog and 4 MiB saved input. Orphan plans after interrupted commits count toward storage. The hot set contains the current revision, one historical slot and a draft. Existing readers keep a reference through serialization. Chunk payload and placement-page bounds from the [first slice](LocalIntegration.md) remain in force.

The isolated API process uses a 512 MiB reservation pool. Hosts reserve 160 MiB each for three 32 MiB revision slots and 64 MiB preparation allowance. Each admitted request reserves a further 40 MiB, with at most eight handlers per host. Admission tests check aggregate refusal and release. Per-world estimates include authored edits, stamp cells, candidate pages and targets across scenes. These are accounting estimates, not measured RSS limits. Calibrate them on the target worker with production saves, transient serialization and response buffers before activation.

## Continuation stress

Existing wide-spacing measurements covered ordinary optional rules. This probe sets a required portal to zero guaranteed exterior repeats, continuation on, minimum interval 16 and same-stamp spacing 10,000. Mixed adds 19 optional tree rules. Dense uses 20 competing required centers and is deliberately blocked, for preview stress only. Eight cold tasks request adjacent chunks. Then 48 chunks forward and reverse plus distant edge pairs are checked against the pre-index serialized output from ee3328d. The probe rejects mismatched output, cold/revisit discrepancies or unexpected blocked status.

| Fixture | Original cold batch ms | Indexed cold batch ms | Original p95 ms | Indexed p95 ms | Indexed worst ms |
|---|---:|---:|---:|---:|---:|
| One continuing | 80.37 | 80.22–81.93 | 2.15 | 1.72–1.78 | 8.10 |
| 20 conflicting | 23.35 | 65.65–73.15 | 16.43 | 3.63–3.74 | 7.79 |
| One continuing + 19 optional | 191.71 | 154.04–161.44 | 3.33 | 2.93–3.24 | 10.37 |

One direct and two indexed local Release runs. Cold is wall time through the entire batch. Other columns measure individual nearby requests. Timing includes serialization and startup effects. Warm dense requests improved but cold contention regressed on the blocked fixture. Treat this as a remaining risk. These server tests do not establish rendering performance. The prior untraced 1.33 s frame, real assets on device, production worker budgets and separately authorized remote validation remain open.
