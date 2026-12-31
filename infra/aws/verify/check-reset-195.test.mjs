// Offline only. Execute the actual two stages with no process, network or filesystem access.
import { readFileSync } from "node:fs";
import { createHash, randomUUID } from "node:crypto";
import { runInNewContext } from "node:vm";
import assert from "node:assert/strict";

const code = readFileSync(new URL("./check-reset-195.mjs", import.meta.url), "utf8").replace(/^import .*$/gm, "");
const a = randomUUID(), p = randomUUID(), op = randomUUID(), w = "fixture";
const t = Date.parse("2026-12-31T18:48:18Z");
const binding = createHash("sha256").update(["1", a, p, w, ""].join("\n")).digest("hex");
const delays = { success: 0, approval: 180000, boundary: 300000, stale: 300001, backwards: -1 };
const accepted = ["success", "approval", "boundary"];
const cases = [...accepted, "before expiry", "backwards", "read only", "pair", "world", "other operation", "duplicate", "version", "admin version", "missing flag", "duplicate operation", "swap operation", "copy",
  "save", "marker", "save drift", "copy drift", "directory drift", "denied", "stale", "rerun", "wrong role",
  "wrong sha", "changed body", "late drift", "conflict", "lost response", "bad readback", "bad tag"];
for (const scenario of cases) {
  const event = { At: new Date(t - 200).toISOString(), Actor: a, Target: p, Action: "reset",
    World: scenario === "world" ? "other" : w, Outcome: "started",
    Operation: scenario === "other operation" ? randomUUID() : op };
  const state = { Realm: "dev", Revision: randomUUID(), Members: {
    [a]: { Id: a, Admin: true, Test: false, Verified: true, Version: 3 },
    [p]: { Id: p, Admin: false, Test: true, Verified: true, Version: scenario === "version" ? 2 : 1, ResetWorld: w }
  }, Events: [{ Outcome: "ok", Operation: randomUUID() }, event], Sessions: { [a]: [randomUUID()] } };
  if (scenario === "duplicate") state.Events.push(event);
  if (scenario === "admin version") state.Members[a].Version++;
  if (scenario === "missing flag") delete state.Members[p].Admin;
  if (scenario === "duplicate operation") state.Events[0].Operation = event.Operation;
  const original = JSON.stringify(state);
  let raw = original, tag = '"before"', staged, proof, puts = 0, reads = 0, copies = 0, saves = 0;
  const log = [];
  function stage(purpose) {
    const apply = purpose === "apply";
    const process = { env: { PURPOSE: purpose, GITHUB_REF: "refs/heads/dev", GITHUB_RUN_ID: "1",
      GITHUB_RUN_ATTEMPT: scenario === "rerun" ? "2" : "1", PROOF: proof,
      BINDING: scenario === "pair" ? "0".repeat(64) : binding,
      GITHUB_SHA: (apply && scenario === "wrong sha" ? "b" : "a").repeat(40) } };
    function execFileSync(bin, args, options) {
      assert.equal(bin, "aws");
      assert.equal(options.env.AWS_MAX_ATTEMPTS, "1");
      const arg = name => args[args.indexOf(name) + 1];
      const key = arg("--key");
      if (args[0] === "sts") return "arn:aws:sts::897154406373:assumed-role/" +
        (apply && scenario !== "wrong role" ? "dev-admin-revoke/audit-1" : "cdk-hnb659fds-lookup-role-897154406373-us-east-1/test");
      if (args[1] === "cp" && args[3] === "-" && args[2].endsWith("/directory/v1.json"))
        return puts && scenario === "bad readback" ? raw + " " : raw;
      if (args[1] === "put-object") {
        puts++;
        assert.ok(apply && key === "directory/v1.json" && arg("--if-match") === tag);
        if (scenario === "conflict") throw Error(p);
        raw = staged;
        tag = '"after"';
        if (scenario === "lost response") throw Error(p);
        return JSON.stringify({ ETag: scenario === "bad tag" ? "wrong" : tag });
      }
      if (args[1] !== "head-object") throw Error(a);
      if (key === "directory/v1.json") {
        reads++;
        const drift = (scenario === "directory drift" && reads === 2) || (scenario === "late drift" && reads === 4);
        return JSON.stringify({ ETag: drift ? "changed" : tag, ContentLength: Buffer.byteLength(raw) });
      }
      if (apply || scenario === "denied") throw Error(p);
      if (key === "recovery/" + op.replaceAll("-", "")) return JSON.stringify({
        LastModified: new Date(t), ContentLength: scenario === "copy" ? 1 : 740,
        ETag: ++copies === 2 && scenario === "copy drift" ? "changed" : "copy" });
      if (key.endsWith("/" + p + "/world-memory/" + w + ".json")) return JSON.stringify({
        LastModified: new Date(scenario === "save" ? t : t - 150000), ContentLength: 25,
        Metadata: scenario === "marker" ? { operatorreset: "1" } : {},
        ETag: ++saves === 2 && scenario === "save drift" ? "changed" : "save" });
      throw Error(op);
    }
    runInNewContext(code, { process, execFileSync, createHash, randomUUID, Buffer,
      console: { log: x => log.push(x), error: x => log.push(x) },
      Date: class extends Date { static now() {
        const checkedAt = scenario === "before expiry" ? t : t + 3600000;
        return checkedAt + (apply ? delays[scenario] ?? 0 : 0);
      } },
      appendFileSync: (_, value) => { proof = value.trim().slice(6); },
      writeFileSync: (_, value) => { staged = value; }, unlinkSync: () => { staged = undefined; } });
    return process.exitCode ?? 0;
  }
  let result = stage(scenario === "read only" ? "check-reset" : "resolve-reset");
  if (scenario === "changed body") raw += " ";
  if (scenario === "swap operation") raw = raw.replace(op, randomUUID());
  if (proof) result = stage("apply");
  assert.equal(result, [...accepted, "read only"].includes(scenario) ? 0 : 1, scenario + " " + log.at(-1));
  assert.equal(puts, [...accepted, "conflict", "lost response", "bad readback", "bad tag"].includes(scenario) ? 1 : 0, scenario);
  assert.equal(staged, undefined);
  if (puts && scenario !== "conflict") assert.equal(raw, original.replace('"started"', '"failed-before-save"'));
  assert.ok([a, p, op, w, binding].every(value => !log.join("").includes(value)));
}
console.log(cases.length + " offline audit cases passed");
