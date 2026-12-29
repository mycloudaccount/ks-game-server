// Only synthetic scopes. Exercise the proposed gate without a dev identity or AWS.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { stageBReady } from "./stage-b-readiness.mjs";

const pair = ["1", "2"].map(d => "00000000-0000-4000-8000-00000000000" + d);
const pin = createHash("sha256").update(pair.join(",")).digest("hex");
const param = (name, value, type = "String") =>
  ({ Name: "/kingdom-stack/dev/config/" + name, Type: type, Value: value });
const catalog = param("PublishingCatalog/Enabled", "true");
const list = param("CreatorLibrary/AllowedOwners", pair.join(","));
const off = { PublishingCatalog__Enabled: "false", CuratedMedia__Enabled: "true", CreatorLibrary__Enabled: "false" };
const on = { ...off, CreatorLibrary__Enabled: "true" };
const params = [catalog, list];
let cases = 0;
function check(want, ...args) {
  assert.equal(stageBReady(...args), want, "Stage B readiness case " + ++cases);
}
for (const phase of ["before", "restored"]) {
  check(true, phase, off, [catalog]);
  check(false, phase, off, params, pin);
  check(false, phase, on, [catalog], pin);
}
for (const phase of ["staged", "active"]) {
  const env = phase === "active" ? on : off;
  check(true, phase, env, params, pin);
  check(true, phase, env, [catalog, { ...list, Value: pair.slice().reverse().join(",") }], pin);
  check(false, phase, env, params);
  check(false, phase, env, params, "0".repeat(64));
  check(false, phase, env, [catalog], pin);
  check(false, phase, env, [list], pin);
  check(false, phase, env, [catalog, { ...list, Type: "SecureString" }], pin);
  check(false, phase, env, [catalog, { ...list, Name: list.Name.replace("/dev/", "/prod/") }], pin);
  for (const value of ["", pair[0], pair.join(",") + ",", pair.join(", "), pair.join(",") + "," + pair[0], [pair[0], pair[0]].join(","), pair.join(",").replace(/2$/, "3")])
    check(false, phase, env, [catalog, { ...list, Value: value }], pin);
  for (const name of ["CreatorLibrary/OpenToAll", "creatorlibrary/opentoall", "CreatorLibrary/Enabled", "CuratedMedia/Enabled", "CreatorLibrary/AllowedOwners", "CreatorLibrary/AllowedOwners/0"])
    check(false, phase, env, [...params, param(name, "false")], pin);
  for (const key of ["CreatorLibrary__OpenToAll", "CreatorLibrary__AllowedOwners", "creatorlibrary__enabled"])
    check(false, phase, { ...env, [key]: "false" }, params, pin);
  check(false, phase, { ...env, CuratedMedia__Enabled: "false" }, params, pin);
  check(false, phase, phase === "active" ? off : on, params, pin);
}
check(false, "unknown", off, [catalog]);
console.log("STAGE B OFFLINE CONTRACT PASS (" + cases + ")");
