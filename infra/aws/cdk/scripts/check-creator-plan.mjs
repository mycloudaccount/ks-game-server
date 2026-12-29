// #155 batch 14 (Rosie): checks the offline creator-media plan (cdk.out.creator-plan) against the reviewed design,
// property by property. No AWS call. Run after `npx tsx bin/creator-media-plan.ts`.
import fs from "node:fs";
import { RESTRICTED } from "../../verify/dev-verify.mjs";

const template = JSON.parse(fs.readFileSync("cdk.out.creator-plan/KingdomStackApiDev.template.json", "utf8"));
const resources = Object.entries(template.Resources);
let passed = 0;
const fail = (text) => { console.error(`FAIL plan: ${text}`); process.exit(1); };
const check = (ok, text) => { if (!ok) fail(text); passed++; console.log(`ok ${passed}: ${text}`); };
const byType = (type) => resources.filter(([, r]) => r.Type === type);
const logical = (prefix, type) => resources.find(([id, r]) => id.startsWith(prefix) && r.Type === type)?.[1];
const json = (v) => JSON.stringify(v);

const [bucketId, bucketResource] = resources.find(([id, r]) => id.startsWith("CreatorMedia") && r.Type === "AWS::S3::Bucket") ?? [];
const media = bucketResource?.Properties;
check(media, "the media bucket exists");
const block = media.PublicAccessBlockConfiguration;
check(block.BlockPublicAcls && block.BlockPublicPolicy && block.IgnorePublicAcls && block.RestrictPublicBuckets, "the media bucket blocks all public access");
check(media.VersioningConfiguration?.Status === "Enabled", "the media bucket is versioned (recovery of image-library/ for 30 days)");
check(media.BucketEncryption?.ServerSideEncryptionConfiguration?.[0]?.ServerSideEncryptionByDefault?.SSEAlgorithm === "AES256", "objects are encrypted at rest");
check(media.OwnershipControls?.Rules?.[0]?.ObjectOwnership === "BucketOwnerEnforced", "ACLs are disabled (bucket owner enforced)");
const rules = Object.fromEntries(media.LifecycleConfiguration.Rules.map((r) => [r.Id, r]));
check(rules.quarantine?.Prefix === "quarantine/" && rules.quarantine.ExpirationInDays === 1, "quarantine/ expires after 1 day");
check(rules.jobs?.Prefix === "jobs/" && rules.jobs.ExpirationInDays === 1, "jobs/ expires after 1 day");
check(rules["library-history"]?.NoncurrentVersionExpiration?.NoncurrentDays === 30 && rules["library-history"].ExpirationInDays === undefined, "image-library/ never expires; its old versions are kept 30 days");
const cors = media.CorsConfiguration.CorsRules;
check(cors.length === 1 && json(cors[0].AllowedOrigins) === json(["https://dn2b9xiqserj6.cloudfront.net"]) && json(cors[0].AllowedMethods.sort()) === json(["GET", "PUT"]),
  "CORS allows only the Studio origin, only PUT and GET");
check(json(cors[0].AllowedHeaders.sort()) === json(["content-type", "if-none-match", "x-amz-checksum-sha256"]), "CORS allows only the signed headers");
const policy = byType("AWS::S3::BucketPolicy").map(([, r]) => r.Properties).find((p) => json(p.Bucket).includes(bucketId));
check(policy && json(policy.PolicyDocument).includes("aws:SecureTransport"), "the media bucket refuses non-TLS requests");

const queue = logical("CreatorMediaWorkerQueue", "AWS::SQS::Queue")?.Properties;
const dlq = logical("CreatorMediaWorkerDeadLetters", "AWS::SQS::Queue")?.Properties;
check(queue && dlq && queue.RedrivePolicy?.maxReceiveCount === 5, "the worker queue moves a message to the DLQ after 5 receives");
check(queue.SqsManagedSseEnabled && dlq.SqsManagedSseEnabled, "both queues are encrypted");
check(queue.VisibilityTimeout === 720, "the visibility timeout is six worker timeouts (720 s)");
check(dlq.MessageRetentionPeriod === 14 * 24 * 3600, "dead letters are kept 14 days");

