import * as cdk from "aws-cdk-lib";
import * as iam from "aws-cdk-lib/aws-iam";
import * as lambda from "aws-cdk-lib/aws-lambda";
import * as s3 from "aws-cdk-lib/aws-s3";
import * as sqs from "aws-cdk-lib/aws-sqs";
import { Construct } from "constructs";
import { PublishingCatalog } from "./publishing-catalog.js";

// #155 (#71 review): the dev cutover's operational boundary, PREPARED OFFLINE. Only in a stack whose props set
// `cutoverOps` (the dev patch only). It adds:
//   - the backup bucket: private, versioned, RETAIN, no lifecycle, and a policy that denies permanently deleting any
//     version, so a cutover's snapshot (cutover/{run}/objects/...), manifest, record and journal can't be lost;
//   - the operator role the runner must run as (tools/PlacementHttp --cutover): assumable only by principals of this
//     account with MFA, for one hour, with exactly the reads and writes the runner makes on this stack's resources,
//     and an explicit deny on every delete. It has no access to anything of the prod stack.
// The runner reads these from the stack's outputs and refuses any other bucket, table, function or role.

export interface CutoverOpsProps {
  stage: string;
  api: lambda.Function;
  dataBucket: s3.IBucket;
  chunksBucket: s3.IBucket;
  catalog: PublishingCatalog;
  /** The exact SSM parameter the cutover flips, and the media flags it only reads. */
  flagParameterArn: string;
  mediaFlagParameterArns: string[];
  workerQueue?: sqs.IQueue;
  /**
   * #155 stage 3 (#153 8166494004, proposed): a GitHub Actions identity with exactly the operator's policy, trusted
   * only by this repository's `dev-stage3-cutover` environment. The human MFA operator role is unchanged.
   */
  stage3Ci?: boolean;
}

export class CutoverOps extends Construct {
  readonly backup: s3.Bucket;
  readonly operator: iam.Role;
  readonly stage3?: iam.Role;

