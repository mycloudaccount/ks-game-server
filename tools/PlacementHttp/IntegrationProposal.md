# #155 · Disabled integration proposal for Morgan and Hazel

**Decision requested now** — review the three code changes below as the next bounded milestone. No infrastructure, registration, deployment or data access is requested. The smallest useful deliverable is an API package whose ordinary startup still uses the legacy path, plus a separately invoked importer. Keep the editor at the reviewed local checkpoint. A later opt-in requires a reviewed Studio client that can obtain tickets and handle conflicts, or an isolated test client. Existing unticketed clients must stay on the unchanged path until the entire target namespace is ready. Leave #150 queued.

## Where the proof stops

Reviewed server `fc2001f98c82c9bbfc5921cf2b7df88fe1216aa5` and editor `b450830717ba136bcb9799b365f0801bdc4adce6`. Only [the test host](Program.cs) supplies `WorldRegistry.Verified`, calls `ConditionalRegistry.Dispatch` and maps draft routes. [Normal startup](../../KingdomStackServer.Api/Program.cs) maps the existing world endpoints. The fixture interprets SDK requests under a process lock and checkpoints one writer to a local file. Its input is already normalized. [The drill](Cutover.md) establishes neither a legacy bucket reader nor durability between independent Lambda workers.

## Three reviewable code changes still needed

### 1. Extract legacy data without changing it

Build a separate .NET tool with read-only inventory and explicit stage/verify commands. No startup scan, HTTP import endpoint or ambient target selection. Require a signed-off dev manifest with account, region, bucket, prefix allowlist, source generation and caps. Use a mock transport until separately approved. Keep the importer out of the Lambda package. Derive keys from [CDK](../../infra/aws/cdk/lib/api-stack.ts), [options](../../KingdomStackServer.Api/AzureBlobProxyOptions.cs) and the existing S3 key builders. Resolve effective overrides before any later run. Refuse mismatches.

| Expected S3 keys under the configured dev data bucket | Conversion and stop conditions |
| --- | --- |
| `user-games/games/users/{scope}/saves/{game}.json` and sibling uploads | Parse both supported save envelopes with the existing game reader. Retain exact bytes, metadata, ETag and version ID when present. Check normalized IDs against paths and validate any embedded owner evidence against the authoritative scope. Classify arbitrary uploads separately. Stop on ambiguous keys or unsupported saves. |
| `game-assets/stacks/users/{scope}/stack-stamps/{id}/` and `game-assets/characters/users/{scope}/characters/{id}/` | Bind definition.json with preview.png or thumbnail.png and applicable sprites.png and sprites.json under one source revision. Verify referenced assets and record explicit absence. Stop on partial pairs or cross-owner references. |
| `worlds/games/{scope}/{game}.json`, `worlds/published/{world}.json`, `worlds/versions/{version}.json` | Join mapping, head and immutable definition. Verify embedded version hash, ID, ownership and visibility. Preserve unpublished links, historical versions and original generator semantics. Never infer publication solely from a staged definition or make every version a head. Stop for review on ambiguous historical publication evidence. |
| Separate chunks bucket `chunks/{version}/{scene}/{cx}.json` | Inventory existing keys and compare retained bytes and content headers. CloudFront tries S3 before the API. A stale or conflicting object can bypass an API fix. Preserve old URLs and built-ins. Stop on collisions, unknown provenance or missing compatible generator. |

Use the existing normalized Cognito subject scope, never display names. Paginate 64 at a time. Persist cursor, sorted key/size/digest manifest, verified pages and exceptions privately. Refuse cursor loops, changed ETags, duplicate normalized IDs and second-pass drift. Copy by digest with conditional creation and verify bytes on duplicate. Resume only against the same frozen manifest. Bound one rehearsal to 32 heads, 2,048 objects, 8,192 metadata rows, 128 MiB and ten minutes including one restart. Stop rather than silently truncating. A disposable subset can validate staging only. A namespace switch requires complete reconciliation.

### 2. Replace the process-local transport

Move request construction into a shared, asynchronous adapter behind the placement interfaces. Use cancellation, bounded retries with jitter and a deadline inside the current 30-second Lambda timeout. Keep fake execution in tools. Ship no local file store, fixture auth or test routes in the Lambda package.

