"""Run from repository root with python -B infra/aws/identity93/test_create.py."""
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
import create as c

SHA = "a" * 40
POOL = "us-east-1_example"
ARN = c.TARGET[:-1] + "example"
FILES = [c.DIR + "create.py", c.DIR + "test_create.py"]
ENV = dict(GITHUB_SHA=SHA, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch",
           GITHUB_RUN_ATTEMPT="1", GITHUB_REPOSITORY=c.REPO, GITHUB_WORKFLOW_SHA=SHA,
           GITHUB_WORKFLOW_REF=f"{c.REPO}/{c.WORKFLOW}@refs/heads/main", GITHUB_RUN_ID="42",
           DEPLOY_ROLE=c.ROLE + "ks-github-api-deploy", GH_TOKEN="fixture")
BODY = c.TEMPLATE.read_bytes()
MISSING = {"Code": "ValidationError", "Message": "Stack with id KingdomStackIdentityProd does not exist"}
ERROR = json.dumps(MISSING)
PROBES = {
    "exists": (0, json.dumps({"Stacks": [{"StackName": c.STACK}]}), "", "target stack present"),
    "empty": (0, '{"Stacks":[]}', "", "malformed response"),
    "access": (254, "", json.dumps(dict(MISSING, Code="AccessDenied")), "access denied"),
    "unknown": (254, "", json.dumps(dict(MISSING, Code="Throttling")), "unknown response"),
    "other": (254, "", ERROR.replace(c.STACK, "KingdomStackApiProd"), "unknown response"),
    "suffix": (254, "", ERROR.replace("exist", "exist today"), "unknown response"),
    "exit": (255, "", ERROR, "unknown response"),
    "mixed": (254, "unexpected", ERROR, "malformed response"),
    "legacy": (254, "", "An error occurred (ValidationError) when calling the DescribeStacks "
               "operation: " + MISSING["Message"], "malformed response"),
    "truncated": (254, "", ERROR[:-1], "malformed response"),
    "duplicate": (254, "", '{"Code":"AccessDenied",' + ERROR[1:], "malformed response"),
    "array": (254, "", "[" + ERROR + "]", "malformed response"),
    "missing_code": (254, "", json.dumps({"Message": MISSING["Message"]}), "malformed response"),
    "extra": (254, "", json.dumps(dict(MISSING, Error="AccessDenied")), "unknown response"),
    "type": (254, "", json.dumps(dict(MISSING, Type="Receiver")), "unknown response"),
}


