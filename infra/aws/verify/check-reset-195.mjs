// Single incident on 8a8e98c. No object bodies except the private directory, held in memory and private tmpfs during conditional PUT.
import { appendFileSync, writeFileSync, unlinkSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";

const admin = "kingdom-stack-dev-admin-897154406373";
const data = "kingdom-stack-dev-897154406373";
const directory = "directory/v1.json";
const incident = Date.parse("2026-12-31T18:48:18Z");
// Run 53018461335 finished at 18:40:05 UTC. The permit lasts at most 30 minutes.
// Confirm no renewal and idle writers before dispatch. The writer cannot read player data.
const permitExpiredBy = Date.parse("2026-12-31T19:10:05Z");
const proofLifetimeMs = 5 * 60 * 1000;
const { BINDING, GITHUB_RUN_ID } = process.env;
const aws = (...args) => execFileSync("aws", [...args, "--region", "us-east-1"], {
  env: { ...process.env, AWS_MAX_ATTEMPTS: "1" }, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"], timeout: 15000
});
const head = (bucket, key) => JSON.parse(aws("s3api", "head-object", "--bucket", bucket,
  "--key", key, "--output", "json", "--no-cli-pager"));
const requireMatch = ok => { if (!ok) throw new Error(); };
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
const { PURPOSE, GITHUB_SHA, GITHUB_RUN_ATTEMPT, PROOF } = process.env;
const apply = PURPOSE === "apply";
const read = () => aws("s3", "cp", "s3://" + admin + "/" + directory, "-", "--only-show-errors");
const fingerprint = (raw, etag, time) => createHash("sha256").update(
  JSON.stringify([GITHUB_SHA, GITHUB_RUN_ID, BINDING, time, etag, raw])).digest("hex");
let phase = "role or workflow";
try {
  requireMatch(process.env.GITHUB_REF === "refs/heads/dev" && /^[a-f0-9]{64}$/.test(BINDING) &&
    /^\d+$/.test(GITHUB_RUN_ID) && ["check-reset", "resolve-reset", "apply"].includes(PURPOSE));
  const arn = aws("sts", "get-caller-identity", "--query", "Arn", "--output", "text").trim();
  if (apply) {
    requireMatch(arn === "arn:aws:sts::897154406373:assumed-role/dev-admin-revoke/audit-" + GITHUB_RUN_ID);
  } else requireMatch(arn.startsWith("arn:aws:sts::897154406373:assumed-role/cdk-hnb659fds-lookup-role-897154406373-us-east-1/"));
  phase = "directory read";
  const before = head(admin, directory);
  const raw = read();
  const state = JSON.parse(raw);
  requireMatch(before.ETag && before.ContentLength === Buffer.byteLength(raw) && uuid.test(state.Revision));
  phase = "single pending operation and private pair";
  const pending = state.Events.filter(e => e.Outcome === "started");
  requireMatch(state.Realm === "dev" && pending.length === 1);
  const e = pending[0], at = Date.parse(e.At);
  requireMatch(e.Action === "reset" && uuid.test(e.Operation) && uuid.test(e.Actor) && uuid.test(e.Target) &&
    e.Actor !== e.Target && /^[a-z0-9-]{1,64}$/.test(e.World) && at >= incident - 15000 && at < incident + 1000 &&
    state.Events.filter(x => x.Operation === e.Operation).length === 1);
  const actor = state.Members[e.Actor], player = state.Members[e.Target];
  requireMatch(actor.Id === e.Actor && actor.Verified === true && actor.Admin === true && actor.Test === false && actor.Version === 3 &&
    player.Id === e.Target && player.Verified === true && player.Admin === false && player.Test === true && player.Version === 1 &&
    player.ResetWorld === e.World && createHash("sha256").update(
      [GITHUB_RUN_ID, e.Actor, e.Target, e.World, ""].join("\n")).digest("hex") === BINDING);
  if (PURPOSE !== "check-reset") requireMatch(GITHUB_RUN_ATTEMPT === "1" && /^[a-f0-9]{40}$/.test(GITHUB_SHA));
  if (apply) {
    phase = "stale or mismatched evidence";
    // A separate protected job has directory access only. Reject stale evidence even after approval.
    const time = Number(PROOF.split(".")[0]);
    requireMatch(time >= permitExpiredBy && PROOF === time + "." + fingerprint(raw, before.ETag, time));
    phase = "unexpected directory encoding";
    // Match the deployed DirectoryEvent encoding. Never reserialize unrelated records.
    const field = '"Outcome":"started","Operation":"' + e.Operation + '"';
    requireMatch(raw.split(field).length === 2);
    const next = raw.replace(field, field.replace('"started"', '"failed-before-save"'));
    e.Outcome = "failed-before-save";
    requireMatch(JSON.stringify(JSON.parse(next)) === JSON.stringify(state));
    const path = "/dev/shm/" + randomUUID();
    writeFileSync(path, next, { flag: "wx", mode: 0o600 });
    try {
      phase = "directory drift or evidence expired";
      requireMatch(head(admin, directory).ETag === before.ETag && Date.now() >= time && Date.now() - time <= proofLifetimeMs);
      phase = "conditional write or readback uncertain, inspect before any action";
      const result = JSON.parse(aws("s3api", "put-object", "--bucket", admin, "--key", directory,
        "--if-match", before.ETag, "--content-type", "application/json", "--body", path, "--output", "json"));
      requireMatch(result.ETag && result.ETag !== before.ETag && read() === next &&
        head(admin, directory).ETag === result.ETag);
    } finally {
      unlinkSync(path);
    }
    console.log("PASS: exact readback, only the pending outcome changed to failed-before-save.");
  } else {
    phase = "recovery metadata";
    const recovery = head(admin, "recovery/" + e.Operation.replaceAll("-", ""));
    requireMatch(recovery.ContentLength === 740 && Date.parse(recovery.LastModified) === incident);
    console.log("MATCH: one pending reset, approved pair and matching recovery metadata.");
    phase = "save metadata";
    const key = "user-preferences/preferences/users/" + e.Target + "/world-memory/" + e.World + ".json";
    const save = head(data, key);
    requireMatch(save.ContentLength > 0 && save.ETag && save.Metadata);
    phase = "operator reset marker present";
    requireMatch(!Object.hasOwn(save.Metadata, "operatorreset"));
    console.log("No persistent operator-reset marker on current save.");
    phase = "save changed or timestamp inconclusive";
    // Cover the entire two-minute preview lifetime, including S3's one-second precision.
    requireMatch(Date.parse(save.LastModified) + 121000 <= at);
    phase = "concurrent change";
    const time = Date.now();
    const copy = head(admin, "recovery/" + e.Operation.replaceAll("-", ""));
    const current = head(data, key);
    requireMatch(recovery.ETag && copy.ETag === recovery.ETag && copy.LastModified === recovery.LastModified &&
      copy.ContentLength === recovery.ContentLength && current.ETag === save.ETag &&
      current.LastModified === save.LastModified && current.ContentLength === save.ContentLength &&
      !Object.hasOwn(current.Metadata, "operatorreset") && head(admin, directory).ETag === before.ETag);
    if (PURPOSE === "resolve-reset") {
      requireMatch(time >= permitExpiredBy);
      appendFileSync(process.env.GITHUB_OUTPUT, "proof=" + time + "." + fingerprint(raw, before.ETag, time) + "\n");
    }
    console.log("PASS: stable save predates admission. No write or resolution performed.");
  }
} catch {
  console.error("STOP: " + phase + ". Do not retry.");
  process.exitCode = 1;
}
