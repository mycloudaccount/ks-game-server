using System.Security.Claims;
using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace KingdomStackServer.Api.Auth;

/// <summary>
/// Cookie-based sign-in through Amazon Cognito's hosted sign-in page (OIDC authorization code + PKCE).
/// The browser only ever holds an HttpOnly session cookie, so existing same-origin fetches with
/// credentials: "include" and plain asset URLs (img src, model loaders) keep working.
/// </summary>
public sealed class CognitoOptions
{
    public const string SectionName = "Cognito";

    /// <summary>https://cognito-idp.{region}.amazonaws.com/{userPoolId}</summary>
    public string Authority { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Hosted sign-in domain, e.g. https://kingdomstack.auth.us-east-1.amazoncognito.com</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>
    /// The origin the browser sees (e.g. http://localhost:4000 or https://kingdomstack.org).
    /// Used for the OIDC callback URL and to reject redirects to other sites. Required behind a
    /// proxy (Vite, CloudFront); when empty, the request's own scheme and host are used.
    /// </summary>
    public string PublicOrigin { get; set; } = string.Empty;

    public string ResolvePublicOrigin(HttpRequest request)
        => string.IsNullOrWhiteSpace(PublicOrigin)
            ? $"{request.Scheme}://{request.Host}"
            : PublicOrigin.TrimEnd('/');
}

public static class CognitoAuthentication
{
    public const string CallbackPath = "/api/auth/callback";

    public static void AddCognitoAuthentication(this WebApplicationBuilder builder, IdentityRealm? realm = null)
    {
        realm ??= new IdentityRealm(builder.Configuration);
        var section = builder.Configuration.GetSection(CognitoOptions.SectionName);
        builder.Services.Configure<CognitoOptions>(section);
        var options = section.Get<CognitoOptions>() ?? new CognitoOptions();

        foreach (var (name, value) in new[]
                 {
                     (nameof(options.Authority), options.Authority),
                     (nameof(options.ClientId), options.ClientId),
                     (nameof(options.ClientSecret), options.ClientSecret),
                     (nameof(options.Domain), options.Domain)
                 })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{CognitoOptions.SectionName}:{name} must be configured.");
            }
        }

