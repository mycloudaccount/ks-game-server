using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Storage;
using System.Text.Json;

try
{
    // No credentials are loaded in offline verification mode.
    if (args is ["check-bundle", var path])
    {
        Bundle.Read(path);
        Console.WriteLine("Verified bundle " + Bundle.Digest);
        return 0;
    }
    string Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
        ? value : throw new InvalidOperationException();
    if (args.Length != 1 || Env("GITHUB_ACTIONS") != "true" || Env("GITHUB_REF") != "refs/heads/dev" ||
        Env("GITHUB_REPOSITORY") != "mycloudaccount/ks-game-server" || Env("GITHUB_EVENT_NAME") != "workflow_dispatch" ||
        Env("GITHUB_SHA") != Env("APPROVED_SHA") || Env("AWS_REGION") != "us-east-1")
        throw new InvalidOperationException();
    var action = args[0];
    var role = action switch {
        "select" or "provision" or "enroll" or "upload-bundle" => "ops",
        "activate" or "arm-reset" => "activate",
        "revoke" => "revoke",
        _ => throw new InvalidOperationException()
    };
    if (Env("PILOT_GATE") != "dev-admin-" + role) throw new InvalidOperationException();
    var credentials = new SessionAWSCredentials(Env("AWS_ACCESS_KEY_ID"), Env("AWS_SECRET_ACCESS_KEY"), Env("AWS_SESSION_TOKEN"));
    using var s3 = new AmazonS3Client(credentials, RegionEndpoint.USEast1);
    var store = new S3BlobStore(s3, AdminComposition.DevBucket, null);
    if (action == "upload-bundle")
    {
        if (Env("EDITOR_SHA") != Bundle.Editor) throw new InvalidOperationException();
        await Bundle.CheckStore(store, Bundle.Read("editor/apps/admin/dist"));
    }
    else
    {
        var subject = Env("OPERATOR_SUB");
        if (!Guid.TryParseExact(subject, "D", out var id) || id.ToString("D") != subject) throw new InvalidOperationException();
        var directory = new AdminDirectory(store, "dev");
        if (action == "arm-reset")
        {
            var player = Env("RESET_PLAYER_SUB");
            var world = Env("RESET_WORLD");
            var state = await directory.Read();
            if (!Guid.TryParseExact(player, "D", out var playerId) || playerId.ToString("D") != player ||
                !long.TryParse(Env("EXPECTED_VERSION"), out var version) ||
                state.Members.GetValueOrDefault(subject) is not { Admin: true, Verified: true, Test: false } op ||
                op.Version != version || state.Passkeys?.GetValueOrDefault(subject)?.Length is not > 0)
                throw new InvalidOperationException();
            var mode = $"reset-one:{AdminComposition.SubjectHash(subject)}:{AdminComposition.SubjectHash(player)}:{world}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1800}";
            if (!ResetPermit.Parse(mode).CanArm(state, player)) throw new InvalidOperationException();
            File.AppendAllText(Env("GITHUB_OUTPUT"), "mode=" + mode + "\n");
        }
        else if (action == "select")
        {
            // Seed only a missing empty document. A missing S3 object can return 403 without ListBucket.
            var empty = new DirectoryState("dev", Guid.NewGuid(), [], []);
            try { await store.UploadAsync("directory/v1.json", JsonSerializer.Serialize(empty),
                new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), default); }
            catch (BlobConditionFailedException) { }
            await directory.Read();
            File.AppendAllText(Env("GITHUB_OUTPUT"), "selector=" + AdminComposition.SubjectHash(subject) + "\n");
        }
        else
        {
            if (action == "activate") await Bundle.CheckStore(store);
            if (!long.TryParse(Env("EXPECTED_VERSION"), out var version) || version < 0 ||
                !await PilotOwner.Apply(directory, "github-run-" + Env("GITHUB_RUN_ID"), subject, version, action))
                throw new InvalidOperationException();
        }
    }
    Console.WriteLine($"Verified dev {action} preconditions and private store. Commit {Env("GITHUB_SHA")}.");
    return 0;
}
catch
{
    Console.Error.WriteLine("Admin operation refused or incomplete. Reconcile before retrying.");
    return 1;
}
