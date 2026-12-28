// #155 stage 2 (#153 8160452763): before any AWS session, prove the GitHub environments the stage 2 roles trust are
// protected. A job that names an environment which doesn't exist makes GitHub create it with no rules, and its token
// would then satisfy the role's trust from any branch; so a missing or weakened environment stops the job.
//   node infra/aws/verify/stage2-environments.mjs
// Reads GitHub's REST API (this repository is public; GITHUB_TOKEN is sent if set). Exit 0 when both environments hold.
import { appendFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

export const REPO = "mycloudaccount/ks-game-server";
export const ENVIRONMENTS = { "dev-stage2-plan": { reviewers: false }, "dev-stage2-release": { reviewers: true } };

/** The problems with one environment, from its REST representation and its branch policies. */
export function judge(name, environment, policies) {
  const want = ENVIRONMENTS[name], problems = [];
  if (!environment || environment.name !== name) return [`${name} doesn't exist`];
  const rules = environment.protection_rules ?? [];
  if (environment.can_admins_bypass !== false) problems.push(`${name}: administrators can bypass its rules`);
  if (environment.deployment_branch_policy?.custom_branch_policies !== true || environment.deployment_branch_policy?.protected_branches !== false)
    problems.push(`${name}: it doesn't use a custom branch policy`);
  const branches = (policies?.branch_policies ?? []).map((p) => `${p.type ?? "branch"}:${p.name}`);
  if (branches.length !== 1 || branches[0] !== "branch:dev") problems.push(`${name}: its branch policy isn't exactly the dev branch (${branches.join(", ") || "none"})`);
  if (want.reviewers) {
    const reviewers = rules.find((r) => r.type === "required_reviewers");
    if (!reviewers || !(reviewers.reviewers ?? []).length) problems.push(`${name}: no required reviewer`);
    else if (reviewers.prevent_self_review !== true) problems.push(`${name}: whoever starts the run could approve it (prevent self-review is off)`);
  }
  return problems;
}

async function get(path) {
  const headers = { accept: "application/vnd.github+json", "x-github-api-version": "2022-11-28" };
  if (process.env.GITHUB_TOKEN) headers.authorization = `Bearer ${process.env.GITHUB_TOKEN}`;
  const base = process.env.KS_STAGE2_GITHUB_API ?? "https://api.github.com";
  const r = await fetch(`${base}/repos/${REPO}/${path}`, { headers });
  return r.status === 200 ? r.json() : null;
}

export async function check() {
  const summary = { environments: {} };
  const problems = [];
  for (const name of Object.keys(ENVIRONMENTS)) {
    const environment = await get(`environments/${name}`);
    const policies = environment ? await get(`environments/${name}/deployment-branch-policies`) : null;
    const p = judge(name, environment, policies);
    summary.environments[name] = p.length ? "NOT PROTECTED" : "protected";
    problems.push(...p);
  }
  summary.result = problems.length ? "STOP" : "PASS";
  summary.problems = problems;
  return summary;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.argv.length !== 2) { console.error("usage: stage2-environments.mjs"); process.exit(2); }
  const summary = await check();
  console.log(JSON.stringify(summary, null, 2));
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `### Stage 2 environments: ${summary.result}\n\n\`\`\`json\n${JSON.stringify(summary, null, 2)}\n\`\`\`\n`);
  process.exit(summary.result === "PASS" ? 0 : 1);
}
