import * as cdk from "aws-cdk-lib";
import * as acm from "aws-cdk-lib/aws-certificatemanager";
import * as cloudfront from "aws-cdk-lib/aws-cloudfront";
import * as origins from "aws-cdk-lib/aws-cloudfront-origins";
import * as iam from "aws-cdk-lib/aws-iam";
import * as ssm from "aws-cdk-lib/aws-ssm";
import * as lambda from "aws-cdk-lib/aws-lambda";
import * as logs from "aws-cdk-lib/aws-logs";
import * as s3 from "aws-cdk-lib/aws-s3";
import { Construct } from "constructs";
import { CreatorMedia } from "./creator-media.js";
import { PublishingCatalog } from "./publishing-catalog.js";
import { CutoverOps } from "./cutover-ops.js";
import { Stage2Ci } from "./stage2-ci.js";
import type { ProdIdentity } from "./prod-identity.js";

export interface KingdomStackApiStackProps extends cdk.StackProps {
  /** "dev" or "prod"; used in SSM parameter paths. */
  stage: string;
  /** Existing bucket holding game-assets/, user-games/, user-preferences/, editor-messages/. */
  bucketName: string;
  /** Output of `dotnet publish -r linux-arm64` for KingdomStackServer.Api. */
  codePath: string;
  cognito: { userPoolId: string; clientId: string; domain: string };
  isolatedIdentity?: ProdIdentity;
  /**
   * Origin the browser sees (the CloudFront address or custom domain). It can't be read from the
   * distribution inside this stack without a dependency cycle, so set it after the first deploy.
   */
  publicOrigin?: string;
  /**
   * Serve the site on a custom domain. The ACM certificate must be in us-east-1 and already validated.
   * Attaching it is safe before DNS points here; visitors only arrive once DNS is switched.
   */
  customDomain?: { name: string; certificateArn: string };
  /**
   * #155 creator image library (prepared offline; no stage sets it in bin/app.ts). When set, the stack adds the
   * private media bucket, the worker queue and DLQ, the worker and sweep functions, least-privilege grants, and the
   * /assets/* behavior to the API. The API's CreatorLibrary__Enabled stays "false" until a reviewed activation.
   */
  creatorMedia?: {
    workerCodePath: string;
    studioOrigins: string[];
    workerMemoryMb?: number;
    workerConcurrency?: number;
    restrictedCreator?: boolean;
    /** The curated release the API is pinned to: its versioned prefix in the media bucket and its catalog's SHA-256. */
    curated?: { prefix: string; catalogSha256: string; enabled?: boolean };
  };
  /**
   * #155 verified catalog registry storage (prepared offline; no stage sets it in bin/app.ts): the DynamoDB table and
   * the private bodies bucket, with the API's least-privilege grants. PublishingCatalog__Enabled stays "false".
   */
  publishingCatalog?: boolean;
  /**
   * #155 the catalog cutover's operational boundary (prepared offline; dev patch only): the versioned RETAIN backup
   * bucket and the MFA-only operator role scoped to this stack's resources. Needs `publishingCatalog`.
   */
  cutoverOps?: boolean;
  /**
   * #155 stage 2 (#153 8160452763, proposed; dev only): the GitHub Actions identities of the stage 2 workflow, a
   * read-only plan role and a create-only curated release role, each trusted by exactly one GitHub environment of this
   * repository. The human MFA roles are unchanged. Needs `cutoverOps` and `creatorMedia`.
   */
  stage2Ci?: boolean;
  /** #155 stage 3 (#153 8166494004, proposed; dev only): the cutover workflow's role, the operator's exact policy. */
  stage3Ci?: boolean;
  /**
   * #195 KS Admin dev pilot (prepared offline; no stage sets it in bin/app.ts). When set (dev only), the stack adds the
   * private Admin bucket (directory/, recovery/ expiring after 1 day, admin-ui/ for the reviewed bundle), the API's
   * least-privilege grants, and the /admin and /admin/* behaviors to the API. AdminPilot__Enabled stays "false"
   * until a reviewed activation; the API then also refuses to start without a step-up verifier.
   */
  adminPilot?: boolean;
}

