using Amazon.S3;
using KingdomStackServer.Api.Auth;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Admin;

/// <summary>
/// The server-side seam a privileged step-up verifier implements (#195; a server-verified passkey is proposed). After
/// verifying the operator's second factor for the current login it stamps an AdminSession on the cookie and calls
/// AdminDirectory.StartSession. The pilot registers PasskeyStepUp; without a verifier it refuses to start.
/// </summary>
public interface IAdminStepUp
{
    void Map(IEndpointRouteBuilder app, AdminDirectory directory);
}

/// <summary>
/// #195 KS Admin dev pilot, OFF by default. A pinned bootstrap digest alone registers only the private directory.
/// It cannot expose routes or change player names. Enabled, the pilot refuses to start
/// unless every check holds: Cognito identity, the dev stage, the dev issuer, client and origin, a private bucket that
/// no other setting uses, a reviewed mode, and a registered step-up verifier.
/// </summary>
public static class AdminComposition
{
    public const string Section = "AdminPilot";
    public const string DevAuthority = "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_1mHZH5Kn6";
    public const string DevClientId = "4v0ndv46h41s4gojcbfou39njl";
    public const string DevOrigin = "https://dn2b9xiqserj6.cloudfront.net";
    public const string DevBucket = "kingdom-stack-dev-admin-897154406373";
    public static string SubjectHash(string sub) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sub)));
    private const string BundlePrefix = "admin-ui/";

    public static void AddAdminPilot(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var section = config.GetSection(Section);
        var enabled = section.GetValue("Enabled", false);
        var digest = section["BootstrapSubjectSha256"];
        if (!enabled && string.IsNullOrEmpty(digest)) return;
        void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException($"{Section}: {message} Refusing to start.");
        }
        Require(string.Equals(config["Identity:Mode"], IdentityModes.Cognito, StringComparison.OrdinalIgnoreCase),
            "needs Identity:Mode=Cognito.");
        Require(string.Equals(config["Nakama:Stage"]?.Trim(), "dev", StringComparison.OrdinalIgnoreCase),
            "is only for the dev stage (Nakama:Stage=dev).");
        Require(config["Cognito:Authority"]?.TrimEnd('/') == DevAuthority, "needs the dev Cognito issuer.");
        Require(config["Cognito:ClientId"] == DevClientId, "needs the dev Cognito app client.");
        Require(config["Cognito:PublicOrigin"]?.TrimEnd('/') == DevOrigin, "needs the dev public origin.");
        if (section["Mode"]?.StartsWith("test-users:", StringComparison.Ordinal) == true)
        {
            Require(enabled && !string.IsNullOrEmpty(digest) && section["Mode"] == "test-users:" + digest,
                "test-user management requires the selected operator and active dev pilot.");
            builder.Services.AddSingleton(new TestUserAccess(digest!));
        }
        else if (section["Mode"] != "read-only")
        {
            var permit = ResetPermit.Parse(section["Mode"]);
            Require(!string.IsNullOrEmpty(digest) && digest == permit.Operator && enabled,
                "reset needs the selected operator and active dev pilot.");
            builder.Services.AddSingleton(permit);
        }
        var bucket = section["Bucket"];
        Require(bucket == DevBucket, "needs the dedicated dev Admin bucket.");
        if (!string.IsNullOrEmpty(digest))
        {
            Require(System.Text.RegularExpressions.Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z"), "invalid bootstrap selector.");
            builder.Services.AddSingleton(new BootstrapSelector(digest));
        }
        // The private store must not be any bucket the product already reads or signs URLs for.
        var others = config.AsEnumerable()
            .Where(kv => kv.Value != null && !kv.Key.StartsWith(Section + ":", StringComparison.OrdinalIgnoreCase))
            .Where(kv => kv.Value!.Contains(bucket!, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key).ToArray();
        Require(others.Length == 0, $"AdminPilot:Bucket is also used by {string.Join(", ", others)}.");
        builder.Services.AddSingleton(sp => new AdminDirectory(new S3BlobStore(sp.GetRequiredService<IAmazonS3>(), bucket!, null), "dev"));
        if (!enabled) return;
        builder.Services.AddSingleton<IPlayerNames>(sp => sp.GetRequiredService<AdminDirectory>());
        builder.Services.AddSingleton<IAdminStepUp, PasskeyStepUp>();
        builder.Services.AddSingleton<IAdminWorlds>(sp =>
            new PublishedAdminWorlds(sp.GetRequiredService<WorldRegistry>(), sp.GetRequiredService<AzureBlobProxyService>()));
    }

    /// <summary>Maps the pilot's routes when it is enabled. Without a step-up verifier it refuses to start.</summary>
    public static void MapAdminPilot(this WebApplication app)
    {
        if (!app.Configuration.GetValue(Section + ":Enabled", false)) return;
        var directory = app.Services.GetService<AdminDirectory>();
        if (directory == null) return;
        var verifier = app.Services.GetService<IAdminStepUp>()
            ?? throw new InvalidOperationException($"{Section}: needs an operator step-up verifier (IAdminStepUp). Refusing to start.");
        verifier.Map(app, directory);
        app.MapAdmin(directory, app.Services.GetRequiredService<IAdminWorlds>(), DevOrigin,
            (route, ct) => Bundle(app.Services.GetRequiredService<IAmazonS3>(), app.Configuration[$"{Section}:Bucket"]!, route, ct),
            readOnly: true);
    }

    // The reviewed Admin bundle lives only in the private bucket, under admin-ui/, and is served through the
    // authorized route above. Only these file names are served; everything else gets the shell.
    private static async Task<IResult> Bundle(IAmazonS3 s3, string bucket, string? route, CancellationToken ct)
    {
        var file = route != null && System.Text.RegularExpressions.Regex.IsMatch(route, @"\Aassets/[A-Za-z0-9_-]+\.(js|css|ttf|woff2)\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? route : "index.html";
        var blob = await new S3BlobStore(s3, bucket, null).DownloadAsync(BundlePrefix + file, ct);
        if (blob == null) return Results.NotFound();
        var type = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".js" => "text/javascript", ".css" => "text/css", ".ttf" => "font/ttf", ".woff2" => "font/woff2", _ => "text/html",
        };
        return Results.Bytes(blob.Content.ToArray(), type);
    }
}