const notifications = byType("Custom::S3BucketNotifications").map(([, r]) => r.Properties.NotificationConfiguration)[0];
const prefixes = notifications.QueueConfigurations.map((q) => q.Filter.Key.FilterRules.find((f) => f.Name === "prefix").Value).sort();
check(json(prefixes) === json(["jobs/variants/", "quarantine/"]) && notifications.QueueConfigurations.every((q) => q.Events.includes("s3:ObjectCreated:*")), "the bucket notifies object-created under quarantine/ and jobs/variants/ to the queue");

const functions = byType("AWS::Lambda::Function").map(([id, r]) => [id, r.Properties]);
const worker = functions.find(([id]) => id.startsWith("CreatorMediaWorker"))?.[1];
const sweep = functions.find(([id]) => id.startsWith("CreatorMediaSweep"))?.[1];
check(worker.Handler === "KingdomStackServer.CreatorWorker::KingdomStackServer.CreatorWorker.Function::HandleAsync" && json(worker.Architectures) === json(["arm64"]) && worker.Runtime === "dotnet10",
  "the worker is the .NET 10 ARM64 function with the SQS handler");
check(worker.MemorySize === 2048 && worker.Timeout === 120 && worker.ReservedConcurrentExecutions === 10, "the worker has 2048 MB, a 120 s timeout and at most 10 at once");
check(sweep.Handler.endsWith("::SweepAsync") && sweep.ReservedConcurrentExecutions === 1 && sweep.Timeout === 300, "the sweep is one at a time, up to 5 minutes");
const mapping = byType("AWS::Lambda::EventSourceMapping").map(([, r]) => r.Properties)[0];
check(mapping.BatchSize === 1 && json(mapping.FunctionResponseTypes) === json(["ReportBatchItemFailures"]) && mapping.ScalingConfig?.MaximumConcurrency === 10, "the queue feeds the worker one message at a time, reporting failed items, at most 10 at once");
const rule = byType("AWS::Events::Rule").map(([, r]) => r.Properties)[0];
check(rule.ScheduleExpression === "rate(5 minutes)", "the sweep runs every 5 minutes");

const policies = byType("AWS::IAM::Policy").map(([id, r]) => [id, r.Properties.PolicyDocument.Statement]);
const statementsOf = (prefix) => policies.filter(([id]) => id.startsWith(prefix)).flatMap(([, s]) => s);
const resourcesOf = (s) => (Array.isArray(s.Resource) ? s.Resource : [s.Resource]).map(json);
const mediaStatements = (stmts) => stmts.filter((s) => resourcesOf(s).some((r) => r.includes(bucketId)));
const api = mediaStatements(statementsOf("ApiServiceRole"));
const actionsOf = (s) => (Array.isArray(s.Action) ? s.Action : [s.Action]);
check(api.length > 0 && api.every((s) => resourcesOf(s).every((r) => /quarantine\/\*|jobs\/variants\/\*|image-library\/\*|curated\/\*/.test(r))), "the API's media grants are only on quarantine/*, jobs/variants/*, image-library/* and curated/*");
check(api.filter((s) => resourcesOf(s).some((r) => r.includes("quarantine"))).every((s) => json(actionsOf(s)) === json(["s3:PutObject"])), "on quarantine/ the API may only put (sign uploads), never read or delete");
const curatedGrants = api.filter((s) => resourcesOf(s).some((r) => r.includes("curated/")));
check(curatedGrants.length === 1 && json(actionsOf(curatedGrants[0])) === json(["s3:GetObject"]) && resourcesOf(curatedGrants[0]).length === 1, "on curated/ the API may only read (the release is written by the reviewed release step, never by a function)");
const touchesCurated = (prefix) => mediaStatements(statementsOf(prefix)).some((s) => resourcesOf(s).some((r) => r.includes("curated/")) || json(s.Condition ?? {}).includes("curated"));
check(!touchesCurated("CreatorMediaWorkerServiceRole") && !touchesCurated("CreatorMediaSweepServiceRole"), "the worker and the sweep have no access to curated/");
const workerStatements = mediaStatements(statementsOf("CreatorMediaWorkerServiceRole"));
check(workerStatements.every((s) => !actionsOf(s).includes("s3:ListBucket")) && workerStatements.every((s) => !actionsOf(s).includes("s3:PutObject") || resourcesOf(s).every((r) => r.includes("image-library"))),
  "the worker can't list, and writes only image-library/");