  constructor(scope: Construct, id: string, props: CutoverOpsProps) {
    super(scope, id);
    this.backup = new s3.Bucket(this, "Backup", {
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      encryption: s3.BucketEncryption.S3_MANAGED,
      enforceSSL: true,
      objectOwnership: s3.ObjectOwnership.BUCKET_OWNER_ENFORCED,
      versioned: true,
      removalPolicy: cdk.RemovalPolicy.RETAIN,
    });
    this.backup.addToResourcePolicy(new iam.PolicyStatement({
      effect: iam.Effect.DENY,
      principals: [new iam.AnyPrincipal()],
      actions: ["s3:DeleteObjectVersion", "s3:PutLifecycleConfiguration"],
      resources: [this.backup.bucketArn, this.backup.arnForObjects("*")],
    }));

    const stack = cdk.Stack.of(this);
    this.operator = new iam.Role(this, "OperatorRole", {
      description: `Kingdom Stack ${props.stage}: the catalog cutover runner only (#155)`,
      assumedBy: new iam.AccountPrincipal(stack.account).withConditions({ Bool: { "aws:MultiFactorAuthPresent": "true" } }),
      maxSessionDuration: cdk.Duration.hours(1),
    });
    // Every grant is recorded so the stage 3 workflow role (below) gets exactly the same policy, statement by statement.
    const grants: [string[], string[], Record<string, unknown> | undefined][] = [];
    const allow = (actions: string[], resources: string[], conditions?: Record<string, unknown>) => {
      grants.push([actions, resources, conditions]);
      this.operator.addToPolicy(new iam.PolicyStatement({ actions, resources, conditions }));
    };
    // Read the legacy data, exactly the prefixes the runner snapshots.
    const legacy = ["user-games/games/users/", "game-assets/stacks/users/", "game-assets/characters/users/", "game-assets/particle-effects/users/", "user-preferences/preferences/users/", "worlds/"];
    allow(["s3:ListBucket"], [props.dataBucket.bucketArn], { StringLike: { "s3:prefix": legacy.map((p) => `${p}*`) } });
    allow(["s3:GetObject"], legacy.map((p) => props.dataBucket.arnForObjects(`${p}*`)));
    allow(["s3:ListBucket"], [props.chunksBucket.bucketArn], { StringLike: { "s3:prefix": ["chunks/*"] } });
    allow(["s3:GetObject"], [props.chunksBucket.arnForObjects("chunks/*")]);
    // The catalog: the rows the import writes (create-only puts and checks) and the scan its verification needs.
    allow(["dynamodb:GetItem", "dynamodb:Query", "dynamodb:Scan", "dynamodb:PutItem", "dynamodb:ConditionCheckItem"], [props.catalog.table.tableArn]);
    allow(["s3:GetObject", "s3:PutObject"], [props.catalog.bodies.arnForObjects("private/revisions/*")]);
    // Its own backups and journal.
    allow(["s3:ListBucket"], [this.backup.bucketArn], { StringLike: { "s3:prefix": ["cutover/*"] } });
    allow(["s3:GetObject", "s3:PutObject"], [this.backup.arnForObjects("cutover/*")]);
    // The fence on the one API function, and its forced new instances.
    allow(["lambda:GetFunctionConcurrency", "lambda:PutFunctionConcurrency", "lambda:DeleteFunctionConcurrency", "lambda:GetFunctionConfiguration", "lambda:UpdateFunctionConfiguration"], [props.api.functionArn]);
    // The one flag it flips, the media flags it only reads, the worker queue's depth, and the stack's outputs.
    allow(["ssm:GetParameter", "ssm:PutParameter"], [props.flagParameterArn]);
    allow(["ssm:GetParameter"], props.mediaFlagParameterArns);
    if (props.workerQueue) allow(["sqs:GetQueueAttributes"], [props.workerQueue.queueArn]);
    allow(["cloudformation:DescribeStacks"], [stack.stackId]);
    // Nothing it can do deletes anything.
    const denyDeletes = () => new iam.PolicyStatement({
      effect: iam.Effect.DENY,
      actions: ["s3:DeleteObject", "s3:DeleteObjectVersion", "s3:DeleteBucket", "dynamodb:DeleteItem", "dynamodb:DeleteTable", "dynamodb:UpdateItem", "lambda:DeleteFunction", "ssm:DeleteParameter", "ssm:DeleteParameters"],
      resources: ["*"],
    });
    this.operator.addToPolicy(denyDeletes());
    if (props.stage3Ci) {
      const issuer = "token.actions.githubusercontent.com";
      this.stage3 = new iam.Role(this, "Stage3CutoverRole", {
        roleName: `${stack.stackName}-Stage3Cutover`,
        description: `Kingdom Stack ${props.stage}: stage 3 workflow, the cutover runner's exact operator policy (#155)`,
        assumedBy: new iam.WebIdentityPrincipal(`arn:aws:iam::${stack.account}:oidc-provider/${issuer}`, {
          StringEquals: { [`${issuer}:aud`]: "sts.amazonaws.com", [`${issuer}:sub`]: "repo:mycloudaccount/ks-game-server:environment:dev-stage3-cutover" },
        }),
        maxSessionDuration: cdk.Duration.hours(1),
      });
      for (const [actions, resources, conditions] of grants) this.stage3.addToPolicy(new iam.PolicyStatement({ actions, resources, conditions }));
      this.stage3.addToPolicy(denyDeletes());
      new cdk.CfnOutput(stack, "Stage3CutoverRoleArn", { value: this.stage3.roleArn });
    }

    new cdk.CfnOutput(stack, "CutoverBackupBucketName", { value: this.backup.bucketName });
    new cdk.CfnOutput(stack, "CutoverOperatorRoleArn", { value: this.operator.roleArn });
  }
}
