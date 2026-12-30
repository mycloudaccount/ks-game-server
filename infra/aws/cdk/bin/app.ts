#!/usr/bin/env node
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import * as cdk from "aws-cdk-lib";
import { KingdomStackApiStack } from "../lib/api-stack.js";
import { ProdIdentity } from "../lib/prod-identity.js";
import { readFileSync } from "node:fs";
import { identityMode } from "../lib/identity-mode.js";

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
  // #195 provisions the private pilot infrastructure only. The API stays disabled.
  adminPilot: true,
  bucketName: "kingdom-stack-dev-897154406373",
  // The SiteUrl output from the first deploy.
  publicOrigin: "https://dn2b9xiqserj6.cloudfront.net",
  tags: { app: "kingdom-stack", env: "dev" },
  // #155 (dev only, reviewed rollout stage 1): the media bucket, worker queue and DLQ, worker and sweep, catalog table
  // and private bodies, and the /assets/{version}/* behavior. The catalog flag is SSM (PublishingCatalog/Enabled=true).
  creatorMedia: {
    restrictedCreator: false,
    workerCodePath: path.join(repoRoot, "artifacts", "lambda-creator-worker"),
    studioOrigins: ["https://dn2b9xiqserj6.cloudfront.net"],
    curated: { prefix: "curated/v1/", catalogSha256: "2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f", enabled: true },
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

const release = JSON.parse(readFileSync(new URL("../identity93-release.json", import.meta.url), "utf8"));
const mode = identityMode(release.phase, app.node.tryGetContext("identity93"));
const identity = mode ? new ProdIdentity(app, { env: shared.env, synthesizer: new cdk.BootstraplessSynthesizer(),
  tags: { app: "kingdom-stack", env: "prod" } }) : undefined;
new KingdomStackApiStack(app, "KingdomStackApiProd", {
  ...shared,
  isolatedIdentity: mode === "isolated" ? identity : undefined,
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
