// Read-only verification of the dev API stack (#153 8140261591, 8140272787). One fixed target (KingdomStackApiDev in
// 897154406373, us-east-1), a few allowlisted checks, and a redacted structured summary. It takes no command, ARN,
// stack or bucket input: only the check name. Every AWS call is a describe, get, list or IAM simulation; nothing is
// written. Values are never printed except *Enabled flags (true/false; reviewed states only) and output names; the creator allowlist is
// reported as a count, other environment variables and parameters by name only.
//
// It runs only as the CDK lookup role (any other session fails before a stack call); preflight and postflight also
// simulate that role's and the deploy role's boundaries, and a simulation that can't be made fails the check. With
// KS_VERIFY_DEPLOY_OUTCOME set (the workflow's postflight), anything but "success" fails: a report, never a pass.
// Run (in the API workflow's verify job, with the CDK lookup role's read-only session):
//   node infra/aws/verify/dev-verify.mjs <baseline|flags-outputs|iam|preflight|postflight>
// Exit 0 when every assertion of the check holds, 1 otherwise, 2 on a usage error. The summary is JSON on stdout and,
// in Actions, Markdown in the step summary.
import { stageBReady } from "./stage-b-readiness.mjs";
import { execFileSync } from "node:child_process";
import { appendFileSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { createHash } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { pathToFileURL } from "node:url";

export const TARGET = Object.freeze({
  account: "897154406373",
  region: "us-east-1",
  stack: "KingdomStackApiDev",
  dataBucket: "kingdom-stack-dev-897154406373",
  prodDataBucket: "kingdom-stack-prod-897154406373",
  configPath: "/kingdom-stack/dev/config",
  site: "https://dn2b9xiqserj6.cloudfront.net",
  // The only identity a check runs as: the CDK bootstrap lookup role (read-only), chained from the deploy role.
  lookupRole: "cdk-hnb659fds-lookup-role-897154406373-us-east-1",
  deployRole: "ks-github-api-deploy",
});
export const CHECKS = ["baseline", "flags-outputs", "iam", "preflight", "postflight", "curated"];
// #155 stage 2 (#153 8165097624): the published curated release, read only.
export const CURATED = Object.freeze({
  prefix: "curated/v1/",
  catalogKey: "curated/v1/curated-media-v1.json",
  catalogSha256: "2cb0ae51742619ca9d7510bf221712d6436a8a92be5b7c6e65cd611bd8cd9b3f",
  objects: 34, // 9 pictures, 24 sounds and the catalog
  probeKey: "curated/v1/create-only-probe",
});
// The outputs stage 1 adds, and the ones the stack has today.
export const STAGE1_OUTPUTS = ["ChunksBucketName", "CatalogTableName", "CatalogBodiesBucketName", "CutoverBackupBucketName", "CutoverOperatorRoleArn",
  "CuratedReleaseRoleArn", "FunctionName", "WorkerQueueUrl", "MediaBucketName",
  // #155 stage 2 (#153 8160452763): the workflow's read-only plan role and create-only release role.
  "Stage2PlanRoleArn", "Stage2ReleaseRoleArn",
  // #155 stage 3 (#153 8166494004): the cutover workflow's role.
  "Stage3CutoverRoleArn"];

const awsCommand = () => process.env.KS_VERIFY_AWS_SHIM ? [process.execPath, [process.env.KS_VERIFY_AWS_SHIM]] : ["aws", []];

/** One read-only AWS CLI call with a fixed argument list; JSON out. */
export function aws(args) {
  const [cmd, pre] = awsCommand();
  const out = execFileSync(cmd, [...pre, ...args, "--region", TARGET.region, "--output", "json"], { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] });
  return out.trim() ? JSON.parse(out) : null;
}

function tryAws(args) {
  try { return { ok: true, value: aws(args) }; }
  catch (e) {
    const text = String(e.stderr ?? e.message ?? e);
    // Only the error code, never the message body (it can carry ARNs of other principals).
    const code = /\(([A-Za-z]+)\)/.exec(text)?.[1] ?? "Error";
    return { ok: false, error: code };
  }
}

const flagName = (name) => /(^|__|\/)Enabled$/.test(name);
// The #155 feature flags: require the reviewed transition. Other *Enabled values are reported, not judged.
export const FEATURE_FLAGS = ["PublishingCatalog", "CuratedMedia", "CreatorLibrary"];
// #155 after the stage 3 cutover (run 52416079797; #153 8170087824): the catalog is on through SSM, exactly "true".
// No media activation flags may come from SSM. The function's own environment keeps PublishingCatalog__Enabled
// "false" (the CDK rollback default; SSM wins at runtime), so only the SSM parameter is expected on.
export const EXPECTED_ON = ["PublishingCatalog"];
// Fixed reviewed target. Only the flag-off build can return to normal dev operation
// after the operator removes BOTH the SSM list and the independent dev secret.
export const RESTRICTED = false;
export const TEMPLATE_ON = RESTRICTED ? ["CuratedMedia", "CreatorLibrary"] : ["CuratedMedia"];
function stageBPhase(check, pin) {
  if (!RESTRICTED && !pin) return "restored";
  if (check === "preflight") return RESTRICTED ? "staged" : "active";
  return RESTRICTED ? "active" : "staged";
}
export const MEDIA_SSM_ABSENT = ["CuratedMedia", "CreatorLibrary"];
const feature = (name) => FEATURE_FLAGS.some((f) => name === `${f}__Enabled` || name === `${f}/Enabled`);
const isTrue = (v) => String(v).trim().toLowerCase() === "true";
// A #155 feature flag must be exactly "false" (the pinned CDK plan's literal) or read as true (which fails); anything
// else ("False", "0", "", "no", ...) is malformed and fails closed, so a flag judged off is always the literal "false".
const malformedFeature = (k, v, where, failures) => {
  if (feature(k) && v !== "false" && !isTrue(v)) failures.push(`${where} ${k} is neither "true" nor "false" (malformed), so it can't be judged off`);
};

