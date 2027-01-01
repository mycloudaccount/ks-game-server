using AdminProof;
using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Auth;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Diagnostics;
using System.Text.Json;

if (args is ["--oidc"] or ["--oidc", _])
{
    await OidcChecks.Run(args.Length == 2 ? args[1] : null);
    return;
}
if (args is not (["--verify"] or ["--durable"] or ["--pilot"] or ["--passkey"] or ["--browser", _] or ["--browser-passkey", _]))
    throw new ArgumentException("Use --verify, --durable, --pilot, --passkey, --browser <admin directory> or --browser-passkey <admin directory>");
var legacy = args[0] == "--verify";
var directory = new DirectoryFixture();
var admin = directory.Register("warden@example.invalid");
var player = directory.Register("scout@example.invalid");
var creator = directory.Register("builder@example.invalid");
var ordinary = directory.Register("guest@example.invalid");
directory.Provision(admin.Id, true);
directory.Choose(admin, "Lantern");
directory.Choose(player, "RiverFox");
directory.Choose(creator, "IronOak");
directory.Worlds.AddRange([new("forest", "Lantern Woods", creator.Id), new("ridge", "Sky Ridge", creator.Id)]);
const string saved = """
{"facts":["found-key"],"talked":{"owl":2},"journal":{"base":{"facts":["found-key"],"talked":{}},"entries":[]},"place":{"scene":"cave","x":7,"y":18},"checkpoints":{"cave":12},"storyScreens":{"seen":{"opening|intro":true},"pending":{},"completed":{}}}
""";
foreach (var (a, id) in new[] { (player, "forest"), (player, "ridge"), (creator, "forest") })
{
    a.Played.Add(id);
    await directory.Store.UploadAsync(DirectoryFixture.PathFor(a.Id, id), saved,
        new BlobWriteOptions("application/json", null, BlobWriteCondition.IfNotExists), default);
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
builder.Configuration.Sources.Clear();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IUserContextProvider, CognitoUserContextProvider>();
var privateS3 = MemoryS3.Create();
((MemoryS3)privateS3).DenyHead = key => key.StartsWith("recovery/", StringComparison.Ordinal);
var privateStore = new S3BlobStore(privateS3, "synthetic-private", null);
// Exercise dev pins with synthetic credentials. Only the Origin header and claims
// carry deployment strings. The destination remains loopback and storage stays fake.
var devPins = args[0] is "--durable" or "--pilot" or "--passkey";
var pilot = args[0] is "--pilot" or "--passkey" or "--browser-passkey";
var passkeyBrowser = args[0] == "--browser-passkey";
const string devOrigin = "https://dn2b9xiqserj6.cloudfront.net";
var members = new AdminDirectory(privateStore, devPins ? "dev" : "fixture");
if (!legacy)
{
    foreach (var a in directory.Accounts.Values)
    {
        await members.Register(a.Id, a.Email, a.Verified);
        if (a.ShortName != null) await members.Choose(a.Id, a.ShortName);
    }
    if (!await members.Provision("fixture-owner", members.Realm, admin.Id, 1, true)) throw new InvalidOperationException();
}
builder.Services.AddSingleton<IPlayerNames>(legacy ? directory : members);
if (!legacy) builder.Services.AddSingleton(members);
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddAuthentication("fixture").AddCookie("fixture", o =>
{
    o.Cookie.Name = "fixture_session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.SlidingExpiration = false;
    // The same sign-out hook as the product cookie: it ends the operator's server-side Admin session.
    o.Events.OnSigningOut = AdminSignOut.Handle;
});
await using var app = builder.Build();
app.UseAuthentication();
if (legacy) app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    var subject = context.User.FindFirstValue("sub");
    await directory.Gate.WaitAsync(context.RequestAborted);
    try
    {
        if (subject == null || !await directory.CanEnter(subject))
        {
            if (subject != null) await context.SignOutAsync("fixture");
            context.Response.StatusCode = 401;
            return;
        }
        var actor = directory.Accounts[subject];
        var path = context.Request.Path;
        if ((path.StartsWithSegments("/admin") || path.StartsWithSegments("/api/admin")) && !actor.IsAdmin)
        {
            directory.Record(subject, subject, new("admin-access"), "denied");
            context.Response.StatusCode = 403;
            return;
        }
        if (!HttpMethods.IsGet(context.Request.Method) &&
            (path.StartsWithSegments("/api/admin") || path.StartsWithSegments("/api/profile")) &&
            (!context.Request.HasJsonContentType() || context.Request.Headers["X-KS-Action"] != "1" ||
             (context.Request.Headers.Origin.Count > 0 && context.Request.Headers.Origin != "http://" + context.Request.Host)))
        {
            context.Response.StatusCode = 403;
            return;
        }
        context.Items["actor"] = actor;
        await next();
        if (HttpMethods.IsPut(context.Request.Method) && path.StartsWithSegments("/api/worlds") &&
            context.Response.StatusCode is >= 200 and < 300 && context.Request.RouteValues["worldId"] is string world)
        {
            actor.Played.Add(world);
            actor.Version++;
        }
    }
    finally { directory.Gate.Release(); }
});
app.MapGet("/api/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync("fixture");
    return Results.Text("Fixture signed out.");
});
app.MapGroup("/api/worlds").MapPlayerMemory((context, owner, world) =>
    (directory.Store, DirectoryFixture.PathFor(owner, world)));
