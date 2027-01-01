using KingdomStackServer.Api.Admin;
using Amazon.S3;
using System.Net.Http.Json;

namespace AdminProof;

// #195 dev pilot (Specter): the product composition is off by default and refuses every unsafe configuration; the
// pilot host is read-only; a privileged proof only counts while its server-side session is listed, and sign-out ends
// it, so a copied cookie stops opening Admin. Loopback, synthetic identities and fake storage only.
internal static class PilotChecks
{
    private static readonly Dictionary<string, string?> Valid = new()
    {
        ["Identity:Mode"] = "Cognito",
        ["Nakama:Stage"] = "dev",
        ["Cognito:Authority"] = AdminComposition.DevAuthority,
        ["Cognito:ClientId"] = AdminComposition.DevClientId,
        ["Cognito:PublicOrigin"] = AdminComposition.DevOrigin,
        ["AzureBlobProxy:UserGamesStorageBaseUrl"] = "s3://synthetic-player-data",
        ["AdminPilot:Enabled"] = "true",
        ["AdminPilot:Mode"] = "read-only",
        ["AdminPilot:Bucket"] = AdminComposition.DevBucket,
    };

    private static WebApplicationBuilder Builder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        return builder;
    }

    private static string? Refusal(Dictionary<string, string?> settings, bool map = false)
    {
        try
        {
            var builder = Builder(settings);
            builder.AddAdminPilot();
            if (map)
            {
                // Without the registered verifier (PasskeyStepUp), mapping must refuse.
                foreach (var d in builder.Services.Where(d => d.ServiceType == typeof(IAdminStepUp)).ToList()) builder.Services.Remove(d);
                builder.Services.AddSingleton<IAmazonS3>(MemoryS3.Create());
                var app = builder.Build();
                app.MapAdminPilot();
            }
            return null;
        }
        catch (InvalidOperationException e) { return e.Message; }
    }

    internal static async Task Run(Account admin, Account target, Account guest, Func<Account?, HttpClient> client,
        AdminDirectory members, Func<string, string> operatorCookie)
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"ok {++count} {label}");
        }
        Dictionary<string, string?> With(string key, string? value) => new(Valid) { [key] = value };

        // 1. The product composition.
        var off = Builder(new(Valid) { ["AdminPilot:Enabled"] = null });
        var before = off.Services.Count;
        off.AddAdminPilot();
        Check(off.Services.Count == before, "off by default: registers nothing (no routes, services, storage or name change)");
        foreach (var (key, value, label) in new[]
        {
            ("Nakama:Stage", "prod", "outside the dev stage"),
            ("Nakama:Stage", null, "with no stage"),
            ("Cognito:Authority", "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_prodPool", "with another issuer"),
            ("Cognito:ClientId", "prod-client", "with another app client"),
            ("Cognito:PublicOrigin", "https://kingdomstack.org", "with another public origin"),
            ("Identity:Mode", "Configured", "without Cognito identity"),
            ("AdminPilot:Mode", "reset", "with unrestricted reset mode"),
            ("AdminPilot:Mode", null, "with no mode"),
            ("AdminPilot:Bucket", null, "without a private bucket"),
            ("AzureBlobProxy:UserGamesStorageBaseUrl", "s3://" + AdminComposition.DevBucket, "when the private bucket is also a player-data bucket"),
        })
            Check(Refusal(With(key, value)) is { } message && message.Contains("Refusing to start"), "enabled, refuses to start " + label);
        var actor = new Member(admin.Id, "operator@example.invalid", true, Admin: true);
        var player = new Member(target.Id, "player@example.invalid", true, Test: true, ResetWorld: "forest");
        var digest = AdminComposition.SubjectHash(actor.Id);
        var management = With("AdminPilot:Mode", "test-users:" + digest);
        management["AdminPilot:BootstrapSubjectSha256"] = AdminComposition.SubjectHash(player.Id);
        Check(Refusal(management) != null, "test-user mode refuses a different operator selector");
        var scope = new TestUserAccess(digest);
        Check(!scope.Allows(actor with { Id = Guid.NewGuid().ToString() }, player, "reset", "forest") &&
            !scope.Allows(actor, player with { Verified = false }, "reset", "forest") &&
            !scope.Allows(actor, player with { Admin = true }, "reset", "forest") &&
            !scope.Allows(actor, player, "reset", "../world") && !scope.Allows(actor, player, "delete", null),
            "only the selected operator can manage verified non-admin test players in valid worlds");
        var mode = $"reset-one:{digest}:{AdminComposition.SubjectHash(player.Id)}:forest:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()+900}";
        var permit = ResetPermit.Parse(mode);
        Check(permit.Allows(actor, player, "reset", "forest") &&
            !permit.Allows(actor, player, "reset", "ridge") &&
            !permit.Allows(actor, player with { Id = guest.Id }, "reset", "forest") &&
            permit.Allows(actor, player with { Version = 1 }, "reset", "forest") &&
            !permit.Allows(actor, player, "unmark", null) &&
            !(permit with { Until = 0 }).Allows(actor, player, "reset", "forest"),
            "fresh resets remain bound to one player, one world and expiry");
        var registered = new DirectoryState("dev", Guid.NewGuid(), new() { [player.Id] = player with { Version = 2 } }, []);
        Check(permit.CanArm(registered, player.Id) &&
            !(permit with { World = "ridge" }).CanArm(registered, player.Id) &&
            !(permit with { Player = AdminComposition.SubjectHash(guest.Id) }).CanArm(registered, guest.Id),
            "renewal accepts the same pair only");
        registered.Events.Add(new(DateTimeOffset.UtcNow, actor.Id, player.Id, "reset", "forest", "started", Guid.NewGuid()));
        Check(!permit.CanArm(registered, player.Id), "unresolved reset blocks renewal");
        Check(Refusal(With("AdminPilot:Mode", mode)) != null &&
            Refusal(new(Valid) { ["AdminPilot:Mode"] = mode, ["AdminPilot:BootstrapSubjectSha256"] = digest }) == null,
            "only a matching bootstrap operator can arm the window");
        var composed = Builder(Valid);
        composed.AddAdminPilot();
        Check(Refusal(Valid) == null && composed.Services.Any(d => d.ServiceType == typeof(IAdminStepUp) && d.ImplementationType == typeof(PasskeyStepUp)) &&
            Refusal(Valid, map: true) is { } noVerifier && noVerifier.Contains("step-up verifier"),
            "a valid dev configuration composes the passkey verifier, and refuses to start if no verifier is registered");

        // 2. The read-only pilot host (the reviewed routes, dev pins, fake private store).
        const string origin = AdminComposition.DevOrigin;
        const string path = "/api/admin/users";
        using var op = client(admin);
        op.DefaultRequestHeaders.Add("Origin", origin);
        using var ordinary = client(guest);
        ordinary.DefaultRequestHeaders.Add("Origin", origin);
        using var anon = client(null);
        Check((await op.GetAsync(path)).IsSuccessStatusCode && (await op.GetAsync(path + "/" + target.Id)).IsSuccessStatusCode &&
            (await op.GetAsync("/admin/")).IsSuccessStatusCode, "read-only: the operator can open Admin, the list and a user's worlds");
        var mark = await op.PostAsJsonAsync(path + "/" + target.Id, new Command("mark"));
        var reset = await op.PostAsJsonAsync(path + "/" + target.Id, new Command("reset", "forest"));
        var name = await op.PostAsJsonAsync("/api/profile/short-name", new { shortName = "Lamplight" });
        Check((int)mark.StatusCode == 403 && (int)reset.StatusCode == 403 && (int)name.StatusCode == 403 &&
            (await mark.Content.ReadAsStringAsync()).Contains("read-only") && !(await members.Read()).Members[target.Id].Test,
            "read-only: mark, reset and name changes are refused and nothing changes");
        Check((int)(await ordinary.GetAsync(path)).StatusCode == 403 && (int)(await ordinary.GetAsync("/admin/")).StatusCode == 403 &&
            (int)(await anon.GetAsync(path)).StatusCode == 401, "ordinary players are denied (403) and anonymous requests need sign-in (401)");

        // 3. Server-side operator sessions.
        using var unlisted = client(null);
        unlisted.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + operatorCookie("unregistered"));
        Check((int)(await unlisted.GetAsync(path)).StatusCode == 403,
            "a correctly stamped proof without a server-side session is refused (no stamping endpoint can mint access)");
        var cookie = operatorCookie("normal");
        using var original = client(null);
        using var copy = client(null);
        original.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + cookie);
        copy.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + cookie);
        Check((await copy.GetAsync(path)).IsSuccessStatusCode, "a copied operator cookie works before sign-out");
        await original.GetAsync("/api/auth/logout");
        var after = await members.Read();
        Check((int)(await copy.GetAsync(path)).StatusCode == 403 && (int)(await copy.GetAsync(path + "/" + target.Id)).StatusCode == 403 &&
            after.Events.Any(e => e.Action == "session-end"), "after sign-out the copied cookie no longer opens Admin (session ended and audited)");
        Check((await copy.GetAsync("/api/worlds/forest/memory")).IsSuccessStatusCode,
            "ordinary play with that cookie is unchanged (provider-side revocation stays out of scope)");
        var other = operatorCookie("normal");
        using var second = client(null);
        second.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + other);
        Check((await second.GetAsync(path)).IsSuccessStatusCode &&
            await members.Provision("fixture-owner", "dev", admin.Id, (await members.Read()).Members[admin.Id].Version, false) &&
            (await members.Read()).Sessions!.GetValueOrDefault(admin.Id) == null &&
            (int)(await second.GetAsync(path)).StatusCode == 403, "revoking the grant ends every operator session at once");
    }
}