function identity(summary, failures) {
  const r = tryAws(["sts", "get-caller-identity"]);
  if (!r.ok) { failures.push(`caller identity: ${r.error}`); return; }
  const role = /:assumed-role\/([^/]+)\//.exec(r.value.Arn ?? "")?.[1] ?? "(not an assumed role)";
  summary.caller = { account: r.value.Account, role };
  if (r.value.Account !== TARGET.account) failures.push(`the session is in account ${r.value.Account}, not ${TARGET.account}`);
  // Never run as anything else (the deploy role, a person's session): the checks' safety rests on this role.
  else if (role !== TARGET.lookupRole) failures.push(`the session is ${role}, not the read-only ${TARGET.lookupRole}`);
}

function stack(summary, failures) {
  const r = tryAws(["cloudformation", "describe-stacks", "--stack-name", TARGET.stack]);
  if (!r.ok) { failures.push(`stack ${TARGET.stack}: ${r.error}`); return null; }
  const s = r.value.Stacks[0];
  summary.stack = { name: s.StackName, status: s.StackStatus, lastUpdated: s.LastUpdatedTime ?? s.CreationTime, outputs: (s.Outputs ?? []).map((o) => o.OutputKey).sort() };
  if (!/_COMPLETE$/.test(s.StackStatus) || /ROLLBACK|DELETE/.test(s.StackStatus)) failures.push(`stack status ${s.StackStatus}`);
  return { id: s.StackId, outputs: Object.fromEntries((s.Outputs ?? []).map((o) => [o.OutputKey, o.OutputValue])) };
}

function functionName(outputs) {
  if (outputs.FunctionName) return outputs.FunctionName;
  // Before stage 1 the stack may not output it: find the API function among the stack's resources.
  const r = tryAws(["cloudformation", "describe-stack-resources", "--stack-name", TARGET.stack]);
  if (!r.ok) return null;
  const api = r.value.StackResources.filter((x) => x.ResourceType === "AWS::Lambda::Function" && /^Api[0-9A-F]{8}$/.test(x.LogicalResourceId));
  return api.length === 1 ? api[0].PhysicalResourceId : null;
}

// Both timestamps carry milliseconds (Lambda "â€¦T16:00:00.000+0000", CloudFormation "â€¦T15:56:28.471000+00:00"), so they
// are compared at millisecond precision with no allowance (#153 8155371166).
const time = (s) => Date.parse(String(s ?? "").replace(/(\.\d{3})\d+/, "$1").replace(/([+-]\d\d)(\d\d)$/, "$1:$2"));

/**
 * The function's environment as CloudFormation deployed it (#153 run 52324857263: the lookup role is denied
 * kms:Decrypt, so Lambda returns the live environment as an error). Used only when the function provably hasn't been
 * changed since CloudFormation last updated it: its LastModified is no later than the resource's last update. A flag
 * that isn't a literal string, a template that can't be read or parsed, or a later change fails closed.
 */
/**
 * Whether the function's only change after CloudFormation's last update is the stage 3 cutover's recycle
 * (#153 8170087824). The runner's recycle sets Description to "<operation> <run id> <ISO time>" and nothing else, and
 * journals "recycled" once Lambda reports it Successful. Accepted only when: the backup bucket's cutover/journal.json
 * is a released apply to "true" whose history has "flag", then "recycled", then "released"; the function's Description
 * is exactly "apply <that run id> <time>"; and the function's LastModified is that recycle (its whole second contains
 * the recycle's time, and it is no later than the journaled "recycled"). Anything else returns why it isn't.
 */
export function recycleEvidence(journal, description, lastModified) {
  if (!journal || journal.operation !== "apply" || journal.phase !== "released" || journal.targetFlag !== "true") return "the cutover journal isn't a released apply to true";
  const at = (phase) => {
    const e = [...(journal.history ?? [])].reverse().find((h) => typeof h === "string" && h.split(" ")[1] === phase);
    return e ? time(e.split(" ")[0]) : NaN;
  };
  const flagAt = at("flag"), recycledAt = at("recycled"), releasedAt = at("released");
  if (![flagAt, recycledAt, releasedAt].every(Number.isFinite) || !(flagAt <= recycledAt && recycledAt <= releasedAt)) return "the journal doesn't record flag, recycled and released in order";
  const m = /^apply ([0-9a-f]{16}) (\S+)$/.exec(String(description ?? ""));
  if (!m || m[1] !== journal.runId) return "the function's description isn't this cutover's recycle";
  const setAt = time(m[2]), reported = time(lastModified);
  const wholeSecond = /\.000([+-]|Z|$)/.test(String(lastModified ?? ""));
  if (![setAt, reported].every(Number.isFinite)) return "the recycle's or the function's time can't be read";
  // The update call follows the description's timestamp, and Lambda reports Successful before the journal says recycled.
  if (!(setAt >= flagAt && reported + (wholeSecond ? 999 : 0) >= setAt && reported <= recycledAt)) return "the function's LastModified isn't this cutover's recycle (a later change)";
  return null;
}

