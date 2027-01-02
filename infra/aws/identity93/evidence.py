"""Manual inventory. No deployment client, credential transfer or write operation."""
from collections import Counter
from datetime import datetime, timedelta, timezone
import json
import os
import re
import subprocess
import sys

ACCOUNT = "897154406373"
REGION = "us-east-1"
ROLE = f"arn:aws:iam::{ACCOUNT}:role/"
CF = f"arn:aws:cloudformation:{REGION}:{ACCOUNT}:stack/"
REPO = "mycloudaccount/ks-game-server"
ENV = os.environ
GITHUB = ROLE + "ks-github-api-deploy"
LOOKUP = ROLE + f"cdk-hnb659fds-lookup-role-{ACCOUNT}-{REGION}"
DEPLOY = ROLE + f"cdk-hnb659fds-deploy-role-{ACCOUNT}-{REGION}"
BASE = "469c8ace8a05fe1884040aa1682a3808eb701582"
FLOW = ".github/workflows/identity93-evidence.yml"
FILES = {FLOW, "infra/aws/identity93/evidence.py"}
BUCKET = "kingdom-stack-prod-897154406373"
STACK = "KingdomStackIdentityProd"
APISTACK = "KingdomStackApiProd"
LEGACY = "us-east-1_1mHZH5Kn6"
LEGACY_CLIENT = "4v0ndv46h41s4gojcbfou39njl"


def require(ok, reason):
    if not ok:
        raise SystemExit(reason)


def local(*args):
    return subprocess.check_output(args, text=True, stderr=subprocess.DEVNULL).strip()


def review():
    sha = ENV["GITHUB_SHA"]
    expected = dict(GITHUB_REPOSITORY=REPO, GITHUB_REF="refs/heads/main",
                    GITHUB_RUN_ATTEMPT="1", GITHUB_WORKFLOW_SHA=sha,
                    GITHUB_WORKFLOW_REF=f"{REPO}/{FLOW}@refs/heads/main",
                    DEPLOY_ROLE=ROLE + "ks-github-api-deploy")
    require(ENV.get("GITHUB_EVENT_NAME") == "workflow_dispatch" and
            all(ENV.get(k) == v for k, v in expected.items()), "Unexpected run")
    require(local("git", "rev-list", "--parents", "-1", "HEAD") == sha + " " + BASE
            and set(local("git", "diff", "--name-only", BASE, sha).splitlines()) == FILES
            and not local("git", "status", "--porcelain"), "Unexpected tree or parent")
    api = "repos/" + REPO
    runs = json.loads(local("gh", "api", api + "/actions/runs?branch=main&per_page=100"))
    require([str(r["id"]) for r in runs["workflow_runs"] if r["status"] != "completed"]
            == [ENV["GITHUB_RUN_ID"]], "Competing run")
    require(local("gh", "api", api + "/commits/main", "--jq", ".sha") == sha, "Stale head")


def allow(action, resource, **extra):
    return dict(Effect="Allow", Action=action, Resource=resource, **extra)



# Policy intersections restrict the existing lookup role. No action from
# a policy simulation is used as a CLI operation.
def aws(session, service, operation, *args):
    env = {k: v for k, v in ENV.items() if k != "GH_TOKEN"}
    result = subprocess.run(["aws", service, operation, *args, "--output", "json",
                             "--region", REGION], env={**env, **session},
                            capture_output=True, text=True, timeout=45)
    require(result.returncode == 0, f"{operation} unavailable")
    return json.loads(result.stdout)


def scoped(*policy):
    creds = aws({}, "sts", "assume-role", "--role-arn", LOOKUP, "--role-session-name",
                "evidence93-" + ENV["GITHUB_RUN_ID"], "--duration-seconds", "900",
                "--policy", json.dumps(dict(Version="2012-10-17", Statement=policy),
                                       separators=(",", ":")))["Credentials"]
    return dict(AWS_ACCESS_KEY_ID=creds["AccessKeyId"], AWS_SECRET_ACCESS_KEY=creds["SecretAccessKey"],
                AWS_SESSION_TOKEN=creds["SessionToken"])


def classify(key):
    if not isinstance(key, str) or not key or any(p in ("", ".", "..") for p in key.split("/")):
        return "unknown"
    for prefix, name in (("user-games/games/users/", "saves"),
                         ("user-preferences/preferences/users/", "preferences"),
                         ("worlds/games/", "ownership"), ("worlds/published/", "published"),
                         ("editor-messages/", "messages")):
        if key.startswith(prefix):
            return name
    if key.startswith("worlds/versions/"):
        return "definitions"
    if key.startswith("game-assets/") and "/users/" in key:
        return "private"
    if key.startswith("game-assets/"):
        return "assets_to_classify"
    # A name alone never proves that content is a stock asset or an orphan.
    return "unknown"