const sweepList = mediaStatements(statementsOf("CreatorMediaSweepServiceRole")).find((s) => actionsOf(s).includes("s3:ListBucket"));
check(sweepList && json(sweepList.Condition).includes("image-library/*") && json(sweepList.Condition).includes("quarantine/*"), "only the sweep lists, and only under image-library/ and quarantine/");
const allStatements = [...byType("AWS::IAM::Policy"), ...byType("AWS::S3::BucketPolicy")].flatMap(([, r]) => r.Properties.PolicyDocument.Statement);
check(allStatements.filter((s) => s.Effect === "Allow").every((s) => !actionsOf(s).includes("s3:*")), "no Allow grants s3:* anywhere in the plan (s3:* appears only in the TLS-enforcing Deny)");

const apiFn = functions.find(([id]) => id.startsWith("Api") && !id.includes("CreatorMedia"))?.[1];
const env = apiFn.Environment.Variables;
check(env.CreatorLibrary__Enabled === String(RESTRICTED) && json(env.CreatorLibrary__Bucket).includes(bucketId), "the API knows the bucket and matches the reviewed creator target");
const queueId = resources.find(([id, r]) => id.startsWith("CreatorMediaWorkerQueue") && r.Type === "AWS::SQS::Queue")[0];
check(json(env.CreatorLibrary__QueueUrl).includes(queueId), "the API is told the worker queue, whose depth is the global backlog");
const sqsGrants = statementsOf("ApiServiceRole").filter((s) => actionsOf(s).some((a) => a.startsWith("sqs:")));
check(sqsGrants.length === 1 && json(actionsOf(sqsGrants[0])) === json(["sqs:GetQueueAttributes"]) && json(sqsGrants[0].Resource).includes(queueId) && !json(sqsGrants[0].Resource).includes("DeadLetters"),
  "the API may only read the worker queue's attributes (no send, receive or delete)");
check(env.CuratedMedia__Enabled === "true" && env.CreatorLibrary__Enabled === String(RESTRICTED) && json(env.CuratedMedia__Bucket).includes(bucketId) && env.CuratedMedia__Prefix === "curated/v1/" && /^[0-9a-f]{64}$/.test(env.CuratedMedia__CatalogSha256 ?? ""),
  "Stage B retains the pinned curated release and reviewed creator target");
check(!Object.keys(env).some(k => /^CreatorLibrary__(AllowedOwners|OpenToAll)$/i.test(k)), "no owner data or public access switch in the template");
check(apiFn.MemorySize === 1024 && apiFn.Handler === "KingdomStackServer.Api", "the API function itself is unchanged (1024 MB, same handler)");

const distribution = byType("AWS::CloudFront::Distribution").map(([, r]) => r.Properties.DistributionConfig)[0];
const assets = distribution.CacheBehaviors.find((b) => b.PathPattern === "/assets/????????????????/*");
check(assets && assets.CachePolicyId === "4135ea2d-6df8-44a3-9df3-4b5a84be39ad" && json(assets.AllowedMethods.sort()) === json(["GET", "HEAD"]), "/assets/{16-character version}/* goes to the API, uncached (CachingDisabled), GET and HEAD only");
check(!distribution.CacheBehaviors.some((b) => b.PathPattern === "/assets/*"), "no /assets/* behavior: Explorer's own /assets/{file} build files stay on the site bucket");
// The verified catalog registry's storage.
const [tableId, tableResource] = resources.find(([id, r]) => id.startsWith("PublishingCatalog") && r.Type === "AWS::DynamoDB::Table") ?? [];
const table = tableResource?.Properties;
check(table && json(table.KeySchema) === json([{ AttributeName: "pk", KeyType: "HASH" }, { AttributeName: "sk", KeyType: "RANGE" }]) && table.BillingMode === "PAY_PER_REQUEST", "the catalog table is pk/sk, on demand");
check(table.PointInTimeRecoverySpecification?.PointInTimeRecoveryEnabled === true && table.DeletionProtectionEnabled === true && tableResource.DeletionPolicy === "Retain" && tableResource.UpdateReplacePolicy === "Retain",
  "the catalog table has point-in-time recovery and deletion protection, and is retained");
