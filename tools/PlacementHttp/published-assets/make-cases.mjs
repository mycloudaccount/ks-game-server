// Generates differential-v1.json: random reference sets (valid and broken) run through Studio's reference serializer
// (apps/studio/src/models/publishedAssets/manifest.ts at an editor commit, read with `git show`, never edited), so the
// C# twin (KingdomStackServer.Api/Publishing/PublishedAssets.cs) can be checked against the same text, hash, problems
// and publish-limit messages by `dotnet run --project tools/PlacementHttp -- --published-assets`.
//
// Run from an editor checkout that has node_modules (for esbuild):
//   node <server>/tools/PlacementHttp/published-assets/make-cases.mjs 1c4ecde
// Deterministic: the same commit gives the same file. The generator for broken sets follows Patches'
// tools/published-assets/differential.mjs; the limit sets are new and only contain valid references.
import { execFileSync } from "node:child_process";
import { createRequire } from "node:module";
import { mkdtempSync, writeFileSync } from "node:fs";
import { createHash } from "node:crypto";
import { dirname, join } from "node:path";
import { tmpdir } from "node:os";
import { fileURLToPath } from "node:url";

const ref = process.argv[2] ?? "1c4ecde";
const commit = execFileSync("git", ["rev-parse", ref], { encoding: "utf8" }).trim();
const { build } = createRequire(join(process.cwd(), "package.json"))("esbuild");
const dir = mkdtempSync(join(tmpdir(), "rosie-published-assets-"));
const source = join(dir, "manifest.ts");
writeFileSync(source, execFileSync("git", ["show", `${commit}:apps/studio/src/models/publishedAssets/manifest.ts`], { encoding: "utf8" }));
const bundled = await build({ entryPoints: [source], bundle: true, write: false, format: "esm", platform: "node" });
writeFileSync(join(dir, "manifest.mjs"), bundled.outputFiles[0].text);
const ts = await import("file:///" + join(dir, "manifest.mjs").replace(/\\/g, "/"));

let seed = 155155155;
const rnd = () => ((seed = (seed * 1664525 + 1013904223) >>> 0) / 2 ** 32);
const pick = (list) => list[Math.floor(rnd() * list.length)];
const hex = () => Array.from({ length: 64 }, () => "0123456789abcdef"[Math.floor(rnd() * 16)]).join("");
const sometimes = (p) => rnd() < p;
const ids = ["voxel-env-01", "voxel-env-09", "img-7f3a", "img-abcdefgh1", "a.b_c-d", "x".repeat(80), "x".repeat(81), "bad id", "", "a/b", "__proto__"];
const soundIds = ["sounds_ui_click_pop", "forest_theme", "z", "a b", "s".repeat(81)];
const types = ["image/webp", "image/png", "image/jpeg", "image/gif", "text/html"];
const stypes = ["audio/mpeg", "audio/ogg", "audio/wav", "audio/mp4", "audio/flac"];
const roles = ["effect-cue", "story-screen-cue", "story-screen-music", "other"];
const fmt = (n) => (n / 100).toFixed(2);