function cutoverJournal(outputs) {
  if (!outputs.CutoverBackupBucketName) return { error: "no CutoverBackupBucketName output" };
  const dir = mkdtempSync(join(tmpdir(), "ks-journal-"));
  try {
    const file = join(dir, "journal.json");
    const g = tryAws(["s3api", "get-object", "--bucket", outputs.CutoverBackupBucketName, "--key", "cutover/journal.json", file]);
    if (!g.ok) return { error: g.error };
    try { return { journal: JSON.parse(readFileSync(file, "utf8")) }; } catch { return { error: "not JSON" }; }
  } finally { rmSync(dir, { recursive: true, force: true }); }
}

function templateEnvironment(name, cfg, outputs, failures, summary) {
  const lastModified = cfg.LastModified;
  const res = tryAws(["cloudformation", "describe-stack-resources", "--stack-name", TARGET.stack]);
  if (!res.ok) { failures.push(`stack resources: ${res.error}`); return null; }
  const api = res.value.StackResources.filter((x) => x.ResourceType === "AWS::Lambda::Function" && x.PhysicalResourceId === name);
  if (api.length !== 1) { failures.push("the API function isn't exactly one resource of the stack, so its deployed environment can't be confirmed"); return null; }
  // DescribeStackResources gives each resource's status time as Timestamp (LastUpdatedTimestamp is only on the
  // singular DescribeStackResource; stage 1 run 52345173767 read it as missing and held). Lambda's LastModified has been
  // seen with whole seconds only (".000"): it is then taken as the end of that second, so the precision can't hide a
  // change made within the same second after CloudFormation's completion.
  const deployed = time(api[0].Timestamp), reported = time(lastModified);
  const modified = /\.000([+-]|Z|$)/.test(String(lastModified ?? "")) ? reported + 999 : reported;
  if (!Number.isFinite(deployed) || !Number.isFinite(modified)) { failures.push("the function's or its resource's update time can't be read, so its environment can't be confirmed"); return null; }
  // CloudFormation's update call sets LastModified before the resource completes, so a deployed function's is earlier.
  let changedBy = null;
  if (!(modified <= deployed)) {
    const j = cutoverJournal(outputs);
    const why = j.journal ? recycleEvidence(j.journal, cfg.Description, lastModified) : `the cutover journal can't be read (${j.error})`;
    if (why) { failures.push(`safe hold: the API function's LastModified is later than CloudFormation's completion of its last update (a possible out-of-band change), so its live environment can't be confirmed from the template; ${why}`); return null; }
    changedBy = `the stage 3 cutover's recycle (journal run ${j.journal.runId}, description only)`;
    summary.functionChangedAfterDeploy = changedBy;
  }
  const t = tryAws(["cloudformation", "get-template", "--stack-name", TARGET.stack, "--template-stage", "Processed"]);
  if (!t.ok) { failures.push(`stack template: ${t.error}`); return null; }
  let body = t.value?.TemplateBody;
  if (typeof body === "string") { try { body = JSON.parse(body); } catch { failures.push("the stack template isn't JSON, so the environment can't be read from it"); return null; } }
  const vars = body?.Resources?.[api[0].LogicalResourceId]?.Properties?.Environment?.Variables;
  if (!vars || typeof vars !== "object") { failures.push("the stack template has no environment for the API function"); return null; }
  const flags = {};
  for (const [k, v] of Object.entries(vars).filter(([k]) => flagName(k))) {
    if (typeof v !== "string") failures.push(`template environment ${k} isn't a literal value`);
    else { malformedFeature(k, v, "template environment", failures); flags[k] = isTrue(v); }
  }
  return { flags, vars, changedBy };
}

function lambdaFlags(summary, failures, outputs, observed) {
  let variableNames = [];
  const name = functionName(outputs);
  if (!name) { failures.push("the API function was not found in the stack"); return; }
  const r = tryAws(["lambda", "get-function-configuration", "--function-name", name]);
  if (!r.ok) { failures.push(`API function configuration: ${r.error}`); return null; }
  let flags, otherVariables, flagSource = "live function environment";
  const envError = r.value.Environment?.Error;
  if (envError) {
    // The live environment can't be decrypted by this role. Only a denial falls back to the deployed template, and
    // only for a function unchanged since CloudFormation updated it; anything else fails closed.
    const code = envError.ErrorCode ?? "Error";
    const fromTemplate = /AccessDenied/.test(code) ? templateEnvironment(name, r.value, outputs, failures, summary) : null;
    if (!fromTemplate) failures.push(`API function environment unreadable: ${code}`);
    flags = fromTemplate?.flags ?? {};
    observed.env = fromTemplate?.vars;
    variableNames = Object.keys(observed.env ?? {});
    otherVariables = variableNames.filter((k) => !flagName(k)).sort();
    flagSource = fromTemplate
      ? `deployed CloudFormation template, not the live environment (the live environment is encrypted and this role is denied it: ${code}; ${fromTemplate.changedBy ? `the function's only change since CloudFormation's last update is ${fromTemplate.changedBy}` : "the function's LastModified is no later than CloudFormation's completion of its last update"})`
      : "unread";
  } else {
    const env = r.value.Environment?.Variables ?? {};
    for (const [k, v] of Object.entries(env)) if (flagName(k)) malformedFeature(k, v, "function environment", failures);
    flags = Object.fromEntries(Object.entries(env).filter(([k]) => flagName(k)).map(([k, v]) => [k, isTrue(v)]));
    observed.env = env;
    variableNames = Object.keys(env);
    otherVariables = Object.keys(env).filter((k) => !flagName(k)).sort();
  }
  flags = Object.fromEntries(Object.entries(flags).sort());
  const c = tryAws(["lambda", "get-function-concurrency", "--function-name", name]);
  summary.function = {
    state: r.value.State, lastUpdateStatus: r.value.LastUpdateStatus, lastModified: r.value.LastModified, codeSha256: r.value.CodeSha256,
    runtime: r.value.Runtime, architectures: r.value.Architectures,
    // Template-based evidence is reported as such, never as live values.
    ...(flagSource === "live function environment" ? { flags } : { liveFlags: "unread (encrypted)", deployedTemplateFlags: flags }),
    flagSource, otherVariables,
    reservedConcurrency: c.ok ? (c.value?.ReservedConcurrentExecutions ?? "unreserved") : `unread (${c.error})`,
  };
  for (const [k, v] of Object.entries(flags)) {
    if (!v || !feature(k)) continue;
    const f = k.slice(0, -"__Enabled".length);
    if (f === "PublishingCatalog") failures.push(`function environment ${k} is true`);
  }
  for (const k of variableNames.filter((k) => /^CreatorLibrary__(AllowedOwners|OpenToAll)$/.test(k))) failures.push(`function environment has ${k}: no creator allowlist or OpenToAll is allowed`);
  if (!c.ok) failures.push(`API function concurrency: ${c.error}`);
  if (r.value.State !== "Active" || r.value.LastUpdateStatus !== "Successful") failures.push(`API function is ${r.value.State}/${r.value.LastUpdateStatus}, not Active/Successful`);
  return `arn:aws:lambda:${TARGET.region}:${TARGET.account}:function:${name}`;
}

