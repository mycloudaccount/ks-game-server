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
/// #195 KS Admin dev pilot, OFF by default. With AdminPilot:Enabled unset or false (every deployment today) it registers
/// nothing: no routes, no services, no storage calls, and player names stay as they are. Enabled, it refuses to start
/// unless every check holds: Cognito identity, the dev stage, the dev issuer, client and origin, a private bucket that
/// no other setting uses, the read-only mode, and a registered step-up verifier.
/// </summary>
public static class AdminComposition
{
    public const string Section = "AdminPilot";
    public const string DevAuthority = "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_1mHZH5Kn6";
    public const string DevClientId = "4v0ndv46h41s4gojcbfou39njl";
    public const string DevOrigin = "https://dn2b9xiqserj6.cloudfront.net";
    private const string BundlePrefix = "admin-ui/";

    public static void AddAdminPilot(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var section = config.GetSection(Section);
        if (!section.GetValue("Enabled", false)) return;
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
        Require(section["Mode"] == "read-only", "only Mode=read-only is reviewed; changes need a separate approval.");
        var bucket = section["Bucket"];
        Require(!string.IsNullOrWhiteSpace(bucket) && System.Text.RegularExpressions.Regex.IsMatch(bucket!, @"\A[a-z0-9][a-z0-9.-]{2,62}\z"),
            "needs AdminPilot:Bucket, a private bucket name.");
        // The private store must not be any bucket the product already reads or signs URLs for.
        var others = config.AsEnumerable()
            .Where(kv => kv.Value != null && !kv.Key.StartsWith(Section + ":", StringComparison.OrdinalIgnoreCase))
            .Where(kv => kv.Value!.Contains(bucket!, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key).ToArray();
        Require(others.Length == 0, $"AdminPilot:Bucket is also used by {string.Join(", ", others)}.");
        builder.Services.AddSingleton(sp => new AdminDirectory(new S3BlobStore(sp.GetRequiredService<IAmazonS3>(), bucket!, null), "dev"));
        builder.Services.AddSingleton<IPlayerNames>(sp => sp.GetRequiredService<AdminDirectory>());
        builder.Services.AddSingleton<IAdminStepUp, PasskeyStepUp>();
        builder.Services.AddSingleton<IAdminWorlds>(sp =>
            new PublishedAdminWorlds(sp.GetRequiredService<WorldRegistry>(), sp.GetRequiredService<AzureBlobProxyService>()));
    }

    /// <summary>Maps the pilot's routes when it is enabled. Without a step-up verifier it refuses to start.</summary>
    public static void MapAdminPilot(this WebApplication app)
    {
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
