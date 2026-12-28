// A stand-in for the AWS CLI in dev-verify.test.mjs: answers from a fixture and logs every call. Offline only.
import { appendFileSync, readFileSync } from "node:fs";

const args = process.argv.slice(2);
const fixture = JSON.parse(readFileSync(process.env.KS_VERIFY_FIXTURE, "utf8"));
appendFileSync(process.env.KS_VERIFY_LOG, JSON.stringify(args) + "\n");
const op = `${args[0]} ${args[1]}`;
const fail = (code) => { process.stderr.write(`An error occurred (${code}) when calling the operation: User arn:aws:iam::111111111111:user/someone is not authorized\n`); process.exit(254); };
if (fixture.deny?.includes(op)) fail("AccessDenied");
if (op === "iam simulate-principal-policy") {
  const input = JSON.parse(args[args.indexOf("--cli-input-json") + 1]);
  const key = `${input.PolicySourceArn} ${input.ActionNames[0]} ${input.ResourceArns[0]}`;
  const decision = fixture.simulate?.[key] ?? fixture.simulateDefault?.[input.ActionNames[0]] ?? "implicitDeny";
  process.stdout.write(JSON.stringify({ EvaluationResults: [{ EvalActionName: input.ActionNames[0], EvalDecision: decision }] }));
} else if (op in fixture.answers) {
  process.stdout.write(JSON.stringify(fixture.answers[op]));
} else fail("ResourceNotFoundException");