function variant(contentHash) {
  const fit = sometimes(0.1) ? "stretch" : pick(["cover", "contain"]);
  const w = sometimes(0.1) ? pick([0, 9000, 1280, 1.5]) : 1600;
  const h = sometimes(0.1) ? pick([0, 9000, 720]) : 900;
  const fx = sometimes(0.1) ? pick([-1, 101, 50.5]) : Math.floor(rnd() * 101);
  const fy = Math.floor(rnd() * 101);
  const cover = fit !== "contain";
  const hashPart = sometimes(0.05) ? hex() : contentHash;
  const sizePart = sometimes(0.05) ? "1600x901" : `${w}x${h}`;
  const key = `v1:${hashPart}:${fit}:${cover ? `${fmt(Number.isFinite(fx) ? Math.max(0, fx) : 0)},${fmt(fy)}` : "centred"}:${sizePart}`;
  const v = { key, fit, w, h, type: sometimes(0.08) ? pick(types) : "image/webp", bytes: sometimes(0.08) ? pick([0, -1, 1.5, 70_000_000]) : 1 + Math.floor(rnd() * 500_000), bytesHash: sometimes(0.05) ? "nothex" : hex() };
  if (fit === "contain") {
    if (sometimes(0.05)) v.focus = { x: 1, y: 1 };
  } else if (!sometimes(0.05)) v.focus = { x: fx, y: fy };
  return v;
}
function image() {
  const contentHash = sometimes(0.05) ? "short" : hex();
  const id = sometimes(0.25) ? pick(ids) : pick(ids.slice(0, 4));
  const variants = Array.from({ length: Math.floor(rnd() * 4) }, () => variant(contentHash));
  if (variants.length && sometimes(0.3)) variants.push({ ...variants[0] });
  if (variants.length && sometimes(0.15)) variants.push({ ...variants[0], bytesHash: hex() });
  return { library: sometimes(0.05) ? "other" : pick(["curated", "creator"]), id, contentHash, variants };
}
function sound() {
  return {
    id: pick(soundIds),
    contentHash: sometimes(0.05) ? "x" : hex(),
    type: sometimes(0.08) ? pick(stypes) : "audio/mpeg",
    bytes: sometimes(0.05) ? pick([0, 70_000_000]) : 1 + Math.floor(rnd() * 1_000_000),
    bytesHash: sometimes(0.05) ? "bad" : hex(),
    decodedBytes: sometimes(0.05) ? 0 : 1 + Math.floor(rnd() * 5_000_000),
    durationMs: sometimes(0.05) ? 0 : 1 + Math.floor(rnd() * 600_000),
    roles: sometimes(0.05) ? [] : Array.from({ length: 1 + Math.floor(rnd() * 3) }, () => (sometimes(0.05) ? "other" : pick(roles.slice(0, 3)))),
  };
}
function referenceSet() {
  const images = Array.from({ length: Math.floor(rnd() * 4) }, image);
  const sounds = Array.from({ length: Math.floor(rnd() * 4) }, sound);
  if (images.length && sometimes(0.3)) images.push(structuredClone(pick(images)));
  if (sounds.length && sometimes(0.3)) sounds.push({ ...pick(sounds), roles: [pick(roles.slice(0, 3))] });
  if (images.length && sometimes(0.1)) images.push({ ...structuredClone(pick(images)), contentHash: hex() });
  return { worldId: sometimes(0.05) ? pick(["bad id", "", "w".repeat(81), "__proto__"]) : pick(["world-1234", "w", "a.b_c"]), images, sounds };
}
// Valid references near and past every publish limit.
function limitSet() {
  const images = Array.from({ length: Math.floor(rnd() * 6) }, (_, i) => {
    const contentHash = hex();
    return {
      library: pick(["curated", "creator"]), id: `img-${i}`, contentHash,
      variants: Array.from({ length: Math.floor(rnd() * 15) }, (_, j) => {
        const [w, h] = sometimes(0.1) ? pick([[1280, 720], [1600, 901], [800, 450]]) : [1600, 900];
        return { key: `v1:${contentHash}:cover:0.50,${fmt(j)}:${w}x${h}`, fit: "cover", focus: { x: 50, y: j }, w, h, type: "image/webp", bytes: 1 + Math.floor(rnd() * (sometimes(0.1) ? 3_000_000 : 400_000)), bytesHash: hex() };
      }),
    };
  });
  const sounds = Array.from({ length: Math.floor(rnd() * (sometimes(0.1) ? 70 : 8)) }, (_, i) => ({
    id: `snd-${i}`, contentHash: hex(), type: "audio/mpeg",
    bytes: 1 + Math.floor(rnd() * (sometimes(0.15) ? 6_000_000 : 1_000_000)), bytesHash: hex(),
    decodedBytes: 1 + Math.floor(rnd() * (sometimes(0.15) ? 90_000_000 : 5_000_000)),
    durationMs: 1 + Math.floor(rnd() * (sometimes(0.2) ? 900_000 : 8_000)),
    roles: sometimes(0.5) ? ["effect-cue"] : [pick(roles.slice(0, 3)), pick(roles.slice(0, 3))],
  }));
  return { worldId: "world-limits", images, sounds };
}

const cases = [];
const record = (set) => {
  const r = ts.canonicalAssetsPayload(set.worldId, structuredClone(set.images), structuredClone(set.sounds));
  const entry = { worldId: set.worldId, images: set.images, sounds: set.sounds, text: r.text ?? null, problems: r.problems };
  if (r.text !== undefined) {
    entry.sha256 = createHash("sha256").update(r.text, "utf8").digest("hex");
    const parsed = JSON.parse(r.text);
    entry.limitProblems = ts.checkPublishLimits(parsed.images, parsed.sounds);
  }
  cases.push(entry);
};
for (let i = 0; i < 700; i++) record(referenceSet());
for (let i = 0; i < 40; i++) record(limitSet());
const out = {
  schema: 1,
  note: "Differential cases for the published-assets canonical form, generated by make-cases.mjs from manifest.ts. Not hand-edited.",
  source: { file: "apps/studio/src/models/publishedAssets/manifest.ts", commit },
  cases,
};
const target = join(dirname(fileURLToPath(import.meta.url)), "differential-v1.json");
writeFileSync(target, JSON.stringify(out) + "\n");
const accepted = cases.filter((c) => c.text !== null).length;
const limited = cases.filter((c) => c.limitProblems?.length).length;
console.log(`${cases.length} cases from ${commit}: ${accepted} accepted (${limited} over a limit), ${cases.length - accepted} refused -> ${target}`);
