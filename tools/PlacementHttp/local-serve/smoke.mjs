// #155: end-to-end smoke test of the real local server over HTTP (real Kestrel on 127.0.0.1, in-memory storage).
// It starts `PlacementHttp --serve`, then saves the Story Screens fixture world, previews, publishes, reads the world
// details, the verified manifest and every listed body, unpublishes, and checks that the assets are revoked (404).
// Run from the server root (Node 20+, .NET 10):  node tools/PlacementHttp/local-serve/smoke.mjs
// Client developers can copy the start/read-first-line part to drive their own tests against the same host.
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { createHash } from "node:crypto";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..", "..");
const server = spawn("dotnet", ["run", "-c", "Release", "--project", "tools/PlacementHttp", "--", "--serve"], { cwd: root, stdio: ["pipe", "pipe", "inherit"] });
const info = await new Promise((resolve, reject) => {
  let buffer = "";
  server.stdout.on("data", (chunk) => {
    buffer += chunk;
    for (const line of buffer.split("\n")) if (line.trim().startsWith("{\"origin\"")) resolve(JSON.parse(line));
  });
  server.on("exit", (code) => reject(new Error(`server exited ${code}`)));
});
const { origin, userHeader } = info;
const call = async (method, path, body, user = "owner") => {
  const response = await fetch(origin + path, {
    method, redirect: "error",
    headers: { ...(user ? { [userHeader]: user } : {}), ...(body ? { "content-type": "application/json" } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  return { status: response.status, headers: response.headers, bytes: Buffer.from(await response.arrayBuffer()) };
};
const json = (r) => JSON.parse(r.bytes.toString("utf8"));
const sha = (bytes) => createHash("sha256").update(bytes).digest("hex");
let steps = 0;
const step = (text) => console.log(`ok ${++steps} ${text}`);
try {
  const world = JSON.parse(readFileSync(join(here, "story-world.json"), "utf8"));
  assert.equal((await call("POST", "/api/games", { gameId: "story", name: "Story", document: world })).status, 200);
  step("save the Story Screens world");
  const preview = json(await call("POST", "/api/worlds/preview-chunks", { gameId: "story", sceneId: "valley", cx: [0] }));
  const published = json(await call("POST", "/api/worlds/publish", { gameId: "story", operationId: "smoke-1", placementTicket: preview.placementTicket }));
  step(`publish ${published.worldId} version ${published.version}`);
  const details = json(await call("GET", `/api/worlds/${published.worldId}`, undefined, null));
  assert.ok(details.storyScreens && details.assetsHash && details.assetsUrl === `/assets/${published.version}/manifest.json`);
  assert.ok(details.scenes[0].milestones.length >= 1);
  assert.equal(details.effects.v, 1);
  step("world details carry storyScreens, scenes[].milestones, effects (v1), assetsHash and assetsUrl");
  const manifest = await call("GET", `/assets/${published.version}/manifest.json`, undefined, null);
  assert.equal(manifest.status, 200);
  assert.equal(manifest.headers.get("cache-control"), "no-store");
  assert.equal(sha(manifest.bytes), details.assetsHash);
  step("the manifest hashes to assetsHash and is no-store");
  const payload = json(manifest);
  const listed = [...payload.images.flatMap((i) => i.variants.map((v) => [v.bytesHash, v.bytes])), ...payload.sounds.map((s) => [s.bytesHash, s.bytes])];
  for (const [hash, size] of listed) {
    const body = await call("GET", `/assets/${published.version}/${hash}`, undefined, null);
    assert.equal(body.status, 200);
    assert.equal(body.bytes.length, size);
    assert.equal(sha(body.bytes), hash);
  }
  step(`${listed.length} listed bodies match their size and SHA-256`);
  assert.equal((await call("GET", `/assets/${published.version}/${"0".repeat(64)}`, undefined, null)).status, 404);
  step("an unlisted body is 404");
  assert.ok([200, 204].includes((await call("DELETE", `/api/worlds/${published.worldId}`)).status));
  assert.equal((await call("GET", `/assets/${published.version}/manifest.json`, undefined, null)).status, 404);
  step("after unpublishing, the assets are revoked (404)");
  console.log(`SMOKE ALL PASS (${steps}) against ${origin}`);
} finally {
  server.stdin.write("stop\n");
  server.stdin.end();
}
