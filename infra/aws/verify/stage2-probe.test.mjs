// Offline proof of stage2-probe.mjs (no AWS): the fake AWS CLI answers from fixtures and logs every call.
// Run: node infra/aws/verify/stage2-probe.test.mjs
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { TARGET } from "./dev-verify.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const script = join(here, "stage2-probe.mjs"), shim = join(here, "dev-verify-shim.mjs");
const dir = mkdtempSync(join(tmpdir(), "stage2-probe-"));
let passed = 0, n = 0;
const check = (ok, text) => { if (!ok) { console.error(`FAIL stage2-probe: ${text}`); process.exit(1); } console.log(`PASS stage2-probe ${++passed}: ${text}`); };
const plan = `arn:aws:iam::${TARGET.account}:role/KingdomStackApiDev-Stage2CiPlanRoleABC`, release = `arn:aws:iam::${TARGET.account}:role/KingdomStackApiDev-Stage2CiReleaseRoleABC`;
const outputs = { CutoverBackupBucketName: "backup-b", MediaBucketName: "media-b", Stage2PlanRoleArn: plan, Stage2ReleaseRoleArn: release };
const fixture = ({ account = TARGET.account, role = "KingdomStackApiDev-Stage2CiPlanRoleABC", headObject = {}, deny = [] } = {}) => ({
  deny, headObject,
  answers: {
    "sts get-caller-identity": { Account: account, Arn: `arn:aws:sts::${account}:assumed-role/${role}/GitHubActions` },
    "cloudformation describe-stacks": { Stacks: [{ StackName: TARGET.stack, Outputs: Object.entries(outputs).map(([OutputKey, OutputValue]) => ({ OutputKey, OutputValue })) }] },
  },
});
function run(which, fx) {
  const fxPath = join(dir, `fx-${++n}.json`), log = join(dir, `log-${n}.txt`);
  writeFileSync(fxPath, JSON.stringify(fx)); writeFileSync(log, "");
  const r = spawnSync(process.execPath, [script, ...which], { env: { ...process.env, KS_VERIFY_AWS_SHIM: shim, KS_VERIFY_FIXTURE: fxPath, KS_VERIFY_LOG: log, GITHUB_STEP_SUMMARY: "" }, encoding: "utf8" });
  let summary = null; try { summary = JSON.parse(r.stdout); } catch { /* usage */ }
  return { code: r.status, summary, calls: readFileSync(log, "utf8").trim().split("\n").filter(Boolean).map((l) => JSON.parse(l)) };
}
const all = [];
let r = run(["plan"], fixture());
all.push(...r.calls);
check(r.code === 0 && r.summary.result === "PASS" && r.summary.keys["CutoverBackupBucketName/cutover/journal.json"] === "404 absent" && r.summary.keys["MediaBucketName/curated/v1/curated-media-v1.json"] === "404 absent",
  "plan probe: both absent keys answer 404 under the plan role: PASS");
r = run(["plan"], fixture({ headObject: { "backup-b/cutover/journal.json": "403" } }));
all.push(...r.calls);
check(r.code === 1 && r.summary.result === "STOP" && r.summary.failures[0].includes("403. SAFE STOP: not proof of absence"), "a 403 is a safe stop, never read as absent");
r = run(["plan"], fixture({ headObject: { "backup-b/cutover/journal.json": "200" } }));
all.push(...r.calls);
check(r.code === 0 && r.summary.keys["CutoverBackupBucketName/cutover/journal.json"] === "200 present", "a present key (an earlier run's journal) is reported; the plan itself judges it");
r = run(["release"], fixture({ role: "KingdomStackApiDev-Stage2CiReleaseRoleABC" }));
all.push(...r.calls);
check(r.code === 0 && Object.keys(r.summary.keys).length === 1 && r.summary.keys["MediaBucketName/curated/v1/curated-media-v1.json"] === "404 absent", "release probe: the catalog key answers 404 under the release role");
r = run(["release"], fixture());
all.push(...r.calls);
check(r.code === 1 && r.summary.failures[0].includes("isn't the stack's Stage2ReleaseRoleArn role") && !r.calls.some((a) => a[1] === "head-object"), "the release probe under the plan role stops before any object call");
r = run(["plan"], fixture({ account: "911167899811" }));
all.push(...r.calls);
check(r.code === 1 && r.calls.length === 1, "another account stops after one call");
r = run(["plan"], fixture({ headObject: { "media-b/curated/v1/curated-media-v1.json": "500" } }));
all.push(...r.calls);
check(r.code === 1 && r.summary.failures[0].includes("error 500"), "any other answer stops");
for (const bad of [[], ["apply"], ["plan", "--bucket", "x"]]) {
  const u = spawnSync(process.execPath, [script, ...bad], { env: { ...process.env, KS_VERIFY_AWS_SHIM: shim }, encoding: "utf8" });
  check(u.status === 2 && u.stdout === "", `usage refused (${JSON.stringify(bad)})`);
}
const ops = [...new Set(all.map((a) => `${a[0]} ${a[1]}`))].sort();
check(ops.every((o) => /^(sts get-caller-identity|cloudformation describe-stacks|s3api head-object)$/.test(o)) && all.every((a) => !a.includes("--stack-name") || a[a.indexOf("--stack-name") + 1] === TARGET.stack),
  `every call is read-only on the fixed stack (${all.length} calls: ${ops.join(", ")})`);
console.log(`STAGE2 PROBE ALL PASS (${passed})`);