function parameters(summary, failures, observed) {
  const r = tryAws(["ssm", "get-parameters-by-path", "--path", TARGET.configPath, "--recursive"]);
  if (!r.ok) { failures.push(`parameters under ${TARGET.configPath}: ${r.error}`); return; }
  const list = r.value.Parameters ?? [];
  observed.params = list;
  const short = (n) => n.slice(TARGET.configPath.length + 1);
  // Preserve the existing grant and private bundle. Never deploy through an active reset window.
  const pilot = list.filter((p) => /^AdminPilot(?:\/|__|:|$)/i.test(short(p.Name)));
  if (pilot.length) {
    const value = (key) => pilot.find((p) => short(p.Name) === "AdminPilot/" + key && p.Type === "String")?.Value;
    const selector = value("BootstrapSubjectSha256");
    const mode = value("Mode");
    const old = /^reset-one:([a-f0-9]{64}):([a-f0-9]{64}):[a-z0-9-]{1,64}:(\d{10})$/.exec(mode);
    const expired = old && old[1] === selector && old[2] !== selector && Number(old[3]) * 1000 <= Date.now();
    const steady = pilot.length === 2 || (pilot.length === 3 &&
      (mode === "read-only" || mode === "test-users:" + selector || expired));
    if (!steady || !/^[a-f0-9]{64}$/.test(selector) || value("Enabled") !== "true")
      failures.push("AdminPilot parameter override is not a known steady dev configuration");
  }
  summary.parameters = {
    flags: Object.fromEntries(list.filter((p) => flagName(p.Name) && (p.Type ?? "String") === "String").map((p) => [short(p.Name), isTrue(p.Value)]).sort()),
    creatorAllowlistEntries: list.filter((p) => /AllowedOwners/.test(p.Name)).reduce((n, p) => n + String(p.Value).split(",").filter((s) => s.trim()).length, 0),
    others: list.filter((p) => !flagName(p.Name) && !/AllowedOwners/.test(p.Name)).map((p) => short(p.Name)).sort(),
  };
  for (const [k, v] of Object.entries(summary.parameters.flags)) if (v && feature(k) && !EXPECTED_ON.includes(k.split("/")[0])) failures.push(`parameter ${k} is true`);
  for (const f of EXPECTED_ON) {
    const p = list.find((x) => x.Name === `${TARGET.configPath}/${f}/Enabled`);
    if (!p || (p.Type ?? "String") !== "String" || p.Value !== "true") failures.push(`parameter ${f}/Enabled is ${p ? "invalid" : "absent"}, expected exactly "true" after the cutover`);
  }
  for (const p of list) if (flagName(p.Name) && (p.Type ?? "String") === "String") malformedFeature(short(p.Name), p.Value, "parameter", failures);
  for (const p of list) {
    const name = short(p.Name);
    if (name !== "CreatorLibrary/AllowedOwners" && MEDIA_SSM_ABSENT.includes(name.split("/")[0]) && /^[^/]+\/(Enabled|AllowedOwners|OpenToAll)$/.test(name))
      failures.push(`parameter ${name} exists: the media flags are set only by the reviewed template, so it must be absent`);
  }
  // A SecureString (or StringList) flag reads back as ciphertext or a list without decryption (the lookup role denies
  // kms:Decrypt), so its value can't be judged: report the type and fail closed (#153 8140715504 a).
  const unreadable = list.filter((p) => flagName(p.Name) && (p.Type ?? "String") !== "String");
  if (unreadable.length) summary.parameters.unreadableFlags = Object.fromEntries(unreadable.map((p) => [short(p.Name), p.Type]).sort());
  for (const p of unreadable) failures.push(`parameter ${short(p.Name)} is a ${p.Type}, so its value can't be read; a flag must be a String`);
}

async function smoke(summary, failures) {
  const base = process.env.KS_VERIFY_SITE ?? TARGET.site;
  const get = async (path) => {
    try { const r = await fetch(base + path, { redirect: "manual" }); return { status: r.status, body: r.status === 200 ? await r.text() : "" }; }
    catch { return { status: "unreachable", body: "" }; }
  };
  const worlds = await get("/api/worlds");
  let count = null;
  try { const j = JSON.parse(worlds.body); count = Array.isArray(j) ? j.length : Array.isArray(j?.worlds) ? j.worlds.length : null; } catch { /* reported as null */ }
  const devSession = await get("/api/auth/dev-session");
  summary.smoke = { worlds: worlds.status, worldCount: count, devSessionSignedOut: devSession.status };
  if (worlds.status !== 200) failures.push(`GET /api/worlds answered ${worlds.status}`);
  if (devSession.status === 200) failures.push("GET /api/auth/dev-session answered 200");
}

