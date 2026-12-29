#!/usr/bin/env node
// #155 batch 14 (Rosie): the creator-media deployment PLAN for dev, synthesized offline for review. It builds the dev
// stack exactly as bin/app.ts does, plus `creatorMedia`, with placeholder code assets, and writes the CloudFormation
// to cdk.out.creator-plan/. It makes no AWS call and deploys nothing: there is no `cdk deploy` here, and bin/app.ts
// (what a real deploy uses) is unchanged.
// Run: npx tsx bin/creator-media-plan.ts   (then node scripts/check-creator-plan.mjs)
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import * as cdk from "aws-cdk-lib";
import { KingdomStackApiStack } from "../lib/api-stack.js";

const placeholder = (name: string) => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), `ks-plan-${name}-`));
  fs.writeFileSync(path.join(dir, "PLACEHOLDER"), "creator-media plan: not a deployable asset\n");
  return dir;
};
const outdir = path.resolve("cdk.out.creator-plan");
const app = new cdk.App({ outdir });
new KingdomStackApiStack(app, "KingdomStackApiDev", {
  env: { account: "897154406373", region: "us-east-1" },
  codePath: placeholder("api"),
  cognito: {
    userPoolId: "us-east-1_1mHZH5Kn6",
    clientId: "4v0ndv46h41s4gojcbfou39njl",
    domain: "https://kingdomstack.auth.us-east-1.amazoncognito.com",
  },
  stage: "dev",
  bucketName: "kingdom-stack-dev-897154406373",
  publicOrigin: "https://dn2b9xiqserj6.cloudfront.net",
  tags: { app: "kingdom-stack", env: "dev" },
  creatorMedia: {
    restrictedCreator: false,
    workerCodePath: placeholder("worker"),
    studioOrigins: ["https://dn2b9xiqserj6.cloudfront.net"],
    // The v1 release: the exact bytes of tools/PlacementHttp/curated/curated-media-v1.json. Stage A: on, as bin/app.ts.
    curated: { prefix: "curated/v1/", catalogSha256: "2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f", enabled: true },
  },
  publishingCatalog: true,
  cutoverOps: true,
  stage2Ci: true,
  stage3Ci: true,
});
app.synth();
console.log(`plan written to ${outdir}`);