def inventory(reader):
    counts = Counter(dict.fromkeys(("saves", "preferences", "private", "published", "ownership",
                                   "messages", "unknown", "uploads", "history", "markers",
                                   "definitions", "assets_to_classify"), 0))
    for op, collection, marker in (("list-object-versions", "Versions", "VersionId"),
                                   ("list-multipart-uploads", "Uploads", "UploadId")):
        args = []
        seen = set()
        while True:
            page = aws(reader, "s3api", op, "--bucket", BUCKET, "--expected-bucket-owner",
                       "897154406373", "--no-paginate", *args)
            require(page.get("Name", page.get("Bucket")) == BUCKET and
                    type(page.get("IsTruncated")) is bool, "Incomplete bucket evidence")
            rows = page.get(collection, [])
            require(isinstance(rows, list), "Malformed page")
            for row in rows:
                if collection == "Uploads":
                    counts["uploads"] += 1
                else:
                    require(type(row.get("IsLatest")) is bool, "Missing version status")
                    counts[classify(row["Key"]) if row["IsLatest"] else "history"] += 1
            if collection == "Versions":
                deletes = page.get("DeleteMarkers", [])
                require(isinstance(deletes, list), "Malformed delete markers")
                counts["markers"] += len(deletes)
            if not page["IsTruncated"]:
                break
            cursor = (page.get("NextKeyMarker"), page.get("Next" + marker + "Marker"))
            require(all(isinstance(x, str) and x for x in cursor) and cursor not in seen,
                    "Incomplete pagination")
            seen.add(cursor)
            args = ["--cli-input-json", json.dumps({"KeyMarker": cursor[0], marker + "Marker": cursor[1]})]
    print("Production metadata counts", json.dumps(counts, sort_keys=True))
    return not any(counts.values())


def outputs(stack):
    reader = scoped(allow("cloudformation:DescribeStacks", CF + stack + "/*"))
    row, = aws(reader, "cloudformation", "describe-stacks", "--stack-name", stack,
               "--query", "Stacks[].{status:StackStatus,outputs:Outputs,id:StackId}")
    require(row["status"] in ("CREATE_COMPLETE", "UPDATE_COMPLETE"), "Unstable stack")
    result = {x["OutputKey"]: x["OutputValue"] for x in row["outputs"]}
    require(len(result) == len(row["outputs"]), "Ambiguous stack")
    require(row["id"].startswith(CF + stack + "/"), "Unexpected stack")
    result["stackArn"] = row["id"]
    return result


def ingress():
    out = outputs(APISTACK)
    fn, dist = out["FunctionName"], out["DistributionId"]
    require(re.fullmatch(r"KingdomStackApiProd-[A-Za-z0-9_-]+", fn)
            and re.fullmatch("[A-Z0-9]+", dist), "Unrecognized target")
    arn = f"arn:aws:lambda:{REGION}:{ACCOUNT}:function:" + fn
    reader = scoped(allow(["lambda:ListAliases", "lambda:ListFunctionUrlConfigs"], arn),
                    allow("cloudfront:GetDistribution", f"arn:aws:cloudfront::{ACCOUNT}:distribution/" + dist))
    aliases = aws(reader, "lambda", "list-aliases", "--function-name", fn, "--query", "Aliases[].Name")
    urls = aws(reader, "lambda", "list-function-url-configs", "--function-name", fn,
               "--query", "FunctionUrlConfigs[].[FunctionUrl,AuthType,FunctionArn]")
    # Project only routing, never origin header values.
    d = aws(reader, "cloudfront", "get-distribution", "--id", dist, "--query",
            "Distribution.{status:Status,domain:DomainName,config:DistributionConfig."
            "{enabled:Enabled,names:Aliases.Items,origins:Origins.Items[].[Id,DomainName],"
            "paths:CacheBehaviors.Items[].[PathPattern,TargetOriginId,CachePolicyId],"
            "groups:OriginGroups.Items[].{id:Id,members:Members.Items[].OriginId}}}")
    cfg = d["config"]
    print("Aliases, function URLs, distribution names, behaviors:", len(aliases), len(urls),
          len(cfg["names"]), len(cfg["paths"]))
    require(not aliases and urls == [[out["FunctionUrl"], "NONE", arn]] and
            d["status"] == "Deployed" and cfg["enabled"] is True and
            cfg["names"] == ["kingdomstack.org"] and
            "https://" + d["domain"] == out["SiteUrl"].rstrip("/"), "Ingress drift")
    origin, = [key for key, host in cfg["origins"] if "https://" + host + "/" == out["FunctionUrl"]]
    paths = {p.lstrip("/"): (key, cache) for p, key, cache in cfg["paths"]}
    group, = cfg["groups"]
    require(len(cfg["paths"]) == 2 and paths["api/*"] == (origin, "4135ea2d-6df8-44a3-9df3-4b5a84be39ad")
            and paths["chunks/*"][0] == group["id"] and group["members"][-1] == origin,
            "API or chunk fallback drift")
    return fn


