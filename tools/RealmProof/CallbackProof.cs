using System.Net;
using System.Security.Cryptography;
using System.Text;
using KingdomStackServer.Api.Auth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

internal static class CallbackProof
{
    // Only the provider is fake. TestServer runs the product challenge, code callback,
    // ticket creation, cookie handler and endpoint authorization without network access.
    internal static async Task Run(IConfiguration dev, IConfiguration prod, SecurityKey key, Action<bool, string> check)
    {
        foreach (var (config, foreign, name) in new[] { (prod, dev, "prod"), (dev, prod, "dev") })
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddConfiguration(config);
            var realm = new IdentityRealm(config);
            realm.Validate(config);
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider().SetApplicationName(realm.ApplicationName);
            builder.AddCognitoAuthentication(realm);
            var provider = new Provider(key);
            builder.Services.Configure<OpenIdConnectOptions>("OpenIdConnect", options =>
            {
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = options.Authority,
                    AuthorizationEndpoint = "https://fixture.invalid/authorize",
                    TokenEndpoint = "https://fixture.invalid/token",
                    SigningKeys = { key }
                };
                options.BackchannelHttpHandler = provider;
                options.Events.OnRemoteFailure = failure =>
                {
                    failure.HandleResponse();
                    failure.Response.StatusCode = 401;
                    return Task.CompletedTask;
                };
            });
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapCognitoAuthEndpoints();
            app.MapGet("/private", (HttpContext c) => Results.Json(new
            {
                subject = c.User.FindFirst("sub")?.Value,
                bound = IdentityRealm.Matches(c.User, config.GetSection("Cognito").Get<CognitoOptions>()!)
            })).RequireAuthorization();
            await app.StartAsync();
            using var client = app.GetTestClient();
            client.BaseAddress = new Uri(config["Cognito:PublicOrigin"]!);
            var issuer = config["Cognito:Authority"]!;
            var audience = config["Cognito:ClientId"]!;

            async Task<(HttpStatusCode Status, CookieContainer Jar)> Login(string iss, string aud, string use)
            {
                var jar = new CookieContainer();
                var response = await client.GetAsync("/api/auth/login?post_login_redirect_uri=/private");
                var redirect = response.Headers.Location!;
                var query = QueryHelpers.ParseQuery(redirect.Query);
                if (redirect.Host != "fixture.invalid" || query["client_id"] != audience ||
                    query["redirect_uri"] != new Uri(client.BaseAddress, CognitoAuthentication.CallbackPath).AbsoluteUri ||
                    query["code_challenge_method"] != "S256") throw new InvalidOperationException("Unexpected challenge.");
                foreach (var header in response.Headers.GetValues("Set-Cookie")) jar.SetCookies(client.BaseAddress, header);
                provider.Prepare(iss, aud, use, query["nonce"].ToString(), query["code_challenge"].ToString());
                var url = new Uri(client.BaseAddress, QueryHelpers.AddQueryString(CognitoAuthentication.CallbackPath,
                    new Dictionary<string, string?> { ["code"] = "local-code", ["state"] = query["state"].ToString() }));
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", jar.GetCookieHeader(url));
                using var callback = await client.SendAsync(request);
                if (!provider.Redeemed) throw new InvalidOperationException("Code exchange was skipped.");
                if (callback.Headers.TryGetValues("Set-Cookie", out var cookies))
                    foreach (var header in cookies) jar.SetCookies(url, header);
                return (callback.StatusCode, jar);
            }

            check((await client.GetAsync("/private")).StatusCode == HttpStatusCode.Unauthorized, name + " protected before login");
            var (status, jar) = await Login(issuer, audience, "id");
            var cookie = jar.GetCookies(client.BaseAddress)[realm.CookieName];
            check(status == HttpStatusCode.Redirect && cookie is { Secure: true, HttpOnly: true }, name + " callback issues session");
            using var request = new HttpRequestMessage(HttpMethod.Get, "/private");
            request.Headers.Add("Cookie", jar.GetCookieHeader(new Uri(client.BaseAddress, "/private")));
            using var result = await client.SendAsync(request);
            check(result.StatusCode == HttpStatusCode.OK, name + " callback cookie authorizes next request");
            var body = await result.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            check(body.GetProperty("subject").GetString() == "same" && body.GetProperty("bound").GetBoolean(),
                name + " protected principal retains validated realm");

            foreach (var (iss, aud, use, label) in new[] {
                (foreign["Cognito:Authority"]!, audience, "id", "issuer"),
                (issuer, foreign["Cognito:ClientId"]!, "id", "audience"),
                (issuer, audience, "access", "token use") })
            {
                var denied = await Login(iss, aud, use);
                check(denied.Status == HttpStatusCode.Unauthorized && denied.Jar.GetCookies(client.BaseAddress)[realm.CookieName] == null,
                    name + " callback rejects wrong " + label + " without issuing a session");
            }
        }
    }

    private sealed class Provider(SecurityKey key) : HttpMessageHandler
    {
        private string token = "";
        private string challenge = "";
        public bool Redeemed { get; private set; }

        public void Prepare(string issuer, string audience, string use, string nonce, string pkce)
        {
            Redeemed = false;
            challenge = pkce;
            token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer, Audience = audience, Expires = DateTime.UtcNow.AddMinutes(2),
                Claims = new Dictionary<string, object> { ["sub"] = "same", ["token_use"] = use, ["nonce"] = nonce },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            var verifier = form["code_verifier"].ToString();
            if (request.RequestUri?.AbsoluteUri != "https://fixture.invalid/token" || request.Method != HttpMethod.Post ||
                form["code"] != "local-code" || Redeemed || verifier.Length == 0 ||
                WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != challenge)
                throw new InvalidOperationException("Invalid local code exchange.");
            Redeemed = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = token, access_token = "fixture", token_type = "Bearer", expires_in = 120 })
            };
        }
    }
}
