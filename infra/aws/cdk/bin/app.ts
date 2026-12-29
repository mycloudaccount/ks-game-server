#!/usr/bin/env node
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import * as cdk from "aws-cdk-lib";
import { KingdomStackApiStack } from "../lib/api-stack.js";

const repoRoot = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "../../../..",
);
const app = new cdk.App();

const shared = {
  env: { account: "897154406373", region: "us-east-1" },
  codePath: path.join(repoRoot, "artifacts", "lambda-api"),
  // One user pool and app client for both stages; each stage's address is registered as a callback.
  cognito: {
    userPoolId: "us-east-1_1mHZH5Kn6",
    clientId: "4v0ndv46h41s4gojcbfou39njl",
    domain: "https://kingdomstack.auth.us-east-1.amazoncognito.com",
  },
};

new KingdomStackApiStack(app, "KingdomStackApiDev", {
  ...shared,
  stage: "dev",
  bucketName: "kingdom-stack-dev-897154406373",
  // The SiteUrl output from the first deploy.
  publicOrigin: "https://dn2b9xiqserj6.cloudfront.net",
  tags: { app: "kingdom-stack", env: "dev" },
  // #155 (dev only, reviewed rollout stage 1): the media bucket, worker queue and DLQ, worker and sweep, catalog table
  // and private bodies, and the /assets/{version}/* behavior. The catalog flag is SSM (PublishingCatalog/Enabled=true).
  // Stage A (#153 8191956720): the curated release is ON by this reviewed template value; the creator library stays
  // "false" with no allowlist, and neither media flag has an SSM value. Roll back with the reviewed flag-off change
  // (enabled: false here and TEMPLATE_ON = [] in the dev verifier), not a plain revert: its preflight must still
  // accept this "true" as the state before the rollback (PREFLIGHT_EITHER).
  creatorMedia: {
    workerCodePath: path.join(repoRoot, "artifacts", "lambda-creator-worker"),
    studioOrigins: ["https://dn2b9xiqserj6.cloudfront.net"],
    // Stage A rolled back (flag-off): the curated release is pinned but "false" again.
    curated: { prefix: "curated/v1/", catalogSha256: "2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f", enabled: false },
  },
  publishingCatalog: true,
  // The cutover's backup bucket and its MFA-only operator role, bound to this stack's resources (#71 review).
  cutoverOps: true,
  // Stage 2's GitHub Actions identities (read-only plan, create-only curated release), each bound to one GitHub
  // environment of this repository (#153 8160452763). The human MFA roles above are unchanged.
  stage2Ci: true,
  // Stage 3's GitHub Actions identity: the cutover runner's exact operator policy, bound to the reviewed
  // dev-stage3-cutover environment (#153 8166494004). The human MFA operator role is unchanged.
  stage3Ci: true,
});

new KingdomStackApiStack(app, "KingdomStackApiProd", {
  ...shared,
  stage: "prod",
  bucketName: "kingdom-stack-prod-897154406373",
  // Sign-in only works on this address; the d12ch69blsir6f.cloudfront.net address still serves the site.
  publicOrigin: "https://kingdomstack.org",
  customDomain: {
    name: "kingdomstack.org",
    certificateArn:
      "arn:aws:acm:us-east-1:897154406373:certificate/c7100bf8-5031-455b-9725-5f167415f49a",
  },
  tags: { app: "kingdom-stack", env: "prod" },
});
