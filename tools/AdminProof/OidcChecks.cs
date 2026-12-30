using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Auth;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AdminProof;

// #195 (Specter), after Flint's #94 CallbackProof: the product's real Cognito composition (OIDC challenge with PKCE,
// code callback, ticket and cookie handler, logout) with only the provider faked, on TestServer. Proves that a real
// sign-in marks the login and records the verified account, that the operator then enrolls and verifies a passkey
// through the product cookie, that a player is never asked, and that sign-out ends the Admin session.
internal static class OidcChecks
{
    internal static async Task Run()
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"ok {++count} {label}");
        }
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cognito:Authority"] = AdminComposition.DevAuthority,
            ["Cognito:ClientId"] = AdminComposition.DevClientId,
            ["Cognito:ClientSecret"] = "synthetic-secret",
            ["Cognito:Domain"] = "https://fixture.invalid",
            ["Cognito:PublicOrigin"] = AdminComposition.DevOrigin,
        });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.AddCognitoAuthentication();
        var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "fixture" };
        var provider = new Provider(key);
        builder.Services.Configure<OpenIdConnectOptions>("OpenIdConnect", options =>
        {
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = AdminComposition.DevAuthority,
                AuthorizationEndpoint = "https://fixture.invalid/authorize",
                TokenEndpoint = "https://fixture.invalid/token",
                SigningKeys = { key },
            };
            options.BackchannelHttpHandler = provider;
        });
        var directory = new AdminDirectory(new S3BlobStore(MemoryS3.Create(), "synthetic-admin-private", null), "dev");
        builder.Services.AddSingleton(directory);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCognitoAuthEndpoints();
        app.MapAdmin(directory, new NoWorlds(), AdminComposition.DevOrigin,
            (_, _) => Task.FromResult(Results.Content("<!doctype html><title>KS Admin</title>", "text/html")), readOnly: true);
        new PasskeyStepUp().Map(app, directory);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri(AdminComposition.DevOrigin);

        async Task<string> Login(string sub, string email)
        {
            var jar = new CookieContainer();
            var response = await client.GetAsync("/api/auth/login?post_login_redirect_uri=%2Fadmin%2F");
            var redirect = response.Headers.Location!;
            var query = QueryHelpers.ParseQuery(redirect.Query);
            if (redirect.Host != "fixture.invalid" || query["code_challenge_method"] != "S256") throw new InvalidOperationException("Unexpected challenge.");
            foreach (var header in response.Headers.GetValues("Set-Cookie")) jar.SetCookies(client.BaseAddress!, header);
            provider.Prepare(sub, email, query["nonce"].ToString(), query["code_challenge"].ToString());
            var url = new Uri(client.BaseAddress!, QueryHelpers.AddQueryString(CognitoAuthentication.CallbackPath,
                new Dictionary<string, string?> { ["code"] = "local-code", ["state"] = query["state"].ToString() }));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", jar.GetCookieHeader(url));
            using var callback = await client.SendAsync(request);
            if (!provider.Redeemed || callback.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException("Callback failed.");
            foreach (var header in callback.Headers.GetValues("Set-Cookie")) jar.SetCookies(url, header);
            return jar.GetCookies(client.BaseAddress!)["ks_session"]!.Value;
        }
        async Task<HttpResponseMessage> Send(string cookie, HttpMethod method, string path, object? body = null, Action<string>? rotated = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", "ks_session=" + cookie);
            request.Headers.Add("Origin", AdminComposition.DevOrigin);
            request.Headers.Add("X-KS-Action", "1");
            if (body != null) request.Content = JsonContent.Create(body);
            var response = await client.SendAsync(request);
            if (rotated != null && response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var v in set) if (v.StartsWith("ks_session=", StringComparison.Ordinal)) rotated(v.Split(';')[0]["ks_session=".Length..]);
            return response;
        }

        var operatorSub = Guid.NewGuid().ToString();
        var playerSub = Guid.NewGuid().ToString();
        var op = await Login(operatorSub, "warden@example.invalid");
        var player = await Login(playerSub, "scout@example.invalid");
        var state = await directory.Read();
        Check(state.Members[operatorSub] is { Verified: true, Admin: false } && state.Members.ContainsKey(playerSub),
            "a real sign-in (OIDC code + PKCE callback) records the verified account in the private directory, with no role");
        Check((int)(await Send(player, HttpMethod.Get, "/api/admin/session")).StatusCode == 403 &&
            (int)(await Send(op, HttpMethod.Get, "/api/admin/users")).StatusCode == 403, "signed-in accounts without a grant are refused");
        Check(await directory.Provision("owner", "dev", operatorSub, 0, true) &&
            await directory.IssueEnrollment("owner", "dev", operatorSub, 1, false), "the owner grants dev Admin and issues an enrollment (library calls)");
        var session = await (await Send(op, HttpMethod.Get, "/api/admin/session")).Content.ReadFromJsonAsync<JsonElement>();
        Check(session.GetProperty("freshLogin").GetBoolean() && session.GetProperty("enrollmentOpen").GetBoolean(),
            "the product cookie carries the sign-in's login marker (fresh)");
        var shell = await Send(op, HttpMethod.Get, "/admin/");
        Check((int)shell.StatusCode == 200 && (int)(await Send(op, HttpMethod.Get, "/api/admin/users")).StatusCode == 403,
            "the operator can load the Admin shell, but no data before step-up");
        var phone = new SoftAuthenticator();
        async Task<JsonElement> Options(string cookie, string purpose) =>
            await (await Send(cookie, HttpMethod.Post, "/api/admin/passkey/options", new { purpose })).Content.ReadFromJsonAsync<JsonElement>();
        var rpId = new Uri(AdminComposition.DevOrigin).Host;
        Check((int)(await Send(op, HttpMethod.Post, "/api/admin/passkey/verify", new JsonObject { ["purpose"] = "enroll",
            ["response"] = phone.Create(await Options(op, "enroll"), AdminComposition.DevOrigin) })).StatusCode == 204, "passkey enrolled through the product cookie");
        var before = op;
        var verify = await Send(op, HttpMethod.Post, "/api/admin/passkey/verify", new JsonObject { ["purpose"] = "step-up",
            ["response"] = phone.Get(await Options(op, "step-up"), AdminComposition.DevOrigin, rpId) }, v => op = v);
        var list = await Send(op, HttpMethod.Get, "/api/admin/users");
        Check((int)verify.StatusCode == 204 && op != before && (int)list.StatusCode == 200 &&
            (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("readOnly").GetBoolean(),
            "step-up re-issues the real ks_session cookie, which opens the read-only pilot");
        Check((int)(await Send(op, HttpMethod.Post, "/api/admin/users/" + playerSub, new { action = "mark" })).StatusCode == 403,
            "read-only: changes are refused");
        var copy = op;
        var logout = await Send(op, HttpMethod.Get, "/api/auth/logout");
        Check((int)logout.StatusCode == 302 && logout.Headers.Location!.Host == "fixture.invalid" &&
            (int)(await Send(copy, HttpMethod.Get, "/api/admin/users")).StatusCode == 403,
            "the product logout ends the Admin session: a copy of the cookie needs step-up again");
        Check(!JsonSerializer.Serialize((await directory.Read()).Events).Contains('@'), "audit has no email");
        await app.StopAsync();
    }

    private sealed class NoWorlds : IAdminWorlds
    {
        public Task<IReadOnlyList<AdminWorld>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdminWorld>>([]);
        public (IBlobStore Store, string Path) Memory(string scope, string world) => throw new InvalidOperationException();
    }

    private sealed class Provider(SecurityKey key) : HttpMessageHandler
    {
        private string token = "";
        private string challenge = "";
        public bool Redeemed { get; private set; }
        public void Prepare(string sub, string email, string nonce, string pkce)
        {
            Redeemed = false;
            challenge = pkce;
            token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = AdminComposition.DevAuthority, Audience = AdminComposition.DevClientId, Expires = DateTime.UtcNow.AddMinutes(2),
                Claims = new Dictionary<string, object> { ["sub"] = sub, ["token_use"] = "id", ["nonce"] = nonce, ["email"] = email, ["email_verified"] = true },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            });
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            var verifier = form["code_verifier"].ToString();
            if (request.RequestUri?.AbsoluteUri != "https://fixture.invalid/token" || form["code"] != "local-code" || Redeemed ||
                WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != challenge)
                throw new InvalidOperationException("Invalid local code exchange.");
            Redeemed = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new { id_token = token, access_token = "fixture", token_type = "Bearer", expires_in = 120 }) };
        }
    }
}
