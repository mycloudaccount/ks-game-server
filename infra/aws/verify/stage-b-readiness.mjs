// Offline Stage B transition contract. No CLI, network, config load or writes.
// Output is deliberately independent of account identifiers and parameter values.
import { createHash } from "node:crypto";

const root = "/kingdom-stack/dev/config/";
const owners = "CreatorLibrary/AllowedOwners";
const scope = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
const digest = value => createHash("sha256").update(value).digest("hex");

// Pin is supplied independently of the SSM response. Hash the sorted comma-separated
// normalized Cognito scopes with no trailing newline. No caller-supplied count override.
export function stageBReady(phase, environment, parameters, pin) {
  if (!["before", "staged", "active", "restored"].includes(phase)) return false;
  if (!environment || !Array.isArray(parameters)) return false;
  const env = Object.entries(environment).filter(([key]) =>
    /^(CreatorLibrary|CuratedMedia|PublishingCatalog)(__|:)(Enabled|AllowedOwners|OpenToAll)($|__|:)/i.test(key));
  if (env.length !== 3 || environment.PublishingCatalog__Enabled !== "false" ||
      environment.CuratedMedia__Enabled !== "true" ||
      environment.CreatorLibrary__Enabled !== (phase === "active" ? "true" : "false")) return false;
  const media = [];
  for (const p of parameters) {
    if (!p || typeof p.Name !== "string" || !p.Name.startsWith(root)) return false;
    const key = p.Name.slice(root.length);
    if (/^(CreatorLibrary|CuratedMedia|PublishingCatalog)(\/|:)(Enabled|AllowedOwners|OpenToAll)($|\/|:)/i.test(key))
      media.push(p);
  }
  const catalog = media.filter(p => p.Name === root + "PublishingCatalog/Enabled");
  if (catalog.length !== 1 || catalog[0].Type !== "String" || catalog[0].Value !== "true") return false;
  if (phase === "before" || phase === "restored") return media.length === 1;
  const list = media.find(p => p.Name === root + owners);
  if (media.length !== 2 || list?.Type !== "String" || typeof list.Value !== "string") return false;
  const ids = list.Value.split(",");
  return ids.length === 2 && ids[0] !== ids[1] && ids.every(id => scope.test(id)) &&
    digest(ids.sort().join(",")) === pin;
}