        builder.Services.AddHttpContextAccessor();
        builder.Services
            .AddAuthentication(auth =>
            {
                auth.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                // API calls without a session get 401 (see OnRedirectToLogin), never a redirect.
                auth.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie(cookie =>
            {
                cookie.Cookie.Name = realm.CookieName;
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
                cookie.Cookie.SecurePolicy = realm.Isolated ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                if (realm.Isolated) cookie.Cookie.Path = "/";
                if (realm.Isolated || builder.Configuration["Nakama:Stage"] == "dev")
                {
                    cookie.Events.OnValidatePrincipal = async context =>
                    {
                        if (realm.AcceptsCookie(context.Principal, options)) return;
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(context.Scheme.Name);
                    };
                }
                cookie.ExpireTimeSpan = TimeSpan.FromDays(7);
                cookie.SlidingExpiration = true;
                cookie.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                cookie.Events.OnSigningOut = KingdomStackServer.Api.Admin.AdminSignOut.Handle;
                cookie.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(oidc =>
            {
                oidc.Authority = options.Authority;
                oidc.ClientId = options.ClientId;
                oidc.ClientSecret = options.ClientSecret;
                oidc.ResponseType = "code";
                oidc.ResponseMode = "query"; // Cognito does not support form_post.
                oidc.UsePkce = true;
                oidc.CallbackPath = CallbackPath;
                oidc.SaveTokens = false;
                oidc.GetClaimsFromUserInfoEndpoint = false;
                oidc.MapInboundClaims = false;
                // Default claim actions strip these after OnTokenValidated. Keep the
                // validated realm on the ticket for subsequent cookie requests.
                oidc.ClaimActions.Remove("iss");
                oidc.ClaimActions.Remove("aud");
                oidc.TokenValidationParameters.NameClaimType = "email";
                oidc.TokenValidationParameters.ValidIssuer = options.Authority;
                oidc.TokenValidationParameters.ValidAudience = options.ClientId;
                oidc.Events.OnTokenValidated = context =>
                {
                    if (!IdentityRealm.Matches(context.Principal, options)) context.Fail("Wrong identity realm.");
                    return Task.CompletedTask;
                };
                oidc.Scope.Clear();
                oidc.Scope.Add("openid");
                oidc.Scope.Add("email");
                oidc.Scope.Add("profile");
                oidc.CorrelationCookie.SameSite = SameSiteMode.Lax;
                oidc.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                oidc.NonceCookie.SameSite = SameSiteMode.Lax;
                oidc.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                // #195: mark the sign-in (time and a random login ID) for the Admin step-up; with the Admin pilot on,
                // record the verified account in its private directory (from the validated token, never the client).
                oidc.Events.OnTicketReceived = async context =>
                {
                    var services = context.HttpContext.RequestServices;
                    if (context.ReturnUri == "/admin/" && context.Properties != null &&
                        services.GetService<IAdminStepUp>() != null) AdminLogin.Mark(context.Properties);
                    var selector = services.GetService<BootstrapSelector>();
                    var principal = context.Principal;
                    var permit = services.GetService<ResetPermit>();
                    if (selector != null && principal?.FindFirstValue("sub") is { } sub &&
                        AdminSession.Bound(principal, "dev", sub) &&
                        (AdminComposition.SubjectHash(sub) == selector.Digest || permit?.MatchesPlayer(sub) == true ||
                         services.GetService<TestUserAccess>() != null) &&
                        principal.FindFirstValue("email_verified") == "true" && principal.FindFirstValue("email") is { } email)
                    {
                        try
                        {
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await services.GetRequiredService<AdminDirectory>().Register(sub, email, true, timeout.Token, permit);
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            services.GetRequiredService<ILoggerFactory>().CreateLogger("AdminBootstrap")
                                .LogWarning("Private registration unavailable. No grant issued.");
                        }
                    }
                };
                oidc.Events.OnRedirectToIdentityProvider = context =>
                {
                    // The API sits behind a proxy (Vite locally, CloudFront in production), so build the
                    // callback URL from the configured public origin rather than the request's Host.
                    context.ProtocolMessage.RedirectUri = options.ResolvePublicOrigin(context.Request) + CallbackPath;
                    if (context.Properties.RedirectUri == "/admin/" &&
                        context.HttpContext.RequestServices.GetService<IAdminStepUp>() != null)
                        context.ProtocolMessage.Prompt = "login";
                    return Task.CompletedTask;
                };
            });

        builder.Services.AddAuthorization();
    }

    public static void MapCognitoAuthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/auth").AllowAnonymous();

        group.MapGet("/login", (string? post_login_redirect_uri, HttpContext context, IOptions<CognitoOptions> options) =>
            Results.Challenge(
                new AuthenticationProperties
                {
                    RedirectUri = ToSafeLocalPath(post_login_redirect_uri, options.Value.ResolvePublicOrigin(context.Request)),
                    IsPersistent = true
                },
                [OpenIdConnectDefaults.AuthenticationScheme]));

        group.MapGet("/logout", async (HttpContext context, IOptions<CognitoOptions> options) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

            // Also end the Cognito hosted session, then come back to the site root
            // (which must be one of the app client's allowed sign-out URLs).
            var value = options.Value;
            var logoutUri = Uri.EscapeDataString(value.ResolvePublicOrigin(context.Request) + "/");
            return Results.Redirect(
                $"{value.Domain.TrimEnd('/')}/logout?client_id={Uri.EscapeDataString(value.ClientId)}&logout_uri={logoutUri}");
        });

        // Same response shape as Azure Static Web Apps' /.auth/me, so the editor's parser is unchanged.
        group.MapGet("/me", (HttpContext context) =>
        {
            var user = context.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                return Results.Ok(new { clientPrincipal = (object?)null });
            }

            var sub = user.FindFirstValue("sub");
            var email = user.FindFirstValue("email");
            var name = user.FindFirstValue("name");
            var claims = new List<object>();
            if (!string.IsNullOrWhiteSpace(email))
            {
                claims.Add(new { typ = "email", val = email });
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                claims.Add(new { typ = "name", val = name });
            }

            return Results.Ok(new
            {
                clientPrincipal = new
                {
                    identityProvider = "cognito",
                    userId = sub,
                    userDetails = email ?? sub,
                    userRoles = new[] { "anonymous", "authenticated" },
                    claims
                }
            });
        });
    }

    /// <summary>Accepts only same-origin return URLs and turns them into a local path, preventing open redirects.</summary>
    private static string ToSafeLocalPath(string? returnUrl, string publicOrigin)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        if (returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\"))
        {
            return returnUrl;
        }

        if (Uri.TryCreate(returnUrl, UriKind.Absolute, out var absolute)
            && Uri.TryCreate(publicOrigin, UriKind.Absolute, out var origin)
            && Uri.Compare(absolute, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
        {
            return absolute.PathAndQuery + absolute.Fragment;
        }

        return "/";
    }
}

/// <summary>Uses the signed-in Cognito user's "sub" as the storage scope key.</summary>
public sealed class CognitoUserContextProvider(IHttpContextAccessor httpContextAccessor) : IUserContextProvider
{
    public Task<StorageUserContext> GetUserContextAsync(CancellationToken cancellationToken)
    {
        var user = GetSignedInUser();
        var sub = user.FindFirstValue("sub")!;
        var scopeKey = ScopeKeys.Normalize(sub)
            ?? throw new UnauthorizedAccessException("The signed-in user has no usable 'sub' claim.");

        return Task.FromResult(new StorageUserContext(
            scopeKey,
            sub,
            user.FindFirstValue("email"),
            user.FindFirstValue("name")));
    }

    public Task<AzureStorageIdentityInfo> GetIdentityInfoAsync(CancellationToken cancellationToken)
    {
        var claims = GetSignedInUser().Claims
            .GroupBy(claim => claim.Type, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(claim => claim.Value).ToArray(), StringComparer.OrdinalIgnoreCase);

        return Task.FromResult(new AzureStorageIdentityInfo("Cognito", DateTimeOffset.MaxValue, claims));
    }

    private ClaimsPrincipal GetSignedInUser()
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.FindFirstValue("sub")))
        {
            throw new UnauthorizedAccessException("No signed-in user.");
        }

        return user;
    }
}
