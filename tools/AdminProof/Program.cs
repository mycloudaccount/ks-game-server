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

if (args is not (["--verify"] or ["--browser", _])) throw new ArgumentException("Use --verify or --browser <admin directory>");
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
builder.Services.AddSingleton<IPlayerNames>(directory);
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddAuthentication("fixture").AddCookie("fixture", o =>
{
    o.Cookie.Name = "fixture_session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.SlidingExpiration = false;
});
await using var app = builder.Build();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    var subject = context.User.FindFirstValue("sub");
    await directory.Gate.WaitAsync(context.RequestAborted);
    try
    {
        if (subject == null || !directory.Active(subject))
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
app.MapGet("/admin/{**route}", (string? route) =>
{
    if (args[0] != "--browser") return Results.Content("Fixture admin", "text/plain");
    var file = route != null && System.Text.RegularExpressions.Regex.IsMatch(route, @"\Aassets/[A-Za-z0-9_-]+\.(js|css|ttf)\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        ? route : "index.html";
    var type = Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".js" => "text/javascript", ".css" => "text/css", ".ttf" => "font/ttf", _ => "text/html"
    };
    return Results.File(Path.Combine(Path.GetFullPath(args[1]), "dist", file), type);
});
await app.StartAsync();
var origin = app.Urls.Single();
var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("fixture");
string Cookie(Account user)
{
    var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user.Id)], "fixture"));
    var ticket = new AuthenticationTicket(principal, new AuthenticationProperties
        { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) }, "fixture");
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
    if (args[0] == "--verify") await RecoveryChecks.Run(directory, admin, player, creator, ordinary, Client);
    else
    {
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(Path.GetFullPath(args[1]), "proof.mjs"));
        using var process = Process.Start(start)!;
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { origin, operatorCookie = Cookie(admin), userCookie = Cookie(player) }));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException("Browser proof failed.");
    }
}
finally { await app.StopAsync(); }

internal sealed record NameRequest(string ShortName);