/**
 * After stage 1 each new flag must be present and explicit in the function's configuration (#153 8155371166): true
 * exactly for TEMPLATE_ON (#155 Stage B), false for every other.
 */
function explicitFlags(summary, failures) {
  const flags = summary.function?.flags ?? summary.function?.deployedTemplateFlags;
  if (!flags) return; // the function's configuration wasn't read: already a failure
  const where = summary.function.flags ? "function environment" : "deployed template";
  summary.expectedTemplateOn = TEMPLATE_ON;
  for (const f of FEATURE_FLAGS) {
    const want = TEMPLATE_ON.includes(f), v = flags[`${f}__Enabled`];
    if (v !== want) failures.push(`${where} ${f}__Enabled is ${v === true ? "true" : v === false ? "false" : "absent"}, not explicitly ${want}`);
  }
}

function outputsCheck(summary, failures, outputs) {
  const missing = STAGE1_OUTPUTS.filter((k) => !outputs[k]);
  summary.stage1Outputs = { missing };
  if (missing.length) failures.push(`stage 1 outputs missing: ${missing.join(", ")}`);
}

/** The simulations: each case is a principal, an action, a resource and (for prefix-scoped lists) an s3:prefix. */
export function simulationCases(outputs, stackId) {
  const a = TARGET.account, region = TARGET.region, flag = (n) => `arn:aws:ssm:${region}:${a}:parameter${TARGET.configPath}/${n}/Enabled`;
  const s3 = (bucket, key) => key === undefined ? `arn:aws:s3:::${bucket}` : `arn:aws:s3:::${bucket}/${key}`;
  const table = `arn:aws:dynamodb:${region}:${a}:table/${outputs.CatalogTableName}`;
  const fn = `arn:aws:lambda:${region}:${a}:function:${outputs.FunctionName}`;
  const queue = `arn:aws:sqs:${region}:${a}:${String(outputs.WorkerQueueUrl ?? "").split("/").pop()}`;
  const op = outputs.CutoverOperatorRoleArn, rel = outputs.CuratedReleaseRoleArn;
  const data = TARGET.dataBucket, chunks = outputs.ChunksBucketName, bodies = outputs.CatalogBodiesBucketName, backup = outputs.CutoverBackupBucketName, media = outputs.MediaBucketName;
  const legacy = ["user-games/games/users/", "game-assets/stacks/users/", "game-assets/characters/users/", "game-assets/particle-effects/users/", "user-preferences/preferences/users/", "worlds/"];
  const allow = (role, action, resource, prefix) => ({ role, action, resource, prefix, expect: "allowed" });
  const deny = (role, action, resource, prefix) => ({ role, action, resource, prefix, expect: "denied" });
  return [
    // The cutover runner's calls (check-creator-plan.mjs lists the same 35 offline).
    allow("operator", "cloudformation:DescribeStacks", stackId),
    ...legacy.flatMap((p) => [allow("operator", "s3:ListBucket", s3(data), `${p}probe`), allow("operator", "s3:GetObject", s3(data, `${p}probe`))]),
    allow("operator", "s3:ListBucket", s3(chunks), "chunks/probe"), allow("operator", "s3:GetObject", s3(chunks, "chunks/probe")),
    ...["GetItem", "Query", "Scan", "PutItem", "ConditionCheckItem"].map((x) => allow("operator", `dynamodb:${x}`, table)),
    allow("operator", "s3:GetObject", s3(bodies, "private/revisions/probe")), allow("operator", "s3:PutObject", s3(bodies, "private/revisions/probe")),
    allow("operator", "s3:ListBucket", s3(backup), "cutover/probe"), allow("operator", "s3:GetObject", s3(backup, "cutover/probe")), allow("operator", "s3:PutObject", s3(backup, "cutover/probe")),
    ...["GetFunctionConcurrency", "PutFunctionConcurrency", "DeleteFunctionConcurrency", "GetFunctionConfiguration", "UpdateFunctionConfiguration"].map((x) => allow("operator", `lambda:${x}`, fn)),
    allow("operator", "ssm:GetParameter", flag("PublishingCatalog")), allow("operator", "ssm:PutParameter", flag("PublishingCatalog")),
    allow("operator", "ssm:GetParameter", flag("CuratedMedia")), allow("operator", "ssm:GetParameter", flag("CreatorLibrary")),
    allow("operator", "sqs:GetQueueAttributes", queue),
    // What the operator must not do.
    deny("operator", "s3:DeleteObject", s3(data, "worlds/probe")), deny("operator", "s3:PutObject", s3(data, "worlds/probe")),
    deny("operator", "s3:DeleteObjectVersion", s3(backup, "cutover/probe")), deny("operator", "dynamodb:DeleteItem", table),
    deny("operator", "ssm:DeleteParameter", flag("PublishingCatalog")), deny("operator", "ssm:PutParameter", flag("CreatorLibrary")),
    deny("operator", "s3:GetObject", s3(media, "curated/v1/probe")), deny("operator", "s3:PutObject", s3(TARGET.prodDataBucket, "worlds/probe")),
    deny("operator", "ssm:PutParameter", `arn:aws:ssm:${region}:${a}:parameter/kingdom-stack/prod/config/PublishingCatalog/Enabled`),
    // The curated release role: list, read and create under curated/v1/ only.
    allow("release", "s3:ListBucket", s3(media), "curated/v1/probe"), allow("release", "s3:GetObject", s3(media, "curated/v1/probe")), allow("release", "s3:PutObject", s3(media, "curated/v1/probe")),
    deny("release", "s3:DeleteObject", s3(media, "curated/v1/probe")), deny("release", "s3:PutObject", s3(media, "image-library/probe")),
    deny("release", "s3:PutObject", s3(media, "quarantine/probe")), deny("release", "s3:GetObject", s3(data, "worlds/probe")),
    // The stage 2 workflow's read-only plan role: the plan's and the dry run's reads, and nothing else.
    allow("plan", "cloudformation:DescribeStacks", stackId), allow("plan", "s3:ListBucket", s3(data), "worlds/probe"), allow("plan", "s3:GetObject", s3(data, "worlds/probe")),
    allow("plan", "s3:ListBucket", s3(backup), "cutover/probe"), allow("plan", "s3:GetObject", s3(backup, "cutover/journal.json")), allow("plan", "dynamodb:GetItem", table),
    allow("plan", "lambda:GetFunctionConcurrency", fn), allow("plan", "ssm:GetParameter", flag("PublishingCatalog")), allow("plan", "sqs:GetQueueAttributes", queue),
    allow("plan", "s3:ListBucket", s3(media), "curated/v1/probe"), allow("plan", "s3:GetObject", s3(media, "curated/v1/probe")),
    deny("plan", "s3:PutObject", s3(backup, "cutover/journal.json")), deny("plan", "s3:PutObject", s3(media, "curated/v1/probe")), deny("plan", "s3:PutObject", s3(bodies, "private/revisions/probe")),
    deny("plan", "dynamodb:PutItem", table), deny("plan", "ssm:PutParameter", flag("PublishingCatalog")), deny("plan", "lambda:PutFunctionConcurrency", fn),
    deny("plan", "lambda:UpdateFunctionConfiguration", fn), deny("plan", "s3:GetObject", s3(media, "image-library/probe")), deny("plan", "s3:ListBucket", s3(media), "image-library/probe"),
    deny("plan", "s3:DeleteObject", s3(data, "worlds/probe")), deny("plan", "sts:AssumeRole", op),
    // The stage 2 workflow's release role: create under curated/v1/ only.
    allow("ci-release", "s3:ListBucket", s3(media), "curated/v1/probe"), allow("ci-release", "s3:GetObject", s3(media, "curated/v1/probe")), allow("ci-release", "s3:PutObject", s3(media, "curated/v1/probe")),
    allow("ci-release", "cloudformation:DescribeStacks", stackId),
    deny("ci-release", "s3:DeleteObject", s3(media, "curated/v1/probe")), deny("ci-release", "s3:PutObject", s3(media, "image-library/probe")),
    deny("ci-release", "s3:GetObject", s3(data, "worlds/probe")), deny("ci-release", "ssm:PutParameter", flag("CuratedMedia")), deny("ci-release", "s3:PutObject", s3(backup, "cutover/probe")),
  ].flatMap((c) => (c.role === "operator" ? [c, { ...c, role: "stage3" }] : [c]))
    .map((c) => ({ ...c, roleArn: { operator: op, release: rel, plan: outputs.Stage2PlanRoleArn, "ci-release": outputs.Stage2ReleaseRoleArn, stage3: outputs.Stage3CutoverRoleArn }[c.role] }));
}