const [bodiesId, bodiesResource] = resources.find(([id, r]) => id.startsWith("PublishingCatalogBodies") && r.Type === "AWS::S3::Bucket") ?? [];
const bodies = bodiesResource?.Properties;
check(bodies && bodies.VersioningConfiguration?.Status === "Enabled" && bodiesResource.DeletionPolicy === "Retain" && bodies.PublicAccessBlockConfiguration.RestrictPublicBuckets && !bodies.LifecycleConfiguration,
  "the private bodies bucket is versioned, retained, private, and never expires anything");
const catalogGrants = statementsOf("ApiServiceRole").filter((s) => resourcesOf(s).some((r) => r.includes(tableId) || r.includes(bodiesId)));
const tableGrants = catalogGrants.filter((s) => resourcesOf(s).some((r) => r.includes(tableId)));
check(tableGrants.length === 1 && json(actionsOf(tableGrants[0]).sort()) === json(["dynamodb:ConditionCheckItem", "dynamodb:GetItem", "dynamodb:PutItem", "dynamodb:Query"]),
  "on the table the API may get, query, put and condition-check only (no delete, update or scan)");
const bodyGrants = catalogGrants.filter((s) => resourcesOf(s).some((r) => r.includes(bodiesId)));
check(bodyGrants.length === 1 && json(actionsOf(bodyGrants[0]).sort()) === json(["s3:GetObject", "s3:PutObject"]) && resourcesOf(bodyGrants[0]).every((r) => r.includes("private/revisions/*")),
  "on the bodies the API may read and create under private/revisions/* only (no delete, no list)");
check(env.PublishingCatalog__Enabled === "false" && json(env.PublishingCatalog__Table).includes(tableId) && json(env.PublishingCatalog__PrivateBucket).includes(bodiesId), "the API knows the catalog storage but keeps the catalog OFF");
// The cutover's operational boundary.
const outputs = template.Outputs;
check(["ChunksBucketName", "CatalogTableName", "CatalogBodiesBucketName", "CutoverBackupBucketName", "CutoverOperatorRoleArn", "FunctionName", "WorkerQueueUrl"].every((k) => outputs[k]),
  "the stack outputs, under their exact names, every resource the cutover runner binds to");
const [backupId, backupResource] = resources.find(([id, r]) => id.startsWith("CutoverOpsBackup") && r.Type === "AWS::S3::Bucket") ?? [];
const backupBucket = backupResource?.Properties;
check(backupBucket && backupBucket.VersioningConfiguration?.Status === "Enabled" && backupResource.DeletionPolicy === "Retain" && !backupBucket.LifecycleConfiguration
  && backupBucket.PublicAccessBlockConfiguration.RestrictPublicBuckets && backupBucket.OwnershipControls?.Rules?.[0]?.ObjectOwnership === "BucketOwnerEnforced",
  "the cutover backup bucket is private, versioned, retained and never expires anything");
const backupPolicy = byType("AWS::S3::BucketPolicy").map(([, r]) => r.Properties).find((p) => json(p.Bucket).includes(backupId));
check(backupPolicy && backupPolicy.PolicyDocument.Statement.some((s) => s.Effect === "Deny" && actionsOf(s).includes("s3:DeleteObjectVersion") && json(s.Principal).includes("*")),
  "nobody may permanently delete a backup version");
