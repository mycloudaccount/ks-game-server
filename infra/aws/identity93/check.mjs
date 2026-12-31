import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { retirementPlan } from "./retire.mjs";
import { identityMode } from "../cdk/lib/identity-mode.ts";
const prod = "https://kingdomstack.org", dev = "https://dn2b9xiqserj6.cloudfront.net";
const client = {
  UserPoolId: "us-east-1_1mHZH5Kn6", ClientId: "4v0ndv46h41s4gojcbfou39njl",
  ClientSecret: "synthetic", CreationDate: 0, RefreshTokenRotation: { Feature: "DISABLED" },
  CallbackURLs: [prod, dev, "http://localhost:4000"].map(x => x + "/api/auth/callback"),
  LogoutURLs: [dev + "/", prod + "/"], DefaultRedirectURI: dev + "/api/auth/callback"
};
const plan = retirementPlan(client);
assert.deepEqual(plan.CallbackURLs, client.CallbackURLs.slice(1));
assert.deepEqual(plan.LogoutURLs, [dev + "/"]);
assert.deepEqual(plan.RefreshTokenRotation, client.RefreshTokenRotation);
assert.ok(!("ClientSecret" in plan) && !("CreationDate" in plan));
for (const change of [{ ClientId: "other" }, { UserPoolId: "other" }, { NewSetting: true },
  { LogoutURLs: [prod + "/"] }, { DefaultRedirectURI: client.CallbackURLs[0] },
  { CallbackURLs: [...client.CallbackURLs, prod + "/other"] }, plan])
  assert.throws(() => retirementPlan({ ...client, ...change }));
assert.equal(identityMode("isolated", undefined), "isolated");
assert.throws(() => identityMode("isolated", "prepare"));
assert.throws(() => identityMode(undefined, undefined));
assert.throws(() => identityMode("review", "legacy"));
const job = readFileSync(new URL("./prepare.yml.example", import.meta.url), "utf8");
assert.doesNotMatch(job, /execute-change-set|cdk deploy|update-user-pool-client|delete-stack|AWS_DEPLOY_ROLE_ARN/i);
assert.match(job, /--change-set-type CREATE/);
const digest = createHash("sha256").update(readFileSync(new URL("./identity.json", import.meta.url))).digest("hex");
assert.ok(job.includes('test "$EXPECTED_TEMPLATE" = ' + digest));
assert.ok(job.includes("describe-stacks") && job.indexOf("describe-stacks") < job.indexOf("create-change-set"));
assert.doesNotMatch(job, /npm |npx |bin\/app/);
console.log("PASS retirement exact delta, drift rejection, release pin and prepare-only commands");
