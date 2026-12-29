import * as cdk from "aws-cdk-lib";
import * as cloudwatch from "aws-cdk-lib/aws-cloudwatch";
import * as events from "aws-cdk-lib/aws-events";
import * as targets from "aws-cdk-lib/aws-events-targets";
import * as iam from "aws-cdk-lib/aws-iam";
import * as lambda from "aws-cdk-lib/aws-lambda";
import { SqsEventSource } from "aws-cdk-lib/aws-lambda-event-sources";
import * as logs from "aws-cdk-lib/aws-logs";
import * as s3 from "aws-cdk-lib/aws-s3";
import * as s3n from "aws-cdk-lib/aws-s3-notifications";
import * as sqs from "aws-cdk-lib/aws-sqs";
import { Construct } from "constructs";

// #155 batch 14 (Rosie): the creator image library's AWS side, PREPARED OFFLINE. It is only in a stack whose props
// set `creatorMedia`, and bin/app.ts sets it for no stage, so `cdk synth` of the real app is unchanged. The plan
// (bin/creator-media-plan.ts) synthesizes it for review without any AWS call. Deploying it needs separate approval;
// even deployed, the API keeps CreatorLibrary__Enabled=false until a reviewed activation flips it.
//
// Shape (docs/proposals/creator-media-deployment.md):
//   browser --signed PUT (exact length, type, SHA-256, If-None-Match)--> media bucket quarantine/
//   media bucket --ObjectCreated quarantine/ and jobs/variants/--> SQS (DLQ after 5) --> worker Lambda (batch 1)
//   worker: verify, normalize (Skia, ARM64), commit by CAS under image-library/, delete the quarantined object
//   sweep Lambda (every 5 min): expiry, lost events and leases, orphans

export interface CreatorMediaProps {
  stage: string;
  /** The API function: it signs PUTs into quarantine/, writes render jobs and reads/writes the library. */
  api: lambda.Function;
  /** Output of `dotnet publish KingdomStackServer.CreatorWorker -r linux-arm64`. */
  workerCodePath: string;
  /** Studio origins allowed to PUT and GET (exact origins; never credentials). */
  studioOrigins: string[];
  /** Worker memory (MB). Starting point; must be confirmed by the ARM64 measurement on dev (checklist D2). */
  workerMemoryMb?: number;
  /** Most worker invocations at once: bounds cost and the account's concurrency pool. */
  workerConcurrency?: number;
  /** The curated release the API reads (read-only), pinned by its versioned prefix and its catalog's SHA-256. */
  curated?: { prefix: string; catalogSha256: string; enabled?: boolean };
}

export class CreatorMedia extends Construct {
  readonly bucket: s3.Bucket;
  readonly queue: sqs.Queue;
  readonly deadLetters: sqs.Queue;
  readonly worker: lambda.Function;
  readonly sweep: lambda.Function;
  readonly curatedRelease: iam.Role;

