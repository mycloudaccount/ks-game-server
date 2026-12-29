// Offline proof of dev-verify.mjs (no AWS, no network beyond 127.0.0.1): a fake AWS CLI answers from fixtures and
// logs every call, and a local server stands in for the dev site.
// Run: node infra/aws/verify/dev-verify.test.mjs
import { spawn, spawnSync } from "node:child_process";
import "./stage-b-readiness.test.mjs";
import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { createOnlyDeny, CURATED, recycleEvidence, safeguardCases, simulationCases, TARGET, STAGE1_OUTPUTS, TEMPLATE_ON, PREFLIGHT_EITHER } from "./dev-verify.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const script = join(here, "dev-verify.mjs"), shim = join(here, "dev-verify-shim.mjs");
const dir = mkdtempSync(join(tmpdir(), "dev-verify-"));
let passed = 0;
const check = (ok, text) => { if (!ok) { console.error(`FAIL dev-verify: ${text}`); process.exit(1); } console.log(`PASS dev-verify ${++passed}: ${text}`); };

const SECRET = "s3cr3t-value-never-printed", SCOPE = "test-scope-key-private";
const stackId = `arn:aws:cloudformation:us-east-1:${TARGET.account}:stack/${TARGET.stack}/guid`;
const stage1 = {
  ChunksBucketName: "chunks-b", CatalogTableName: "catalog-t", CatalogBodiesBucketName: "bodies-b", CutoverBackupBucketName: "backup-b",
  CutoverOperatorRoleArn: `arn:aws:iam::${TARGET.account}:role/operator`, CuratedReleaseRoleArn: `arn:aws:iam::${TARGET.account}:role/release`,
  FunctionName: "api-fn", WorkerQueueUrl: `https://sqs.us-east-1.amazonaws.com/${TARGET.account}/worker-q`, MediaBucketName: "media-b",
  Stage2PlanRoleArn: `arn:aws:iam::${TARGET.account}:role/stage2-plan`, Stage2ReleaseRoleArn: `arn:aws:iam::${TARGET.account}:role/stage2-release`,
  Stage3CutoverRoleArn: `arn:aws:iam::${TARGET.account}:role/stage3-cutover`,
};
const fnArn = `arn:aws:lambda:us-east-1:${TARGET.account}:function:api-fn`;
const OFF = { PublishingCatalog__Enabled: "false", CuratedMedia__Enabled: "false", CreatorLibrary__Enabled: "false" };
// #155 Stage A: the committed expectation (TEMPLATE_ON: the curated release on by the template literal "true" after
// activation, [] after the flag-off rollback); everything else "false". CURATED_ON is the activated state itself.
const ON = { ...OFF, ...Object.fromEntries(TEMPLATE_ON.map((f) => [`${f}__Enabled`, "true"])) };
const CURATED_ON = { ...OFF, CuratedMedia__Enabled: "true" };
const fixture = ({ account = TARGET.account, role = TARGET.lookupRole, outputs = { WebBucketName: "web", DistributionId: "D1" }, env = {}, params = [["PublishingCatalog/Enabled", "true"]], deny = [], flip, fn = {}, template, resourceUpdated = "2026-12-23T16:01:30.000Z" } = {}) => {
  const simulate = {};
  for (const c of safeguardCases(fnArn, stackId)) simulate[`${c.roleArn} ${c.action} ${c.resource}`] = c.expect === "allowed" ? "allowed" : "implicitDeny";
  if (outputs.CutoverOperatorRoleArn) for (const c of simulationCases(outputs, stackId)) simulate[`${c.roleArn} ${c.action} ${c.resource}${c.prefix ? ` ${c.prefix}` : ""}`] = c.expect === "allowed" ? "allowed" : "implicitDeny";
  if (flip) simulate[flip] = simulate[flip] === "allowed" ? "explicitDeny" : "allowed";
  return {
    deny, simulate,
    answers: {
      "sts get-caller-identity": { Account: account, Arn: `arn:aws:sts::${account}:assumed-role/${role}/GitHubActions`, UserId: "AROA:x" },
      "cloudformation describe-stacks": { Stacks: [{ StackName: TARGET.stack, StackId: stackId, StackStatus: "UPDATE_COMPLETE", LastUpdatedTime: "2026-12-23T16:00:00Z", Outputs: Object.entries(outputs).map(([OutputKey, OutputValue]) => ({ OutputKey, OutputValue })) }] },
      "cloudformation describe-stack-resources": { StackResources: [{ LogicalResourceId: "Api1A2B3C4D", ResourceType: "AWS::Lambda::Function", PhysicalResourceId: "api-fn", Timestamp: resourceUpdated }] },
      ...(template === undefined ? {} : { "cloudformation get-template": { TemplateBody: template } }),
      "lambda get-function-configuration": { State: "Active", LastUpdateStatus: "Successful", LastModified: "2026-12-23T16:00:00.000+0000", CodeSha256: "abc=", Runtime: "dotnet10", Architectures: ["arm64"],
        Environment: { Variables: { Cognito__ClientSecret: SECRET, Identity__Mode: "Cognito", ...env } }, ...fn },
      "lambda get-function-concurrency": {},
      "ssm get-parameters-by-path": { Parameters: params.map(([n, v, Type = "String"]) => ({ Name: `${TARGET.configPath}/${n}`, Value: v, Type })) },
    },
  };
};

