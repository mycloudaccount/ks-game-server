using KingdomStackServer.Api.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Security.Cryptography;

int passed = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception(label);
    Console.WriteLine($"ok {++passed} {label}");
}
const string root = IdentityRealm.Root;
const string prefix = "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_";
ConfigurationManager Config(bool prod)
{
    var config = new ConfigurationManager();
    if (prod) config["KS_IDENTITY_REALM"] = "prod-v2";
    config["KS_SSM_CONFIG_PATH"] = (prod ? root : "/kingdom-stack/dev") + "/config";
    config["DataProtection:SsmPath"] = (prod ? root : "/kingdom-stack/dev") + "/data-protection";
    config["Identity:Mode"] = "Cognito";
    config["Nakama:Stage"] = prod ? "prod" : "dev";
    config["Cognito:PublicOrigin"] = prod ? "https://kingdomstack.org" : "https://dn2b9xiqserj6.cloudfront.net";
    config["Cognito:Authority"] = prefix + (prod ? "NewTestProd" : "1mHZH5Kn6");
    config["Cognito:ClientId"] = prod ? "syntheticProdClient" : "4v0ndv46h41s4gojcbfou39njl";
    config["Cognito:Domain"] = prod ? "https://kingdomstack-prod-897154406373.auth.us-east-1.amazoncognito.com" : "https://kingdomstack.auth.us-east-1.amazoncognito.com";
    config["Cognito:ClientSecret"] = config["OriginVerify:Secret"] = "fixture";
    foreach (var key in new[] { "StorageBaseUrl", "UserGamesStorageBaseUrl", "UserPreferencesStorageBaseUrl",
             "ClientMessagesStorageBaseUrl", "StackStampsStorageBaseUrl", "ParticleEffectsStorageBaseUrl" })
        config["AzureBlobProxy:" + key] = "s3://kingdom-stack-prod-897154406373/synthetic";
    return config;
}
{
    var legacy = Config(false);
    legacy["KS_SSM_CONFIG_PATH"] = "/kingdom-stack/prod/config";
    legacy["DataProtection:SsmPath"] = "/kingdom-stack/prod/data-protection";
    legacy["Nakama:Stage"] = "prod";
    legacy["Cognito:PublicOrigin"] = "https://kingdomstack.org";
    var denied = false;
    try { _ = new IdentityRealm(legacy); } catch (InvalidOperationException) { denied = true; }
    Check(denied, "old shared production deployment refused even when all isolation markers are missing");
}
foreach (var key in new[] { "KS_IDENTITY_REALM", "KS_SSM_CONFIG_PATH", "DataProtection:SsmPath", "Identity:Mode",
    "Nakama:Stage", "Cognito:PublicOrigin", "Cognito:Authority", "Cognito:ClientId", "Cognito:Domain",
    "Cognito:ClientSecret", "OriginVerify:Secret", "AzureBlobProxy:UserPreferencesStorageBaseUrl" })
{
    var config = Config(true);
    config[key] = "";
    var denied = false;
    try { new IdentityRealm(config).Validate(config); } catch (InvalidOperationException) { denied = true; }
    Check(denied, "missing " + key);
}
foreach (var key in new[] { "Cognito:Authority", "Cognito:ClientId", "Cognito:Domain", "Cognito:PublicOrigin", "DataProtection:SsmPath" })
{
    var config = Config(true);
    var realm = new IdentityRealm(config);
    config[key] = Config(false)[key];
    var denied = false;
    try { realm.Validate(config); } catch (InvalidOperationException) { denied = true; }
    Check(denied, "reject dev override " + key);
    var devConfig = Config(false);
    var devRealm = new IdentityRealm(devConfig);
    devConfig[key] = Config(true)[key];
    denied = false;
    try { devRealm.Validate(devConfig); } catch (InvalidOperationException) { denied = true; }
    Check(denied, "reject prod override " + key);
}

foreach (var (key, value) in new[] { ("Enabled", "true"), ("BootstrapSubjectSha256", new string('a', 64)),
    ("Mode", "test-users:" + new string('a', 64)) })
{
    var config = Config(true);
    var realm = new IdentityRealm(config);
    config["AdminPilot:" + key] = value;
    var denied = false;
    try { realm.Validate(config); } catch (InvalidOperationException) { denied = true; }
    Check(denied, "isolated production rejects dev Admin " + key);
}