const [roleId, roleResource] = resources.find(([id, r]) => id.startsWith("CutoverOpsOperatorRole") && r.Type === "AWS::IAM::Role") ?? [];
const trust = roleResource?.Properties.AssumeRolePolicyDocument.Statement;
check(trust && trust.length === 1 && json(trust[0].Principal).includes(":iam::897154406373:root") && trust[0].Condition?.Bool?.["aws:MultiFactorAuthPresent"] === "true" && roleResource.Properties.MaxSessionDuration === 3600,
  "the operator role is assumable only from this account with MFA, for at most an hour");
const operator = statementsOf("CutoverOpsOperatorRoleDefaultPolicy");
const allowed = operator.filter((s) => s.Effect === "Allow");
check(allowed.every((s) => resourcesOf(s).every((r) => r !== '"*"')) && allowed.flatMap(actionsOf).every((a) => !/Delete|\*|Scan$/.test(a) || a === "dynamodb:Scan" || a === "lambda:DeleteFunctionConcurrency"),
  "every operator Allow names exact resources; its only delete-named action is removing the function's reserved concurrency");
check(operator.some((s) => s.Effect === "Deny" && json(s.Resource) === '"*"' && ["s3:DeleteObject", "s3:DeleteObjectVersion", "dynamodb:DeleteItem", "dynamodb:DeleteTable", "dynamodb:UpdateItem", "lambda:DeleteFunction", "ssm:DeleteParameter"].every((a) => actionsOf(s).includes(a))),
  "the operator role is explicitly denied every delete");
const lambdaGrant = allowed.find((s) => actionsOf(s).includes("lambda:PutFunctionConcurrency"));
check(lambdaGrant && resourcesOf(lambdaGrant).length === 1 && /"Fn::GetAtt":\["Api[0-9A-F]{8}","Arn"\]/.test(resourcesOf(lambdaGrant)[0]), "the fence covers the one API function only");
const ssmGrant = allowed.find((s) => actionsOf(s).includes("ssm:PutParameter"));
check(ssmGrant && resourcesOf(ssmGrant).length === 1 && json(ssmGrant.Resource).includes("/kingdom-stack/dev/config/PublishingCatalog/Enabled") && !json(ssmGrant.Resource).includes("*"),
  "the operator may write exactly one parameter: the dev PublishingCatalog flag");
check(allowed.filter((s) => actionsOf(s).includes("s3:PutObject")).every((s) => resourcesOf(s).every((r) => r.includes("cutover/*") || r.includes("private/revisions/*"))),
  "the operator writes only its backups and journal (cutover/*) and catalog bodies (private/revisions/*); the legacy data is read only");