/** Whether a bucket policy statement denies, to everyone, a curated/ PUT that carries no If-None-Match. */
export function createOnlyDeny(statement, bucket) {
  const list = (v) => (Array.isArray(v) ? v : v === undefined ? [] : [v]);
  const everyone = statement.Principal === "*" || list(statement.Principal?.AWS).includes("*");
  const nullKey = Object.entries(statement.Condition?.Null ?? {}).find(([k]) => k.toLowerCase() === "s3:if-none-match")?.[1];
  return statement.Effect === "Deny" && everyone && list(statement.Action).some((a) => a === "s3:PutObject" || a === "s3:*")
    && list(statement.Resource).some((r) => r === `arn:aws:s3:::${bucket}/curated/*` || r === `arn:aws:s3:::${bucket}/*`)
    && String(nullKey) === "true" && Object.keys(statement.Condition ?? {}).length === 1;
}

/**
 * The published curated release, read only, as the lookup role (#153 8165097624): the bucket policy's create-only deny,
 * the objects under the prefix (and that no probe object exists), the catalog's SHA-256, and the IAM simulator's
 * decisions for the release role with and without If-None-Match, given that bucket policy. The simulator evaluates
 * policies against the context it is given; it is not a live request and doesn't prove S3's own enforcement.
 */
