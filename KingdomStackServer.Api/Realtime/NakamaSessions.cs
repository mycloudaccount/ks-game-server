using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using KingdomStackServer.Api.Storage;
using KingdomStackServer.Api.Admin;
using Microsoft.Extensions.Options;

namespace KingdomStackServer.Api.Realtime;

/// <summary>
/// Settings for reaching Nakama. On AWS they come from SSM:
/// /kingdom-stack/{stage}/config/Nakama/{BaseUrl,HttpKey,ServerKey}.
/// </summary>
public sealed class NakamaOptions
{
    public const string SectionName = "Nakama";

    /// <summary>Public Nakama address, e.g. https://ws.kingdomstack.org</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Runtime http_key for server-to-server RPCs. Secret; never sent to browsers.</summary>
    public string HttpKey { get; set; } = string.Empty;

    /// <summary>Nakama's client server_key. Not secret: game clients embed it.</summary>
    public string ServerKey { get; set; } = string.Empty;

    /// <summary>
    /// "dev" or "prod" (set by the CDK stack). Sent with every session so Nakama keeps each stage's
    /// rooms apart; they share one Nakama server. Left empty, rooms have no stage prefix.
    /// </summary>
    public string Stage { get; set; } = string.Empty;

    public bool IsConfigured =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(HttpKey);
}

/// <summary>What the browser gets: a short-lived Nakama session plus where to connect.</summary>
public sealed record NakamaSessionResponse(
    string Token,
    long ExpiresAt,
    string UserId,
    string Host,
    int Port,
    bool UseSsl,
    string ServerKey);

/// <summary>
/// Architecture doc section 5.1: ASP.NET is the only way to get a Nakama session. It reads the
/// signed-in Cognito user and calls Nakama's server-only issue_session RPC with the http_key.
/// </summary>
public sealed class NakamaSessionIssuer(HttpClient httpClient, IOptions<NakamaOptions> options, ILogger<NakamaSessionIssuer> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<NakamaSessionResponse?> IssueAsync(string sub, string? displayName, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var baseUri = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
        // "unwrap" passes the JSON body to the RPC as-is and returns the RPC's own JSON.
        var rpcUri = new Uri(baseUri, $"v2/rpc/issue_session?unwrap&http_key={Uri.EscapeDataString(settings.HttpKey)}");

        using var response = await httpClient.PostAsJsonAsync(
            rpcUri,
            new { sub, displayName, stage = string.IsNullOrWhiteSpace(settings.Stage) ? null : settings.Stage.Trim().ToLowerInvariant() },
            JsonOptions,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // The URL holds the http_key, so log only the status.
            logger.LogWarning("Nakama issue_session failed with HTTP {StatusCode}", (int)response.StatusCode);
            return null;
        }

        var issued = await response.Content.ReadFromJsonAsync<IssuedSession>(JsonOptions, cancellationToken);
        if (issued is null || string.IsNullOrWhiteSpace(issued.Token))
        {
            logger.LogWarning("Nakama issue_session returned no token");
            return null;
        }

        var port = baseUri.IsDefaultPort ? (baseUri.Scheme == Uri.UriSchemeHttps ? 443 : 80) : baseUri.Port;
        return new NakamaSessionResponse(
            issued.Token,
            issued.Exp,
            issued.UserId,
            baseUri.Host,
            port,
            baseUri.Scheme == Uri.UriSchemeHttps,
            settings.ServerKey);
    }

    private sealed record IssuedSession(
        [property: JsonPropertyName("token")] string Token,
        [property: JsonPropertyName("exp")] long Exp,
        [property: JsonPropertyName("userId")] string UserId);
}

public static class NakamaSessionEndpoints
{
    public static void AddNakamaSessions(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<NakamaOptions>(builder.Configuration.GetSection(NakamaOptions.SectionName));
        // Nakama only accepts the http_key in the query string, so turn off HttpClient's request logging,
        // which would otherwise write the URL to the logs.
        builder.Services.AddHttpClient<NakamaSessionIssuer>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers();
    }

    /// <summary>POST /api/realtime/session. Requires a signed-in user when Cognito is on.</summary>
    public static RouteHandlerBuilder MapNakamaSessionEndpoint(this WebApplication app)
    {
        return app.MapPost("/api/realtime/session", async (
            HttpContext context,
            IUserContextProvider users,
            NakamaSessionIssuer issuer,
            CancellationToken cancellationToken) =>
        {
            if (!issuer.IsConfigured)
            {
                return Results.Problem("Realtime isn't configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            StorageUserContext user;
            try
            {
                user = await users.GetUserContextAsync(cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }

            var sub = user.ObjectId;
            if (string.IsNullOrWhiteSpace(sub))
            {
                return Results.Unauthorized();
            }

            var names = context.RequestServices.GetService<IPlayerNames>();
            var displayName = PlayerNames.Label(names == null ? null : await names.ReservedNameAsync(sub, cancellationToken));
            var session = await issuer.IssueAsync(sub, displayName, cancellationToken);
            context.Response.Headers.CacheControl = "no-store";
            return session is null
                ? Results.Problem("Couldn't start a realtime session.", statusCode: StatusCodes.Status502BadGateway)
                : Results.Ok(session);
        });
    }
}
