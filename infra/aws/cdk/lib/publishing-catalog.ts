import * as cdk from "aws-cdk-lib";
import * as dynamodb from "aws-cdk-lib/aws-dynamodb";
import * as iam from "aws-cdk-lib/aws-iam";
import * as lambda from "aws-cdk-lib/aws-lambda";
import * as s3 from "aws-cdk-lib/aws-s3";
import { Construct } from "constructs";

// #155 deployment preparation (Rosie, #71 review item 1): the verified catalog registry's storage, PREPARED OFFLINE.
// It is only in a stack whose props set `publishingCatalog`, and bin/app.ts sets it for no stage. Even deployed, the API
// keeps PublishingCatalog__Enabled=false until a reviewed activation (after the bootstrap, backup, dry run and import
// on dev) turns it on through SSM.
//
//   table:   pk/sk strings, on-demand, point-in-time recovery, deletion protection, RETAIN. Rows are generation-scoped
//            (placement-v1/...) apart from the routing row writer-epoch, which the bootstrap step creates once.
//   bodies:  private/revisions/{SHA-256} create-only objects (saves, bundles, frozen versions, published assets),
//            versioned and RETAIN; never deleted by the API (it has no delete permission).

export interface PublishingCatalogProps {
  stage: string;
  /** The API function: it reads and writes rows and bodies; it can't delete either. */
  api: lambda.Function;
}

export class PublishingCatalog extends Construct {
  readonly table: dynamodb.Table;
  readonly bodies: s3.Bucket;

  constructor(scope: Construct, id: string, props: PublishingCatalogProps) {
    super(scope, id);
    this.table = new dynamodb.Table(this, "Table", {
      partitionKey: { name: "pk", type: dynamodb.AttributeType.STRING },
      sortKey: { name: "sk", type: dynamodb.AttributeType.STRING },
      billingMode: dynamodb.BillingMode.PAY_PER_REQUEST,
      pointInTimeRecoverySpecification: { pointInTimeRecoveryEnabled: true },
      deletionProtection: true,
      encryption: dynamodb.TableEncryption.AWS_MANAGED,
      removalPolicy: cdk.RemovalPolicy.RETAIN,
    });
    this.bodies = new s3.Bucket(this, "Bodies", {
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      encryption: s3.BucketEncryption.S3_MANAGED,
      enforceSSL: true,
      objectOwnership: s3.ObjectOwnership.BUCKET_OWNER_ENFORCED,
      versioned: true,
      removalPolicy: cdk.RemovalPolicy.RETAIN,
    });
    // Least privilege: point and transactional reads, the base-table query, transactional puts and condition checks.
    props.api.addToRolePolicy(new iam.PolicyStatement({
      actions: ["dynamodb:GetItem", "dynamodb:Query", "dynamodb:PutItem", "dynamodb:ConditionCheckItem"],
      resources: [this.table.tableArn],
    }));
    props.api.addToRolePolicy(new iam.PolicyStatement({
      actions: ["s3:GetObject", "s3:PutObject"],
      resources: [this.bodies.arnForObjects("private/revisions/*")],
    }));
    props.api.addEnvironment("PublishingCatalog__Enabled", "false");
    props.api.addEnvironment("PublishingCatalog__Table", this.table.tableName);
    props.api.addEnvironment("PublishingCatalog__PrivateBucket", this.bodies.bucketName);
    // Stack-level outputs, so their keys are exactly these names (the cutover runner reads them).
    new cdk.CfnOutput(cdk.Stack.of(this), "CatalogTableName", { value: this.table.tableName });
    new cdk.CfnOutput(cdk.Stack.of(this), "CatalogBodiesBucketName", { value: this.bodies.bucketName });
  }
}