function curated(summary, failures, outputs) {
  const bucket = outputs.MediaBucketName, role = outputs.Stage2ReleaseRoleArn;
  if (!bucket || !role) { failures.push("curated: the media bucket or the release role isn't deployed"); return; }
  const out = (summary.curated = {});
  const p = tryAws(["s3api", "get-bucket-policy", "--bucket", bucket]);
  let policy = null;
  if (!p.ok) failures.push(`curated: bucket policy: ${p.error}`);
  else {
    try { policy = JSON.parse(p.value.Policy); } catch { failures.push("curated: the bucket policy isn't JSON"); }
    const denies = (policy?.Statement ?? []).filter((s) => createOnlyDeny(s, bucket));
    out.createOnlyDeny = denies.length === 1 ? { sid: denies[0].Sid ?? "(no sid)", action: denies[0].Action, resource: denies[0].Resource, condition: denies[0].Condition } : `${denies.length} matching statements`;
    if (denies.length !== 1) failures.push(`curated: the bucket policy has ${denies.length} create-only deny statements, expected exactly 1`);
  }
  const keys = [];
  let token;
  do {
    const r = tryAws(["s3api", "list-objects-v2", "--bucket", bucket, "--prefix", CURATED.prefix, ...(token ? ["--starting-token", token] : [])]);
    if (!r.ok) { failures.push(`curated: list ${CURATED.prefix}: ${r.error}`); break; }
    keys.push(...(r.value?.Contents ?? []).map((o) => o.Key));
    token = r.value?.NextToken;
  } while (token);
  out.objects = keys.length;
  out.probeObjectPresent = keys.includes(CURATED.probeKey);
  if (keys.length !== CURATED.objects) failures.push(`curated: ${keys.length} objects under ${CURATED.prefix}, expected ${CURATED.objects}`);
  if (out.probeObjectPresent) failures.push(`curated: ${CURATED.probeKey} exists (the create-only probe was written)`);
  const dir = mkdtempSync(join(tmpdir(), "ks-curated-"));
  try {
    const file = join(dir, "catalog.json");
    const g = tryAws(["s3api", "get-object", "--bucket", bucket, "--key", CURATED.catalogKey, file]);
    if (!g.ok) failures.push(`curated: catalog: ${g.error}`);
    else {
      out.catalogSha256 = createHash("sha256").update(readFileSync(file)).digest("hex");
      if (out.catalogSha256 !== CURATED.catalogSha256) failures.push(`curated: the catalog's SHA-256 ${out.catalogSha256} isn't the pinned ${CURATED.catalogSha256}`);
    }
  } finally { rmSync(dir, { recursive: true, force: true }); }
  if (policy) {
    const decide = (context) => {
      const input = { PolicySourceArn: role, ActionNames: ["s3:PutObject"], ResourceArns: [`arn:aws:s3:::${bucket}/${CURATED.prefix}probe`], ResourcePolicy: JSON.stringify(policy),
        // S3 ARNs carry no account: the bucket and its policy belong to the dev account.
        ResourceOwner: `arn:aws:iam::${TARGET.account}:root`, ContextEntries: context };
      const r = tryAws(["iam", "simulate-principal-policy", "--cli-input-json", JSON.stringify(input)]);
      return r.ok ? r.value.EvaluationResults[0].EvalDecision : `error ${r.error}`;
    };
    out.simulated = {
      withoutIfNoneMatch: decide([]),
      withIfNoneMatch: decide([{ ContextKeyName: "s3:if-none-match", ContextKeyValues: ["*"], ContextKeyType: "string" }]),
      note: "IAM policy simulator with the bucket policy as the resource policy; not a live S3 request",
    };
    // The simulator may refuse this input (with a resource policy it wants an IAM user as the caller, and this is a
    // role): a refusal is recorded as a limitation, not evidence either way. A decision that contradicts the policy fails.
    const unsupported = [out.simulated.withoutIfNoneMatch, out.simulated.withIfNoneMatch].some((d) => d.startsWith("error "));
    if (unsupported) out.simulated.note += "; the simulator refused the input, so there is no simulated decision (limitation, not a pass)";
    if (!unsupported && out.simulated.withoutIfNoneMatch !== "explicitDeny") failures.push(`curated: simulated PUT without If-None-Match: ${out.simulated.withoutIfNoneMatch}, expected explicitDeny`);
    if (!unsupported && out.simulated.withIfNoneMatch !== "allowed") failures.push(`curated: simulated create-only PUT: ${out.simulated.withIfNoneMatch}, expected allowed`);
  }
}

/** The trust boundary the checks rely on: the lookup role reads and can't write, the deploy role can't act directly. */
export function safeguardCases(fnArn, stackId) {
  const a = TARGET.account, region = TARGET.region;
  const lookup = `arn:aws:iam::${a}:role/${TARGET.lookupRole}`, deploy = `arn:aws:iam::${a}:role/${TARGET.deployRole}`;
  const flag = `arn:aws:ssm:${region}:${a}:parameter${TARGET.configPath}/PublishingCatalog/Enabled`;
  const data = `arn:aws:s3:::${TARGET.dataBucket}/worlds/probe`;
  const allow = (roleArn, role, action, resource) => ({ roleArn, role, action, resource, expect: "allowed" });
  const deny = (roleArn, role, action, resource) => ({ roleArn, role, action, resource, expect: "denied" });
  return [
    // Every read the checks make.
    allow(lookup, "lookup", "cloudformation:DescribeStacks", stackId), allow(lookup, "lookup", "cloudformation:DescribeStackResources", stackId), allow(lookup, "lookup", "cloudformation:GetTemplate", stackId),
    allow(lookup, "lookup", "lambda:GetFunctionConfiguration", fnArn), allow(lookup, "lookup", "lambda:GetFunctionConcurrency", fnArn),
    allow(lookup, "lookup", "ssm:GetParametersByPath", `arn:aws:ssm:${region}:${a}:parameter${TARGET.configPath}`),
    allow(lookup, "lookup", "iam:SimulatePrincipalPolicy", lookup),
    // No write, decrypt or role change.
    deny(lookup, "lookup", "cloudformation:UpdateStack", stackId), deny(lookup, "lookup", "cloudformation:DeleteStack", stackId),
    deny(lookup, "lookup", "lambda:UpdateFunctionConfiguration", fnArn), deny(lookup, "lookup", "lambda:PutFunctionConcurrency", fnArn),
    deny(lookup, "lookup", "ssm:PutParameter", flag), deny(lookup, "lookup", "s3:PutObject", data), deny(lookup, "lookup", "s3:DeleteObject", data),
    deny(lookup, "lookup", "kms:Decrypt", `arn:aws:kms:${region}:${a}:key/probe`), deny(lookup, "lookup", "iam:PutRolePolicy", deploy),
    deny(lookup, "lookup", "sts:AssumeRole", deploy),
    // The deploy role only reaches the CDK roles; it can't write anything itself.
    allow(deploy, "deploy", "sts:AssumeRole", lookup),
    deny(deploy, "deploy", "s3:PutObject", data), deny(deploy, "deploy", "ssm:PutParameter", flag), deny(deploy, "deploy", "lambda:UpdateFunctionConfiguration", fnArn),
    deny(deploy, "deploy", "iam:CreateRole", `arn:aws:iam::${a}:role/probe`),
  ];
}

