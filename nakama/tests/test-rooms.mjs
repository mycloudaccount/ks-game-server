// Checks that Nakama rooms are kept apart by stage (dev and prod share one Nakama server).
// Needs a running Nakama with the modules built from this repo. Defaults target local Docker; set
// NAKAMA_URL and NAKAMA_HTTP_KEY to test another server. Prints PASS/FAIL per check, never the keys.
// It creates a few test accounts (test-user-...), so use a local Nakama, not the shared server.
// Run: node nakama/tests/test-rooms.mjs
const base = process.env.NAKAMA_URL ?? "http://127.0.0.1:7350";
const httpKey = process.env.NAKAMA_HTTP_KEY ?? "local-http-key";
const results = [];
const check = (name, ok, detail = "") => { results.push(ok); console.log(`${ok ? "PASS" : "FAIL"}  ${name}${detail ? "  (" + detail + ")" : ""}`); };

async function issue(sub, stage) {
  const body = { sub, displayName: sub };
  if (stage !== undefined) body.stage = stage;
  const response = await fetch(`${base}/v2/rpc/issue_session?unwrap&http_key=${httpKey}`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) });
  const text = await response.text();
  return { status: response.status, json: response.ok ? JSON.parse(text) : undefined, text };
}
async function findMatch(token, payload) {
  const response = await fetch(`${base}/v2/rpc/find_match?unwrap`, { method: "POST", headers: { authorization: `Bearer ${token}`, "content-type": "application/json" }, body: JSON.stringify(payload) });
  const text = await response.text();
  return { status: response.status, matchId: response.ok ? JSON.parse(text).matchId : undefined, text };
}
const vars = (token) => JSON.parse(Buffer.from(token.split(".")[1], "base64url").toString()).vrs;
const room = { world: "forgotten-kingdom", scene: "overworld" };

const dev1 = await issue("test-user-aaaaaa", "dev");
const dev2 = await issue("test-user-bbbbbb", "dev");
const prod1 = await issue("test-user-cccccc", "prod");
const none = await issue("test-user-dddddd");
const nul = await issue("test-user-eeeeee", null);
check("sessions are issued for dev, prod, no stage and null stage", [dev1, dev2, prod1, none, nul].every((s) => s.status === 200 && s.json?.token));
check("the token carries the stage as a session variable", vars(dev1.json.token)?.stage === "dev" && vars(prod1.json.token)?.stage === "prod", JSON.stringify(vars(dev1.json.token)));
check("no stage means no session variable", !vars(none.json.token)?.stage && !vars(nul.json.token)?.stage);

const a = await findMatch(dev1.json.token, room);
const b = await findMatch(dev2.json.token, room);
const c = await findMatch(prod1.json.token, room);
const d = await findMatch(none.json.token, room);
check("find_match works for every session", [a, b, c, d].every((m) => m.status === 200 && m.matchId), [a.status, b.status, c.status, d.status].join(","));
check("two dev players in the same world and scene share a room", a.matchId === b.matchId);
check("a prod player in the same world and scene gets a different room", c.matchId !== a.matchId);
check("a session with no stage keeps its own (old) room", d.matchId !== a.matchId && d.matchId !== c.matchId);
const again = await findMatch(prod1.json.token, room);
check("asking again gives the same room (it is stable)", again.matchId === c.matchId);
const forged = await findMatch(dev1.json.token, { ...room, stage: "prod" });
check("a stage in the find_match payload is ignored", forged.matchId === a.matchId);
const otherScene = await findMatch(dev1.json.token, { world: "forgotten-kingdom", scene: "valley" });
check("a different scene is a different room", otherScene.matchId !== a.matchId);
const bad = await issue("test-user-ffffff", "Bad Stage!");
check("an invalid stage is rejected when issuing a session", bad.status === 400, `HTTP ${bad.status}`);
const direct = await fetch(`${base}/v2/rpc/issue_session?unwrap`, { method: "POST", headers: { authorization: `Bearer ${dev1.json.token}`, "content-type": "application/json" }, body: JSON.stringify({ sub: "test-user-gggggg", stage: "prod" }) });
check("a signed-in client cannot call issue_session to change its stage", direct.status !== 200, `HTTP ${direct.status}`);

console.log(results.every(Boolean) ? "\nALL PASSED" : "\nSOME FAILED");
process.exit(results.every(Boolean) ? 0 : 1);
