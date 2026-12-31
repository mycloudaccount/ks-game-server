// No credentials, CLI lookups or deployments. Uses the same local artifacts as bin/app.ts.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createHash } from "node:crypto";

function synth(identity93) {
  const out = mkdtempSync(join(tmpdir(), "ks93-"));
  execFileSync(process.execPath, ["--import", "tsx", "bin/app.ts"], {
    env: { ...process.env, CDK_OUTDIR: out, CDK_CONTEXT_JSON: JSON.stringify({ identity93 }) }
  });
  const read = name => {
    const file = join(out, "KingdomStack" + name + ".template.json");
    return existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : null;
  };
  return { dev: read("ApiDev"), prod: read("ApiProd"), identity: read("IdentityProd") };
}
const base = synth(), prepare = synth("prepare"), split = synth("isolated");
assert.ok(base.dev && base.prod && prepare.identity && split.identity);
assert.equal(base.identity, null);
assert.deepEqual(base.dev, prepare.dev);
assert.deepEqual(base.dev, split.dev);
assert.deepEqual(base.prod, prepare.prod);
assert.deepEqual(prepare.identity, split.identity);
const standalone = execFileSync(process.execPath, ["--import", "tsx", "bin/prepare93.ts"]);
assert.deepEqual(JSON.parse(standalone), prepare.identity);
assert.deepEqual(standalone, readFileSync("../identity93/identity.json"));
console.log("Standalone identity template SHA256", createHash("sha256").update(standalone).digest("hex"));
const resources = Object.values(split.identity.Resources);
const get = type => resources.find(r => r.Type === "AWS::Cognito::" + type);
for (const type of ["UserPool", "UserPoolClient", "UserPoolDomain"]) {
  assert.equal(get(type).DeletionPolicy, "Retain");
  assert.equal(get(type).UpdateReplacePolicy, "Retain");
}
assert.equal(get("UserPool").Properties.DeletionProtection, "ACTIVE");
assert.equal(get("UserPool").Properties.MfaConfiguration, "OPTIONAL");
assert.equal(get("UserPool").Properties.AdminCreateUserConfig.AllowAdminCreateUserOnly, true);
assert.equal(resources.length, 3);
assert.deepEqual(Object.values(split.identity.Outputs).map(o => o.Export.Name).sort(),
  ["KingdomStackIdentityProd-ClientId", "KingdomStackIdentityProd-PoolId"]);
const client = get("UserPoolClient").Properties;
assert.deepEqual(client.CallbackURLs, ["https://kingdomstack.org/api/auth/callback"]);
assert.deepEqual(client.LogoutURLs, ["https://kingdomstack.org/"]);
assert.deepEqual(client.AllowedOAuthFlows, ["code"]);
assert.ok(client.GenerateSecret && client.EnableTokenRevocation);
const prod = JSON.stringify(split.prod);
assert.doesNotMatch(prod, /1mHZH5Kn6|4v0ndv46h41s4gojcbfou39njl|kingdom-stack-dev-|cognito-idp:|\/prod\/config/);
assert.doesNotMatch(JSON.stringify(split.identity.Outputs), /secret/i);
const api = Object.values(split.prod.Resources).find(r => r.Properties?.Environment?.Variables?.KS_IDENTITY_REALM);
const env = api.Properties.Environment.Variables;
assert.equal(env.KS_IDENTITY_REALM, "prod-v2");
assert.equal(env.KS_SSM_CONFIG_PATH, "/kingdom-stack/prod/identity-v2/config");
assert.equal(env.DataProtection__SsmPath, "/kingdom-stack/prod/identity-v2/data-protection");
assert.match(JSON.stringify(env.Cognito__Authority), /Fn::ImportValue/);
assert.ok(env.Cognito__ClientId["Fn::ImportValue"]);
assert.equal(env.Cognito__PublicOrigin, "https://kingdomstack.org");
console.log("PASS default, prepare, isolated templates, dev stable, prod-only pool and client, URLs, retention, SSM and IAM");