check(!json(operator).includes("prod"), "nothing in the operator role names prod");
// Every AWS call the runner's adapters make (CutoverAws.cs), on the resource it makes it on, is allowed by the
// operator role and not denied. GetCallerIdentity needs no permission. HeadObject is s3:GetObject; TransactWriteItems
// needs PutItem and ConditionCheckItem per item, TransactGetItems GetItem.
const idOf = (prefix, type) => resources.find(([id, r]) => id.startsWith(prefix) && r.Type === type)?.[0];
const dataBucketName = "kingdom-stack-dev-897154406373";
const chunksId = idOf("Chunks", "AWS::S3::Bucket"), apiId = resources.find(([id, r]) => /^Api[0-9A-F]{8}$/.test(id) && r.Type === "AWS::Lambda::Function")[0];
const required = [
  ["cloudformation:DescribeStacks", ["AWS::StackId"]],
  ["s3:ListBucket", [dataBucketName], "user-games/games/users/"], ["s3:ListBucket", [dataBucketName], "game-assets/stacks/users/"],
  ["s3:ListBucket", [dataBucketName], "game-assets/characters/users/"], ["s3:ListBucket", [dataBucketName], "game-assets/particle-effects/users/"],
  ["s3:ListBucket", [dataBucketName], "user-preferences/preferences/users/"], ["s3:ListBucket", [dataBucketName], "worlds/"],
  ["s3:GetObject", [dataBucketName, "user-games/games/users/*"]], ["s3:GetObject", [dataBucketName, "game-assets/stacks/users/*"]],
  ["s3:GetObject", [dataBucketName, "game-assets/characters/users/*"]], ["s3:GetObject", [dataBucketName, "game-assets/particle-effects/users/*"]],
  ["s3:GetObject", [dataBucketName, "user-preferences/preferences/users/*"]], ["s3:GetObject", [dataBucketName, "worlds/*"]],
  ["s3:ListBucket", [chunksId], "chunks/"], ["s3:GetObject", [chunksId, "chunks/*"]],
  ["dynamodb:GetItem", [tableId]], ["dynamodb:Query", [tableId]], ["dynamodb:Scan", [tableId]], ["dynamodb:PutItem", [tableId]], ["dynamodb:ConditionCheckItem", [tableId]],
  ["s3:GetObject", [bodiesId, "private/revisions/*"]], ["s3:PutObject", [bodiesId, "private/revisions/*"]],
  ["s3:ListBucket", [backupId], "cutover/"], ["s3:GetObject", [backupId, "cutover/*"]], ["s3:PutObject", [backupId, "cutover/*"]],
  ...["GetFunctionConcurrency", "PutFunctionConcurrency", "DeleteFunctionConcurrency", "GetFunctionConfiguration", "UpdateFunctionConfiguration"].map((a) => [`lambda:${a}`, [apiId]]),
  ["ssm:GetParameter", ["/kingdom-stack/dev/config/PublishingCatalog/Enabled"]], ["ssm:PutParameter", ["/kingdom-stack/dev/config/PublishingCatalog/Enabled"]],
  ["ssm:GetParameter", ["/kingdom-stack/dev/config/CuratedMedia/Enabled"]], ["ssm:GetParameter", ["/kingdom-stack/dev/config/CreatorLibrary/Enabled"]],
  ["sqs:GetQueueAttributes", [queueId]],
];
const covers = (s, action, parts, prefix) => actionsOf(s).includes(action) && resourcesOf(s).some((r) => parts.every((p) => r.includes(p)))
  && (prefix === undefined || json(s.Condition ?? {}).includes(`${prefix}*`));
const missing = required.filter(([action, parts, prefix]) => !allowed.some((s) => covers(s, action, parts, prefix)));
const denied = required.filter(([action]) => operator.some((s) => s.Effect === "Deny" && actionsOf(s).includes(action)));
check(missing.length === 0 && denied.length === 0, `the operator role allows every one of the runner's ${required.length} calls on its exact resource and denies none (missing: ${json(missing)}, denied: ${json(denied)})`);
// The curated release: a separate role that may only read and create under the pinned prefix.
const releaseRole = resources.find(([id, r]) => id.startsWith("CreatorMediaCuratedReleaseRole") && r.Type === "AWS::IAM::Role")?.[1];
const release = statementsOf("CreatorMediaCuratedReleaseRoleDefaultPolicy");
check(releaseRole && json(releaseRole.Properties.AssumeRolePolicyDocument).includes("aws:MultiFactorAuthPresent") && releaseRole.Properties.MaxSessionDuration === 3600 && outputs.CuratedReleaseRoleArn,
  "the curated release has its own role: MFA-only, one hour, output as CuratedReleaseRoleArn");
const releaseAllowed = release.filter((s) => s.Effect === "Allow");
check(releaseAllowed.length === 2 && releaseAllowed.every((s) => resourcesOf(s).every((r) => r.includes(bucketId)))
  && releaseAllowed.some((s) => json(actionsOf(s).sort()) === json(["s3:GetObject", "s3:PutObject"]) && resourcesOf(s).every((r) => r.includes("curated/v1/*")))
  && releaseAllowed.some((s) => json(actionsOf(s)) === json(["s3:ListBucket"]) && json(s.Condition).includes("curated/v1/*"))
  && release.some((s) => s.Effect === "Deny" && actionsOf(s).includes("s3:DeleteObject")),
  "it may only list, read and create under curated/v1/ in the media bucket, and is denied every delete");