def activity(fn):
    # Aggregate only. Missing samples cannot establish inactivity.
    end = datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)
    reader = scoped(allow("cloudwatch:GetMetricStatistics", "*",
                          Condition={"StringEquals": {"aws:RequestedRegion": REGION}}))
    points = aws(reader, "cloudwatch", "get-metric-statistics", "--namespace", "AWS/Lambda",
                 "--metric-name", "Invocations", "--dimensions", "Name=FunctionName,Value=" + fn,
                 "--start-time", (end - timedelta(days=7)).isoformat(), "--end-time", end.isoformat(),
                 "--period", "3600", "--statistics", "Sum", "--query", "Datapoints[].Sum")
    print("Prior 168 hours, sampled hours and Lambda invocations:", len(points), sum(points))
    return len(points) == 168 and sum(points) == 0


def pool_arn(pool):
    return f"arn:aws:cognito-idp:{REGION}:{ACCOUNT}:userpool/" + pool


def clients():
    out = outputs(STACK)
    pool, client = out["PoolId"], out["ClientId"]
    require(re.fullmatch("us-east-1_[A-Za-z0-9]+", pool) and pool != LEGACY
            and client and client != LEGACY_CLIENT, "Identity drift")
    reader = scoped(allow("cognito-idp:ListUserPoolClients", [pool_arn(LEGACY), pool_arn(pool)]),
                    allow("cognito-idp:DescribeUserPool", pool_arn(pool)))
    for target, expected, label in [(LEGACY, LEGACY_CLIENT, "shared"), (pool, client, "isolated")]:
        ids = aws(reader, "cognito-idp", "list-user-pool-clients", "--user-pool-id", target,
                  "--query", "UserPoolClients[].ClientId")
        print(label, "client count, expected present:", len(ids), expected in ids)
        require(ids == [expected], "Unexpected client inventory")
    closed, estimate = aws(reader, "cognito-idp", "describe-user-pool", "--user-pool-id", pool,
                           "--query", "UserPool.[AdminCreateUserConfig.AllowAdminCreateUserOnly,EstimatedNumberOfUsers]")
    require(type(estimate) is int and estimate >= 0, "Missing population estimate")
    print("Isolated signup closed, estimated users:", closed is True, estimate)
    return closed is True and estimate == 0


def feasibility():
    # Simulation inputs only. Never assume a writer or retrieve either client secret.
    reader = scoped(allow("iam:SimulatePrincipalPolicy", [GITHUB, DEPLOY, LOOKUP]))
    root = f"arn:aws:ssm:{REGION}:{ACCOUNT}:parameter/kingdom-stack/prod/identity-v2/config/"
    pool = outputs(STACK)["PoolId"]
    require(re.fullmatch("us-east-1_[A-Za-z0-9]+", pool) and pool != LEGACY, "Pool mismatch")
    checks = [("client read", "cognito-idp:DescribeUserPoolClient", pool_arn(pool)),
              ("client parameter", "ssm:PutParameter", root + "Cognito/ClientSecret"),
              ("origin parameter", "ssm:PutParameter", root + "OriginVerify/Secret"),
              ("shared client delta", "cognito-idp:UpdateUserPoolClient", pool_arn(LEGACY)),
              ("API stack update", "cloudformation:UpdateStack", outputs(APISTACK)["stackArn"])]
    for label, role in [("OIDC", GITHUB), ("bootstrap deploy", DEPLOY), ("lookup", LOOKUP)]:
        for purpose, action, resource in checks:
            result, = aws(reader, "iam", "simulate-principal-policy", "--policy-source-arn", role,
                          "--action-names", action, "--resource-arns", resource,
                          "--query", "EvaluationResults[].[EvalDecision,MissingContextValues]")
            decision, missing = result
            print(label, purpose, decision if not missing and decision in
                  ("allowed", "implicitDeny", "explicitDeny") else "unknown")
    print("Simulation only. No write authority established.")


def main():
    require(sys.argv[1:] in (["check"], ["collect"]), "Unexpected command")
    review()
    if sys.argv[1] == "check":
        return
    who = aws({}, "sts", "get-caller-identity")
    require(who["Account"] == ACCOUNT and who["Arn"] ==
            f"arn:aws:sts::{ACCOUNT}:assumed-role/ks-github-api-deploy/evidence93-" + ENV["GITHUB_RUN_ID"],
            "Unexpected caller")
    print("Expected account and OIDC role confirmed")
    reader = scoped(allow(["s3:ListBucketVersions", "s3:ListBucketMultipartUploads"],
                          "arn:aws:s3:::" + BUCKET))
    issues = []
    fn = None
    for label, probe in [("storage", lambda: inventory(reader)), ("ingress", ingress),
                         ("clients", clients), ("role simulations", feasibility)]:
        try:
            result = probe()
            if label == "ingress":
                fn = result
            if result is False:
                issues.append(label)
        except (Exception, SystemExit):
            print(label, "incomplete or denied")
            issues.append(label)
    if fn:
        try:
            if not activity(fn):
                issues.append("activity")
        except (Exception, SystemExit):
            issues.append("activity")
    print("No switch authorized. Unverified: active consumers, exact callbacks, effective writes, safe hold.")
    print("Review:", ", ".join(issues) or "residual uncertainties")
    require(not issues, "Incomplete or nonempty evidence")


if __name__ == "__main__":
    try:
        main()
    except Exception:
        raise SystemExit("Evidence unavailable. Stop for review.") from None
