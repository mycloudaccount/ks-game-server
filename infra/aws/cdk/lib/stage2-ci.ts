import * as cdk from "aws-cdk-lib";
import * as iam from "aws-cdk-lib/aws-iam";
import * as lambda from "aws-cdk-lib/aws-lambda";
import * as s3 from "aws-cdk-lib/aws-s3";
import * as sqs from "aws-cdk-lib/aws-sqs";
import { Construct } from "constructs";
import { PublishingCatalog } from "./publishing-catalog.js";

// #155 stage 2 (#153 8160452763), PROPOSED: two GitHub Actions identities for the dev stage 2 workflow, next to (not
// replacing) the human MFA roles in cutover-ops.ts and creator-media.ts, whose trust is unchanged.
//   - Stage2PlanRole: READ ONLY. The cutover plan's reads, the curated release's dry-run reads and the missing-key
//     probes. Assumable only through GitHub OIDC by this repository's `dev-stage2-plan` environment.
//   - Stage2ReleaseRole: the curated release's create-only writes under the pinned prefix, nothing else. Assumable only
//     by the `dev-stage2-release` environment (which requires a reviewer's approval before its job starts).
// Both: one-hour sessions at most, an explicit deny on every delete, nothing of the prod stack. The OIDC provider is the
// account's existing one (infra/aws/create-github-deploy-roles.ps1); nothing here creates or changes it.

export const GITHUB_REPO = "mycloudaccount/ks-game-server";
export const PLAN_ENVIRONMENT = "dev-stage2-plan";
export const RELEASE_ENVIRONMENT = "dev-stage2-release";

export interface Stage2CiProps {
  stage: string;
  api: lambda.Function;
  dataBucket: s3.IBucket;
  chunksBucket: s3.IBucket;
  catalog: PublishingCatalog;
  backupBucket: s3.IBucket;
  mediaBucket: s3.IBucket;
  curatedPrefix: string;
  flagParameterArn: string;
  mediaFlagParameterArns: string[];
  workerQueue?: sqs.IQueue;
}

export class Stage2Ci extends Construct {
  readonly planRole: iam.Role;
  readonly releaseRole: iam.Role;

