// #155 stage 2 (#153 8160452763): the missing-key probe, run first in each stage 2 job under that job's own role.
// It asks S3 for keys that the plan and the release read before anything else and that don't exist yet. S3 answers a
// missing key with 404 only when the caller may list the bucket; otherwise 403. A 403 is a SAFE STOP: it is not proof
// of absence, and the step that follows would throw on it. Read only (HeadObject), fixed target, fixed keys; the only
// input is which role's probe to run.
//   node infra/aws/verify/stage2-probe.mjs <plan|release>
// Exit 0 when every key answers 404 (absent) or 200 (present), 1 otherwise (403 or anything else), 2 on usage.
import { execFileSync } from "node:child_process";
import { appendFileSync } from "node:fs";
import { pathToFileURL } from "node:url";
import { TARGET } from "./dev-verify.mjs";

export const PROBES = {
  plan: { output: "Stage2PlanRoleArn", keys: [["CutoverBackupBucketName", "cutover/journal.json"], ["MediaBucketName", "curated/v1/curated-media-v1.json"]] },
  release: { output: "Stage2ReleaseRoleArn", keys: [["MediaBucketName", "curated/v1/curated-media-v1.json"]] },
};

function call(args) {
  const [cmd, pre] = process.env.KS_VERIFY_AWS_SHIM ? [process.execPath, [process.env.KS_VERIFY_AWS_SHIM]] : ["aws", []];
  try { return { ok: true, value: JSON.parse(execFileSync(cmd, [...pre, ...args, "--region", TARGET.region, "--output", "json"], { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }) || "null") }; }
  catch (e) { return { ok: false, code: /\(([A-Za-z0-9]+)\)/.exec(String(e.stderr ?? e.message ?? e))?.[1] ?? "Error" }; }
}

export function probe(which) {
  const spec = PROBES[which];
  const summary = { probe: which, target: { account: TARGET.account, stack: TARGET.stack } }, failures = [];
  const me = call(["sts", "get-caller-identity"]);
  const stack = me.ok && me.value.Account === TARGET.account ? call(["cloudformation", "describe-stacks", "--stack-name", TARGET.stack]) : null;
  const outputs = stack?.ok ? Object.fromEntries((stack.value.Stacks[0].Outputs ?? []).map((o) => [o.OutputKey, o.OutputValue])) : {};
  const role = outputs[spec.output]?.split("/").pop();
  summary.caller = me.ok ? { account: me.value.Account, role: /:assumed-role\/([^/]+)\//.exec(me.value.Arn ?? "")?.[1] ?? "(not an assumed role)" } : { error: me.code };
  if (!me.ok || me.value.Account !== TARGET.account) failures.push("the session isn't in the dev account");
  else if (!stack?.ok) failures.push(`stack outputs: ${stack?.code ?? "unread"}`);
  else if (!role || summary.caller.role !== role) failures.push(`the session isn't the stack's ${spec.output} role`);
  else {
    summary.keys = {};
    for (const [bucketOutput, key] of spec.keys) {
      const bucket = outputs[bucketOutput];
      if (!bucket) { failures.push(`no ${bucketOutput} output`); continue; }
      const r = call(["s3api", "head-object", "--bucket", bucket, "--key", key]);
      const status = r.ok ? "200 present" : r.code === "404" ? "404 absent" : r.code === "403" ? "403 forbidden" : `error ${r.code}`;
      summary.keys[`${bucketOutput}/${key}`] = status;
      if (status.startsWith("403")) failures.push(`${bucketOutput}/${key}: 403. SAFE STOP: not proof of absence (the role can't list this key); the step would fail on its first read`);
      else if (!/^(200|404)/.test(status)) failures.push(`${bucketOutput}/${key}: ${status}`);
    }
  }
  summary.result = failures.length ? "STOP" : "PASS";
  summary.failures = failures;
  return summary;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const which = process.argv[2];
  if (!(which in PROBES) || process.argv.length !== 3) { console.error("usage: stage2-probe.mjs <plan|release>"); process.exit(2); }
  const summary = probe(which);
  console.log(JSON.stringify(summary, null, 2));
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `### Stage 2 probe (${which}): ${summary.result}\n\n\`\`\`json\n${JSON.stringify(summary, null, 2)}\n\`\`\`\n`);
  process.exit(summary.result === "PASS" ? 0 : 1);
}