class Offline(unittest.TestCase):
    def exercise(self, case):
        self.writes = []
        heads = iter([SHA, "moved" if case == "race" else SHA])

        def local(*cmd):
            if cmd[1] == "rev-list":
                return SHA + " " + ("old" if case == "parent" else c.BASE)
            if cmd[1] == "diff":
                return "\n".join(FILES + (["api.yml"] if case == "scope" else []))
            if cmd[1] == "status":
                return ""
            if cmd[-1] == ".sha":
                return next(heads)
            run = {"status": "in_progress", "id": 42}
            return json.dumps({"workflow_runs": [run] * (2 if case == "busy" else 1)})

        def fake(cmd, env, **kwargs):
            self.assertNotIn("GH_TOKEN", env)
            op = cmd[2]
            if op == "assume-role":
                self.assertLess(len(cmd[cmd.index("--policy") + 1]), 2049)
                data = {"Credentials": dict(AccessKeyId="x", SecretAccessKey="x", SessionToken="x")}
            elif op == "get-role":
                trust = dict(Effect="Allow", Action="sts:AssumeRole",
                             Principal={"Service": "cloudformation.amazonaws.com"})
                data = {"Role": dict(Arn=c.EXEC, AssumeRolePolicyDocument={
                    "Statement": [] if case == "trust" else [trust]})}
            elif op == "simulate-principal-policy":
                data = {"EvaluationResults": [
                    dict(EvalActionName=a, EvalDecision="implicitDeny" if case == "denied" else "allowed")
                    for a in cmd[cmd.index("--action-names")+1:cmd.index("--output")]]}
            elif op == "describe-stacks":
                name = cmd[4]
                if name == c.STACK:
                    self.assertEqual(cmd[5:7], ["--cli-error-format", "json"])
                    if case in PROBES:
                        return subprocess.CompletedProcess(cmd, *PROBES[case][:3])
                    error = json.dumps(dict(MISSING, Type="Sender")) if case == "sender" else ERROR
                    return subprocess.CompletedProcess(cmd, 254, "", error)
                if name in c.APIS:
                    data = {"Stacks": [dict(StackName=name, StackStatus="UPDATE_COMPLETE",
                                            Changed=bool(self.writes) and case == "api")]}
                else:
                    outputs = [dict(OutputKey=k, ExportName=c.STACK + "-" + k, OutputValue=v)
                               for k, v in [("PoolId", POOL), ("ClientId", "client")]]
                    data = {"Stacks": [dict(StackId=ARN, RoleARN=c.EXEC, EnableTerminationProtection=True,
                                            StackStatus="CREATE_FAILED" if case == "failed" else "CREATE_COMPLETE",
                                            Outputs=[] if case == "exports" else outputs)]}
            elif op == "create-stack":
                self.writes.append(cmd)
                self.assertEqual(cmd[4], c.STACK)
                self.assertEqual(cmd[6], c.EXEC)
                self.assertEqual(cmd[8].encode(), BODY)
                self.assertEqual(cmd[cmd.index("--resource-types")+1:cmd.index("--output")],
                                 list(c.TYPES.values()))
                if case == "timeout":
                    return subprocess.CompletedProcess(cmd, 1, "", "timeout")
                data = {"StackId": ARN}
            elif op == "get-template":
                data = {"TemplateBody": "{}" if case == "stored" else BODY.decode()}
            elif op == "list-stack-resources":
                ids = dict(Pool=POOL, Web="client", Domain="kingdomstack-prod-897154406373")
                rows = [dict(LogicalResourceId=k, PhysicalResourceId=ids[k], ResourceType=t,
                             ResourceStatus="CREATE_COMPLETE") for k, t in c.TYPES.items()]
                data = {"StackResourceSummaries": rows[:2] if case == "missing" else rows}
            elif op == "list-user-pool-clients":
                data = [] if case == "client" else ["client"]
            elif op == "list-users":
                data = int(case == "occupied")
            else:
                self.fail(op)
            return subprocess.CompletedProcess(cmd, 0, json.dumps(data), "")

        env = dict(ENV)
        if case == "rerun":
            env["GITHUB_RUN_ATTEMPT"] = "2"
        if case == "branch":
            env["GITHUB_REF"] = "refs/heads/dev"
        with (patch.object(c, "ENV", env), patch.object(c, "local", local),
              patch.object(subprocess, "run", fake),
              patch.object(Path, "read_bytes", return_value=BODY + (b" " if case == "hash" else b""))):
            c.create()

    def test_success(self):
        self.exercise("pass")
        self.assertEqual(len(self.writes), 1)

    def test_sender(self):
        self.exercise("sender")
        self.assertEqual(len(self.writes), 1)

    def test_probe_scope(self):
        with patch.object(subprocess, "run") as run, self.assertRaisesRegex(SystemExit, "Unexpected absence"):
            c.aws({}, "cloudformation", "describe-stacks", "--stack-name", c.APIS[0], absence=True)
        run.assert_not_called()


def refusal(case, count):
    def test(self):
        with self.assertRaises(SystemExit) as stopped:
            self.exercise(case)
        if case in PROBES:
            self.assertIn("DescribeStacks: " + PROBES[case][3], str(stopped.exception))
            self.assertNotIn(c.STACK, str(stopped.exception))
        self.assertEqual(len(self.writes), count)
    return test


for name in [*"parent scope busy race branch rerun hash trust denied".split(), *PROBES]:
    setattr(Offline, "test_" + name, refusal(name, 0))
for name in "timeout failed exports stored missing client occupied api".split():
    setattr(Offline, "test_" + name, refusal(name, 1))

if __name__ == "__main__":
    unittest.main()
