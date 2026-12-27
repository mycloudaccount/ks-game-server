using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.S3;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
// #155 (#71 review): the cutover runner's AWS side. OFFLINE ARTIFACT: never run by the suites or by me. Reached only by
//   dotnet run -c Release --project tools/PlacementHttp -- --cutover <plan|apply|rollback-check|rollback|release>
//     --chunks-bucket <b> --table <t> --bodies-bucket <b> --backup-bucket <b> --function <f> [--confirm "<phrase>"]
// with an operator role's credentials, after a CLAIM dev. The data bucket, account and region are fixed to dev.
internal static class CutoverAws
{
    /// <summary>The caller, from STS.</summary>
    private sealed class StsIdentity(IAmazonSecurityTokenService sts) : ICutoverIdentity
    {
        public async Task<(string Account, string Arn)> WhoAsync(CancellationToken ct)
        {
            var who = await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest(), ct);
            return (who.Account, who.Arn);
        }
    }

    /// <summary>
    /// The fence: the API function's reserved concurrency set to 0, so Lambda runs no invocation at all (warm instances
    /// included), then a wait longer than its 30 s timeout for anything in flight. Recycle changes only the function's
    /// description, which makes every later invocation start a new instance (reading SSM again). Release restores the
    /// reserved concurrency the function had (none, for this stack).
    /// </summary>
    private sealed class LambdaFence(IAmazonLambda lambda, string function) : IWriterFence
    {
        private static readonly TimeSpan Drain = TimeSpan.FromSeconds(35);
        private int? original;
        private bool engaged;

        public async Task EngageAsync(CancellationToken ct)
        {
            original ??= (await lambda.GetFunctionConcurrencyAsync(new GetFunctionConcurrencyRequest { FunctionName = function }, ct)).ReservedConcurrentExecutions;
            if (original == 0) original = null;
            await lambda.PutFunctionConcurrencyAsync(new PutFunctionConcurrencyRequest { FunctionName = function, ReservedConcurrentExecutions = 0 }, ct);
            engaged = true;
            await Task.Delay(Drain, ct);
        }

        public async Task RecycleAsync(string reason, CancellationToken ct)
        {
            await lambda.UpdateFunctionConfigurationAsync(new UpdateFunctionConfigurationRequest { FunctionName = function, Description = $"{reason} {DateTimeOffset.UtcNow:O}" }, ct);
            for (var i = 0; i < 60; i++)
            {
                var state = await lambda.GetFunctionConfigurationAsync(new GetFunctionConfigurationRequest { FunctionName = function }, ct);
                if (state.LastUpdateStatus == LastUpdateStatus.Successful) return;
                if (state.LastUpdateStatus == LastUpdateStatus.Failed) throw new InvalidOperationException("the function's configuration update failed");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            throw new InvalidOperationException("the function's configuration update didn't finish");
        }

        public async Task ReleaseAsync(CancellationToken ct)
        {
            if (original is { } value) await lambda.PutFunctionConcurrencyAsync(new PutFunctionConcurrencyRequest { FunctionName = function, ReservedConcurrentExecutions = value }, ct);
            else await lambda.DeleteFunctionConcurrencyAsync(new DeleteFunctionConcurrencyRequest { FunctionName = function }, ct);
            engaged = false;
        }

        public async Task<bool> EngagedAsync(CancellationToken ct) =>
            engaged || (await lambda.GetFunctionConcurrencyAsync(new GetFunctionConcurrencyRequest { FunctionName = function }, ct)).ReservedConcurrentExecutions == 0;
    }

    private sealed class SsmFlags(IAmazonSimpleSystemsManagement ssm) : IFlagStore
    {
        public async Task<string?> GetAsync(string name, CancellationToken ct)
        {
            try { return (await ssm.GetParameterAsync(new GetParameterRequest { Name = name }, ct)).Parameter.Value; }
            catch (ParameterNotFoundException) { return null; }
        }

        public Task PutAsync(string name, string value, CancellationToken ct) =>
            ssm.PutParameterAsync(new PutParameterRequest { Name = name, Value = value, Type = ParameterType.String, Overwrite = true }, ct);
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        string Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? throw new ArgumentException($"{name} is required");
        string? Optional(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var command = args[1];
        var region = Amazon.RegionEndpoint.USEast1;
        var target = new CutoverTarget(CutoverTarget.DevAccount, region.SystemName, CutoverTarget.DevBucket, Arg("--chunks-bucket"), Arg("--table"), Arg("--bodies-bucket"), Arg("--backup-bucket"), Arg("--function"));
        // Refuse a non-dev target before any client exists.
        if (target.ScopeProblems() is { Count: > 0 } problems) { foreach (var p in problems) Console.WriteLine("REFUSED: " + p); return 2; }
        var s3 = new AmazonS3Client(region);
        var dynamo = new AmazonDynamoDBClient(region);
        var options = new CatalogOptions { Table = target.Table };
        IBlobStore Store(string bucket, string? root) => new S3BlobStore(s3, bucket, root);
        // The layout the dev API uses (AzureBlobProxy__*StorageBaseUrl and the default prefixes), read only.
        var legacy = new List<LegacyStore>
        {
            new("games", Store(target.DataBucket, "user-games"), "games/users/"),
            new("stamps", Store(target.DataBucket, "game-assets"), "stacks/users/"),
            new("characters", Store(target.DataBucket, "game-assets"), "characters/users/"),
            new("effects", Store(target.DataBucket, "game-assets"), "particle-effects/users/"),
            new("preferences", Store(target.DataBucket, "user-preferences"), "preferences/users/"),
            new("worlds", Store(target.DataBucket, null), "worlds/"),
            new("chunks", Store(target.ChunksBucket, null), "chunks/"),
        };
        async Task<IReadOnlyList<string>> RowKeys(CancellationToken ct)
        {
            var keys = new List<string>();
            Dictionary<string, AttributeValue>? start = null;
            do
            {
                var page = await dynamo.ScanAsync(new ScanRequest { TableName = target.Table, ConsistentRead = true, ProjectionExpression = "pk, sk", ExclusiveStartKey = start }, ct);
                keys.AddRange(page.Items.Select(i => DynamoRequests.Logical(i)));
                start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
            } while (start is not null);
            return keys;
        }
        var runner = new CutoverRunner(target, new StsIdentity(new AmazonSecurityTokenServiceClient(region)), new LambdaFence(new AmazonLambdaClient(region), target.FunctionName),
            new SsmFlags(new AmazonSimpleSystemsManagementClient(region)), legacy, Store(target.BackupBucket, null),
            new DynamoCatalogTransport(dynamo, options), new S3PrivateBodies(s3, target.BodiesBucket), RowKeys);
        var report = command switch
        {
            "plan" => await runner.PlanAsync(default),
            "apply" => await runner.ApplyAsync(Optional("--confirm"), default),
            "rollback-check" => await runner.RollbackCheckAsync(default),
            "rollback" => await runner.RollbackAsync(Optional("--confirm"), default),
            "release" => await runner.ReleaseAsync(default),
            _ => throw new ArgumentException("command: plan, apply, rollback-check, rollback or release"),
        };
        foreach (var line in report.Lines) Console.WriteLine(line);
        Console.WriteLine($"{report.Command}: {(report.Ok ? "OK" : "NOT DONE")}");
        return report.Ok ? 0 : 1;
    }
}