  constructor(scope: Construct, id: string, props: CreatorMediaProps) {
    super(scope, id);
    const workerTimeout = cdk.Duration.seconds(120);

    this.bucket = new s3.Bucket(this, "Media", {
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      encryption: s3.BucketEncryption.S3_MANAGED,
      enforceSSL: true,
      objectOwnership: s3.ObjectOwnership.BUCKET_OWNER_ENFORCED,
      // Versioned so a mistaken delete or a bad write under image-library/ can be recovered (30 days).
      versioned: true,
      removalPolicy: cdk.RemovalPolicy.RETAIN,
      lifecycleRules: [
        { id: "quarantine", prefix: "quarantine/", expiration: cdk.Duration.days(1), noncurrentVersionExpiration: cdk.Duration.days(1), abortIncompleteMultipartUploadAfter: cdk.Duration.days(1) },
        { id: "jobs", prefix: "jobs/", expiration: cdk.Duration.days(1), noncurrentVersionExpiration: cdk.Duration.days(1) },
        { id: "library-history", prefix: "image-library/", noncurrentVersionExpiration: cdk.Duration.days(30) },
      ],
      cors: [
        {
          allowedOrigins: props.studioOrigins,
          allowedMethods: [s3.HttpMethods.PUT, s3.HttpMethods.GET],
          allowedHeaders: ["content-type", "x-amz-checksum-sha256", "if-none-match"],
          maxAge: 300,
        },
      ],
    });

    this.deadLetters = new sqs.Queue(this, "WorkerDeadLetters", {
      retentionPeriod: cdk.Duration.days(14),
      encryption: sqs.QueueEncryption.SQS_MANAGED,
      enforceSSL: true,
    });
    this.queue = new sqs.Queue(this, "WorkerQueue", {
      // Longer than six worker timeouts, as Lambda's SQS guidance asks.
      visibilityTimeout: cdk.Duration.seconds(workerTimeout.toSeconds() * 6),
      retentionPeriod: cdk.Duration.days(4),
      encryption: sqs.QueueEncryption.SQS_MANAGED,
      enforceSSL: true,
      deadLetterQueue: { queue: this.deadLetters, maxReceiveCount: 5 },
    });
    for (const prefix of ["quarantine/", "jobs/variants/"])
      this.bucket.addEventNotification(s3.EventType.OBJECT_CREATED, new s3n.SqsDestination(this.queue), { prefix });

    const code = lambda.Code.fromAsset(props.workerCodePath);
    const environment = { MEDIA_BUCKET: this.bucket.bucketName };
    this.worker = new lambda.Function(this, "Worker", {
      runtime: lambda.Runtime.DOTNET_10,
      architecture: lambda.Architecture.ARM_64,
      handler: "KingdomStackServer.CreatorWorker::KingdomStackServer.CreatorWorker.Function::HandleAsync",
      code,
      memorySize: props.workerMemoryMb ?? 2048,
      timeout: workerTimeout,
      reservedConcurrentExecutions: props.workerConcurrency ?? 10,
      environment,
      logGroup: new logs.LogGroup(this, "WorkerLogs", { retention: logs.RetentionDays.TWO_WEEKS, removalPolicy: cdk.RemovalPolicy.DESTROY }),
    });
    this.worker.addEventSource(new SqsEventSource(this.queue, { batchSize: 1, reportBatchItemFailures: true, maxConcurrency: props.workerConcurrency ?? 10 }));

    this.sweep = new lambda.Function(this, "Sweep", {
      runtime: lambda.Runtime.DOTNET_10,
      architecture: lambda.Architecture.ARM_64,
      handler: "KingdomStackServer.CreatorWorker::KingdomStackServer.CreatorWorker.Function::SweepAsync",
      code,
      memorySize: props.workerMemoryMb ?? 2048,
      timeout: cdk.Duration.minutes(5),
      reservedConcurrentExecutions: 1,
      environment,
      logGroup: new logs.LogGroup(this, "SweepLogs", { retention: logs.RetentionDays.TWO_WEEKS, removalPolicy: cdk.RemovalPolicy.DESTROY }),
    });
    new events.Rule(this, "SweepSchedule", { schedule: events.Schedule.rate(cdk.Duration.minutes(5)), targets: [new targets.LambdaFunction(this.sweep)] });

    // Least privilege. The browser never gets a role: it only holds a pre-signed URL the API's role signed.
    const objects = (prefix: string) => this.bucket.arnForObjects(`${prefix}*`);
    const allow = (fn: lambda.Function, actions: string[], prefixes: string[]) =>
      fn.addToRolePolicy(new iam.PolicyStatement({ actions, resources: prefixes.map(objects) }));
    const list = (fn: lambda.Function, prefixes: string[]) =>
      fn.addToRolePolicy(new iam.PolicyStatement({ actions: ["s3:ListBucket"], resources: [this.bucket.bucketArn], conditions: { StringLike: { "s3:prefix": prefixes.map((p) => `${p}*`) } } }));
    // API: sign PUTs into quarantine/ (a pre-signed URL carries the signer's permission), write jobs, own the library index and reads.
    allow(props.api, ["s3:PutObject"], ["quarantine/", "jobs/variants/"]);
    allow(props.api, ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], ["image-library/"]);
    // Worker: read and remove what it processes; write the library.
    allow(this.worker, ["s3:GetObject", "s3:DeleteObject"], ["quarantine/", "jobs/variants/"]);
    allow(this.worker, ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], ["image-library/"]);
    // Sweep: the same, plus listing to find owners, orphans and lost uploads.
    allow(this.sweep, ["s3:GetObject", "s3:DeleteObject"], ["quarantine/", "jobs/variants/"]);
    allow(this.sweep, ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], ["image-library/"]);
    list(this.sweep, ["image-library/", "quarantine/"]);

    // The worker queue's depth is the global backlog the API measures new uploads and framings against.
    props.api.addToRolePolicy(new iam.PolicyStatement({ actions: ["sqs:GetQueueAttributes"], resources: [this.queue.queueArn] }));

    // The curated release: written once by the reviewed release step (not by any function here); the API may only
    // read it, and nothing else may touch it.
    const curated = props.curated ?? { prefix: "curated/v1/", catalogSha256: "" };
    if (!/^[a-z0-9-]+(\/[a-z0-9-]+)*\/v[0-9]+\/$/.test(curated.prefix)) throw new Error(`curated.prefix must be a versioned release prefix: ${curated.prefix}`);
    allow(props.api, ["s3:GetObject"], ["curated/"]);
    // Who writes it: a separate release role, MFA-only, one hour, that may only read and create objects under the
    // pinned release prefix. The bucket refuses any curated/ write that isn't create-only (If-None-Match: *).
    this.curatedRelease = new iam.Role(this, "CuratedReleaseRole", {
      description: `Kingdom Stack ${props.stage}: the curated media release (${curated.prefix}) only (#155)`,
      assumedBy: new iam.AccountPrincipal(cdk.Stack.of(this).account).withConditions({ Bool: { "aws:MultiFactorAuthPresent": "true" } }),
      maxSessionDuration: cdk.Duration.hours(1),
    });
    this.curatedRelease.addToPolicy(new iam.PolicyStatement({ actions: ["s3:GetObject", "s3:PutObject"], resources: [this.bucket.arnForObjects(`${curated.prefix}*`)] }));
    this.curatedRelease.addToPolicy(new iam.PolicyStatement({ actions: ["s3:ListBucket"], resources: [this.bucket.bucketArn], conditions: { StringLike: { "s3:prefix": [`${curated.prefix}*`] } } }));
    this.curatedRelease.addToPolicy(new iam.PolicyStatement({ effect: iam.Effect.DENY, actions: ["s3:DeleteObject", "s3:DeleteObjectVersion", "s3:PutBucketPolicy", "s3:PutLifecycleConfiguration"], resources: ["*"] }));
    this.bucket.addToResourcePolicy(new iam.PolicyStatement({
      effect: iam.Effect.DENY,
      principals: [new iam.AnyPrincipal()],
      actions: ["s3:PutObject"],
      resources: [this.bucket.arnForObjects("curated/*")],
      conditions: { Null: { "s3:if-none-match": "true" } },
    }));
    new cdk.CfnOutput(cdk.Stack.of(this), "CuratedReleaseRoleArn", { value: this.curatedRelease.roleArn });

    // The creator library stays OFF here: it appears only through a separately reviewed activation. The API loads SSM
    // after these environment variables (SSM wins), so no media value may exist in SSM (the dev verifier fails on one).
    // The "false" defaults are the rollback state.
    props.api.addEnvironment("CreatorLibrary__Enabled", "false");
    props.api.addEnvironment("CreatorLibrary__Bucket", this.bucket.bucketName);
    props.api.addEnvironment("CreatorLibrary__QueueUrl", this.queue.queueUrl);
    // #155 Stage A (#153 8191956720): the curated release alone may be switched on here, by a reviewed template
    // change on the dev stage only (no SSM value). Its rollback is the reviewed flag-off change, back to "false".
    if (curated.enabled && !curated.catalogSha256) throw new Error("curated.enabled needs the release's catalogSha256");
    props.api.addEnvironment("CuratedMedia__Enabled", curated.enabled ? "true" : "false");
    props.api.addEnvironment("CuratedMedia__Bucket", this.bucket.bucketName);
    props.api.addEnvironment("CuratedMedia__Prefix", curated.prefix);
    if (curated.catalogSha256) props.api.addEnvironment("CuratedMedia__CatalogSha256", curated.catalogSha256);

    // Alarms (no notification target here; wiring them to someone is part of dev approval).
    new cloudwatch.Alarm(this, "DeadLettersAlarm", {
      metric: this.deadLetters.metricApproximateNumberOfMessagesVisible({ period: cdk.Duration.minutes(5) }),
      threshold: 0, comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_THRESHOLD, evaluationPeriods: 1,
      alarmDescription: `Creator media ${props.stage}: messages in the worker's dead-letter queue`,
    });
    new cloudwatch.Alarm(this, "BacklogAgeAlarm", {
      metric: this.queue.metricApproximateAgeOfOldestMessage({ period: cdk.Duration.minutes(5) }),
      threshold: 300, comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_THRESHOLD, evaluationPeriods: 2,
      alarmDescription: `Creator media ${props.stage}: the worker backlog is older than 5 minutes`,
    });
    new cdk.CfnOutput(cdk.Stack.of(this), "MediaBucketName", { value: this.bucket.bucketName });
    new cdk.CfnOutput(cdk.Stack.of(this), "WorkerQueueUrl", { value: this.queue.queueUrl });
  }
}
