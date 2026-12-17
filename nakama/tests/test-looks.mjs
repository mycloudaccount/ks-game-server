// Loads the compiled Nakama module and checks sanitizeLook on good and bad looks.
// Run after building the modules: cd nakama/modules && npm run build && node ../tests/test-looks.mjs
import { readFileSync } from "node:fs";
import vm from "node:vm";
const source = readFileSync(new URL("../modules/build/index.js", import.meta.url), "utf8");
const context = {};
vm.createContext(context);
vm.runInContext(`${source}\nthis.sanitizeLook = sanitizeLook;`, context);
const sanitize = context.sanitizeLook;

const good = {
  selectedPackId: "meshtint-characters",
  recipe: {
    gender: "male",
    skinToneId: "walnut",
    hairTextureId: "hair_brown",
    enabledAttachmentCategories: ["bracer", "shuriken"],
    selectedModelIds: { hair: "hair_male_02", bracer: "bracer_01", shuriken: "shuriken_01", face: undefined },
    extra: "dropped",
  },
  attachmentPositionOffsets: { bracer_01: { x: 1, y: 2, z: 5000 } },
  attachmentRotationOffsets: {},
  notAField: { anything: true },
};
const cases = [
  ["good look", good, "ok"],
  ["null is the default", null, "null"],
  ["missing pack id uses the approved pack", { recipe: { selectedModelIds: { hair: "hair_male_01" } } }, "ok"],
  ["other pack", { ...good, selectedPackId: "someone-elses-pack" }, "invalid"],
  ["URL as a part id", { ...good, recipe: { ...good.recipe, selectedModelIds: { hair: "https://evil.example/x.glb" } } }, "invalid"],
  ["path as a part id", { ...good, recipe: { ...good.recipe, selectedModelIds: { hair: "../../secret" } } }, "invalid"],
  ["unknown category", { ...good, recipe: { ...good.recipe, selectedModelIds: { jetpack: "jetpack_01" } } }, "invalid"],
  ["unknown enabled category", { ...good, recipe: { ...good.recipe, enabledAttachmentCategories: ["jetpack"] } }, "invalid"],
  ["texture id with a slash", { ...good, recipe: { ...good.recipe, textureId: "a/b" } }, "invalid"],
  ["NaN offset", { ...good, attachmentPositionOffsets: { bracer_01: { x: "NaN", y: 0, z: 0 } } }, "invalid"],
  ["too many offsets", { ...good, attachmentRotationOffsets: Object.fromEntries(Array.from({ length: 33 }, (_, i) => [`item_${i}`, { x: 0, y: 0, z: 0 }])) }, "invalid"],
  ["not an object", "hello", "invalid"],
];
let failed = 0;
for (const [name, input, expected] of cases) {
  const result = sanitize(input);
  const got = result === undefined ? "invalid" : result === null ? "null" : "ok";
  const pass = got === expected;
  if (!pass) failed++;
  console.log(`${pass ? "PASS" : "FAIL"} ${name}: ${got}`);
}
const cleaned = sanitize(good);
console.log(`cleaned good look: ${JSON.stringify(cleaned)}`);
console.log(failed === 0 ? "all passed" : `${failed} failed`);
process.exit(failed === 0 ? 0 : 1);
