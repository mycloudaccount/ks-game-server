using System.Security.Claims;

namespace KingdomStackServer.Api.Auth;

// Capture trusted deployment values before Systems Manager is added (it has higher precedence).
public sealed class IdentityRealm
{
    public const string Root = "/kingdom-stack/prod/identity-v2";
    private const string Provider = "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_";
    private readonly Dictionary<string, string?> pins = new();
    public bool Isolated { get; }
    public string ApplicationName => Isolated ? "kingdom-stack-prod-v2" : "kingdom-stack";
    public string CookieName => Isolated ? "__Host-ks_prod_v2" : "ks_session";

    public IdentityRealm(IConfiguration config)
    {
        var marker = config["KS_IDENTITY_REALM"];
        Isolated = marker != null || config["KS_SSM_CONFIG_PATH"]?.StartsWith(Root, StringComparison.Ordinal) == true
            || config["DataProtection:SsmPath"]?.StartsWith(Root, StringComparison.Ordinal) == true
            || config["Cognito:Domain"] == "https://kingdomstack-prod-897154406373.auth.us-east-1.amazoncognito.com";
        // Offline storage probes also use the dev path, without a Lambda or OIDC host.
        if (config["KS_SSM_CONFIG_PATH"] == "/kingdom-stack/dev/config" &&
            (config["AWS_LAMBDA_FUNCTION_NAME"] != null || config["Identity:Mode"] == "Cognito"))
        {
            if (Isolated || config["Cognito:Authority"] != Provider + "1mHZH5Kn6"
                || config["Cognito:ClientId"] != "4v0ndv46h41s4gojcbfou39njl"
                || config["Cognito:Domain"] != "https://kingdomstack.auth.us-east-1.amazoncognito.com"
                || config["Cognito:PublicOrigin"] != "https://dn2b9xiqserj6.cloudfront.net"
                || config["Nakama:Stage"] != "dev" || config["Identity:Mode"] != "Cognito"
                || config["DataProtection:SsmPath"] != "/kingdom-stack/dev/data-protection")
                throw new InvalidOperationException("Invalid dev Cognito deployment.");
            pins.Add("KS_SSM_CONFIG_PATH", config["KS_SSM_CONFIG_PATH"]);
            pins.Add("Identity:Mode", "Cognito");
            return;
        }
        if (!Isolated && (config["Nakama:Stage"] == "prod"
            || config["Cognito:PublicOrigin"] == "https://kingdomstack.org"
            || config["KS_SSM_CONFIG_PATH"] == "/kingdom-stack/prod/config"))
            throw new InvalidOperationException("Shared production identity is retired.");
        if (!Isolated) return;
        var authority = config["Cognito:Authority"] ?? "";
        var client = config["Cognito:ClientId"] ?? "";
        if (marker != "prod-v2" || config["KS_SSM_CONFIG_PATH"] != Root + "/config"
            || config["DataProtection:SsmPath"] != Root + "/data-protection"
            || config["Identity:Mode"] != "Cognito" || config["Nakama:Stage"] != "prod"
            || config["Cognito:PublicOrigin"] != "https://kingdomstack.org"
            || config["Cognito:Domain"] != "https://kingdomstack-prod-897154406373.auth.us-east-1.amazoncognito.com"
            || !authority.StartsWith(Provider, StringComparison.Ordinal) || authority == Provider + "1mHZH5Kn6"
            || authority.Length == Provider.Length || !authority[Provider.Length..].All(char.IsAsciiLetterOrDigit)
            || client.Length < 10 || !client.All(char.IsAsciiLetterOrDigit) || client == "4v0ndv46h41s4gojcbfou39njl")
            throw new InvalidOperationException("Invalid isolated Cognito deployment.");
        foreach (var key in new[] { "KS_IDENTITY_REALM", "KS_SSM_CONFIG_PATH", "DataProtection:SsmPath", "Identity:Mode",
                     "Nakama:Stage", "Cognito:Authority", "Cognito:ClientId", "Cognito:PublicOrigin", "Cognito:Domain" })
            pins.Add(key, config[key]);
    }

    public void Validate(IConfiguration config)
    {
        if (pins.Any(p => config[p.Key] != p.Value) || Isolated != new IdentityRealm(config).Isolated)
            throw new InvalidOperationException("Identity deployment override denied.");
        if (!Isolated) return;
        if (config.GetValue<bool>("AdminPilot:Enabled") ||
            !string.IsNullOrEmpty(config["AdminPilot:BootstrapSubjectSha256"]) ||
            config["AdminPilot:Mode"] is not (null or "read-only"))
            throw new InvalidOperationException("Dev Admin configuration is not permitted in isolated production.");
        if (config.GetSection("Cors:AllowedOrigins").GetChildren().Any(o => o.Value != "https://kingdomstack.org"))
            throw new InvalidOperationException("Unexpected isolated CORS origin.");
        if (string.IsNullOrWhiteSpace(config["OriginVerify:Secret"]) || string.IsNullOrWhiteSpace(config["Cognito:ClientSecret"]))
            throw new InvalidOperationException("Missing isolated configuration.");
        foreach (var key in new[] { "StorageBaseUrl", "UserGamesStorageBaseUrl", "UserPreferencesStorageBaseUrl",
                     "ClientMessagesStorageBaseUrl", "StackStampsStorageBaseUrl", "ParticleEffectsStorageBaseUrl" })
            if (config["AzureBlobProxy:" + key]?.StartsWith("s3://kingdom-stack-prod-897154406373/", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Invalid isolated storage target.");
    }

    // Legacy dev cookies can lack both realm claims. Never accept a partial or conflicting pair.
    public bool AcceptsCookie(ClaimsPrincipal? user, CognitoOptions expected)
    {
        if (Isolated || user == null || user.HasClaim(c => c.Type is "iss" or "aud"))
            return Matches(user, expected);
        return SubjectIsUnique(user) && user.FindAll("token_use").Select(c => c.Value).SequenceEqual(["id"]);
    }

    private static bool SubjectIsUnique(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true && user.FindAll("sub").ToArray() is [var subject] &&
        !string.IsNullOrWhiteSpace(subject.Value);

    public static bool Matches(ClaimsPrincipal? user, CognitoOptions expected)
    {
        bool Exact(string key, string value) => user?.FindAll(key).Select(c => c.Value).SequenceEqual([value]) == true;
        return SubjectIsUnique(user)
            && Exact("iss", expected.Authority) && Exact("aud", expected.ClientId) && Exact("token_use", "id");
    }
}
