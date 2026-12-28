// #155 deployment prep (Rosie, #71 review item 5): the gate for any change to bin/app.ts. Synthesizes the real app
// (bin/app.ts, both stages) from the working tree and from a base revision (a temporary git worktree sharing this
// node_modules and the repository's artifacts/), and requires the prod stack's template to be byte-identical. The dev
// stack may differ (that is the change under review); its difference is summarized by resource type. No AWS call.
// Run: npx tsx scripts/check-prod-unchanged.ts <base revision, e.g. origin/main>
import { execFileSync } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
const revision = process.argv[2];
if (!revision) { console.error("usage: npx tsx scripts/check-prod-unchanged.ts <base revision>"); process.exit(64); }
const cdkDir = process.cwd();
const repo = path.resolve(cdkDir, "../../..");
// The code assets the app names must exist; placeholders are enough (both synths hash the same directories).
for (const name of ["lambda-api", "lambda-creator-worker"]) {
  const dir = path.join(repo, "artifacts", name);
  if (!fs.existsSync(dir)) { fs.mkdirSync(dir, { recursive: true }); fs.writeFileSync(path.join(dir, "PLACEHOLDER"), "prod-unchanged check\n"); }
}
const shell = process.platform === "win32";
function synth(cwd: string) {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "ks-prod-out-"));
  execFileSync("npx", ["tsx", "bin/app.ts"], { cwd, env: { ...process.env, CDK_OUTDIR: out }, stdio: "inherit", shell });
  const read = (id: string) => fs.readFileSync(path.join(out, `${id}.template.json`), "utf8");
  return { dev: read("KingdomStackApiDev"), prod: read("KingdomStackApiProd") };
}
const types = (template: string) => {
  const counts: Record<string, number> = {};
  for (const r of Object.values(JSON.parse(template).Resources) as { Type: string }[]) counts[r.Type] = (counts[r.Type] ?? 0) + 1;
  return counts;
};
const base = fs.mkdtempSync(path.join(os.tmpdir(), "ks-prod-base-"));
fs.rmSync(base, { recursive: true, force: true });
execFileSync("git", ["worktree", "add", "--detach", base, revision], { cwd: repo, stdio: "ignore" });
try {
  const baseCdk = path.join(base, "infra", "aws", "cdk");
  fs.symlinkSync(path.join(cdkDir, "node_modules"), path.join(baseCdk, "node_modules"), "junction");
  fs.symlinkSync(path.join(repo, "artifacts"), path.join(base, "artifacts"), "junction");
  const before = synth(baseCdk);
  const now = synth(cdkDir);
  if (before.prod !== now.prod) { console.error(`FAIL prod-unchanged: KingdomStackApiProd differs from ${revision}`); process.exit(1); }
  console.log(`ok: KingdomStackApiProd synthesizes byte-identical to ${revision} (${now.prod.length} bytes)`);
  const [b, n] = [types(before.dev), types(now.dev)];
  const added = Object.keys(n).filter((t) => (n[t] ?? 0) !== (b[t] ?? 0)).map((t) => `${t} ${b[t] ?? 0}->${n[t]}`);
  console.log(before.dev === now.dev ? "dev: unchanged" : `dev: changed (${added.join(", ") || "properties only"})`);
  console.log("PROD UNCHANGED PASS");
} finally {
  // Remove the links themselves (never their targets) before git removes the worktree; if one can't be removed,
  // leave the worktree in place rather than let a recursive delete follow it.
  let linksGone = true;
  for (const link of [path.join(base, "infra", "aws", "cdk", "node_modules"), path.join(base, "artifacts")]) {
    try { if (process.platform === "win32") fs.rmdirSync(link); else if (fs.lstatSync(link).isSymbolicLink()) fs.unlinkSync(link); } catch { /* not created, or not a link */ }
    if (fs.existsSync(link)) linksGone = false;
  }
  if (linksGone) execFileSync("git", ["worktree", "remove", "--force", base], { cwd: repo, stdio: "ignore" });
  else console.error(`warning: left the base worktree at ${base} (a link could not be removed safely)`);
}