check(policy.PolicyDocument.Statement.some((s) => s.Effect === "Deny" && actionsOf(s).includes("s3:PutObject") && json(s.Resource).includes("curated/*") && s.Condition?.Null?.["s3:if-none-match"] === "true"),
  "the media bucket refuses any curated/ write that isn't create-only (no If-None-Match: *)");
check(!allowed.some((s) => resourcesOf(s).some((r) => r.includes(bucketId))), "the cutover operator has no access to the media bucket (the release is the release role's)");
const alarms = byType("AWS::CloudWatch::Alarm").map(([, r]) => r.Properties);
check(alarms.some((a) => a.MetricName === "ApproximateNumberOfMessagesVisible") && alarms.some((a) => a.MetricName === "ApproximateAgeOfOldestMessage"), "alarms on dead letters and on a backlog older than 5 minutes");
// #155 stage 2 (#153 8160452763): the workflow's GitHub Actions identities. Each is trusted only by GitHub OIDC for
// exactly one environment of this repository; the human MFA roles keep their trust (checked above).
const roleOf = (prefix) => resources.find(([id, r]) => id.startsWith(prefix) && r.Type === "AWS::IAM::Role")?.[1];
for (const [prefix, environment, name] of [["Stage2CiPlanRole", "dev-stage2-plan", "KingdomStackApiDev-Stage2Plan"], ["Stage2CiReleaseRole", "dev-stage2-release", "KingdomStackApiDev-Stage2Release"]]) {
  const t = roleOf(prefix)?.Properties.AssumeRolePolicyDocument.Statement;
  const eq = t?.[0]?.Condition?.StringEquals ?? {};
  check(t && t.length === 1 && t[0].Action === "sts:AssumeRoleWithWebIdentity" && t[0].Effect === "Allow"
    && json(t[0].Principal) === json({ Federated: "arn:aws:iam::897154406373:oidc-provider/token.actions.githubusercontent.com" })
    && json(Object.keys(t[0].Condition)) === json(["StringEquals"]) && eq["token.actions.githubusercontent.com:aud"] === "sts.amazonaws.com"
    && eq["token.actions.githubusercontent.com:sub"] === `repo:mycloudaccount/ks-game-server:environment:${environment}` && roleOf(prefix).Properties.MaxSessionDuration === 3600 && roleOf(prefix).Properties.RoleName === name,
    `${prefix} (${name}) is assumable only through the account's GitHub OIDC provider by exactly repo:mycloudaccount/ks-game-server:environment:${environment} (no wildcard), for at most an hour`);
}
check(["CutoverOpsOperatorRole", "CreatorMediaCuratedReleaseRole"].every((p) => json(roleOf(p)?.Properties.AssumeRolePolicyDocument).includes("aws:MultiFactorAuthPresent")
  && !json(roleOf(p)?.Properties.AssumeRolePolicyDocument).includes("oidc-provider")), "the human operator and release roles keep their MFA-only trust and trust no workflow");
const plan = statementsOf("Stage2CiPlanRoleDefaultPolicy");
const planAllowed = plan.filter((s) => s.Effect === "Allow");
const READS = /^(s3:(GetObject|ListBucket)|dynamodb:GetItem|lambda:GetFunctionConcurrency|ssm:GetParameter|sqs:GetQueueAttributes|cloudformation:DescribeStacks)$/;
check(planAllowed.length > 0 && planAllowed.flatMap(actionsOf).every((a) => READS.test(a)) && planAllowed.every((s) => resourcesOf(s).every((r) => r !== '"*"')),
  "the plan role may only read (object gets and prefix-scoped lists, one catalog item, the fence's value, flags, queue depth, stack outputs), each on exact resources");