- Use one on-demand DynamoDB Standard table in one region. Use partition and sort keys for the routing record, generation-scoped sources, heads, links, versions, operations and per-owner listings. Keep a paginated active-world partition updated in the same transaction or derive it from head rows. Avoid table scans. Store large bodies in private S3 under immutable digest keys. Verify length and digest on restore.
- Strongly read the routing row and pin generation, monotonically increasing epoch and mode at request start. Read a consistent dependency snapshot. Every mutation must condition-check the writable route and exact source/head revisions or absence. Include receipt, listing updates, quota reservation and ordered change entry in the transaction. Recalculate limits including these extra actions before staging. Reject over 100 actions, 400 KiB per item or 4 MiB per transaction. Never split a publication. Keep oversized or blocked plans private within save limits.
- For this bounded dev window use a conditional per-generation sequence row and append replayable changes including deletes. Re-read on contention. Bind an operation ID to scope, world and request fingerprint. Resolve ambiguous commits from the original receipt. Closing an uncommitted operation must compete on that same key. Never fall back to legacy writes on timeout. Retain replay history through sign-off.
- Keep ten-minute promotion, 12-hour same-tab recovery and 24-hour server detail windows. Enforce expiry on reads and writes. Cap pending recovery at 4,096. Rotate the writer barrier before recycling compacted refusal keys. Delayed requests and old tickets must fail. Sweep unreachable objects only after checking all live, historical, pending and rollback roots under a freeze. Do not rely on background TTL deletion for correctness.

### 3. Cover readers and writers together

| Current entrypoint | Required behavior when enabled later |
| --- | --- |
| AssetsController and AzureBlobProxyService using the S3 store | Route UploadUserGameAsync, SaveUserGameJsonAsync and DeleteUserGameAsync through source CAS. Include autosave, rename, copy, raw uploads and both keys of a move. Reject unclassified uploads. Get, list, open and download must see the same revisions and preserve existing ETag semantics. |
| StackStampsController and CharactersController | Route SaveUserStackStampAsync, DeleteUserStackStampAsync, SaveUserEditorCharacterAsync, DeleteUserEditorCharacterAsync and SaveUserEditorCharacterSpritesAsync together. Commit sidecars and listing metadata atomically with the definition. Return a conflict on stale preview or sprite updates. All eight legacy methods currently refuse writes under fixture injection. They still need working replacements. |
| WorldEndpoints, WorldRegistry and PlacementDrafts | Use one catalog for preview, publish, unpublish, signed-in status, public list/detail/chunks, create, cancel, promote and both resolutions. Preserve authorization and admission limits. Private promotion grants no ticket. Require fresh validation before publishing. Preserve old public versions and keep drafts out of shared caches. |
| ParticleEffectsController, content tools, old API versions, retries, local test servers and direct bucket writers | Pin referenced effects and shared assets or block activation. Verify preferences, messages and player memory cannot overwrite a placement input. Deny unmanaged storage writes even if an old process ignores the route. Include the chunk cache writer. Retire in-flight requests before switching. |

**Disabled package contract.** Omit the composition call from ordinary startup and ship no activation setting, new grants, resources, middleware, fixture header or editor switch. A config value alone must be unable to turn this on. A later separately reviewed dev-only composition patch must check the exact stack, account, region, Cognito mode, resource allowlist and approved manifest. The CDK stack uses ASPNETCORE_ENVIRONMENT=Production even on dev. Never use that variable as the stage boundary. Require valid frozen/validating/writable state, reject unknown configuration and fail closed on lost dependencies. No automatic reversion to independent writers.

## Local acceptance inventory

Already reviewed at the heads above. These are recorded results from the previous checkpoints.

- **227 World tests** passed. **311 editor tests** passed plus the full-app creator walkthrough covering opt-in, invalid and blocked saves, correction, undo/redo and same-tab recovery. The 94 pre-existing Studio diagnostics remain. No hardware conclusion.
- **23 PlacementHttp PASS lines** in the [full run](Cutover.md). Lines 1–3 cover response admission, placement/publication failures and traversal, cold restore and rollback. Lines 4–6 cover capacity, two reclaim cycles and SDK transaction limits. Lines 7–15 cover legacy bytes, eight blocked writers, dependency fences, interrupted and ambiguous commits, exact reads, two-worker draft access, private saves, lifecycle and concurrent publication. Lines 16–17 repeat the legacy and writer checks in the drill. Lines 18–23 cover stale mutations, damaged checkpoints, import and reversal, restart receipts, sweep and delta rollback. These are grouped checks with two repetitions.

**Required before requesting infrastructure** — add the following suites with network disabled and fake credentials. Record each result on the exact prospective build.

1. Boot the packaged normal API with missing, false, invalid and forced-on settings. Compare route and dependency inventories, auth and legacy HTTP behavior with baseline. Assert no new storage calls or CDK resources and no draft route. Check that normal Studio and Explorer builds exclude the fixture.
2. Feed raw keys and bytes through the extractor for both save formats, duplicate IDs, a second owner, missing sidecars, deleted and unpublished records, orphan versions, built-ins, hash mismatch and cache collisions. Exercise pagination, page interruption, drift, every cap and exact resume.
3. Run two independently constructed API hosts sharing only the adapter transport. Drive every row of the writer matrix over HTTP, including valid and stale writes and unauthorized access. Pause before commit and rotate the route. Inject throttling, conditional failure, lost acknowledgements, restart and quota exhaustion. Verify no partial visibility or duplicate writes.
4. Test actual serialized SDK actions at 100/101 and byte boundaries including new rows. Replay ordered edits, unpublish, delete and private saves with duplicate and missing sequence cases. Compare cold heads, lists, owner reads, historical URLs and stored/fallback chunk bytes before and after reversal. Refuse gaps and incompatible rollback.

