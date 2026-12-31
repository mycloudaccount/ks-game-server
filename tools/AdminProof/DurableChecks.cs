using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Storage;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace AdminProof;

internal static class DurableChecks
{
    internal static async Task Run(IBlobStore store, Account admin, Account target, Account creator, Account guest,
        Func<Account?, HttpClient> client, IDataProtectionProvider keys, Func<string, string> operatorCookie)
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"ok {++count} {label}");
        }
        AdminDirectory Reopen() => new(store, "dev");
        using var op = client(admin);
        using var player = client(target);
        using var ordinary = client(guest);
        using var owner = client(creator);
        using var anon = client(null);
        const string path = "/api/admin/users";
        const string forest = "/api/worlds/forest/memory";
        string user = path + "/" + target.Id;
        const string origin = "https://dn2b9xiqserj6.cloudfront.net";
        Check(op.BaseAddress!.IsLoopback, "only loopback transport");
        op.DefaultRequestHeaders.Add("Origin", origin);
        ordinary.DefaultRequestHeaders.Add("Origin", origin);
        Task<HttpResponseMessage> Act(Command cmd) => op.PostAsJsonAsync(user, cmd);
        async Task<Command> Preview(string action, string? world = null)
        {
            var response = await Act(new(action, world));
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new(action, world, data.GetProperty("ticket").GetString(), data.GetProperty("phrase").GetString());
        }
        Check((int)(await anon.GetAsync("/admin/users/id")).StatusCode == 401 &&
            (int)(await ordinary.GetAsync("/admin/assets/app.js")).StatusCode == 403, "private shell and bundle");
        Check((int)(await ordinary.PostAsJsonAsync(user, new Command("mark"))).StatusCode == 403, "no self escalation");
        foreach (var scenario in new[] { "foreign", "other-client", "access", "ordinary", "expired", "wrong-sub", "wrong-realm" })
        {
            using var probe = client(null);
            probe.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + operatorCookie(scenario));
            probe.DefaultRequestHeaders.Add("X-Admin-MFA", "true");
            var expected = scenario is "foreign" or "other-client" or "access" ? 401 : 403;
            // #195 pilot: the shell (no data) loads for a verified operator grant so the operator can step up; every
            // API answer still needs the exact realm and a current, listed step-up proof.
            Check((int)(await probe.GetAsync(path)).StatusCode == expected &&
                (int)(await probe.GetAsync("/admin/users/any")).StatusCode == (expected == 401 ? 401 : 200), "reject " + scenario + " on API (deep link shell only)");
        }
        Check((int)(await Act(new("reset", "forest"))).StatusCode == 403, "unmarked reset denied");
        using var forged = client(admin);
        forged.DefaultRequestHeaders.Add("Origin", "https://foreign.invalid");
        Check((int)(await forged.PostAsJsonAsync(user, new Command("mark"))).StatusCode == 403, "cross-origin denied");
        Check(!await Reopen().Provision("owner", "prod", guest.Id, 0, true), "wrong bootstrap realm denied");
        var unverified = Guid.NewGuid().ToString();
        await Reopen().Register(unverified, "unverified@example.invalid", false);
        Check(!await Reopen().Provision("owner", "dev", unverified, 0, true), "unverified bootstrap denied");
        var mismatch = false;
        try { await new AdminDirectory(store, "fixture").Read(); } catch (InvalidDataException) { mismatch = true; }
        Check(mismatch, "wrong private store rejected");
        var competitor = Guid.NewGuid().ToString();
        var regular = new Account(Guid.NewGuid().ToString(), "regular@example.invalid");
        await Reopen().Register(regular.Id, regular.Email, true);
        using var profile = client(regular);
        profile.DefaultRequestHeaders.Add("Origin", origin);
        Check((await profile.PostAsJsonAsync("/api/profile/short-name", new { shortName = "TrailFox" })).IsSuccessStatusCode &&
            (await Reopen().Read()).Members[regular.Id] is { ShortName: "TrailFox", Admin: false, Test: false } &&
            (int)(await profile.GetAsync(path)).StatusCode == 403, "ordinary profile needs no step-up and gains no admin rights");
        await Reopen().Register(competitor, "test@example.invalid", true);
        var attempts = await Task.WhenAll(Task.Run(() => Reopen().Choose(guest.Id, "Skyward")),
            Task.Run(() => Reopen().Choose(competitor, "skyWARD")));
        Check(attempts.Count(v => v) == 1 && (await Reopen().Read()).Members.Values.Count(
            x => PlayerNames.Normalize(x.ShortName) == "skyward") == 1, "two independent name writers, one reservation");
        var mark = await Preview("mark");
        using var otherSession = client(admin);
        otherSession.DefaultRequestHeaders.Add("Origin", origin);
        Check((int)(await otherSession.PostAsJsonAsync(user, mark)).StatusCode == 409, "different operator session cannot confirm");
        Check(await Reopen().Provision("owner", "dev", admin.Id, 2, false) &&
            (int)(await op.GetAsync(path)).StatusCode == 403, "persisted revocation immediately enforced");
        Check(await Reopen().Provision("owner", "dev", admin.Id, 3, true) &&
            (int)(await Act(mark)).StatusCode == 403, "old operator session stays blocked on regrant");
        op.DefaultRequestHeaders.Remove("Cookie");
        op.DefaultRequestHeaders.Add("Cookie", "fixture_session=" + operatorCookie("regrant"));
        Check((int)(await Act(mark)).StatusCode == 409, "fresh step-up cannot revive stale preview");
        var shared = await Preview("mark");
        var race = await Task.WhenAll(Act(shared), Act(shared));
        Check(race.Count(r => r.IsSuccessStatusCode) == 1 && (await Reopen().Read()).Members[target.Id].Test,
            "mark committed once and survives reopening");
        Check((int)(await Act(new("delete"))).StatusCode == 403, "deletion unavailable even when marked");
        var oldPreview = await Preview("reset", "forest");
        var original = await player.GetStringAsync(forest);
        using var update = new StringContent(original, System.Text.Encoding.UTF8, "application/json");
        Check((await player.PutAsync(forest, update)).IsSuccessStatusCode &&
            (int)(await Act(oldPreview)).StatusCode == 409, "intervening save invalidates reset preview");
        var prior = await player.GetAsync(forest);
        var ridge = await player.GetStringAsync("/api/worlds/ridge/memory");
        var control = await owner.GetStringAsync(forest);
        var reset = await Preview("reset", "forest");
        Check((int)(await Act(reset with { Confirm = "DELETE" })).StatusCode == 409 &&
            (int)(await Act(reset with { Ticket = "not-a-ticket" })).StatusCode == 409, "wrong confirmation and invalid ticket rejected");
        Check((int)(await Act(reset with { World = "ridge" })).StatusCode == 409, "world substitution denied");
        Check((await Act(reset)).IsSuccessStatusCode && (int)(await Act(reset)).StatusCode == 409, "reset and replay rejection");
        var state = await player.GetFromJsonAsync<KingdomStack.World.WorldMemoryDocument>(forest);
        Check(state is { Place: null, Facts.Count: 0, StoryScreens: null, Checkpoints: null, Journal: null },
            "world-memory cleared for fresh start");
        var stale = new HttpRequestMessage(HttpMethod.Put, "/api/worlds/forest/bound-memory");
        foreach (var field in new[] { "Revision", "Progress", "Position", "Binding" })
            stale.Headers.Add("X-Memory-" + field, prior.Headers.GetValues("X-Memory-" + field));
        stale.Headers.Add("X-Memory-Write", Guid.NewGuid().ToString());
        stale.Headers.Add("X-Memory-Mode", "progress");
        stale.Content = JsonContent.Create(new { facts = new[] { "old" }, talked = new { } });
        Check((int)(await player.SendAsync(stale)).StatusCode == 412 &&
            (int)(await player.PutAsJsonAsync(forest, new { })).StatusCode == 412, "stale bound and legacy writes fenced");
        Check(ridge == await player.GetStringAsync("/api/worlds/ridge/memory") && control == await owner.GetStringAsync(forest),
            "other world and player unchanged");
        var again = await Preview("reset", "forest");
        var repeatResults = await Task.WhenAll(Act(again), Act(again));
        Check(repeatResults.Count(a => a.IsSuccessStatusCode) == 1 && repeatResults.Count(a => (int)a.StatusCode == 409) == 1 &&
            (int)(await Act(reset)).StatusCode == 409, "fresh second preview admits once, old confirmation stays invalid");
        var outdated = await Preview("reset", "forest");
        Check((await Act(await Preview("unmark"))).IsSuccessStatusCode && (int)(await Act(outdated)).StatusCode == 403,
            "unmark fences outstanding reset");
        var after = await Reopen().Read();
        Check(new[] { "step-up", "eligibility", "confirmation" }.All(action =>
            after.Events.Any(e => e.Action == action && e.Outcome == "denied")), "persist redacted privileged denials");
        Check(!after.Members[target.Id].Test && after.Events.Count(e => e.Action == "reset" && e.Outcome == "ok") == 2
            && !JsonSerializer.Serialize(after.Events).Contains('@'), "audit and unmark persisted without email in audit");
        var operation = after.Events.First(e => e.Action == "reset").Operation;
        var backup = await store.DownloadAsync($"recovery/{operation:N}", default) ?? throw new InvalidOperationException();
        var restore = keys.CreateProtector("KS.Admin.Recovery.v1", "dev", target.Id, "forest", operation.ToString("N"))
            .ToTimeLimitedDataProtector().Unprotect(backup.Content.ToArray(), out var expiry);
        using var recovered = JsonDocument.Parse(restore);
        Check(recovered.RootElement.GetProperty("place").GetProperty("scene").GetString() == "cave" &&
            expiry > DateTimeOffset.UtcNow && expiry <= DateTimeOffset.UtcNow.AddHours(24), "protected pre-reset recovery copy");
    }
}
