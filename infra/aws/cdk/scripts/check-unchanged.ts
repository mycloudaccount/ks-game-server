// #155 batch 14 (Rosie): proves the real stages are unchanged by the creator-media construct. Synthesizes both
// stacks of bin/app.ts (dev and prod, no creatorMedia) with the current lib/api-stack.ts and with the version from a
// given git revision, using the same placeholder code asset, and compares the templates. No AWS call.
// Run: npx tsx scripts/check-unchanged.ts <git-revision>
import { execFileSync } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { pathToFileURL } from "node:url";
import * as cdk from "aws-cdk-lib";

const revision = process.argv[2] ?? "HEAD";
const code = fs.mkdtempSync(path.join(os.tmpdir(), "ks-unchanged-code-"));
fs.writeFileSync(path.join(code, "PLACEHOLDER"), "unchanged check\n");
const shared = {
  env: { account: "897154406373", region: "us-east-1" },
  codePath: code,
  cognito: { userPoolId: "us-east-1_1mHZH5Kn6", clientId: "4v0ndv46h41s4gojcbfou39njl", domain: "https://kingdomstack.auth.us-east-1.amazoncognito.com" },
};
const stages = [
  ["KingdomStackApiDev", { ...shared, stage: "dev", bucketName: "kingdom-stack-dev-897154406373", publicOrigin: "https://dn2b9xiqserj6.cloudfront.net", tags: { app: "kingdom-stack", env: "dev" } }],
  ["KingdomStackApiProd", { ...shared, stage: "prod", bucketName: "kingdom-stack-prod-897154406373", publicOrigin: "https://kingdomstack.org",
    customDomain: { name: "kingdomstack.org", certificateArn: "arn:aws:acm:us-east-1:897154406373:certificate/c7100bf8-5031-455b-9725-5f167415f49a" }, tags: { app: "kingdom-stack", env: "prod" } }],
] as const;

async function synth(stackModule: string, outdir: string) {
  const { KingdomStackApiStack } = await import(pathToFileURL(stackModule).href);
  const app = new cdk.App({ outdir });
  for (const [id, props] of stages) new KingdomStackApiStack(app, id, props);
  app.synth();
  return Object.fromEntries(stages.map(([id]) => [id, fs.readFileSync(path.join(outdir, `${id}.template.json`), "utf8")]));
}

const before = fs.mkdtempSync(path.join(process.cwd(), ".ks-unchanged-before-"));
try {
  // Every lib/ module at that revision, so its api-stack.ts imports its own constructs.
  const files = execFileSync("git", ["ls-tree", "--name-only", "--full-tree", revision, "infra/aws/cdk/lib/"], { encoding: "utf8" })
    .split("\n").map((f) => path.posix.basename(f.trim())).filter((f) => f.endsWith(".ts"));
  for (const file of files)
    fs.writeFileSync(path.join(before, file), execFileSync("git", ["show", `${revision}:infra/aws/cdk/lib/${file}`], { encoding: "utf8" }));
  const old = await synth(path.join(before, "api-stack.ts"), fs.mkdtempSync(path.join(os.tmpdir(), "ks-out-before-")));
  const now = await synth(path.resolve("lib/api-stack.ts"), fs.mkdtempSync(path.join(os.tmpdir(), "ks-out-now-")));
  for (const [id] of stages) {
    if (old[id] !== now[id]) { console.error(`FAIL unchanged: ${id} differs from ${revision}`); process.exit(1); }
    console.log(`ok: ${id} synthesizes byte-identical to ${revision} (${now[id].length} bytes)`);
  }
  console.log("UNCHANGED PASS");
} finally {
  fs.rmSync(before, { recursive: true, force: true });
}