WebApplication HostFor(bool prod)
{
    var builder = WebApplication.CreateBuilder();
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddConfiguration(Config(prod));
    builder.Logging.ClearProviders();
    var realm = new IdentityRealm(builder.Configuration);
    realm.Validate(builder.Configuration);
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider().SetApplicationName(realm.ApplicationName);
    builder.AddCognitoAuthentication(realm);
    return builder.Build();
}
await using var dev = HostFor(false);
await using var prod = HostFor(true);
CookieAuthenticationOptions Cookie(WebApplication app) =>
    app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
OpenIdConnectOptions Login(WebApplication app) =>
    app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("OpenIdConnect");
Check(Cookie(dev).Cookie.Name == "ks_session" && Cookie(prod).Cookie.Name == "__Host-ks_prod_v2"
    && Cookie(prod).Cookie.Domain == null && Cookie(prod).Cookie.SecurePolicy == CookieSecurePolicy.Always, "host cookies");
using var keyPair = RSA.Create(2048);
async Task<bool> Authenticate(WebApplication host, string cookie)
{
    using var scope = host.Services.CreateScope();
    var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
    context.Request.Scheme = "https";
    context.Request.Headers.Cookie = Cookie(host).Cookie.Name + "=" + cookie;
    return (await context.AuthenticateAsync("Cookies")).Succeeded;
}
var signingKey = new RsaSecurityKey(keyPair) { KeyId = "synthetic" };
var handler = new JsonWebTokenHandler();
foreach (var (source, other, name) in new[] { (dev, prod, "dev"), (prod, dev, "prod") })
{
    var expected = Login(source);
    var foreign = Login(other);
    var options = source.Services.GetRequiredService<IOptions<CognitoOptions>>().Value;
    // Same signing key and same subject in both tests isolate issuer and audience checks.
    async Task<bool> Accept(string issuer, string client, string kind)
    {
        var jwt = handler.CreateToken(new SecurityTokenDescriptor {
            Issuer = issuer, Audience = client, Expires = DateTime.UtcNow.AddMinutes(2),
            Claims = new Dictionary<string, object> { ["sub"] = "same", ["token_use"] = kind },
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
        });
        var validation = expected.TokenValidationParameters.Clone();
        validation.IssuerSigningKey = signingKey;
        var result = await handler.ValidateTokenAsync(jwt, validation);
        return result.IsValid && IdentityRealm.Matches(new ClaimsPrincipal(result.ClaimsIdentity), options);
    }
    Check(await Accept(expected.Authority!, expected.ClientId!, "id"), name + " valid ID");
    Check(!await Accept(foreign.Authority!, expected.ClientId!, "id"), name + " rejects other issuer");
    Check(!await Accept(expected.Authority!, foreign.ClientId!, "id"), name + " rejects other client");
    Check(!await Accept(foreign.Authority!, foreign.ClientId!, "id"), name + " rejects other realm");
    Check(!await Accept(expected.Authority!, expected.ClientId!, "access"), name + " rejects access token");
    var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub","same"),
        new Claim("iss", expected.Authority!), new Claim("aud", expected.ClientId!), new Claim("token_use","id"),
        new Claim(ClaimTypes.Role, "Admin") }, "Cookies"));
    var ticket = new AuthenticationTicket(principal, "Cookies");
    var value = Cookie(source).TicketDataFormat.Protect(ticket);
    Check(await Authenticate(source, value) && !await Authenticate(other, value), name + " middleware rejects renamed foreign cookie");
    Check(!await Authenticate(other, Cookie(other).TicketDataFormat.Protect(ticket)),
        name + " foreign issuer denied even under destination keys");
    foreach (var malformed in new[] {
        principal.Claims.Where(c => c.Type != "iss"),
        principal.Claims.Where(c => c.Type != "aud"),
        principal.Claims.Append(new Claim("sub", "another"))
    })
    {
        var invalid = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(malformed, "Cookies")), "Cookies");
        Check(!await Authenticate(source, Cookie(source).TicketDataFormat.Protect(invalid)),
            name + " rejects incomplete or ambiguous cookie identity");
    }
    Check(Cookie(source).TicketDataFormat.Unprotect(value) != null &&
        Cookie(other).TicketDataFormat.Unprotect(value) == null, name + " role-bearing cookie cannot cross");
    Check(!IdentityRealm.Matches(principal, other.Services.GetRequiredService<IOptions<CognitoOptions>>().Value),
        name + " role cannot override issuer");
}

var legacyDev = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "same"),
    new Claim("token_use", "id") }, "Cookies"));
Check(await Authenticate(dev, Cookie(dev).TicketDataFormat.Protect(new AuthenticationTicket(legacyDev, "Cookies"))),
    "existing dev session without issuer or audience remains valid");
await CallbackProof.Run(Config(false), Config(true), signingKey, Check);
