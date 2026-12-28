// Offline proof of stage2-environments.mjs: a local server stands in for GitHub's REST API.
// Run: node infra/aws/verify/stage2-environments.test.mjs
import { spawn } from "node:child_process";
import { createServer } from "node:http";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { judge } from "./stage2-environments.mjs";

let passed = 0;
const check = (ok, text) => { if (!ok) { console.error(`FAIL stage2-environments: ${text}`); process.exit(1); } console.log(`PASS stage2-environments ${++passed}: ${text}`); };
const env = (name, extra = {}) => ({ name, can_admins_bypass: false, deployment_branch_policy: { protected_branches: false, custom_branch_policies: true }, protection_rules: [{ type: "branch_policy" }], ...extra });
const reviewed = (name, prevent = true, login = "mycloudaccount") => env(name, { protection_rules: [{ type: "branch_policy" }, { type: "required_reviewers", prevent_self_review: prevent, reviewers: [{ type: "User", reviewer: { login } }] }] });
const dev = { branch_policies: [{ name: "dev", type: "branch" }] };

check(judge("dev-stage2-plan", env("dev-stage2-plan"), dev).length === 0, "the plan environment: dev branch only, no admin bypass: protected");
check(judge("dev-stage2-release", reviewed("dev-stage2-release"), dev).length === 0, "the release environment: dev branch only, a required reviewer, self-review prevented, no admin bypass: protected");
check(judge("dev-stage2-plan", null, null)[0] === "dev-stage2-plan doesn't exist", "a missing environment stops (GitHub would create it unprotected)");
check(judge("dev-stage2-plan", env("dev-stage2-plan", { can_admins_bypass: true }), dev).some((p) => p.includes("bypass")), "admin bypass stops");
check(judge("dev-stage2-plan", env("dev-stage2-plan"), { branch_policies: [] }).some((p) => p.includes("isn't exactly the dev branch")), "no branch policy stops");
check(judge("dev-stage2-plan", env("dev-stage2-plan"), { branch_policies: [{ name: "*", type: "branch" }] }).some((p) => p.includes("isn't exactly the dev branch")), "a wildcard branch stops");
check(judge("dev-stage2-plan", env("dev-stage2-plan"), { branch_policies: [{ name: "dev", type: "tag" }] }).some((p) => p.includes("isn't exactly the dev branch")), "a tag named dev stops");
check(judge("dev-stage2-plan", env("dev-stage2-plan", { deployment_branch_policy: null }), dev).some((p) => p.includes("custom branch policy")), "all branches allowed stops");
check(judge("dev-stage2-release", env("dev-stage2-release"), dev).includes("dev-stage2-release: no required reviewer"), "a release environment without a reviewer stops");
check(judge("dev-stage2-release", reviewed("dev-stage2-release", false), dev).some((p) => p.includes("prevent self-review is off")), "a release environment that allows self-approval stops");

// Actor separation (#153 8162422589): the release's only reviewer is Morgan's human account, and the run's starter isn't it.
check(judge("dev-stage2-release", reviewed("dev-stage2-release", true, "kingdomstack"), dev).some((p) => p.includes("isn't exactly mycloudaccount")), "a release reviewer other than mycloudaccount (e.g. the machine account) stops");
check(judge("dev-stage2-release", reviewed("dev-stage2-release"), dev, "kingdomstack").length === 0, "started by kingdomstack, approvable only by mycloudaccount: separate actors, protected");
check(judge("dev-stage2-release", reviewed("dev-stage2-release"), dev, "mycloudaccount").some((p) => p.includes("started by mycloudaccount, who is a reviewer")), "a run started by the reviewer itself stops (the agents still on the human account)");
check(judge("dev-stage2-plan", env("dev-stage2-plan"), dev, "mycloudaccount").length === 0, "the plan environment has no reviewer, so its starter isn't judged");

// The script end to end against a fake API.
const state = { "dev-stage2-plan": env("dev-stage2-plan"), "dev-stage2-release": reviewed("dev-stage2-release") };
const server = createServer((req, res) => {
  const m = /^\/repos\/mycloudaccount\/ks-game-server\/environments\/([^/]+)(\/deployment-branch-policies)?$/.exec(req.url);
  const e = m && state[m[1]];
  if (!e) { res.writeHead(404); res.end("{}"); return; }
  res.writeHead(200, { "content-type": "application/json" }); res.end(JSON.stringify(m[2] ? dev : e));
});
await new Promise((r) => server.listen(0, "127.0.0.1", r));
const script = join(dirname(fileURLToPath(import.meta.url)), "stage2-environments.mjs");
let actor = "kingdomstack";
const run = () => new Promise((resolve) => {
  const p = spawn(process.execPath, [script], { env: { ...process.env, KS_STAGE2_GITHUB_API: `http://127.0.0.1:${server.address().port}`, GITHUB_TOKEN: "", GITHUB_STEP_SUMMARY: "", KS_TRIGGERING_ACTOR: actor } });
  let out = ""; p.stdout.on("data", (d) => (out += d)); p.on("close", (code) => resolve({ code, summary: JSON.parse(out) }));
});
let r = await run();
check(r.code === 0 && r.summary.result === "PASS" && r.summary.triggeringActor === "kingdomstack", "both environments protected, run started by kingdomstack: PASS");
actor = "mycloudaccount";
r = await run();
check(r.code === 1 && r.summary.problems.some((p) => p.includes("started by mycloudaccount")), "the same check, run started by the reviewer: STOP");
actor = "kingdomstack";
delete state["dev-stage2-release"];
r = await run();
check(r.code === 1 && r.summary.environments["dev-stage2-release"] === "NOT PROTECTED", "a missing release environment: STOP");
// Stage 3 names its environments: the cutover environment is judged like the release one.
check(judge("dev-stage3-cutover", reviewed("dev-stage3-cutover"), dev, "kingdomstack").length === 0 && judge("dev-stage3-cutover", env("dev-stage3-cutover"), dev).includes("dev-stage3-cutover: no required reviewer"),
  "the stage 3 cutover environment needs mycloudaccount as its only reviewer, self-review prevented, dev only, no bypass");
state["dev-stage2-release"] = reviewed("dev-stage2-release");
const runWith = (args) => new Promise((resolve) => {
  const p = spawn(process.execPath, [script, ...args], { env: { ...process.env, KS_STAGE2_GITHUB_API: `http://127.0.0.1:${server.address().port}`, GITHUB_TOKEN: "", GITHUB_STEP_SUMMARY: "", KS_TRIGGERING_ACTOR: "kingdomstack" } });
  let out = ""; p.stdout.on("data", (d) => (out += d)); p.on("close", (code) => resolve({ code, out }));
});
r = await runWith(["dev-stage2-plan", "dev-stage3-cutover"]);
check(r.code === 1 && JSON.parse(r.out).environments["dev-stage3-cutover"] === "NOT PROTECTED", "a stage 3 run before its environment exists: STOP");
state["dev-stage3-cutover"] = reviewed("dev-stage3-cutover");
r = await runWith(["dev-stage2-plan", "dev-stage3-cutover"]);
check(r.code === 0 && Object.keys(JSON.parse(r.out).environments).join() === "dev-stage2-plan,dev-stage3-cutover", "named environments only, both protected: PASS");
r = await runWith(["dev-stage9"]);
check(r.code === 2 && r.out === "", "an unknown environment name is a usage error");
server.close();
console.log(`STAGE2 ENVIRONMENTS ALL PASS (${passed})`);