if (legacy)
{
    app.MapGet("/api/admin/users", () => Results.Ok(new
    {
        environment = "DEV · FIXTURE",
        users = directory.Accounts.Values.Select(DirectoryFixture.Summary)
    }));
    app.MapGet("/api/admin/users/{id}", async (string id) => directory.Accounts.TryGetValue(id, out var a)
        ? Results.Ok(await directory.Detail(a)) : Results.NotFound());
    app.MapPost("/api/admin/users/{id}", async (HttpContext c, string id, Command cmd) =>
        directory.Accounts.TryGetValue(id, out var a)
            ? await directory.Execute((Account)c.Items["actor"]!, a, cmd) : Results.NotFound());
    app.MapPost("/api/profile/short-name", (HttpContext c, NameRequest body) =>
        directory.Choose((Account)c.Items["actor"]!, body.ShortName));
    app.MapGet("/api/profile", (HttpContext c) => Results.Ok(new { label = PlayerNames.Label(((Account)c.Items["actor"]!).ShortName) }));
    app.MapGet("/admin/{**route}", (string? route) => Results.Content("Fixture admin", "text/plain"));
}
else
{
    app.MapAdmin(members, new FixtureWorlds(directory), devPins ? devOrigin : "fixture", (route, _) => Task.FromResult(Asset(route)), readOnly: pilot);
    new PasskeyStepUp().Map(app, members);
}
IResult Asset(string? route)
{
    if (args[0] is not ("--browser" or "--browser-passkey")) return Results.Content("Fixture admin", "text/plain");
    var file = route != null && System.Text.RegularExpressions.Regex.IsMatch(route, @"\Aassets/[A-Za-z0-9_-]+\.(js|css|ttf)\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        ? route : "index.html";
    var type = Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".js" => "text/javascript", ".css" => "text/css", ".ttf" => "font/ttf", _ => "text/html"
    };
    return Results.File(Path.Combine(Path.GetFullPath(args[1]), "dist", file), type);
}
await app.StartAsync();
var origin = app.Urls.Single();
var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("fixture");
string Cookie(Account user, string scenario = "normal")
{
    var principal = new ClaimsPrincipal(new ClaimsIdentity([
        new Claim("sub", user.Id),
        new Claim("iss", scenario == "foreign" ? "https://foreign.invalid" :
            devPins ? "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_1mHZH5Kn6" : "https://fixture.invalid"),
        new Claim("aud", scenario == "other-client" ? "wrong" : devPins ? "4v0ndv46h41s4gojcbfou39njl" : "fixture-client"),
        new Claim("token_use", scenario == "access" ? "access" : "id")], "fixture"));
    var ticket = new AuthenticationTicket(principal, new AuthenticationProperties
        { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) }, "fixture");
    // A real sign-in marks the login (time and ID); "stale-login" is 20 minutes old and "no-login" predates the marker.
    var loginId = Guid.NewGuid().ToString("N");
    if (scenario != "no-login")
    {
        ticket.Properties.Items[AdminLogin.AtKey] = DateTimeOffset.UtcNow.AddMinutes(scenario == "stale-login" ? -20 : 0).ToString("O");
        ticket.Properties.Items[AdminLogin.IdKey] = loginId;
    }
    if (!legacy && user == admin && scenario is not ("ordinary" or "login-only" or "stale-login" or "no-login"))
    {
        var proof = new AdminSession(scenario == "wrong-realm" ? "prod" : members.Realm,
            scenario == "wrong-sub" ? player.Id : user.Id, scenario == "regrant" ? 4 : 2,
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(scenario == "expired" ? -11 : 0), loginId);
        proof.Stamp(ticket.Properties);
        // The trusted verifier lists the session server-side. "unregistered" is a stamp no verifier issued.
        if (scenario != "unregistered") members.StartSession(proof).GetAwaiter().GetResult();
    }
    return options.TicketDataFormat.Protect(ticket);
}
HttpClient Client(Account? account)
{
    var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = new Uri(origin) };
    if (account != null) client.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + Cookie(account));
    client.DefaultRequestHeaders.Add("X-KS-Action", "1");
    return client;
}
try
{
    if (legacy) await RecoveryChecks.Run(directory, admin, player, creator, ordinary, Client);
    else if (args[0] == "--passkey") await PasskeyChecks.Run(admin, ordinary, Client, members, Cookie);
    else if (args[0] == "--pilot") await PilotChecks.Run(admin, player, ordinary, Client, members, scenario => Cookie(admin, scenario));
    else if (args[0] == "--durable") await DurableChecks.Run(privateStore, admin, player, creator, ordinary, Client,
        app.Services.GetRequiredService<IDataProtectionProvider>(), scenario => Cookie(admin, scenario));
    else
    {
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(Path.GetFullPath(args[1]), passkeyBrowser ? "proof-passkey.mjs" : "proof.mjs"));
        using var process = Process.Start(start)!;
        // The passkey browser run starts from a plain, fresh operator sign-in with an owner-issued enrollment.
        if (passkeyBrowser && !await members.IssueEnrollment("fixture-owner", "fixture", admin.Id, (await members.Read()).Members[admin.Id].Version, false))
            throw new InvalidOperationException("enrollment");
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { origin = passkeyBrowser ? origin.Replace("127.0.0.1", "localhost") : origin,
            operatorCookie = Cookie(admin, passkeyBrowser ? "login-only" : "normal"), userCookie = Cookie(player) }));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException("Browser proof failed.");
    }
}
finally { await app.StopAsync(); }

internal sealed record NameRequest(string ShortName);

internal sealed class FixtureWorlds(DirectoryFixture directory) : IAdminWorlds
{
    public Task<IReadOnlyList<AdminWorld>> List(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AdminWorld>>(directory.Worlds.Select(w => new AdminWorld(w.Id, w.Name, w.Owner, "v1")).ToArray());

    public (IBlobStore Store, string Path) Memory(string scope, string world) =>
        (directory.Store, DirectoryFixture.PathFor(scope, world));
}