const site = { worlds: 200, devSession: 404 };
const server = createServer((req, res) => {
  if (req.url === "/api/worlds") { res.writeHead(site.worlds, { "content-type": "application/json" }); res.end(JSON.stringify([{ id: "a" }, { id: "b" }])); }
  else if (req.url === "/api/auth/dev-session") { res.writeHead(site.devSession); res.end(site.devSession === 200 ? `{"token":"${SECRET}"}` : ""); }
  else { res.writeHead(404); res.end(); }
});
await new Promise((r) => server.listen(0, "127.0.0.1", r));
const siteBase = `http://127.0.0.1:${server.address().port}`;

let n = 0;
async function verify(checkName, fx, extraEnv = {}) {
  const fxPath = join(dir, `fx-${++n}.json`), log = join(dir, `log-${n}.txt`);
  writeFileSync(fxPath, JSON.stringify(fx)); writeFileSync(log, "");
  // Asynchronous, so the local site keeps answering while the check runs.
  const r = await new Promise((resolve) => {
    const p = spawn(process.execPath, [script, checkName], { env: { ...process.env, KS_VERIFY_AWS_SHIM: shim, KS_VERIFY_FIXTURE: fxPath, KS_VERIFY_LOG: log, KS_VERIFY_SITE: siteBase, GITHUB_STEP_SUMMARY: "", ...extraEnv } });
    let out = "", err = ""; p.stdout.on("data", (d) => (out += d)); p.stderr.on("data", (d) => (err += d));
    p.on("close", (code) => resolve({ code, out, err }));
  });
  const calls = readFileSync(log, "utf8").trim().split("\n").filter(Boolean).map((l) => JSON.parse(l));
  let summary = null; try { summary = JSON.parse(r.out); } catch { /* usage errors print nothing */ }
  return { ...r, calls, summary };
}

const READ_ONLY = /^(sts get-caller-identity|cloudformation describe-stacks|cloudformation describe-stack-resources|cloudformation get-template|s3api get-bucket-policy|s3api list-objects-v2|s3api get-object|lambda get-function-configuration|lambda get-function-concurrency|ssm get-parameters-by-path|iam simulate-principal-policy)$/;
const allCalls = [];
const fixedTarget = (calls) => calls.every((a) => {
  const v = (flag) => a[a.indexOf(flag) + 1];
  return a.at(-4) === "--region" && a.at(-3) === TARGET.region && (!a.includes("--stack-name") || v("--stack-name") === TARGET.stack) && (!a.includes("--path") || v("--path") === TARGET.configPath);
});