## Morgan’s separate dev decisions

**No approval is implied.** The [stack source](../../infra/aws/cdk/bin/app.ts) names KingdomStackApiDev in us-east-1 and data bucket `kingdom-stack-dev-897154406373`. This is repository intent only. Resolve the generated chunks bucket and verify actual resource identities, policies, encryption and backup status only after read-only approval.

| Proposed role | Smallest dev scope |
| --- | --- |
| Inventory | Prefix-conditioned s3:ListBucket and scoped s3:GetObject on approved inputs and chunk evidence. Add s3:ListBucketVersions and s3:GetObjectVersion only for approved version history. No writes. |
| Staging and runtime | One new private dev bucket with public access blocked and managed S3 encryption. Grant s3:GetObject and conditional s3:PutObject only on required object prefixes. No runtime deletes. Restrict staging to an inactive generation. On the single dev table allow dynamodb:GetItem, Query, PutItem and ConditionCheckItem for permitted keys. Use conditional puts for replacements. Limit route mutation to a separate operator. [Transaction IAM](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html) and [S3 permissions](https://docs.aws.amazon.com/AmazonS3/latest/userguide/using-with-s3-policy-actions.html) describe the underlying actions. |
| Provisioning, switch and cleanup | Separate reviewed dev CDK change set for table, bucket, backup, logging, IAM and Lambda configuration. Restrict role passing to the dev execution role. Require a conditional routing update by the operator. Reserve dynamodb:DeleteItem and s3:DeleteObject for an approved cleanup job and disposable keys. If customer-managed keys are encountered, stop for key-specific review. |

The current [API stack](../../infra/aws/cdk/lib/api-stack.ts) grants the function broad data-bucket read/write and put access on the chunk prefix. Adding a narrower grant leaves the broad one effective. Replace or explicitly deny bypasses for affected keys, audit direct principals and verify denial with a disposable stale writer. Keep unrelated stores functional.

**Illustrative incremental cost in USD**, before credits, assuming US East rates. Disabled code adds no service resources. The estimate covers one small rehearsal window. It does not cap the bill.

| Component | Assumed use and public rate | Estimate |
| --- | --- | ---: |
| [DynamoDB Standard](https://aws.amazon.com/dynamodb/pricing/) | 20,000 billed write units at $0.625/M, 50,000 read units at $0.125/M and 0.1 GB-month at $0.25. Count transactional multipliers, item sizes and retries in unit totals. | $0.04375 |
| [S3 Standard](https://aws.amazon.com/s3/pricing/) | 5,000 PUT/LIST at $0.005/1,000, 10,000 GET at $0.0004/1,000 and 0.5 GB-month at $0.023 | $0.04050 |
| [Lambda Arm](https://aws.amazon.com/lambda/pricing/) | 1,000 requests at $0.20/M and 1,000 GB-seconds at $0.0000133334 | $0.01353 |

Modeled subtotal about **$0.10**. Storage recurs until cleanup. Backup/PITR, logs, CloudFront misses, transfer, KMS, taxes and existing services are outside the subtotal. Reprice from the approved inventory, include these extras and obtain a spend ceiling and expiry date before provisioning. Stop if either usage or cost assumptions are exceeded.

### Approval sequence and stop rules

1. **Read-only inventory** after local acceptance and Morgan’s explicit scope approval. Confirm dev identity and exact resources. Report aggregate counts, drift, rollback coverage and revised cost. No copied player records in comms.
2. **Isolated rehearsal** after separate provisioning and write approval. Check #153, both workflow queues and prior release. Claim dev before shared work. Run the test harness against isolated dev resources with the dedicated Studio test identity and disposable worlds only. No shared routing change. Prove cross-worker conditions, policy denial, restart, capacity, backup restore and cleanup. A real legacy copy requires its own authorization.
3. **Disabled deployment** requires separate reviewed heads and merge approval. A dev merge triggers deployment. Verify the original route inventory, unchanged public bytes and zero new catalog traffic. Keep device testing separately approved.
4. **Migration and activation** require explicit approval for the data set, maintenance window, tested rollback artifacts, dev-only composition patch and exact builds. Freeze and deny all previous writers, drain and reconcile outstanding receipts, then verify the final manifest twice. Switch read-only, compare all heads and URLs and rehearse reversal under a fresh epoch. Require a separate go decision before enabling writes. Never run two authorities for one namespace.
5. **Stop on drift, unexpected access, missing data, incompatible clients, failed smoke or excessive cost.** Before writes, reverse conditionally to the verified original. After writes, freeze, reconcile receipts and replay the complete ordered delta into a compatible copy. Remain read-only on a gap. Verify cold readers and the original URLs before reopening. Unpublish and remove only disposable test data, record retained backups and release dev in #153. Production remains outside scope.
