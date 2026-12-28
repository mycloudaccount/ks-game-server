using Amazon.CloudFormation;
using Amazon.CloudFormation.Model;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.S3;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
// #155 (#71 review): the cutover runner's AWS side. OFFLINE ARTIFACT: never run by the suites or by me. Reached only by
//   dotnet run -c Release --project tools/PlacementHttp -- --cutover <plan|apply|recover|rollback-check|rollback>
//     [--confirm "<phrase>"] [--table <t> --function <f> ...]   (optional names must equal the stack's outputs)
// as a session of the dev stack's CutoverOperatorRole, after a CLAIM dev. Every resource comes from the
// KingdomStackApiDev stack's CloudFormation outputs; the data bucket, account and region are fixed to dev.
internal static class CutoverAws
{
    private sealed class StsIdentity(IAmazonSecurityTokenService sts) : ICutoverIdentity
    {
        public async Task<(string Account, string Arn)> WhoAsync(CancellationToken ct)
        {
            var who = await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest(), ct);
            return (who.Account, who.Arn);
        }
    }

    /// <summary>
    /// Reserved concurrency 0 makes Lambda run no invocation at all, warm instances included. The drain waits past the
    /// API's 30 s timeout. A description-only configuration update makes every later invocation a new instance, which
    /// reads SSM again; it returns only once Lambda reports the update Successful.
    /// </summary>
    private sealed class LambdaFence(IAmazonLambda lambda, string function) : IWriterFence
    {
        public async Task<int?> ReadConcurrencyAsync(CancellationToken ct) =>
            (await lambda.GetFunctionConcurrencyAsync(new GetFunctionConcurrencyRequest { FunctionName = function }, ct)).ReservedConcurrentExecutions;

        public Task SetConcurrencyAsync(int? value, CancellationToken ct) => value is { } v
            ? lambda.PutFunctionConcurrencyAsync(new PutFunctionConcurrencyRequest { FunctionName = function, ReservedConcurrentExecutions = v }, ct)
            : lambda.DeleteFunctionConcurrencyAsync(new DeleteFunctionConcurrencyRequest { FunctionName = function }, ct);

        public Task DrainAsync(CancellationToken ct) => Task.Delay(TimeSpan.FromSeconds(35), ct);

        public async Task RecycleAsync(string reason, CancellationToken ct)
        {
            var description = $"{reason} {DateTimeOffset.UtcNow:O}";
            await lambda.UpdateFunctionConfigurationAsync(new UpdateFunctionConfigurationRequest { FunctionName = function, Description = description }, ct);
            for (var i = 0; i < 90; i++)
            {
                var state = await lambda.GetFunctionConfigurationAsync(new GetFunctionConfigurationRequest { FunctionName = function }, ct);
                if (state.Description == description && state.LastUpdateStatus == LastUpdateStatus.Successful) return;
                if (state.LastUpdateStatus == LastUpdateStatus.Failed) throw new System.InvalidOperationException("the configuration update failed");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            throw new TimeoutException("the configuration update didn't report Successful");
        }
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

    /// <summary>The media flags must be off, and the creator worker's queue (when the stack has one) empty.</summary>
    private sealed class Quiet(IFlagStore flags, IAmazonSQS sqs, string? queueUrl) : IQuiesceCheck
    {
        public async Task<IReadOnlyList<string>> ProblemsAsync(CancellationToken ct)
        {
            var problems = new List<string>();
            foreach (var name in CutoverTarget.MediaFlags)
                if (await flags.GetAsync(name, ct) == "true") problems.Add($"{name} is true");
            if (queueUrl is not null)
            {
                var a = (await sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest { QueueUrl = queueUrl, AttributeNames = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible", "ApproximateNumberOfMessagesDelayed"] }, ct)).Attributes;
                var depth = a.Values.Sum(v => int.TryParse(v, out var n) ? n : 0);
                if (depth > 0) problems.Add($"the creator worker queue holds {depth} messages");
            }
            return problems;
        }
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        string? Optional(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var command = args[1];
        var region = Amazon.RegionEndpoint.USEast1;
        var cloudFormation = new AmazonCloudFormationClient(region);
        var stack = (await cloudFormation.DescribeStacksAsync(new DescribeStacksRequest { StackName = CutoverTarget.DevStack })).Stacks.Single();
        var outputs = stack.Outputs.ToDictionary(o => o.OutputKey, o => o.OutputValue);
        var account = stack.StackId.Split(':')[4];
        var given = new[] { "--chunks-bucket", "--table", "--bodies-bucket", "--backup-bucket", "--function" }.ToDictionary(o => o, Optional);
        var (target, problems) = CutoverTarget.FromOutputs(outputs, account, region.SystemName, given);
        if (target is null) { foreach (var p in problems) Console.WriteLine("REFUSED: " + p); return 2; }
        var s3 = new AmazonS3Client(region);
        var dynamo = new AmazonDynamoDBClient(region);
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
        var flags = new SsmFlags(new AmazonSimpleSystemsManagementClient(region));
        var runner = new CutoverRunner(target, new StsIdentity(new AmazonSecurityTokenServiceClient(region)), new LambdaFence(new AmazonLambdaClient(region), target.FunctionName),
            flags, new Quiet(flags, new AmazonSQSClient(region), target.WorkerQueueUrl), legacy, Store(target.BackupBucket, null),
            new DynamoCatalogTransport(dynamo, new CatalogOptions { Table = target.Table }), new S3PrivateBodies(s3, target.BodiesBucket), RowKeys);
        var report = command switch
        {
            "plan" => await runner.PlanAsync(default),
            "apply" => await runner.ApplyAsync(Optional("--confirm"), default),
            "recover" => await runner.RecoverAsync(Optional("--confirm"), default),
            "rollback-check" => await runner.RollbackCheckAsync(default),
            "rollback" => await runner.RollbackAsync(Optional("--confirm"), default),
            _ => throw new ArgumentException("command: plan, apply, recover, rollback-check or rollback"),
        };
        // KS_CUTOVER_REDACT=1 (the stage 2 workflow, whose log is public): findings keep only their code.
        var redact = System.Environment.GetEnvironmentVariable("KS_CUTOVER_REDACT") == "1";
        foreach (var line in report.Lines) Console.WriteLine(redact ? CutoverRunner.Redact(line) : line);
        Console.WriteLine($"{report.Command}: {report.Outcome.ToString().ToUpperInvariant()}");
        return report.Outcome switch { CutoverOutcome.Done => 0, CutoverOutcome.Stopped => 1, CutoverOutcome.Refused => 2, _ => 3 };
    }
}