/**
 * KingdomStackServer.Api on Lambda plus the editor on S3, both behind one CloudFront distribution.
 * Everything here stays inside the AWS always-free tiers at Kingdom Stack's usage:
 * Lambda (1M requests, 400k GB-s), function URLs (no charge), SSM standard parameters,
 * CloudWatch Logs (5 GB, kept for 2 weeks), CloudFront (1 TB out, 10M requests,
 * 2M CloudFront Function calls), and S3 for a few MB of editor files.
 */
export class KingdomStackApiStack extends cdk.Stack {
  constructor(scope: Construct, id: string, props: KingdomStackApiStackProps) {
    super(scope, id, props);

    const bucket = s3.Bucket.fromBucketName(this, "Data", props.bucketName);
    const isolated = props.isolatedIdentity;
    if (isolated && (props.stage !== "prod" || props.publicOrigin !== "https://kingdomstack.org"))
      throw Error("Invalid isolated identity target");
    const identity = isolated?.config ?? props.cognito;
    const root = `/kingdom-stack/${props.stage}` + (isolated ? "/identity-v2" : "");
    const configPath = root + "/config";
    const dataProtectionPath = root + "/data-protection";
    const s3Url = (prefix: string) => `s3://${props.bucketName}/${prefix}`;
    const parameterArn = (pathPattern: string) =>
      this.formatArn({
        service: "ssm",
        resource: "parameter",
        resourceName: pathPattern.replace(/^\//, ""),
      });

    const logGroup = new logs.LogGroup(this, "ApiLogs", {
      retention: logs.RetentionDays.TWO_WEEKS,
      removalPolicy: cdk.RemovalPolicy.DESTROY,
    });

    const environment: Record<string, string> = {
      ASPNETCORE_ENVIRONMENT: "Production",
      KS_SSM_CONFIG_PATH: configPath,
      DataProtection__SsmPath: dataProtectionPath,
      Identity__Mode: "Cognito",
      Cognito__Authority: `https://cognito-idp.${this.region}.amazonaws.com/${identity.userPoolId}`,
      Cognito__ClientId: identity.clientId,
      Cognito__Domain: identity.domain,
      ...(isolated ? { KS_IDENTITY_REALM: "prod-v2" } : {}),
      AzureBlobProxy__StorageBaseUrl: s3Url("game-assets"),
      AzureBlobProxy__UserGamesStorageBaseUrl: s3Url("user-games"),
      AzureBlobProxy__UserPreferencesStorageBaseUrl: s3Url("user-preferences"),
      AzureBlobProxy__ClientMessagesStorageBaseUrl: s3Url("editor-messages"),
      AzureBlobProxy__StackStampsStorageBaseUrl: s3Url("game-assets"),
      AzureBlobProxy__ParticleEffectsStorageBaseUrl: s3Url("game-assets"),
      // Lambda responses are capped at ~6 MB (binary is base64-encoded), so larger files redirect to S3.
      AzureBlobProxy__RedirectToStorageAboveBytes: "4000000",
    };
    if (props.publicOrigin) {
      environment.Cognito__PublicOrigin = props.publicOrigin;
    }

    const fn = new lambda.Function(this, "Api", {
      runtime: lambda.Runtime.DOTNET_10,
      architecture: lambda.Architecture.ARM_64,
      handler: "KingdomStackServer.Api",
      code: lambda.Code.fromAsset(props.codePath),
      memorySize: 1024,
      timeout: cdk.Duration.seconds(30),
      logGroup,
      environment,
    });

    bucket.grantReadWrite(fn);

    // --- Generated chunks (architecture D2, section 5.2). Chunks never change once written (their URL
    // holds the world version hash), so the bucket only grows; old world versions can be removed by
    // prefix. Within the always-free tiers at experiment scale (a chunk is about 33 KB).
    const chunksBucket = new s3.Bucket(this, "Chunks", {
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      encryption: s3.BucketEncryption.S3_MANAGED,
      enforceSSL: true,
    });
    chunksBucket.grantPut(fn, "chunks/*");
    fn.addEnvironment("Chunks__BucketName", chunksBucket.bucketName);
    // Published worlds (records and immutable definitions) live in the data bucket under worlds/.
    // The function already has read/write access to that bucket.
    fn.addEnvironment("Worlds__BucketName", props.bucketName);
    // Nakama is shared by the stages; the API says which one a session is for, so rooms stay apart.
    fn.addEnvironment("Nakama__Stage", props.stage);

    // Settings and secrets (Cognito client secret) loaded at startup.
    fn.addToRolePolicy(
      new iam.PolicyStatement({
        actions: ["ssm:GetParametersByPath"],
        resources: [parameterArn(configPath), parameterArn(`${configPath}/*`)],
      }),
    );

    // Shared keys for the sign-in cookie, created on first use.
    fn.addToRolePolicy(
      new iam.PolicyStatement({
        actions: [
          "ssm:GetParametersByPath",
          "ssm:PutParameter",
          "ssm:AddTagsToResource",
        ],
        resources: [parameterArn(`${dataProtectionPath}*`)],
      }),
    );

    // Public URL, but the API refuses requests without CloudFront's X-Ks-Origin-Verify header.
    const functionUrl = fn.addFunctionUrl({
      authType: lambda.FunctionUrlAuthType.NONE,
    });

    // --- Editor hosting: one CloudFront address serves the editor (S3) and /api/* (Lambda),
    // so the sign-in cookie is first-party and the API needs no CORS.
    const webBucket = new s3.Bucket(this, "Web", {
      blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
      encryption: s3.BucketEncryption.S3_MANAGED,
      enforceSSL: true,
    });

    // App routing (architecture D13). Paths without a file extension are app pages:
    //   /studio and /studio/...  -> Studio  (/studio/index.html)
    //   everything else          -> Explorer (/index.html): the world browser at / and /world/*
    // Files (paths with an extension) are served as they are. Runs only on the site behavior, never
    // on /api/* or /chunks/*.
    const spaFallback = new cloudfront.Function(this, "SpaFallback", {
      runtime: cloudfront.FunctionRuntime.JS_2_0,
      code: cloudfront.FunctionCode.fromInline(`
function handler(event) {
  var request = event.request;
  var uri = request.uri;
  if (uri === '/studio') {
    return { statusCode: 301, statusDescription: 'Moved Permanently', headers: { location: { value: '/studio/' } } };
  }
  var lastSegment = uri.substring(uri.lastIndexOf('/') + 1);
  if (lastSegment.indexOf('.') === -1) {
    request.uri = uri.indexOf('/studio/') === 0 ? '/studio/index.html' : '/index.html';
  }
  return request;
}`),
    });

    // Resolved at deploy time; the API loads the same parameter through KS_SSM_CONFIG_PATH.
    const originSecret = ssm.StringParameter.valueForStringParameter(
      this,
      `${configPath}/OriginVerify/Secret`,
    );

    const apiOrigin = new origins.FunctionUrlOrigin(functionUrl, {
      customHeaders: { "X-Ks-Origin-Verify": originSecret },
    });

    // #195: the KS Admin pilot's private store. Never public, never under a signed-URL route, never Studio's bucket.
    if (props.adminPilot && (props.stage !== "dev" || this.account !== "897154406373" ||
        this.region !== "us-east-1" || props.publicOrigin !== "https://dn2b9xiqserj6.cloudfront.net"))
      throw new Error("adminPilot is dev only");
    const adminBucket = props.adminPilot
      ? new s3.Bucket(this, "AdminPilot", {
          bucketName: "kingdom-stack-dev-admin-897154406373",
          blockPublicAccess: s3.BlockPublicAccess.BLOCK_ALL,
          encryption: s3.BucketEncryption.S3_MANAGED,
          enforceSSL: true,
          objectOwnership: s3.ObjectOwnership.BUCKET_OWNER_ENFORCED,
          removalPolicy: cdk.RemovalPolicy.RETAIN,
          lifecycleRules: [{ id: "recovery-copies-expire", prefix: "recovery/", expiration: cdk.Duration.days(1) }],
        })
      : undefined;
    if (adminBucket) {
      const directory = adminBucket.arnForObjects("directory/v1.json");
      const bundle = adminBucket.arnForObjects("admin-ui/*");
      fn.addToRolePolicy(new iam.PolicyStatement({ actions: ["s3:GetObject"], resources: [directory, bundle] }));
      fn.addToRolePolicy(new iam.PolicyStatement({ actions: ["s3:PutObject"], resources: [directory] }));
      fn.addToRolePolicy(new iam.PolicyStatement({ actions: ["s3:PutObject"], resources: [adminBucket.arnForObjects("recovery/*")] }));
      const issuer = "token.actions.githubusercontent.com";
      for (const gate of ["ops", "activate", "revoke"] as const) {
        const role = new iam.Role(this, "Pilot-" + gate, {
          roleName: "dev-admin-" + gate,
          assumedBy: new iam.WebIdentityPrincipal(`arn:aws:iam::${this.account}:oidc-provider/${issuer}`, {
            StringEquals: {
              [issuer + ":aud"]: "sts.amazonaws.com",
              [issuer + ":sub"]: "repo:mycloudaccount/ks-game-server:environment:dev-admin-" + gate,
            },
          }),
        });
        const allow = (actions: string[], resources: string[]) =>
          role.addToPolicy(new iam.PolicyStatement({ actions, resources }));
        const selector = parameterArn(configPath + "/AdminPilot/BootstrapSubjectSha256");
        const enabled = parameterArn(configPath + "/AdminPilot/Enabled");
        const mode = parameterArn(configPath + "/AdminPilot/Mode");
        allow(["s3:GetObject"], gate === "revoke" ? [directory] : [directory, bundle]);
        if (gate !== "activate") allow(["s3:PutObject"], gate === "ops" ? [directory, bundle] : [directory]);
        if (gate === "ops") allow(["ssm:PutParameter"], [selector]);
        if (gate === "activate") allow(["ssm:PutParameter"], [enabled, mode]);
        if (gate === "revoke") allow(["ssm:DeleteParameter"], [mode, enabled, selector]);
      }
      fn.addEnvironment("AdminPilot__Enabled", "false");
      fn.addEnvironment("AdminPilot__Mode", "read-only");
      fn.addEnvironment("AdminPilot__Bucket", adminBucket.bucketName);
    }
    const adminBehavior: cloudfront.BehaviorOptions = {
      origin: apiOrigin,
      viewerProtocolPolicy: cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
      allowedMethods: cloudfront.AllowedMethods.ALLOW_GET_HEAD,
      cachePolicy: cloudfront.CachePolicy.CACHING_DISABLED,
      originRequestPolicy: cloudfront.OriginRequestPolicy.ALL_VIEWER_EXCEPT_HOST_HEADER,
    };

    const creatorMedia = props.creatorMedia
      ? new CreatorMedia(this, "CreatorMedia", { stage: props.stage, api: fn, ...props.creatorMedia })
      : undefined;
    const catalog = props.publishingCatalog ? new PublishingCatalog(this, "PublishingCatalog", { stage: props.stage, api: fn }) : undefined;
    let cutover: CutoverOps | undefined;
    if (props.cutoverOps) {
      if (!catalog) throw new Error("cutoverOps needs publishingCatalog");
      cutover = new CutoverOps(this, "CutoverOps", {
        stage: props.stage,
        api: fn,
        dataBucket: bucket,
        chunksBucket,
        catalog,
        flagParameterArn: parameterArn(`${configPath}/PublishingCatalog/Enabled`),
        mediaFlagParameterArns: ["CuratedMedia", "CreatorLibrary"].map((s) => parameterArn(`${configPath}/${s}/Enabled`)),
        workerQueue: creatorMedia?.queue,
        stage3Ci: props.stage3Ci,
      });
    }
    if (props.stage3Ci && !props.cutoverOps) throw new Error("stage3Ci needs cutoverOps");
    if (props.stage2Ci) {
      if (!cutover || !catalog || !creatorMedia) throw new Error("stage2Ci needs cutoverOps, publishingCatalog and creatorMedia");
      new Stage2Ci(this, "Stage2Ci", {
        stage: props.stage,
        api: fn,
        dataBucket: bucket,
        chunksBucket,
        catalog,
        backupBucket: cutover.backup,
        mediaBucket: creatorMedia.bucket,
        curatedPrefix: props.creatorMedia?.curated?.prefix ?? "curated/v1/",
        flagParameterArn: parameterArn(`${configPath}/PublishingCatalog/Enabled`),
        mediaFlagParameterArns: ["CuratedMedia", "CreatorLibrary"].map((s) => parameterArn(`${configPath}/${s}/Enabled`)),
        workerQueue: creatorMedia.queue,
      });
    }

    const distribution = new cloudfront.Distribution(this, "Site", {
      comment: `Kingdom Stack ${props.stage}`,
      priceClass: cloudfront.PriceClass.PRICE_CLASS_100,
      ...(props.customDomain
        ? {
            domainNames: [props.customDomain.name],
            certificate: acm.Certificate.fromCertificateArn(
              this,
              "SiteCertificate",
              props.customDomain.certificateArn,
            ),
          }
        : {}),
      defaultRootObject: "index.html",
      defaultBehavior: {
        origin: origins.S3BucketOrigin.withOriginAccessControl(webBucket),
        viewerProtocolPolicy: cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
        cachePolicy: cloudfront.CachePolicy.CACHING_OPTIMIZED,
        functionAssociations: [
          {
            function: spaFallback,
            eventType: cloudfront.FunctionEventType.VIEWER_REQUEST,
          },
        ],
      },
      additionalBehaviors: {
        // Stored chunks come straight from S3. A missing chunk makes S3 answer 403 (CloudFront's access
        // can't list the bucket), and the origin group then asks the API, which generates and stores it.
        // Responses are cached by CloudFront using the chunk's immutable Cache-Control header.
        "/chunks/*": {
          origin: new origins.OriginGroup({
            primaryOrigin:
              origins.S3BucketOrigin.withOriginAccessControl(chunksBucket),
            fallbackOrigin: apiOrigin,
            fallbackStatusCodes: [403, 404],
          }),
          viewerProtocolPolicy:
            cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
          allowedMethods: cloudfront.AllowedMethods.ALLOW_GET_HEAD,
          cachePolicy: cloudfront.CachePolicy.CACHING_OPTIMIZED,
        },
        // Published worlds' pictures and sounds (#155): verified on every read by the API, never cached (no-store).
        // Only /assets/{16-character version}/...: Explorer's own build files are /assets/{name}-{hash}.{ext} at
        // the site root (one segment, served by the default S3 behavior), and must never reach the API.
        ...(creatorMedia
          ? {
              "/assets/????????????????/*": {
                origin: apiOrigin,
                viewerProtocolPolicy: cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
                allowedMethods: cloudfront.AllowedMethods.ALLOW_GET_HEAD,
                cachePolicy: cloudfront.CachePolicy.CACHING_DISABLED,
                originRequestPolicy: cloudfront.OriginRequestPolicy.ALL_VIEWER_EXCEPT_HOST_HEADER,
              },
            }
          : {}),
        ...(adminBucket ? { "/admin": adminBehavior, "/admin/*": adminBehavior } : {}),
        "/api/*": {
          origin: apiOrigin,
          viewerProtocolPolicy:
            cloudfront.ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
          allowedMethods: cloudfront.AllowedMethods.ALLOW_ALL,
          cachePolicy: cloudfront.CachePolicy.CACHING_DISABLED,
          originRequestPolicy:
            cloudfront.OriginRequestPolicy.ALL_VIEWER_EXCEPT_HOST_HEADER,
        },
      },
    });

    new cdk.CfnOutput(this, "FunctionUrl", { value: functionUrl.url });
    new cdk.CfnOutput(this, "FunctionName", { value: fn.functionName });
    new cdk.CfnOutput(this, "SiteUrl", {
      value: `https://${distribution.distributionDomainName}`,
    });
    new cdk.CfnOutput(this, "DistributionId", {
      value: distribution.distributionId,
    });
    new cdk.CfnOutput(this, "WebBucketName", { value: webBucket.bucketName });
    new cdk.CfnOutput(this, "ChunksBucketName", {
      value: chunksBucket.bucketName,
    });
  }
}
