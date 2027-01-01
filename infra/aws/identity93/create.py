"""One reviewed squash, one manual prod run, one CreateStack request. No updates."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

REPO = "mycloudaccount/ks-game-server"
BASE = "20115392395978e0fd38b652244f30552d12578e"
WORKFLOW = ".github/workflows/identity93-create.yml"
DIR = "infra/aws/identity93/"
TEMPLATE = Path(DIR + "identity.json")
DIGEST = "5a13bbaf852d727c9f95022b96ec4549ce6b03ed1e27d091565b21881b5c7b5d"
STACK = "KingdomStackIdentityProd"
APIS = ["KingdomStackApiDev", "KingdomStackApiProd"]
ROLE = "arn:aws:iam::897154406373:role/"
CF = "arn:aws:cloudformation:us-east-1:897154406373:stack/"
TARGET = CF + STACK + "/*"
EXEC = ROLE + "cdk-hnb659fds-cfn-exec-role-897154406373-us-east-1"
TYPES = {"Pool": "AWS::Cognito::UserPool", "Web": "AWS::Cognito::UserPoolClient",
         "Domain": "AWS::Cognito::UserPoolDomain"}
ENV = os.environ


def require(ok, reason):
    if not ok:
        raise SystemExit(reason)


def local(*args):
    return subprocess.check_output(args, text=True, stderr=subprocess.DEVNULL).strip()


def review():
    sha = ENV["GITHUB_SHA"]
    expected = dict(GITHUB_REPOSITORY=REPO, GITHUB_REF="refs/heads/main",
                    GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_RUN_ATTEMPT="1",
                    GITHUB_WORKFLOW_REF=f"{REPO}/{WORKFLOW}@refs/heads/main",
                    GITHUB_WORKFLOW_SHA=sha, DEPLOY_ROLE=ROLE + "ks-github-api-deploy")
    require(all(ENV.get(k) == v for k, v in expected.items()), "Unexpected run")
    require(local("git", "rev-list", "--parents", "-1", "HEAD") == sha + " " + BASE,
            "Expected one reviewed squash on pinned main")
    files = {DIR + "create.py", DIR + "test_create.py"}
    require(set(local("git", "diff", "--name-only", BASE, sha).splitlines()) == files
            and not local("git", "status", "--porcelain"), "Unexpected files")
    body = TEMPLATE.read_bytes()
    require(hashlib.sha256(body).hexdigest() == DIGEST, "Template drift")
    api = "repos/" + REPO
    runs = json.loads(local("gh", "api", api + "/actions/runs?branch=main&per_page=100"))
    require([str(r["id"]) for r in runs["workflow_runs"] if r["status"] != "completed"]
            == [ENV["GITHUB_RUN_ID"]], "Unexpected main run")
    require(local("gh", "api", api + "/commits/main", "--jq", ".sha") == sha, "Stale head")
    return body.decode()


def allow(action, resource, **extra):
    return dict(Effect="Allow", Action=action, Resource=resource, **extra)


DEPLOY = [
    allow("cloudformation:CreateStack", TARGET, Condition={"StringEquals": {
        "cloudformation:RoleArn": EXEC}, "ForAllValues:StringEquals": {
        "cloudformation:ResourceTypes": list(TYPES.values())},
        "Null": {"cloudformation:ResourceTypes": "false"}}),
    allow(["cloudformation:DescribeStacks", "cloudformation:GetTemplate",
           "cloudformation:ListStackResources"], TARGET),
    allow("iam:PassRole", EXEC, Condition={"StringEquals": {
        "iam:PassedToService": "cloudformation.amazonaws.com"}})]
LOOKUP = [
    allow("cloudformation:DescribeStacks", [CF + x + "/*" for x in APIS]),
    allow(["iam:GetRole", "iam:SimulatePrincipalPolicy"], EXEC)]
CFN = "cloudformation"


def require_absent(result):
    # The CLI writes structured errors to stderr. Never log either response stream.
    malformed = "DescribeStacks: malformed response"

    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), malformed)
        return obj

    try:
        success = result.returncode == 0
        require(not (result.stderr if success else result.stdout).strip(), malformed)
        data = json.loads(result.stdout if success else result.stderr, object_pairs_hook=unique)
    except ValueError:
        raise SystemExit(malformed) from None
    require(isinstance(data, dict), malformed)
    if success:
        stacks = data.get("Stacks")
        require(isinstance(stacks, list) and len(stacks) == 1 and isinstance(stacks[0], dict)
                and stacks[0].get("StackName") == STACK, malformed)
        raise SystemExit("DescribeStacks: target stack present")
    code, message = data.get("Code"), data.get("Message")
    require(isinstance(code, str) and code and isinstance(message, str) and message, malformed)
    require(code not in ("AccessDenied", "AccessDeniedException", "UnauthorizedOperation"),
            "DescribeStacks: access denied")
    require(result.returncode == 254 and code == "ValidationError"
            and message == f"Stack with id {STACK} does not exist"
            and set(data) <= {"Code", "Message", "Type"}
            and data.get("Type", "Sender") == "Sender",
            "DescribeStacks: unknown response, absence unproven")


def aws(session, service, operation, *args, absence=False):
    env = {k: v for k, v in ENV.items() if k != "GH_TOKEN"}
    if absence:
        require((service, operation, args) == (CFN, "describe-stacks", ("--stack-name", STACK)),
                "Unexpected absence probe")
        args += ("--cli-error-format", "json")
    result = subprocess.run(["aws", service, operation, *args, "--output", "json",
                             "--region", "us-east-1"], env={**env, **session},
                            capture_output=True, text=True, timeout=45)
    if absence:
        return require_absent(result)
    require(result.returncode == 0, f"{operation} failed. Stop for review")
    return json.loads(result.stdout)


def assume(kind, policy):
    arn = ROLE + f"cdk-hnb659fds-{kind}-role-897154406373-us-east-1"
    creds = aws({}, "sts", "assume-role", "--role-arn", arn, "--role-session-name",
                "identity93-" + ENV["GITHUB_RUN_ID"], "--duration-seconds", "900",
                "--policy", json.dumps(dict(Version="2012-10-17", Statement=policy),
                                       separators=(",", ":")))["Credentials"]
    return dict(AWS_ACCESS_KEY_ID=creds["AccessKeyId"], AWS_SECRET_ACCESS_KEY=creds["SecretAccessKey"],
                AWS_SESSION_TOKEN=creds["SessionToken"])


def preflight(reader):
    role = aws(reader, "iam", "get-role", "--role-name", EXEC.split("/")[-1])["Role"]
    trust = role["AssumeRolePolicyDocument"]["Statement"]
    require(role["Arn"] == EXEC and len(trust) == 1 and trust[0]["Effect"] == "Allow"
            and trust[0]["Principal"] == {"Service": "cloudformation.amazonaws.com"}
            and trust[0]["Action"] == "sts:AssumeRole" and "Condition" not in trust[0],
            "Unexpected execution role trust")
    actions = ["cognito-idp:" + a for a in (
        "CreateUserPool", "CreateUserPoolClient", "CreateUserPoolDomain", "TagResource",
        "DescribeUserPool", "DescribeUserPoolClient", "DescribeUserPoolDomain",
        "SetUserPoolMfaConfig", "GetUserPoolMfaConfig", "ListTagsForResource")]
    results = aws(reader, "iam", "simulate-principal-policy", "--policy-source-arn",
                  EXEC, "--action-names", *actions)["EvaluationResults"]
    require(sorted(r["EvalActionName"] for r in results) == sorted(actions)
            and all(r["EvalDecision"] == "allowed" and not r.get("MissingContextValues")
                    for r in results), "Execution permissions unconfirmed")


def api_state(reader):
    states = []
    for name in APIS:
        stack, = aws(reader, CFN, "describe-stacks", "--stack-name", name)["Stacks"]
        require(stack["StackName"] == name and stack["StackStatus"] in
                ("CREATE_COMPLETE", "UPDATE_COMPLETE", "UPDATE_ROLLBACK_COMPLETE"),
                "API stack unstable")
        states.append(stack)
    return states


def create():
    body = review()
    reader = assume("lookup", LOOKUP)
    writer = assume("deploy", DEPLOY)
    preflight(reader)
    before = api_state(reader)
    aws(writer, CFN, "describe-stacks", "--stack-name", STACK, absence=True)
    require(review() == body, "Review drift")
    print("Preflight complete. Submitting once. Reconcile any failure independently.", flush=True)
    arn = aws(writer, CFN, "create-stack", "--stack-name", STACK, "--role-arn", EXEC,
              "--template-body", body, "--on-failure", "DO_NOTHING", "--enable-termination-protection",
              "--client-request-token", "identity93-" + ENV["GITHUB_RUN_ID"],
              "--resource-types", *TYPES.values())["StackId"]
    require(arn.startswith(TARGET[:-1]), "Unexpected stack")
    verify(writer, arn, json.loads(body))
    require(api_state(reader) == before, "API drift")
    print("CREATE_COMPLETE. Three retained resources, two exports, zero users, API stacks unchanged.")


def verify(writer, arn, template):
    import time
    for _ in range(60):
        stack, = aws(writer, CFN, "describe-stacks", "--stack-name", arn)["Stacks"]
        if stack["StackStatus"] != "CREATE_IN_PROGRESS":
            break
        time.sleep(10)
    require(stack["StackStatus"] == "CREATE_COMPLETE" and stack["StackId"] == arn
            and stack["RoleARN"] == EXEC and stack["EnableTerminationProtection"], "Check stack")
    original = aws(writer, CFN, "get-template", "--stack-name", arn,
                   "--template-stage", "Original")["TemplateBody"]
    require((json.loads(original) if isinstance(original, str) else original) == template,
            "Stored template drift")
    rows = aws(writer, CFN, "list-stack-resources", "--stack-name", arn)["StackResourceSummaries"]
    require(len(rows) == 3 and all(r["ResourceStatus"] == "CREATE_COMPLETE" for r in rows)
            and {r["LogicalResourceId"]: r["ResourceType"] for r in rows} == TYPES, "Resource drift")
    ids = {r["LogicalResourceId"]: r["PhysicalResourceId"] for r in rows}
    require(ids["Domain"] == template["Resources"]["Domain"]["Properties"]["Domain"], "Domain drift")
    outputs = {"PoolId": ids["Pool"], "ClientId": ids["Web"]}
    require(len(stack["Outputs"]) == 2 and all(
        item["ExportName"] == STACK + "-" + item["OutputKey"]
        and item["OutputValue"] == outputs[item["OutputKey"]] for item in stack["Outputs"])
        and {i["OutputKey"] for i in stack["Outputs"]} == set(outputs), "Export drift")
    pool = ids["Pool"]
    require(pool.startswith("us-east-1_") and pool[10:].isalnum(), "Invalid pool")
    read = assume("lookup", [allow(["cognito-idp:ListUsers", "cognito-idp:ListUserPoolClients"],
                                  "arn:aws:cognito-idp:us-east-1:897154406373:userpool/" + pool)])
    # Do not describe the confidential client. Verify URLs via the retained template only.
    clients = aws(read, "cognito-idp", "list-user-pool-clients", "--user-pool-id", pool,
                  "--query", "UserPoolClients[].ClientId")
    require(clients == [ids["Web"]], "Client drift")
    count = aws(read, "cognito-idp", "list-users", "--user-pool-id", pool, "--page-size", "1",
                "--max-items", "1", "--query", "length(Users)")
    require(count == 0, "Pool not empty")


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["check"]:
            review()
        elif sys.argv[1:] == ["create"]:
            create()
        else:
            raise SystemExit("Expected check or create")
    except Exception:
        raise SystemExit("Incomplete evidence. Stop and reconcile before any further action.") from None
