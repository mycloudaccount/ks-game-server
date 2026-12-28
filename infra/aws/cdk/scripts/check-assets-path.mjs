// #155 deployment prep (Rosie, #71 review item 4): proves the published-assets behavior can't take Explorer's or
// Studio's own files. It reads the planned distribution's behaviors from cdk.out.creator-plan (in order, as
// CloudFront evaluates them), lists every file of a real editor build (dist/), and routes each request path with
// CloudFront's path-pattern rules (case-sensitive; * is zero or more characters including /, ? exactly one). No AWS call.
// Run: node scripts/check-assets-path.mjs <editor dist directory>
import fs from "node:fs";
import path from "node:path";
const dist = process.argv[2];
if (!dist || !fs.existsSync(path.join(dist, "index.html"))) { console.error("usage: node scripts/check-assets-path.mjs <editor dist with index.html>"); process.exit(64); }
const template = JSON.parse(fs.readFileSync("cdk.out.creator-plan/KingdomStackApiDev.template.json", "utf8"));
const config = Object.values(template.Resources).find((r) => r.Type === "AWS::CloudFront::Distribution").Properties.DistributionConfig;
const behaviors = config.CacheBehaviors.map((b) => ({ pattern: b.PathPattern, origin: b.TargetOriginId }));
let passed = 0;
const fail = (text) => { console.error(`FAIL assets path: ${text}`); process.exit(1); };
const check = (ok, text) => { if (!ok) fail(text); passed++; console.log(`ok ${passed}: ${text}`); };
const toRegex = (pattern) => new RegExp("^" + pattern.split("").map((c) => (c === "*" ? ".*" : c === "?" ? "." : c.replace(/[.+^${}()|[\]\\]/g, "\\$&"))).join("") + "$");
const route = (url, list = behaviors) => list.find((b) => toRegex(b.pattern).test(url))?.pattern ?? "(default: site bucket)";
// The matcher itself, on CloudFront's documented examples.
check(toRegex("/images/*.jpg").test("/images/a/b.jpg") && !toRegex("/images/*.jpg").test("/Images/a.jpg") && toRegex("/a?c").test("/abc") && !toRegex("/a?c").test("/ac"),
  "the matcher follows CloudFront's rules (* spans /, ? is one character, case-sensitive)");
const files = [];
const walk = (dir) => { for (const e of fs.readdirSync(dir, { withFileTypes: true })) { const p = path.join(dir, e.name); if (e.isDirectory()) walk(p); else files.push("/" + path.relative(dist, p).split(path.sep).join("/")); } };
walk(dist);
const rootAssets = files.filter((f) => f.startsWith("/assets/"));
check(rootAssets.length > 0, `the build has Explorer files under /assets/ at the site root (${rootAssets.length}, e.g. ${rootAssets[0]})`);
const assetsBehavior = behaviors.find((b) => b.pattern.startsWith("/assets/"));
check(assetsBehavior?.pattern === "/assets/????????????????/*", `the published-assets behavior is ${assetsBehavior?.pattern}`);
const misrouted = files.filter((f) => route(f) !== "(default: site bucket)");
check(misrouted.length === 0, `every one of the ${files.length} built files (Explorer and /studio/) goes to the site bucket, none to the API${misrouted.length ? ": " + misrouted.slice(0, 5).join(", ") : ""}`);
const version = "0123456789abcdef", hash = "a".repeat(64);
for (const url of [`/assets/${version}/manifest.json`, `/assets/${version}/${hash}`])
  check(route(url) === assetsBehavior.pattern, `${url.replace(hash, "{sha256}")} goes to the API's published-assets behavior`);
check(route(`/chunks/${version}/valley/0.json`) === "/chunks/*" && route("/api/worlds") === "/api/*", "chunks and the API keep their behaviors");
// The finding this fixes: the earlier plan's /assets/* would have sent Explorer's own files to the API.
const earlier = behaviors.map((b) => (b === assetsBehavior ? { ...b, pattern: "/assets/*" } : b));
const taken = files.filter((f) => route(f, earlier) === "/assets/*");
check(taken.length === rootAssets.length, `with the earlier /assets/* pattern, all ${taken.length} root /assets/ files (Explorer's scripts, styles and images) would have gone to the API`);
console.log(`ASSETS PATH CHECKS PASS (${passed})`);