/** Simulates each case; a simulation that can't be made counts as wrong (fail closed). */
function simulate(cases) {
  const wrong = [];
  for (const c of cases) {
    const input = { PolicySourceArn: c.roleArn, ActionNames: [c.action], ResourceArns: [c.resource] };
    if (c.prefix) input.ContextEntries = [{ ContextKeyName: "s3:prefix", ContextKeyValues: [c.prefix], ContextKeyType: "string" }];
    const r = tryAws(["iam", "simulate-principal-policy", "--cli-input-json", JSON.stringify(input)]);
    const decision = r.ok ? r.value.EvaluationResults[0].EvalDecision : `error ${r.error}`;
    const got = decision === "allowed" ? "allowed" : /Deny$/.test(decision) ? "denied" : decision;
    if (got !== c.expect) wrong.push(`${c.role} ${c.action} on ${c.resource.replace(/^arn:aws:[a-z0-9]+:[a-z0-9-]*:\d*:/, "")}${c.prefix ? ` (${c.prefix})` : ""}: ${got}, expected ${c.expect}`);
  }
  return wrong;
}

function safeguards(summary, failures, fnArn, stackId) {
  if (!fnArn) { failures.push("safeguards: the API function is unknown, so they can't be checked"); summary.safeguards = { ran: false }; return; }
  const cases = safeguardCases(fnArn, stackId);
  const wrong = simulate(cases);
  summary.safeguards = { ran: true, cases: cases.length, wrong };
  failures.push(...wrong.map((w) => `safeguards: ${w}`));
}

function iam(summary, failures, outputs, stackId) {
  if (!outputs.CutoverOperatorRoleArn || !outputs.CuratedReleaseRoleArn || !outputs.Stage2PlanRoleArn || !outputs.Stage2ReleaseRoleArn || !outputs.Stage3CutoverRoleArn) { failures.push("iam: the operator, release, stage 2 and stage 3 roles are not all deployed"); summary.iam = { ran: false }; return; }
  const cases = simulationCases(outputs, stackId);
  const wrong = simulate(cases);
  summary.iam = { ran: true, cases: cases.length, allowedExpected: cases.filter((c) => c.expect === "allowed").length, deniedExpected: cases.filter((c) => c.expect === "denied").length, wrong };
  failures.push(...wrong.map((w) => `iam: ${w}`));
}

export async function run(check) {
  const summary = { check, target: { account: TARGET.account, region: TARGET.region, stack: TARGET.stack } }, failures = [];
  // A postflight after a deploy step that didn't succeed is a state report, never a success (#153 8150747671).
  const deployOutcome = process.env.KS_VERIFY_DEPLOY_OUTCOME;
  if (deployOutcome !== undefined) {
    summary.deployOutcome = deployOutcome || "unknown";
    if (deployOutcome !== "success") failures.push(`the deploy step's outcome is ${summary.deployOutcome}: this is a state report after a failed or partial deploy, not a success`);
  }
  identity(summary, failures);
  if (summary.caller?.account === TARGET.account && summary.caller.role === TARGET.lookupRole) {
    const s = stack(summary, failures);
    if (s) {
      let fnArn = null;
      if (["baseline", "flags-outputs", "preflight", "postflight"].includes(check)) {
        // Raw inputs never reach either output format.
        const observed = {};
        fnArn = lambdaFlags(summary, failures, s.outputs, observed);
        parameters(summary, failures, observed);
        const pin = process.env.KS_STAGE_B_PAIR_PIN;
        summary.creatorPhase = stageBPhase(check, pin);
        if (!stageBReady(summary.creatorPhase, observed.env, observed.params, pin))
          failures.push("Stage B: unexpected flags, owner list or independent pair pin");
      }
      if (["preflight", "postflight"].includes(check)) safeguards(summary, failures, fnArn, s.id);
      if (["baseline", "preflight", "postflight"].includes(check)) await smoke(summary, failures);
      if (["flags-outputs", "postflight"].includes(check)) outputsCheck(summary, failures, s.outputs);
      if (["baseline", "flags-outputs", "postflight"].includes(check)) explicitFlags(summary, failures);
      if (["iam", "postflight"].includes(check)) iam(summary, failures, s.outputs, s.id);
      if (check === "curated") curated(summary, failures, s.outputs);
    }
  }
  summary.result = failures.length ? "FAIL" : "PASS";
  summary.failures = failures;
  return summary;
}

function markdown(s) {
  const deploy = s.deployOutcome === undefined ? "" : ` (deploy step: ${s.deployOutcome})`;
  const lines = [`### Dev verification: ${s.check}: ${s.result}${deploy}`, "", "```json", JSON.stringify(s, null, 2), "```"];
  return lines.join("\n") + "\n";
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const check = process.argv[2];
  if (!CHECKS.includes(check) || process.argv.length !== 3) { console.error(`usage: dev-verify.mjs <${CHECKS.join("|")}>`); process.exit(2); }
  const summary = await run(check);
  console.log(JSON.stringify(summary, null, 2));
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, markdown(summary));
  process.exit(summary.result === "PASS" ? 0 : 1);
}