check(planAllowed.filter((s) => actionsOf(s).includes("s3:ListBucket")).every((s) => json(s.Condition ?? {}).includes("s3:prefix")), "every list the plan role makes is prefix-scoped (no unconditioned s3:ListBucket)");
const planDenied = plan.filter((s) => s.Effect === "Deny" && json(s.Resource) === '"*"').flatMap(actionsOf);
check(["s3:PutObject", "s3:DeleteObject", "dynamodb:PutItem", "dynamodb:DeleteItem", "ssm:PutParameter", "lambda:PutFunctionConcurrency", "lambda:UpdateFunctionConfiguration", "sts:AssumeRole"].every((a) => planDenied.includes(a)),
  "the plan role is explicitly denied every write, delete, fence change and role chaining");
check(planAllowed.filter((s) => resourcesOf(s).some((r) => r.includes(bucketId))).every((s) => resourcesOf(s).every((r) => r.includes(bucketId)) && json(s).includes("curated/v1/")),
  "in the media bucket the plan role reads only curated/v1/ (never image-library/, quarantine/ or jobs/)");
const rel = statementsOf("Stage2CiReleaseRoleDefaultPolicy");
const relAllowed = rel.filter((s) => s.Effect === "Allow");
check(relAllowed.length === 3
  && relAllowed.some((s) => json(actionsOf(s).sort()) === json(["s3:GetObject", "s3:PutObject"]) && resourcesOf(s).length === 1 && resourcesOf(s)[0].includes(bucketId) && resourcesOf(s)[0].includes("curated/v1/*"))
  && relAllowed.some((s) => json(actionsOf(s)) === json(["s3:ListBucket"]) && json(s.Condition).includes("curated/v1/*"))
  && relAllowed.some((s) => json(actionsOf(s)) === json(["cloudformation:DescribeStacks"])),
  "the release role may only read and create under curated/v1/ in the media bucket (plus the stack's outputs)");
check(rel.some((s) => s.Effect === "Deny" && ["s3:DeleteObject", "s3:DeleteObjectVersion", "s3:PutBucketPolicy"].every((a) => actionsOf(s).includes(a))),
  "the release role is denied every delete and bucket policy change; the bucket still refuses a curated/ PUT without If-None-Match (checked above)");
check(!json([plan, rel]).includes("prod"), "nothing in the stage 2 roles names prod");
// #155 stage 3 (#153 8166494004): the cutover workflow's role has exactly the human operator's policy and trusts only
// its own reviewed environment; the operator's MFA trust is unchanged (checked above).
const s3Role = roleOf("CutoverOpsStage3CutoverRole");
const s3Trust = s3Role?.Properties.AssumeRolePolicyDocument.Statement;
const s3Eq = s3Trust?.[0]?.Condition?.StringEquals ?? {};
check(s3Role && s3Role.Properties.RoleName === "KingdomStackApiDev-Stage3Cutover" && s3Role.Properties.MaxSessionDuration === 3600 && s3Trust.length === 1
  && s3Trust[0].Action === "sts:AssumeRoleWithWebIdentity" && json(s3Trust[0].Principal) === json({ Federated: "arn:aws:iam::897154406373:oidc-provider/token.actions.githubusercontent.com" })
  && json(Object.keys(s3Trust[0].Condition)) === json(["StringEquals"]) && s3Eq["token.actions.githubusercontent.com:aud"] === "sts.amazonaws.com"
  && s3Eq["token.actions.githubusercontent.com:sub"] === "repo:mycloudaccount/ks-game-server:environment:dev-stage3-cutover",
  "the stage 3 role (KingdomStackApiDev-Stage3Cutover) is assumable only through GitHub OIDC by exactly environment:dev-stage3-cutover, for at most an hour");
check(json(statementsOf("CutoverOpsStage3CutoverRoleDefaultPolicy")) === json(statementsOf("CutoverOpsOperatorRoleDefaultPolicy")),
  "the stage 3 role's policy is statement for statement the operator role's (the runner's 35 calls on exact resources, every delete denied, no media access)");
console.log(`PLAN CHECKS PASS (${passed})`);
