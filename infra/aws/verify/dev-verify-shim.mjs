// A stand-in for the AWS CLI in dev-verify.test.mjs: answers from a fixture and logs every call. Offline only.
import { appendFileSync, readFileSync, writeFileSync } from "node:fs";

const args = process.argv.slice(2);
const fixture = JSON.parse(readFileSync(process.env.KS_VERIFY_FIXTURE, "utf8"));
appendFileSync(process.env.KS_VERIFY_LOG, JSON.stringify(args) + "\n");
const op = `${args[0]} ${args[1]}`;
const fail = (code) => { process.stderr.write(`An error occurred (${code}) when calling the operation: User arn:aws:iam::111111111111:user/someone is not authorized\n`); process.exit(254); };
if (fixture.deny?.includes(op)) fail("AccessDenied");
if (op === "s3api get-object") {
  // dev-verify's curated check: the object's bytes go to the outfile (the last argument before the fixed tail).
  const key = args[args.indexOf("--key") + 1];
  if (!(key in (fixture.objects ?? {}))) fail("NoSuchKey");
  writeFileSync(args[args.indexOf("--key") + 2], fixture.objects[key]);
  process.stdout.write(JSON.stringify({ ContentLength: fixture.objects[key].length }));
} else if (op === "s3api head-object") {
  // stage2-probe.test.mjs: "200" answers, anything else fails with that code ("404", "403").
  const key = `${args[args.indexOf("--bucket") + 1]}/${args[args.indexOf("--key") + 1]}`;
  const status = fixture.headObject?.[key] ?? "404";
  if (status !== "200") fail(status);
  process.stdout.write(JSON.stringify({ ContentLength: 1 }));
} else if (op === "iam simulate-principal-policy") {
  const input = JSON.parse(args[args.indexOf("--cli-input-json") + 1]);
  const prefix = input.ContextEntries?.find((e) => e.ContextKeyName === "s3:prefix")?.ContextKeyValues?.[0];
  const inm = input.ContextEntries?.some((e) => e.ContextKeyName === "s3:if-none-match") ? " if-none-match" : input.ResourcePolicy ? " no-if-none-match" : "";
  const key = `${input.PolicySourceArn} ${input.ActionNames[0]} ${input.ResourceArns[0]}${prefix ? ` ${prefix}` : ""}${inm}`;
  const decision = fixture.simulate?.[key] ?? fixture.simulateDefault?.[input.ActionNames[0]] ?? "implicitDeny";
  process.stdout.write(JSON.stringify({ EvaluationResults: [{ EvalActionName: input.ActionNames[0], EvalDecision: decision }] }));
} else if (op in fixture.answers) {
  process.stdout.write(JSON.stringify(fixture.answers[op]));
} else fail("ResourceNotFoundException");
