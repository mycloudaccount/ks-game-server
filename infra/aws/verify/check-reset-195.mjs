// Single incident on 8a8e98c. No object bodies except the private directory, held in memory.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";

const admin = "kingdom-stack-dev-admin-897154406373";
const data = "kingdom-stack-dev-897154406373";
const directory = "directory/v1.json";
const incident = Date.parse("2026-12-31T18:48:18Z");
const { BINDING, GITHUB_RUN_ID } = process.env;
const aws = (...args) => execFileSync("aws", [...args, "--region", "us-east-1"], {
  encoding: "utf8", stdio: ["ignore", "pipe", "pipe"], timeout: 15000
});
const head = (bucket, key) => JSON.parse(aws("s3api", "head-object", "--bucket", bucket,
  "--key", key, "--output", "json", "--no-cli-pager"));
const requireMatch = ok => { if (!ok) throw new Error(); };
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
let phase = "read-only role";
try {
  requireMatch(process.env.GITHUB_REF === "refs/heads/dev" && /^[a-f0-9]{64}$/.test(BINDING) &&
    /^\d+$/.test(GITHUB_RUN_ID) && aws("sts", "get-caller-identity", "--query", "Arn", "--output", "text")
      .startsWith("arn:aws:sts::897154406373:assumed-role/cdk-hnb659fds-lookup-role-897154406373-us-east-1/"));
  phase = "directory read";
  const before = head(admin, directory);
  const state = JSON.parse(aws("s3", "cp", "s3://" + admin + "/" + directory, "-", "--only-show-errors"));
  phase = "single pending operation and private pair";
  const pending = state.Events.filter(e => e.Outcome === "started");
  requireMatch(state.Realm === "dev" && pending.length === 1);
  const e = pending[0], at = Date.parse(e.At);
  requireMatch(e.Action === "reset" && uuid.test(e.Operation) && uuid.test(e.Actor) && uuid.test(e.Target) &&
    e.Actor !== e.Target && /^[a-z0-9-]{1,64}$/.test(e.World) && at >= incident - 15000 && at < incident + 1000 &&
    state.Events.filter(x => x.Operation === e.Operation).length === 1);
  const actor = state.Members[e.Actor], player = state.Members[e.Target];
  requireMatch(actor.Id === e.Actor && actor.Verified && actor.Admin && !actor.Test && actor.Version === 3 &&
    player.Id === e.Target && player.Verified && !player.Admin && player.Test && player.Version === 1 &&
    player.ResetWorld === e.World && createHash("sha256").update(
      [GITHUB_RUN_ID, e.Actor, e.Target, e.World, ""].join("\n")).digest("hex") === BINDING);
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
  requireMatch(before.ETag && head(admin, directory).ETag === before.ETag && head(data, key).ETag === save.ETag);
  console.log("PASS: stable save predates admission. No write or resolution performed.");
} catch {
  console.error("STOP: " + phase + ". Keep the pending operation blocked.");
  process.exitCode = 1;
}