  constructor(scope: Construct, id: string, props: Stage2CiProps) {
    super(scope, id);
    const stack = cdk.Stack.of(this);
    const issuer = "token.actions.githubusercontent.com";
    const provider = `arn:aws:iam::${stack.account}:oidc-provider/${issuer}`;
    // Exactly one environment of exactly this repository: the environment's branch policy (dev only) and, for the
    // release, its required reviewers are what GitHub enforces before it issues the token.
    const github = (environment: string) => new iam.WebIdentityPrincipal(provider, {
      StringEquals: { [`${issuer}:aud`]: "sts.amazonaws.com", [`${issuer}:sub`]: `repo:${GITHUB_REPO}:environment:${environment}` },
    });
    const denyDeletes = () => new iam.PolicyStatement({
      effect: iam.Effect.DENY,
      actions: ["s3:DeleteObject", "s3:DeleteObjectVersion", "s3:DeleteBucket", "s3:PutBucketPolicy", "s3:PutLifecycleConfiguration",
        "dynamodb:DeleteItem", "dynamodb:DeleteTable", "dynamodb:UpdateItem", "lambda:DeleteFunction", "ssm:DeleteParameter", "ssm:DeleteParameters"],
      resources: ["*"],
    });

    // Fixed names, so the workflow names its role without reading anything first (the trust, not the name, is the control).
    this.planRole = new iam.Role(this, "PlanRole", {
      roleName: `${stack.stackName}-Stage2Plan`,
      description: `Kingdom Stack ${props.stage}: stage 2 workflow, read only (plan, curated dry run, probes) (#155)`,
      assumedBy: github(PLAN_ENVIRONMENT),
      maxSessionDuration: cdk.Duration.hours(1),
    });
    const read = (actions: string[], resources: string[], conditions?: Record<string, unknown>) =>
      this.planRole.addToPolicy(new iam.PolicyStatement({ actions, resources, conditions }));
    // The cutover plan's reads (CutoverRunner.PlanAsync): the legacy data and chunks it inventories, the journal, the
    // catalog's routing row, the flags, the queue depth, the fence's current value and the stack's outputs.
    const legacy = ["user-games/games/users/", "game-assets/stacks/users/", "game-assets/characters/users/", "game-assets/particle-effects/users/", "user-preferences/preferences/users/", "worlds/"];
    read(["s3:ListBucket"], [props.dataBucket.bucketArn], { StringLike: { "s3:prefix": legacy.map((p) => `${p}*`) } });
    read(["s3:GetObject"], legacy.map((p) => props.dataBucket.arnForObjects(`${p}*`)));
    read(["s3:ListBucket"], [props.chunksBucket.bucketArn], { StringLike: { "s3:prefix": ["chunks/*"] } });
    read(["s3:GetObject"], [props.chunksBucket.arnForObjects("chunks/*")]);
    read(["dynamodb:GetItem"], [props.catalog.table.tableArn]);
    read(["s3:ListBucket"], [props.backupBucket.bucketArn], { StringLike: { "s3:prefix": ["cutover/*"] } });
    read(["s3:GetObject"], [props.backupBucket.arnForObjects("cutover/*")]);
    read(["lambda:GetFunctionConcurrency"], [props.api.functionArn]);
    read(["ssm:GetParameter"], [props.flagParameterArn, ...props.mediaFlagParameterArns]);
    if (props.workerQueue) read(["sqs:GetQueueAttributes"], [props.workerQueue.queueArn]);
    read(["cloudformation:DescribeStacks"], [stack.stackId]);
    // The curated release's dry run: which pinned objects are already there.
    read(["s3:ListBucket"], [props.mediaBucket.bucketArn], { StringLike: { "s3:prefix": [`${props.curatedPrefix}*`] } });
    read(["s3:GetObject"], [props.mediaBucket.arnForObjects(`${props.curatedPrefix}*`)]);
    // Read only, whatever else may be attached later.
    this.planRole.addToPolicy(denyDeletes());
    this.planRole.addToPolicy(new iam.PolicyStatement({
      effect: iam.Effect.DENY,
      actions: ["s3:PutObject", "dynamodb:PutItem", "dynamodb:BatchWriteItem", "ssm:PutParameter", "lambda:PutFunctionConcurrency", "lambda:DeleteFunctionConcurrency",
        "lambda:UpdateFunctionConfiguration", "lambda:UpdateFunctionCode", "sts:AssumeRole"],
      resources: ["*"],
    }));

    this.releaseRole = new iam.Role(this, "ReleaseRole", {
      roleName: `${stack.stackName}-Stage2Release`,
      description: `Kingdom Stack ${props.stage}: stage 2 workflow, curated release (${props.curatedPrefix}) create-only (#155)`,
      assumedBy: github(RELEASE_ENVIRONMENT),
      maxSessionDuration: cdk.Duration.hours(1),
    });
    // The same grant as the human CuratedReleaseRole; the bucket policy still refuses any curated/ PUT without
    // If-None-Match: *, so nothing already released can be overwritten.
    this.releaseRole.addToPolicy(new iam.PolicyStatement({ actions: ["s3:GetObject", "s3:PutObject"], resources: [props.mediaBucket.arnForObjects(`${props.curatedPrefix}*`)] }));
    this.releaseRole.addToPolicy(new iam.PolicyStatement({ actions: ["s3:ListBucket"], resources: [props.mediaBucket.bucketArn], conditions: { StringLike: { "s3:prefix": [`${props.curatedPrefix}*`] } } }));
    this.releaseRole.addToPolicy(new iam.PolicyStatement({ actions: ["cloudformation:DescribeStacks"], resources: [stack.stackId] }));
    this.releaseRole.addToPolicy(denyDeletes());

    new cdk.CfnOutput(stack, "Stage2PlanRoleArn", { value: this.planRole.roleArn });
    new cdk.CfnOutput(stack, "Stage2ReleaseRoleArn", { value: this.releaseRole.roleArn });
  }
}
