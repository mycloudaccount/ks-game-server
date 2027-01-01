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
    internal static async Task Run(string? bundlePath)
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"ok {++count} {label}");
        }
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var provider = new Provider(key);
        var operatorSub = Guid.NewGuid().ToString();
        var playerSub = Guid.NewGuid().ToString();
        var s3 = MemoryS3.Create();
        var saves = new S3BlobStore(s3, "fixture-saves", null);
        ((MemoryS3)s3).DenyHead = key => key.StartsWith("recovery/", StringComparison.Ordinal);
        async Task<WebApplication> Host(bool enabled, bool selected, string mode = "read-only")
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Mode"] = "Cognito", ["Nakama:Stage"] = "dev",
                ["AdminPilot:Enabled"] = enabled.ToString(), ["AdminPilot:Mode"] = mode,
                ["AdminPilot:Bucket"] = AdminComposition.DevBucket,
                ["AdminPilot:BootstrapSubjectSha256"] = selected ? AdminComposition.SubjectHash(operatorSub) : null,
                ["Cognito:Authority"] = AdminComposition.DevAuthority,
                ["Cognito:ClientId"] = AdminComposition.DevClientId,
                ["Cognito:ClientSecret"] = "synthetic-secret",
                ["Cognito:Domain"] = "https://fixture.invalid",
                ["Cognito:PublicOrigin"] = AdminComposition.DevOrigin,
            });
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.AddCognitoAuthentication();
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
            builder.Services.AddSingleton<Amazon.S3.IAmazonS3>(s3);
            builder.AddAdminPilot();
            builder.Services.AddSingleton<IAdminWorlds>(new TestWorlds(saves));
            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapCognitoAuthEndpoints();
            app.MapAdminPilot();
            await app.StartAsync();
            return app;
        }
        HttpClient Connect(WebApplication host)
        {
            var http = host.GetTestClient();
            http.BaseAddress = new Uri(AdminComposition.DevOrigin);
            return http;
        }
        await using var off = await Host(false, false);
        using var disabled = Connect(off);
        var client = disabled;
        async Task<string> Login(string sub, string email, bool admin = false, bool verified = true)
        {
            var jar = new CookieContainer();
            var response = await client.GetAsync(admin ? "/api/auth/login?post_login_redirect_uri=%2Fadmin%2F" : "/api/auth/login");
            var redirect = response.Headers.Location!;
            var query = QueryHelpers.ParseQuery(redirect.Query);
            if (redirect.Host != "fixture.invalid" || query["code_challenge_method"] != "S256") throw new InvalidOperationException("Unexpected challenge.");
            foreach (var header in response.Headers.GetValues("Set-Cookie")) jar.SetCookies(client.BaseAddress!, header);
            if (admin ? query["prompt"] != "login" : query.ContainsKey("prompt")) throw new InvalidOperationException("Wrong login prompt.");
            provider.Prepare(sub, email, verified, query["nonce"].ToString(), query["code_challenge"].ToString());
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

        async Task<bool> Closed() =>
            (await client.GetAsync("/admin/")).StatusCode == HttpStatusCode.NotFound &&
            (await client.GetAsync("/api/admin/users")).StatusCode == HttpStatusCode.NotFound &&
            (await client.PostAsJsonAsync("/api/admin/passkey/options", new { purpose = "enroll" })).StatusCode == HttpStatusCode.NotFound;
        await Login(operatorSub, "warden@example.invalid");
        Check(await Closed() && off.Services.GetService<AdminDirectory>() == null && ((MemoryS3)s3).Writes.Count == 0,
            "disabled sign-in has no private writes, shell, API or enrollment");
        await using var bootstrap = await Host(false, true);
        using var registration = Connect(bootstrap);
        client = registration;
        var directory = bootstrap.Services.GetRequiredService<AdminDirectory>();
        await Login(playerSub, "scout@example.invalid");
        await Login(operatorSub, "warden@example.invalid", verified: false);
        Check(await Closed() && (await directory.Read()).Members.Count == 0, "unselected and unverified logins do not register");
        ((MemoryS3)s3).DenyGet = (_, _, _) => true;
        var ordinary = await Login(operatorSub, "warden@example.invalid");
        Check((await Send(ordinary, HttpMethod.Get, "/api/auth/me")).IsSuccessStatusCode, "storage denial does not block sign-in");
        ((MemoryS3)s3).DenyGet = null;
        await Login(operatorSub, "warden@example.invalid");
        var state = await directory.Read();
        Check(state.Members.Count == 1 && state.Members[operatorSub] is { Verified: true, Admin: false },
            "only selected verified OIDC login recorded, without role");
        Check(!await PilotOwner.Apply(directory, "owner", operatorSub, 1, "provision") &&
            await PilotOwner.Apply(directory, "owner", operatorSub, 0, "provision") &&
            !await PilotOwner.Apply(directory, "owner", operatorSub, 0, "enroll") &&
            await PilotOwner.Apply(directory, "owner", operatorSub, 1, "enroll") &&
            await PilotOwner.Apply(directory, "owner", operatorSub, 1, "activate") && await Closed(),
            "version-bound owner grant and enrollment before routes open");
        var bundleStore = new S3BlobStore(s3, AdminComposition.DevBucket, null);
        if (bundlePath == null)
            await bundleStore.UploadAsync("admin-ui/index.html",
                "<!doctype html><title>KS Admin</title>", new BlobWriteOptions("text/html"), default);
        else
        {
            var files = Bundle.Read(bundlePath);
            await Bundle.CheckStore(bundleStore, files);
            await Bundle.CheckStore(bundleStore, files);
            await Bundle.CheckStore(bundleStore);
            files["index.html"][0] ^= 1;
            var rejected = false;
            try { await Bundle.CheckStore(bundleStore, files); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "pinned bundle delivery, replay, readback and tamper refusal");
        }
        await using var app = await Host(true, false);
        using var active = Connect(app);
        client = active;
        foreach (var entry in new[] { "/admin", "/admin/" })
        {
            var start = await client.GetAsync(entry);
            Check(start.StatusCode == HttpStatusCode.Found &&
                start.Headers.Location?.OriginalString == "/api/auth/login?post_login_redirect_uri=%2Fadmin%2F",
                $"signed-out {entry} starts Admin login without Fetch Metadata");
        }
        Check((await client.GetAsync("/api/admin/users")).StatusCode == HttpStatusCode.Unauthorized &&
            (await client.GetAsync("/admin/assets/app.js")).StatusCode == HttpStatusCode.Unauthorized,
            "anonymous API and asset requests remain denied");
        var player = await Login(playerSub, "scout@example.invalid");
        var op = await Login(operatorSub, "warden@example.invalid", admin: true);
        Check((int)(await Send(player, HttpMethod.Get, "/api/admin/session")).StatusCode == 403 &&
            (await directory.Read()).Members.Count == 1, "ordinary login has no prompt, import or Admin access");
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
        await using var armed = await Host(true, true,
            $"reset-one:{AdminComposition.SubjectHash(operatorSub)}:{AdminComposition.SubjectHash(playerSub)}:forest:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()+900}");
        using var armedClient = Connect(armed);
        client = armedClient;
        await Login(Guid.NewGuid().ToString(), "control@example.invalid");
        var disposable = await Login(playerSub, "scout@example.invalid");
        var armedState = await directory.Read();
        Check(armedState.Members.Count == 2 && armedState.Members[playerSub] is { Test: true, Admin: false, Version: 0, ResetWorld: "forest" } &&
            (int)(await Send(disposable, HttpMethod.Get, "/api/admin/users")).StatusCode == 403,
            "only the designated verified player joins as test and cannot enter Admin");
        await using var steady = await Host(true, true, "test-users:" + AdminComposition.SubjectHash(operatorSub));
        using var steadyClient = Connect(steady);
        client = steadyClient;
        var other = Guid.NewGuid().ToString();
        var otherCookie = await Login(other, "other@example.invalid");
        var unverified = Guid.NewGuid().ToString();
        await Login(unverified, "unverified@example.invalid", verified: false);
        var users = await directory.Read();
        Check(users.Members[other] is { Test: false, Admin: false } && !users.Members.ContainsKey(unverified) &&
            (int)(await Send(otherCookie, HttpMethod.Get, "/api/admin/users")).StatusCode == 403,
            "verified dev login is listed without test or operator privileges");
        op = await Login(operatorSub, "warden@example.invalid", admin: true);
        var step = await Send(op, HttpMethod.Post, "/api/admin/passkey/verify", new JsonObject { ["purpose"] = "step-up",
            ["response"] = phone.Get(await Options(op, "step-up"), AdminComposition.DevOrigin, rpId) }, v => op = v);
        Check((int)step.StatusCode == 204 && !(await (await Send(op, HttpMethod.Get, "/api/admin/users"))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("readOnly").GetBoolean(),
            "fresh host uses existing operator and passkey without regrant");
        foreach (var keyName in new[] { other + "/ridge", other + "/forest", playerSub + "/ridge" })
            await saves.UploadAsync(keyName, """{"facts":["found-key"],"talked":{}}""",
                new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), default);
        const string root = "/api/admin/users/";
        Task<HttpResponseMessage> Act(string id, string action, string? world = null, string? ticket = null) =>
            Send(op, HttpMethod.Post, root + id, new { action, world, ticket, confirm = action.ToUpperInvariant() });
        async Task<string> Preview(string action, string? world = null)
        {
            var preview = await Act(other, action, world);
            preview.EnsureSuccessStatusCode();
            return (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString()!;
        }
        Check((int)(await Act(operatorSub, "mark")).StatusCode == 403 &&
            (int)(await Act(other, "reset", "ridge")).StatusCode == 403, "self and unmarked targets blocked");
        Check((int)(await Act(other, "mark", ticket: await Preview("mark"))).StatusCode == 204 &&
            (int)(await Act(other, "delete")).StatusCode == 403, "confirmed test designation, no deletion");
        var reset = await Preview("reset", "ridge");
        Check((int)(await Act(other, "reset", "forest", reset)).StatusCode == 409 &&
            (int)(await Act(playerSub, "reset", "ridge", reset)).StatusCode == 409,
            "preview cannot move to another world or test player");
        var writeStart = ((MemoryS3)s3).Writes.Count;
        Check((int)(await Act(other, "reset", "ridge", reset)).StatusCode == 204 &&
            (int)(await Act(other, "reset", "ridge", reset)).StatusCode == 409,
            "reset succeeds with write-only recovery and cannot replay");
        var writes = ((MemoryS3)s3).Writes.Skip(writeStart).ToList();
        Check(writes.Single(x => x.Bucket == "fixture-saves").Key == other + "/ridge" &&
            writes.Count(x => x.Key.StartsWith("recovery/")) == 1 &&
            (await directory.Read()).Events.Single(x => x.Action == "reset") is { World: "ridge", Outcome: "ok" } audit &&
            audit.Target == other, "one recovery, one target save and matching completed audit");
        Check((int)(await Act(other, "unmark", ticket: await Preview("unmark"))).StatusCode == 204 &&
            (int)(await Act(other, "reset", "ridge")).StatusCode == 403, "unmark removes reset eligibility");
        client = active;
        Check(await PilotOwner.Apply(directory, "owner", operatorSub, 1, "revoke") &&
            (await Send(copy, HttpMethod.Get, "/admin/")).StatusCode == HttpStatusCode.Forbidden,
            "owner revocation closes the shell even on an active host");
        Check(!await PilotOwner.Apply(directory, "owner", operatorSub, 2, "activate") &&
            await PilotOwner.Apply(directory, "owner", operatorSub, 2, "provision") &&
            !await PilotOwner.Apply(directory, "owner", operatorSub, 1, "activate") &&
            !await PilotOwner.Apply(directory, "owner", operatorSub, 3, "enroll") &&
            await PilotOwner.Apply(directory, "owner", operatorSub, 3, "activate") &&
            (int)(await Send(copy, HttpMethod.Get, "/api/admin/users")).StatusCode == 403,
            "reviewed regrant uses the existing passkey without replacement or revival of the previous session");
        Check(!JsonSerializer.Serialize((await directory.Read()).Events).Contains('@'), "audit has no email");
        await app.StopAsync();
    }

    private sealed class TestWorlds(IBlobStore saves) : IAdminWorlds
    {
        public Task<IReadOnlyList<AdminWorld>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdminWorld>>(
            [new("forest", "Forest", null, "v1"), new("ridge", "Ridge", null, "v1")]);
        public (IBlobStore Store, string Path) Memory(string scope, string world) => (saves, scope + "/" + world);
    }

    private sealed class Provider(SecurityKey key) : HttpMessageHandler
    {
        private string token = "";
        private string challenge = "";
        public bool Redeemed { get; private set; }
        public void Prepare(string sub, string email, bool verified, string nonce, string pkce)
        {
            Redeemed = false;
            challenge = pkce;
            token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = AdminComposition.DevAuthority, Audience = AdminComposition.DevClientId, Expires = DateTime.UtcNow.AddMinutes(2),
                Claims = new Dictionary<string, object> { ["sub"] = sub, ["token_use"] = "id", ["nonce"] = nonce, ["email"] = email, ["email_verified"] = verified },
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