// 1. Preflight against today's dev stack shape: no stage 1 outputs, no flags anywhere.
let r = await verify("preflight", fixture({ env: { Other__Enabled: "true" } }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.result === "PASS" && r.summary.caller.role.startsWith("cdk-hnb659fds-lookup-role") && r.summary.function.flags.Other__Enabled === true && r.summary.smoke.worlds === 200 && r.summary.smoke.worldCount === 2 && r.summary.smoke.devSessionSignedOut === 404,
  `preflight on the current stack shape passes: caller, stack, function, parameters and smoke reported; an unrelated Enabled flag is reported (true), not judged (${r.code})`);
check(!r.out.includes(SECRET) && r.summary.function.otherVariables.includes("Cognito__ClientSecret"), "an environment variable's value is never printed, only its name");

// 2. Flags: any true flag in the function environment or in SSM fails; false ones are reported as false.
r = await verify("preflight", fixture({ env: { PublishingCatalog__Enabled: "false", CreatorLibrary__Enabled: "TRUE" }, params: [["CuratedMedia/Enabled", "false"], ["CreatorLibrary/AllowedOwners", SCOPE]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.includes("CreatorLibrary__Enabled is true")) && r.summary.function.flags.PublishingCatalog__Enabled === false && r.summary.parameters.flags["CuratedMedia/Enabled"] === false,
  "a true flag in the function environment fails the check; false flags read as false");
check(!r.out.includes(SCOPE) && r.summary.parameters.creatorAllowlistEntries === 1, "the creator allowlist is reported as a count, never its scope keys");
r = await verify("flags-outputs", fixture({ outputs: stage1, params: [["PublishingCatalog/Enabled", "true"], ["CuratedMedia/Enabled", "true"]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.includes("parameter CuratedMedia/Enabled is true")) && !r.summary.failures.some((f) => f.includes("parameter PublishingCatalog")), "a media flag true in SSM fails the check; the catalog flag true is the expected post-cutover state");

const CIPHER = "AQICAHciphertextNeverPrinted";
r = await verify("preflight", fixture({ params: [["CreatorLibrary/Enabled", CIPHER, "SecureString"], ["CuratedMedia/Enabled", "false"]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.parameters.unreadableFlags["CreatorLibrary/Enabled"] === "SecureString" && r.summary.failures.some((f) => f.includes("CreatorLibrary/Enabled is a SecureString")) && !("CreatorLibrary/Enabled" in r.summary.parameters.flags) && !r.out.includes(CIPHER),
  "a flag stored as a SecureString (unreadable without kms:Decrypt) fails closed with its type reported, never read as false, and its ciphertext is never printed");

// 3. Outputs: after stage 1 every new output must be there.
r = await verify("flags-outputs", fixture({ outputs: stage1, env: ON }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.stage1Outputs.missing.length === 0 && r.summary.expectedTemplateOn.join() === TEMPLATE_ON.join(), `flags-outputs passes with all ${STAGE1_OUTPUTS.length} stage 1 outputs and every flag explicitly as committed (on: ${TEMPLATE_ON.join(", ") || "none"})`);
const { MediaBucketName, ...withoutMedia } = stage1;
r = await verify("flags-outputs", fixture({ outputs: withoutMedia }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.stage1Outputs.missing.join() === "MediaBucketName", "a missing stage 1 output fails flags-outputs and is named");

// 4. IAM: every expected allow and deny, and one wrong decision fails by name.
r = await verify("iam", fixture({ outputs: stage1 }));
allCalls.push(...r.calls);
const cases = simulationCases(stage1, stackId);
const by = (role, expect) => cases.filter((c) => c.role === role && c.expect === expect).length;
check(r.code === 0 && r.summary.iam.cases === cases.length && by("operator", "allowed") === 35 && by("release", "allowed") === 3 && by("plan", "allowed") === 11 && by("ci-release", "allowed") === 4
  && by("plan", "denied") === 11 && by("ci-release", "denied") === 5 && by("stage3", "allowed") === 35 && by("stage3", "denied") === by("operator", "denied") && cases.every((c) => c.roleArn),
  `iam simulates ${cases.length} decisions: the operator's 35 runner calls, the human release role's 3, the stage 2 plan role's 11 reads and the stage 2 release role's 4 allowed; the plan role's 11 writes, image-library and role-chaining cases, the release role's 5 out-of-scope cases and the human roles' deletes, media, prod and out-of-prefix cases denied`);
const flipped = cases.find((c) => c.role === "operator" && c.action === "s3:GetObject" && c.resource.includes("media-b"));
r = await verify("iam", fixture({ outputs: stage1, flip: `${flipped.roleArn} ${flipped.action} ${flipped.resource}` }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.iam.wrong.length === 1 && r.summary.iam.wrong[0].includes("operator s3:GetObject") && r.summary.iam.wrong[0].includes("allowed, expected denied"), "an operator allowed into the media bucket fails iam, named");
r = await verify("iam", fixture());
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.iam.ran === false, "iam before stage 1 reports that the roles aren't deployed (no simulation)");

// 5. Postflight: everything together.
r = await verify("postflight", fixture({ outputs: stage1, env: ON }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.result === "PASS" && r.summary.iam.ran && r.summary.stage1Outputs.missing.length === 0 && r.summary.smoke.worlds === 200, "postflight passes: outputs, Stage A flags (curated on, the rest off), IAM, smoke");
site.devSession = 200;
r = await verify("postflight", fixture({ outputs: stage1 }));
site.devSession = 404;
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("GET /api/auth/dev-session answered 200") && !r.out.includes(SECRET), "a dev-session answering 200 fails, and its body is never printed");

// 6. Wrong account or a denied read: fails closed, the error code only, no further calls.
r = await verify("postflight", fixture({ account: "911167899811", outputs: stage1 }));
allCalls.push(...r.calls);
check(r.code === 1 && r.calls.length === 1 && r.summary.failures[0].includes("not 897154406373"), "a session in another account fails before any stack call");
r = await verify("baseline", fixture({ deny: ["lambda get-function-configuration"] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("API function configuration: AccessDenied") && !r.out.includes("111111111111"), "a denied read fails with its error code only (the message, with its ARNs, is dropped)");

// 7. Identity and safeguards (#153 8150747671): only the lookup role, its boundary and the deploy role's simulated
// before anything else is judged, and any check that can't be made fails closed.
r = await verify("preflight", fixture({ role: TARGET.deployRole }));
allCalls.push(...r.calls);
check(r.code === 1 && r.calls.length === 1 && r.summary.failures[0].includes(`not the read-only ${TARGET.lookupRole}`), "a session as the deploy role (or anything but the lookup role) fails before any stack call");
r = await verify("preflight", fixture());
allCalls.push(...r.calls);
const guards = safeguardCases(fnArn, stackId);
check(r.code === 0 && r.summary.safeguards.ran && r.summary.safeguards.cases === guards.length && r.summary.safeguards.wrong.length === 0,
  `preflight simulates ${guards.length} safeguards: the lookup role allowed its ${guards.filter((g) => g.role === "lookup" && g.expect === "allowed").length} reads and denied ${guards.filter((g) => g.role === "lookup" && g.expect === "denied").length} writes, decrypt and role changes; the deploy role allowed only to reach the lookup role`);
const writable = guards.find((g) => g.role === "lookup" && g.action === "ssm:PutParameter");
r = await verify("preflight", fixture({ flip: `${writable.roleArn} ${writable.action} ${writable.resource}` }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.safeguards.wrong.length === 1 && r.summary.safeguards.wrong[0].includes("lookup ssm:PutParameter"), "a lookup role that could write a flag fails the preflight, named");
r = await verify("preflight", fixture({ deny: ["iam simulate-principal-policy"] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.safeguards.wrong.length === guards.length && r.summary.safeguards.wrong.every((w) => w.includes("error AccessDenied")), "safeguards that can't be simulated (no iam:SimulatePrincipalPolicy) fail the preflight closed");
r = await verify("preflight", fixture({ deny: ["lambda get-function-concurrency"] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("API function concurrency: AccessDenied"), "an unreadable reserved concurrency fails the preflight");
// The lookup role is denied kms:Decrypt, so Lambda returns the live environment as an error (run 52324857263). Only a
// function unchanged since CloudFormation updated it is read from the deployed template; everything else fails closed.
const encrypted = { Environment: { Error: { ErrorCode: "AccessDeniedException", Message: SECRET } } };
const tpl = (vars) => ({ Resources: { Api1A2B3C4D: { Type: "AWS::Lambda::Function", Properties: { Environment: { Variables: { Cognito__ClientSecret: { Ref: "Secret" }, Identity__Mode: "Cognito", ...vars } } } } } });
r = await verify("preflight", fixture({ fn: encrypted }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("stack template: ResourceNotFoundException") && r.summary.failures.includes("API function environment unreadable: AccessDeniedException") && !r.out.includes(SECRET),
  "an encrypted environment whose template can't be read fails closed (never read as no flags), the error's message dropped");
r = await verify("preflight", fixture({ fn: encrypted, template: tpl({ PublishingCatalog__Enabled: "false", CuratedMedia__Enabled: "false", CreatorLibrary__Enabled: "false" }) }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.function.deployedTemplateFlags.PublishingCatalog__Enabled === false && r.summary.function.flags === undefined && r.summary.function.liveFlags === "unread (encrypted)"
  && r.summary.function.flagSource.startsWith("deployed CloudFormation template, not the live environment") && r.summary.function.otherVariables.includes("Cognito__ClientSecret") && r.summary.safeguards.ran && !r.out.includes(SECRET),
  "an encrypted environment of a function unchanged since its last stack update is read from the deployed template and reported as template evidence, never as live values; safeguards run");
r = await verify("preflight", fixture({ fn: encrypted, template: JSON.stringify(tpl({})) }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.function.flagSource.startsWith("deployed CloudFormation template"), "a template returned as a JSON string reads the same (today's stack has no new flags: none reported)");
r = await verify("preflight", fixture({ fn: encrypted, template: tpl({ CreatorLibrary__Enabled: "true" }) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("function environment CreatorLibrary__Enabled is true"), "a true flag in the deployed template fails");
r = await verify("preflight", fixture({ fn: encrypted, template: tpl({ PublishingCatalog__Enabled: { Ref: "Flag" } }) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("template environment PublishingCatalog__Enabled isn't a literal value"), "a flag that isn't a literal in the template fails closed");
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T17:00:00.000+0000" }, template: tpl({}) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("safe hold: the API function's LastModified is later")) && !r.calls.some((a) => a[1] === "get-template"),
  "a function changed after CloudFormation last updated it (an out-of-band edit) fails closed without trusting the template");
// No blanket allowance: one millisecond after CloudFormation's completion is a safe hold (#153 8155371166);
// CloudFormation's microsecond timestamps compare at millisecond precision.
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T16:01:30.001+0000" }, template: tpl({}) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("safe hold: the API function's LastModified is later")), "a function modified even 1 ms after CloudFormation completed its update is a safe hold (no grace period)");
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T16:01:30.471+0000" }, template: tpl({}), resourceUpdated: "2026-12-23T16:01:30.471000+00:00" }));
allCalls.push(...r.calls);
check(r.code === 0, "equal times at CloudFormation's microsecond precision (truncated to milliseconds) are accepted");
// Lambda's whole-second LastModified (seen live: "â€¦:34.000+0000") counts as the end of its second.
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T16:01:30.000+0000" }, template: tpl({}), resourceUpdated: "2026-12-23T16:01:30.500000+00:00" }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("safe hold")), "a whole-second LastModified in the same second as CloudFormation's completion is a safe hold (its precision can't hide a later change)");
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T16:01:30.000+0000" }, template: tpl({}), resourceUpdated: "2026-12-23T16:01:31.000000+00:00" }));
allCalls.push(...r.calls);
check(r.code === 0, "a whole-second LastModified in an earlier second than CloudFormation's completion is accepted");
// The resource's time is DescribeStackResources' Timestamp; without it the check holds (stage 1 run 52345173767).
r = await verify("preflight", fixture({ fn: encrypted, template: tpl({}), resourceUpdated: null }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("the function's or its resource's update time can't be read, so its environment can't be confirmed"), "a resource without a Timestamp holds (fails closed)");
r = await verify("preflight", fixture({ fn: { ...encrypted, LastModified: "2026-12-23T16:01:30.472+0000" }, template: tpl({}), resourceUpdated: "2026-12-23T16:01:30.471999+00:00" }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("safe hold")), "a function modified after CloudFormation's completion within the same second is a safe hold");

// Postflight: the three new flags must be present and explicitly false, live or (if encrypted) in the deployed
// template; SSM overrides are still judged.
r = await verify("postflight", fixture({ outputs: stage1, env: { PublishingCatalog__Enabled: "false", CuratedMedia__Enabled: "false" } }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("function environment CreatorLibrary__Enabled is absent, not explicitly false"), "postflight fails when a new flag is absent from the function (not explicitly false)");
r = await verify("postflight", fixture({ outputs: stage1, fn: encrypted, template: tpl(ON) }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.function.deployedTemplateFlags.CreatorLibrary__Enabled === false && r.summary.function.deployedTemplateFlags.CuratedMedia__Enabled === TEMPLATE_ON.includes("CuratedMedia") && r.summary.iam.ran, "postflight with an encrypted environment passes on the deployed template's explicit committed flags, reported as template evidence");
r = await verify("postflight", fixture({ outputs: stage1, fn: encrypted, template: tpl({ PublishingCatalog__Enabled: "false", CuratedMedia__Enabled: ON.CuratedMedia__Enabled }) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("deployed template CreatorLibrary__Enabled is absent, not explicitly false"), "postflight fails when the deployed template lacks an explicit false flag");
r = await verify("postflight", fixture({ outputs: stage1, env: OFF, params: [["CuratedMedia/Enabled", "true"]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("parameter CuratedMedia/Enabled is true"), "postflight still fails on an SSM override set to true");

r = await verify("preflight", fixture({ fn: { Environment: { Error: { ErrorCode: "KMSInvalidStateException", Message: SECRET } } }, template: tpl({}) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("API function environment unreadable: KMSInvalidStateException") && r.summary.function.flagSource === "unread", "an environment error other than a denial fails closed (no template fallback)");
r = await verify("preflight", fixture({ fn: encrypted, template: "Resources: {}\n" }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("the stack template isn't JSON, so the environment can't be read from it"), "a template that isn't JSON fails closed");
r = await verify("preflight", fixture({ fn: { LastUpdateStatus: "InProgress" } }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.includes("Active/InProgress")), "a function mid-update fails the preflight");

// Explicitly false means the literal "false" (#153 8156170229): a malformed value is never judged off.
for (const bad of ["False", "FALSE", "0", "", "no", " false"]) {
  r = await verify("postflight", fixture({ outputs: stage1, env: { ...OFF, CreatorLibrary__Enabled: bad } }));
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("function environment CreatorLibrary__Enabled is neither")), `postflight fails a live flag set to ${JSON.stringify(bad)} (not the literal "false")`);
}
r = await verify("postflight", fixture({ outputs: stage1, fn: encrypted, template: tpl({ ...OFF, CuratedMedia__Enabled: "0" }) }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("template environment CuratedMedia__Enabled is neither")), 'postflight fails a deployed-template flag that isn\'t the literal "false"');
r = await verify("preflight", fixture({ params: [["PublishingCatalog/Enabled", "yes"]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("parameter PublishingCatalog/Enabled is neither")), "a malformed SSM flag override fails closed");
r = await verify("preflight", fixture({ env: { Other__Enabled: "maybe" } }));
allCalls.push(...r.calls);
check(r.code === 0, "an unrelated *Enabled value is still reported, not judged");
// 8. After a deploy step that didn't succeed, the postflight is a report, never a pass.
for (const outcome of ["failure", "cancelled", "skipped", ""]) {
  r = await verify("postflight", fixture({ outputs: stage1 }), { KS_VERIFY_DEPLOY_OUTCOME: outcome });
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.deployOutcome === (outcome || "unknown") && r.summary.failures[0].includes("not a success") && r.summary.iam.ran && r.summary.stage1Outputs,
    `postflight after a deploy step "${outcome || "(empty)"}" still reports the full state but fails as a report`);
}
r = await verify("postflight", fixture({ outputs: stage1, env: ON }), { KS_VERIFY_DEPLOY_OUTCOME: "success" });
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.deployOutcome === "success", "postflight after a successful deploy step passes");

// 9a. The published curated release (#153 8165097624), read only as the lookup role.
const catalogBytes = readFileSync(join(here, "..", "..", "..", "tools", "PlacementHttp", "curated", "curated-media-v1.json"), "utf8");
const media = stage1.MediaBucketName, relArn = stage1.Stage2ReleaseRoleArn;
const denyStatement = { Sid: "CreateOnly", Effect: "Deny", Principal: { AWS: "*" }, Action: "s3:PutObject", Resource: `arn:aws:s3:::${media}/curated/*`, Condition: { Null: { "s3:if-none-match": "true" } } };
const tls = { Effect: "Deny", Principal: { AWS: "*" }, Action: "s3:*", Resource: [`arn:aws:s3:::${media}`, `arn:aws:s3:::${media}/*`], Condition: { Bool: { "aws:SecureTransport": "false" } } };
const curatedKeys = [CURATED.catalogKey, ...Array.from({ length: 33 }, (_, i) => `curated/v1/file-${i}`)];
const curatedFixture = ({ statements = [tls, denyStatement], keys = curatedKeys, catalog = catalogBytes, without = "explicitDeny", withInm = "allowed", deny = [] } = {}) => {
  const fx = fixture({ outputs: stage1, env: OFF, deny });
  fx.answers["s3api get-bucket-policy"] = { Policy: JSON.stringify({ Version: "2012-10-17", Statement: statements }) };
  fx.answers["s3api list-objects-v2"] = { Contents: keys.map((Key) => ({ Key })) };
  fx.objects = { [CURATED.catalogKey]: catalog };
  const resource = `arn:aws:s3:::${media}/curated/v1/probe`;
  fx.simulate[`${relArn} s3:PutObject ${resource} no-if-none-match`] = without;
  fx.simulate[`${relArn} s3:PutObject ${resource} if-none-match`] = withInm;
  return fx;
};
check(createOnlyDeny(denyStatement, media) && !createOnlyDeny({ ...denyStatement, Effect: "Allow" }, media) && !createOnlyDeny({ ...denyStatement, Resource: `arn:aws:s3:::${media}/image-library/*` }, media)
  && !createOnlyDeny({ ...denyStatement, Condition: { Null: { "s3:if-none-match": "true" }, StringEquals: { "aws:PrincipalAccount": "x" } } }, media) && !createOnlyDeny({ ...denyStatement, Principal: { AWS: "arn:aws:iam::1:root" } }, media),
  "the create-only deny is recognized only as a Deny to everyone of s3:PutObject on curated/* with exactly Null s3:if-none-match = true");
r = await verify("curated", curatedFixture());
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.curated.objects === 34 && r.summary.curated.probeObjectPresent === false && r.summary.curated.catalogSha256 === CURATED.catalogSha256
  && r.summary.curated.createOnlyDeny.sid === "CreateOnly" && r.summary.curated.simulated.withoutIfNoneMatch === "explicitDeny" && r.summary.curated.simulated.withIfNoneMatch === "allowed" && r.summary.curated.simulated.note.includes("not a live S3 request"),
  "curated: the bucket policy's create-only deny, 34 objects with no probe object, the catalog's pinned SHA-256, and the simulator's explicit deny without If-None-Match and allow with it (labelled as simulation): PASS");
for (const [name, fx, expect] of [
  ["no create-only deny", curatedFixture({ statements: [tls] }), "0 create-only deny statements"],
  ["a probe object", curatedFixture({ keys: [...curatedKeys, CURATED.probeKey] }), "create-only-probe exists"],
  ["a missing object", curatedFixture({ keys: curatedKeys.slice(1) }), "33 objects under curated/v1/"],
  ["a changed catalog", curatedFixture({ catalog: catalogBytes + " " }), "isn't the pinned"],
  ["a simulated allow without If-None-Match", curatedFixture({ without: "allowed" }), "simulated PUT without If-None-Match: allowed"],
  ["an unreadable bucket policy", curatedFixture({ deny: ["s3api get-bucket-policy"] }), "bucket policy: AccessDenied"],
]) {
  r = await verify("curated", fx);
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.some((f) => f.includes(expect)), `curated fails closed on ${name}`);
}
const refused = curatedFixture();
refused.deny = ["iam simulate-principal-policy"];
r = await verify("curated", refused);
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.curated.simulated.withoutIfNoneMatch === "error AccessDenied" && r.summary.curated.simulated.note.includes("limitation, not a pass"),
  "a simulator that refuses the input is recorded as a limitation (no simulated decision), and the statement, object and hash evidence still decide");

// 9b. After the stage 3 cutover (#153 8170087824): the catalog flag on in SSM, exactly "true"; the media flags off; and
// a function changed only by the cutover's journaled recycle is accepted, anything else still holds.
for (const [name, params, expect] of [
  ["absent", [], "parameter PublishingCatalog/Enabled is absent, expected exactly \"true\""],
  ["false", [["PublishingCatalog/Enabled", "false"]], "parameter PublishingCatalog/Enabled is \"false\", expected exactly \"true\""],
  ["TRUE", [["PublishingCatalog/Enabled", "TRUE"]], "expected exactly \"true\""],
]) {
  r = await verify("preflight", fixture({ params }));
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.some((f) => f.includes(expect)), `the catalog flag ${name} in SSM fails: after the cutover it must be exactly "true"`);
}
r = await verify("preflight", fixture({ params: [["PublishingCatalog/Enabled", "true"], ["CreatorLibrary/Enabled", "true"]] }));
allCalls.push(...r.calls);
check(r.code === 1 && r.summary.failures.includes("parameter CreatorLibrary/Enabled is true") && !r.summary.failures.some((f) => f.includes("parameter PublishingCatalog")), "with the catalog on, a media flag on still fails");
const runId = "0b61a9c107aa01f4";
const journal = (over = {}) => ({ operation: "apply", runId, phase: "released", targetFlag: "true", previousFlag: null,
  history: ["2026-12-23T16:04:00.0000000+00:00 fencing", "2026-12-23T16:05:00.1000000+00:00 flag", "2026-12-23T16:05:03.0000000+00:00 recycled", "2026-12-23T16:05:03.5000000+00:00 releasing", "2026-12-23T16:05:04.0000000+00:00 released"], ...over });
const recycled = { ...encrypted, LastModified: "2026-12-23T16:05:01.000+0000", Description: `apply ${runId} 2026-12-23T16:05:01.2000000+00:00` };
const postCutover = (fn, j = journal()) => { const fx = fixture({ outputs: stage1, env: ON, fn, template: tpl(ON) }); fx.objects = j === null ? {} : { "cutover/journal.json": JSON.stringify(j) }; return fx; };
r = await verify("postflight", postCutover(recycled));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.functionChangedAfterDeploy.includes(runId) && r.summary.function.flagSource.includes("only change since CloudFormation's last update is the stage 3 cutover's recycle") && r.summary.function.deployedTemplateFlags.PublishingCatalog__Enabled === false,
  "a function changed only by the cutover's recycle (journal: released apply to true, flag then recycled then released; description apply <run> <time>; LastModified that second): accepted, reported as such, template flags still literal false");
for (const [name, fn, j, expect] of [
  ["no journal", recycled, null, "the cutover journal can't be read"],
  ["an unfinished journal", recycled, journal({ phase: "recycled" }), "isn't a released apply to true"],
  ["a rollback's journal", recycled, journal({ operation: "rollback", targetFlag: "false" }), "isn't a released apply to true"],
  ["another run's description", { ...recycled, Description: `apply ffffffffffffffff 2026-12-23T16:05:01.2000000+00:00` }, journal(), "isn't this cutover's recycle"],
  ["a description someone else set", { ...recycled, Description: "manual edit" }, journal(), "isn't this cutover's recycle"],
  ["a change after the recycle", { ...recycled, LastModified: "2026-12-23T17:00:00.000+0000" }, journal(), "a later change"],
  ["a journal out of order", recycled, journal({ history: ["2026-12-23T16:05:04.0000000+00:00 flag", "2026-12-23T16:05:03.0000000+00:00 recycled", "2026-12-23T16:05:05.0000000+00:00 released"] }), "in order"],
]) {
  r = await verify("postflight", postCutover(fn, j));
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.some((f) => f.startsWith("safe hold") && f.includes(expect)) && !r.out.includes(SECRET), `the hold stands for ${name}`);
}
check(recycleEvidence(journal(), recycled.Description, recycled.LastModified) === null && recycleEvidence(journal(), recycled.Description, "2026-12-23T16:05:00.000+0000") !== null,
  "the function's whole second must contain the recycle's time: a LastModified a second earlier is not the recycle");

// 9c. #155 Stage A (#153 8191956720): CuratedMedia on only by the reviewed template literal; CreatorLibrary off with no
// allowlist; no media value in SSM. The preflight sees the state before its deploy, so for CuratedMedia it accepts
// either literal (activation and rollback); every other check requires the committed TEMPLATE_ON exactly.
check(PREFLIGHT_EITHER.join() === "CuratedMedia" && TEMPLATE_ON.every((f) => PREFLIGHT_EITHER.includes(f)), "Stage A: the preflight's either-state allowance is exactly the curated flag, and covers every committed on flag");
for (const [name, vars] of [["before activation (curated false)", OFF], ["before a rollback (curated true)", CURATED_ON]]) {
  r = await verify("preflight", fixture({ fn: encrypted, template: tpl(vars) }));
  allCalls.push(...r.calls);
  check(r.code === 0 && r.summary.result === "PASS", `Stage A: the preflight passes ${name}`);
}
for (const [name, vars, expect] of [
  ["the creator library true", { ...CURATED_ON, CreatorLibrary__Enabled: "true" }, "function environment CreatorLibrary__Enabled is true"],
  ["the catalog's environment flag true (it is SSM's)", { ...CURATED_ON, PublishingCatalog__Enabled: "true" }, "function environment PublishingCatalog__Enabled is true"],
  ["a creator allowlist in the environment", { ...CURATED_ON, CreatorLibrary__AllowedOwners: SCOPE }, "function environment has CreatorLibrary__AllowedOwners"],
  ["OpenToAll in the environment", { ...CURATED_ON, CreatorLibrary__OpenToAll: "false" }, "function environment has CreatorLibrary__OpenToAll"],
]) {
  r = await verify("preflight", fixture({ fn: encrypted, template: tpl(vars) }));
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.some((f) => f.startsWith(expect)) && !r.out.includes(SCOPE), `Stage A: the preflight fails with ${name}`);
}
// The state other than the committed one (before the deploy that applies it) fails every check but the preflight.
const other = TEMPLATE_ON.includes("CuratedMedia") ? OFF : CURATED_ON, want = TEMPLATE_ON.includes("CuratedMedia");
for (const checkName of ["postflight", "baseline", "flags-outputs"]) {
  r = await verify(checkName, fixture({ outputs: stage1, fn: encrypted, template: tpl(other) }));
  allCalls.push(...r.calls);
  check(r.code === 1 && r.summary.failures.includes(`deployed template CuratedMedia__Enabled is ${!want}, not explicitly ${want}`), `Stage A: ${checkName} fails while the deployed template still has the curated flag ${!want} (the committed state is required)`);
}
r = await verify("baseline", fixture({ fn: encrypted, template: tpl(ON) }));
allCalls.push(...r.calls);
check(r.code === 0 && r.summary.expectedTemplateOn.join() === TEMPLATE_ON.join() && r.summary.function.deployedTemplateFlags.CuratedMedia__Enabled === want, `Stage A: the baseline passes on the committed state (catalog true in SSM, curated ${want} and creator false in the template)`);
for (const [name, param] of [
  ["CuratedMedia/Enabled false (it would mask the template)", ["CuratedMedia/Enabled", "false"]],
  ["CuratedMedia/Enabled true (it would bypass review)", ["CuratedMedia/Enabled", "true"]],
  ["CreatorLibrary/Enabled false", ["CreatorLibrary/Enabled", "false"]],
  ["a creator allowlist", ["CreatorLibrary/AllowedOwners", SCOPE]],
  ["CreatorLibrary/OpenToAll", ["CreatorLibrary/OpenToAll", "false"]],
]) {
  for (const checkName of ["preflight", "baseline"]) {
    r = await verify(checkName, fixture({ fn: encrypted, template: tpl(checkName === "baseline" ? ON : CURATED_ON), params: [["PublishingCatalog/Enabled", "true"], param] }));
    allCalls.push(...r.calls);
    check(r.code === 1 && r.summary.failures.includes(`parameter ${param[0]} exists: the media flags are set only by the reviewed template, so it must be absent`) && !r.out.includes(SCOPE), `Stage A: ${checkName} fails on an SSM ${name}`);
  }
}

// 9. Usage: only the allowlisted check names, nothing else.
for (const bad of [["deploy"], ["baseline", "--stack-name", "KingdomStackApiProd"], []]) {
  const u = spawnSync(process.execPath, [script, ...bad], { env: { ...process.env, KS_VERIFY_AWS_SHIM: shim }, encoding: "utf8" });
  check(u.status === 2 && u.stdout === "", `usage refused (${JSON.stringify(bad)}): exit 2, no call`);
}

// 10. Every call any check made was a read on the fixed target.
const ops = [...new Set(allCalls.map((a) => `${a[0]} ${a[1]}`))].sort();
check(ops.every((o) => READ_ONLY.test(o)) && fixedTarget(allCalls), `every AWS call is read-only on the fixed target (${allCalls.length} calls: ${ops.join(", ")})`);
server.close();
console.log(`DEV VERIFY ALL PASS (${passed})`);
