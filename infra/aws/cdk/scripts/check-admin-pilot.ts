// #195 (Specter): what the prepared, unset `adminPilot` prop would add to the dev stack, and that prod refuses it.
// Synthesizes with a placeholder code asset; no AWS call. Run: npx tsx scripts/check-admin-pilot.ts
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import * as cdk from "aws-cdk-lib";
import { KingdomStackApiStack } from "../lib/api-stack.js";
const code = fs.mkdtempSync(path.join(os.tmpdir(), "ks-admin-pilot-code-"));
fs.writeFileSync(path.join(code, "PLACEHOLDER"), "admin pilot check\n");
const shared = {
  env: { account: "897154406373", region: "us-east-1" },
  codePath: code,
  cognito: { userPoolId: "us-east-1_1mHZH5Kn6", clientId: "4v0ndv46h41s4gojcbfou39njl", domain: "https://kingdomstack.auth.us-east-1.amazoncognito.com" },
};
const synth = (adminPilot: boolean) => {
  const app = new cdk.App({ outdir: fs.mkdtempSync(path.join(os.tmpdir(), "ks-admin-pilot-out-")) });
  const stack = new KingdomStackApiStack(app, "KingdomStackApiDev", { ...shared, stage: "dev", bucketName: "kingdom-stack-dev-897154406373", publicOrigin: "https://dn2b9xiqserj6.cloudfront.net", adminPilot });
  return app.synth().getStackByName(stack.stackName).template as { Resources: Record<string, { Type: string; Properties?: any }> };
};
let failed = 0;
const check = (ok: boolean, label: string) => { console.log(`${ok ? "ok  " : "FAIL"} ${label}`); if (!ok) failed++; };
const base = synth(false), pilot = synth(true);
const added = Object.keys(pilot.Resources).filter((id) => !(id in base.Resources)).map((id) => `${pilot.Resources[id].Type} ${id}`);
console.log("added:", added.join(", "));
const bucket = Object.values(pilot.Resources).find((r) => r.Type === "AWS::S3::Bucket" && JSON.stringify(r.Properties).includes("recovery-copies-expire"));
check(Boolean(bucket) && JSON.stringify(bucket!.Properties.PublicAccessBlockConfiguration) === JSON.stringify({ BlockPublicAcls: true, BlockPublicPolicy: true, IgnorePublicAcls: true, RestrictPublicBuckets: true }), "a private bucket (all public access blocked), recovery/ expiring after 1 day");
const fn = Object.values(pilot.Resources).find((r) => r.Type === "AWS::Lambda::Function" && r.Properties?.Handler === "KingdomStackServer.Api")!;
const env = fn.Properties.Environment.Variables;
check(env.AdminPilot__Enabled === "false" && env.AdminPilot__Mode === "read-only" && Boolean(env.AdminPilot__Bucket), "the API gets AdminPilot__Enabled=false, Mode=read-only and the bucket name");
const dist = Object.values(pilot.Resources).find((r) => r.Type === "AWS::CloudFront::Distribution")!;
const behaviors = dist.Properties.DistributionConfig.CacheBehaviors.map((b: any) => b.PathPattern);
check(behaviors.includes("/admin") && behaviors.includes("/admin/*") && behaviors.indexOf("/admin/*") < behaviors.indexOf("/api/*"), "/admin and /admin/* go to the API, uncached");
const policies = JSON.stringify(Object.values(pilot.Resources).filter((r) => r.Type === "AWS::IAM::Policy"));
const recovery = Object.values(pilot.Resources).flatMap(r => r.Properties?.PolicyDocument?.Statement ?? [])
  .filter(s => JSON.stringify(s).includes("recovery/*"));
check(recovery.length === 1 && recovery[0].Action === "s3:PutObject", "write-only recovery prefix");
check(!/s3:\*|cognito-idp/.test(policies), "no wildcard S3 actions and no Cognito administration permissions");
check(bucket?.Properties.BucketName === "kingdom-stack-dev-admin-897154406373", "fixed dev bucket");
for (const gate of ["ops", "activate", "revoke"]) {
  const role = Object.entries(pilot.Resources).find(([, r]) => r.Type === "AWS::IAM::Role" &&
    r.Properties.RoleName === "dev-admin-" + gate);
  const policy = JSON.stringify(Object.values(pilot.Resources).filter(r => r.Type === "AWS::IAM::Policy" &&
    JSON.stringify(r.Properties.Roles).includes(role![0])));
  check(JSON.stringify(role![1]).includes("repo:mycloudaccount/ks-game-server:environment:dev-admin-" + gate) &&
    policy.includes("directory/v1.json") && !/cognito-idp|sts:AssumeRole|s3:Delete|recovery\/|ssm:Get/.test(policy) &&
    policy.includes("ssm:DeleteParameter") === (gate === "revoke") &&
    policy.includes("s3:PutObject") === (gate !== "activate") &&
    policy.includes("AdminPilot/Enabled") === (gate !== "ops") &&
    policy.includes("AdminPilot/Mode") === (gate !== "ops") &&
    policy.includes("AdminPilot/BootstrapSubjectSha256") === (gate !== "activate"), gate + " isolated trust and scope");
}
let refused = false;
try { new KingdomStackApiStack(new cdk.App(), "KingdomStackApiProd", { ...shared, stage: "prod", bucketName: "kingdom-stack-prod-897154406373", adminPilot: true }); } catch { refused = true; }
check(refused, "the prod stage refuses adminPilot");
process.exit(failed ? 1 : 0);
