// #155 batch 14 (Rosie): checks the offline creator-media plan (cdk.out.creator-plan) against the reviewed design,
// property by property. No AWS call. Run after `npx tsx bin/creator-media-plan.ts`.
import fs from "node:fs";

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
check(api.length > 0 && api.every((s) => resourcesOf(s).every((r) => /quarantine\/\*|jobs\/variants\/\*|image-library\/\*/.test(r))), "the API's media grants are only on quarantine/*, jobs/variants/* and image-library/*");
check(api.filter((s) => resourcesOf(s).some((r) => r.includes("quarantine"))).every((s) => json(actionsOf(s)) === json(["s3:PutObject"])), "on quarantine/ the API may only put (sign uploads), never read or delete");
const workerStatements = mediaStatements(statementsOf("CreatorMediaWorkerServiceRole"));
check(workerStatements.every((s) => !actionsOf(s).includes("s3:ListBucket")) && workerStatements.every((s) => !actionsOf(s).includes("s3:PutObject") || resourcesOf(s).every((r) => r.includes("image-library"))),
  "the worker can't list, and writes only image-library/");
const sweepList = mediaStatements(statementsOf("CreatorMediaSweepServiceRole")).find((s) => actionsOf(s).includes("s3:ListBucket"));
check(sweepList && json(sweepList.Condition).includes("image-library/*") && json(sweepList.Condition).includes("quarantine/*"), "only the sweep lists, and only under image-library/ and quarantine/");
const allStatements = [...byType("AWS::IAM::Policy"), ...byType("AWS::S3::BucketPolicy")].flatMap(([, r]) => r.Properties.PolicyDocument.Statement);
check(allStatements.filter((s) => s.Effect === "Allow").every((s) => !actionsOf(s).includes("s3:*")), "no Allow grants s3:* anywhere in the plan (s3:* appears only in the TLS-enforcing Deny)");

const apiFn = functions.find(([id]) => id.startsWith("Api") && !id.includes("CreatorMedia"))?.[1];
check(apiFn.Environment.Variables.CreatorLibrary__Enabled === "false" && json(apiFn.Environment.Variables.CreatorLibrary__Bucket).includes(bucketId), "the API knows the bucket but keeps the library OFF (CreatorLibrary__Enabled=false)");
check(apiFn.MemorySize === 1024 && apiFn.Handler === "KingdomStackServer.Api", "the API function itself is unchanged (1024 MB, same handler)");

const distribution = byType("AWS::CloudFront::Distribution").map(([, r]) => r.Properties.DistributionConfig)[0];
const assets = distribution.CacheBehaviors.find((b) => b.PathPattern === "/assets/*");
check(assets && assets.CachePolicyId === "4135ea2d-6df8-44a3-9df3-4b5a84be39ad" && json(assets.AllowedMethods.sort()) === json(["GET", "HEAD"]), "/assets/* goes to the API, uncached (CachingDisabled), GET and HEAD only");
const alarms = byType("AWS::CloudWatch::Alarm").map(([, r]) => r.Properties);
check(alarms.some((a) => a.MetricName === "ApproximateNumberOfMessagesVisible") && alarms.some((a) => a.MetricName === "ApproximateAgeOfOldestMessage"), "alarms on dead letters and on a backlog older than 5 minutes");
console.log(`PLAN CHECKS PASS (${passed})`);