internal sealed record BootstrapSelector(string Digest);

// Explicitly enabled for one verified operator. A legacy permit never becomes this grant.
public sealed record TestUserAccess(string Operator)
{
    public bool Selected(Member actor) => actor is { Admin: true, Verified: true, Test: false } &&
        AdminComposition.SubjectHash(actor.Id) == Operator;

    public bool Allows(Member actor, Member target, string action, string? world) =>
        Selected(actor) && actor.Id != target.Id && target is { Verified: true, Admin: false } &&
        (action switch
        {
            "mark" => !target.Test && world == null,
            "unmark" => target.Test && world == null,
            "reset" => target.Test && world != null && KingdomStack.World.SceneIds.IsValid(world),
            _ => false
        });
}

// Private, time-bounded override. No subject or email in SSM. Expiry is checked even on warm hosts.
public sealed record ResetPermit(string Operator, string Player, string World, long Until)
{
    public static ResetPermit Parse(string? mode)
    {
        static bool Digest(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        if (mode?.Split(':') is not ["reset-one", var op, var player, var world, var expiry] ||
            !Digest(op) || !Digest(player) || op == player || !KingdomStack.World.SceneIds.IsValid(world) ||
            !long.TryParse(expiry, out var until) || until > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1800)
            throw new InvalidOperationException("Invalid Admin pilot mode. Refusing to start.");
        return new(op, player, world, until);
    }

    public bool Active => DateTimeOffset.UtcNow.ToUnixTimeSeconds() < Until;
    public bool MatchesPlayer(string id) => Active && Player == AdminComposition.SubjectHash(id);
    public bool CanArm(DirectoryState state, string player)
    {
        if (!MatchesPlayer(player) || state.Events.Any(e => e.Target == player && e.Outcome == "started") ||
            state.Members.Values.Any(m => m.Test && m.Id != player)) return false;
        return !state.Members.TryGetValue(player, out var member) || Eligible(member);
    }
    private bool Eligible(Member target) =>
        target is { Admin: false, Test: true, Verified: true } && target.ResetWorld == World && MatchesPlayer(target.Id);
    public bool Allows(Member actor, Member target, string action, string? world) =>
        action == "reset" && world == World && actor.Admin && actor.Verified &&
        Operator == AdminComposition.SubjectHash(actor.Id) && Eligible(target);
}
