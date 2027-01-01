using System.Text.Json;
using System.Net.Http.Json;
using KingdomStackServer.Api.Admin;
using KingdomStack.World;

namespace AdminProof;

internal static class RecoveryChecks
{
    internal static async Task Run(DirectoryFixture db, Account op, Account player, Account creator,
        Account ordinary, Func<Account?, HttpClient> client)
    {
        var count = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine($"ok {++count} {name}");
        }

        using var admin = client(op);
        using var normal = client(ordinary);
        using var tab1 = client(player);
        using var tab2 = client(player);
        using var guest = client(null);
        using var owner = client(creator);
        const string root = "/api/admin/users";
        const string forest = "/api/worlds/forest/memory";
        string Target(Account target) => root + "/" + target.Id;
        Task<HttpResponseMessage> Act(Account target, Command cmd) => admin.PostAsJsonAsync(Target(target), cmd);
        async Task<Command> Preview(Account target, string action, string? world = null)
        {
            var command = new Command(action, world);
            var result = await Act(target, command);
            result.EnsureSuccessStatusCode();
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            return command with { Ticket = body.GetProperty("ticket").GetString(), Confirm = body.GetProperty("phrase").GetString() };
        }
        async Task Commit(Account target, string action, string? world = null) =>
            (await Act(target, await Preview(target, action, world))).EnsureSuccessStatusCode();

        async Task<int> Save(HttpResponseMessage snapshot, HttpClient c, string mode)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, "/api/worlds/forest/bound-memory" + (mode == "place" ? "/place" : ""));
            foreach (var key in new[] { "Revision", "Progress", "Position", "Binding" })
                request.Headers.Add("X-Memory-" + key, snapshot.Headers.GetValues("X-Memory-" + key));
            request.Headers.Add("X-Memory-Write", Guid.NewGuid().ToString());
            request.Headers.Add("X-Memory-Mode", mode);
            var place = new { scene = "cave", x = 5, y = 8 };
            request.Content = mode == "place" ? JsonContent.Create(place)
                : JsonContent.Create(new { facts = new[] { "later" }, talked = new { }, place });
            return (int)(await c.SendAsync(request)).StatusCode;
        }

        Check((int)(await guest.GetAsync("/admin/users/example")).StatusCode == 401, "anonymous deep link denied");
        Check((int)(await normal.GetAsync("/admin/")).StatusCode == 403 && (int)(await normal.GetAsync(root)).StatusCode == 403, "ordinary user denied UI and API");
        Check((int)(await normal.PostAsJsonAsync(Target(ordinary), new { action = "mark", admin = true })).StatusCode == 403, "no client escalation");
        Check((await admin.GetAsync("/admin/")).IsSuccessStatusCode, "operator allowed");
        using var csrf = client(op);
        csrf.DefaultRequestHeaders.Remove("X-KS-Action");
        Check((int)(await csrf.PostAsJsonAsync(Target(player), new Command("mark"))).StatusCode == 403, "cross-site form rejected");
        var priorGrant = await Preview(player, "mark");
        db.Provision(op.Id, false);
        Check((int)(await admin.GetAsync(root)).StatusCode == 403, "revocation immediate for active cookie");
        db.Provision(op.Id, true);
        Check((int)(await Act(player, priorGrant)).StatusCode == 409, "role regrant invalidates earlier tickets");
        Check((int)(await Act(op, new("mark"))).StatusCode == 403, "cannot target admin");
        Check((int)(await Act(player, new("delete"))).StatusCode == 403 &&
            (int)(await Act(player, new("reset", "forest"))).StatusCode == 403, "unmarked player protected");
        Check(PlayerNames.Label("person@example.invalid") == "Player" && PlayerNames.Label(null) == "Player", "non-identifying fallback");
        using var contender = client(db.Register("second@example.invalid"));
        var contenders = await Task.WhenAll(normal.PostAsJsonAsync("/api/profile/short-name", new { shortName = "WindWalker" }),
            contender.PostAsJsonAsync("/api/profile/short-name", new { shortName = "windwalker" }));
        Check(contenders.Count(r => r.IsSuccessStatusCode) == 1 && contenders.Count(r => (int)r.StatusCode == 409) == 1, "one case-insensitive reservation");
        Check((int)(await normal.PostAsJsonAsync("/api/profile/short-name", new { shortName = "bad@example.invalid" })).StatusCode == 400, "email rejected as label");

        var mark = await Preview(player, "mark");
        Check(!player.Test && (int)(await Act(player, mark with { Confirm = "wrong" })).StatusCode == 409, "preview and wrong confirmation leave state unchanged");
        await Commit(player, "mark");
        var reset = await Preview(player, "reset", "forest");
        await Commit(player, "unmark");
        Check((int)(await Act(player, reset)).StatusCode == 403, "designation checked again at commit");
        await Commit(player, "mark");
        Check((int)(await Act(player, reset)).StatusCode == 409, "old ticket invalid after re-designation");
        var prior = await tab1.GetAsync(forest);
        var seeded = await prior.Content.ReadFromJsonAsync<WorldMemoryDocument>();
        Check(seeded is { Place.Scene: "cave", Checkpoints.Count: 1, StoryScreens.Seen.Count: 1, Journal: not null, Facts.Count: 1 }, "seeded progress is real");
        var otherWorld = await tab1.GetStringAsync("/api/worlds/ridge/memory");
        var otherPlayer = await owner.GetStringAsync(forest);
        var retry = await Preview(player, "reset", "forest");
        Check((int)(await Act(player, retry with { World = "ridge" })).StatusCode == 409, "world cannot be swapped");
        var stale = await Preview(player, "reset", "forest");
        Check(await Save(prior, tab2, "place") == 204, "second tab writes before confirmation");
        Check((int)(await Act(player, stale)).StatusCode == 409, "concurrent change invalidates dry run");
        var old = await tab2.GetAsync(forest);
        await Commit(player, "reset", "forest");
        var fresh = await tab1.GetAsync(forest);
        var empty = await fresh.Content.ReadFromJsonAsync<WorldMemoryDocument>();
        Check(empty is { Place: null, Journal: null, Checkpoints: null, StoryScreens: null, Facts.Count: 0, Talked.Count: 0 }, "fresh start and opening eligible");
        Check(await Save(old, tab1, "progress") == 412 && await Save(old, tab2, "place") == 412, "stale progress and position fenced");
        Check(await Save(fresh, tab1, "both") == 204 && (int)(await tab2.PutAsJsonAsync(forest, new { })).StatusCode == 412, "fresh bound save allowed, legacy still fenced");
        await Commit(player, "reset", "forest");
        Check(await Save(fresh, tab2, "both") == 412, "repeated reset rejects stale save");
        Check(otherWorld == await tab1.GetStringAsync("/api/worlds/ridge/memory") && otherPlayer == await owner.GetStringAsync(forest), "control saves unchanged");

        Check((int)(await Act(player, new("delete"))).StatusCode == 409, "shared pool always blocked");
        db.IsolatedPool = true;
        await Commit(creator, "mark");
        Check((int)(await Act(creator, new("delete"))).StatusCode == 409, "authored worlds block deletion");
        player.UnknownDependencies = true;
        Check((int)(await Act(player, new("delete"))).StatusCode == 409, "unknown dependency blocks deletion");
        player.UnknownDependencies = false;
        db.Rooms["socket-1"] = player.Id;
        var obsolete = await Preview(player, "delete");
        Check(await Save(await tab1.GetAsync(forest), tab1, "both") == 204 &&
            (int)(await Act(player, obsolete)).StatusCode == 409, "save invalidates deletion preview");
        var concurrent = await Preview(player, "delete");
        db.FailProvider = true;
        var late = await tab1.GetAsync(forest);
        Check((int)(await Act(player, await Preview(player, "delete"))).StatusCode == 503, "simulated provider outage");
        Check(!db.Active(player.Id) && db.Rooms.Count == 0 && db.Accounts.ContainsKey(player.Id) &&
            await db.Store.DownloadAsync(DirectoryFixture.PathFor(player.Id, "ridge"), default) != null, "fail closed with data retained");
        Check((int)(await tab1.GetAsync(forest)).StatusCode == 401 && await Save(late, tab2, "both") == 401, "both signed sessions fenced");
        var operation = await DirectoryFixture.Retirement(db.Store, player.Id);
        Check(operation.HasValue && await DirectoryFixture.Retirement(db.Store, creator.Id) == null,
            "retirement persisted for the selected fixture identity only");
        // Lose the process-local deny state. The persisted record must still block both clients.
        player.Fenced = false;
        db.Tombstones.Clear();
        Check((int)(await tab1.GetAsync(forest)).StatusCode == 401 && await Save(late, tab2, "both") == 401,
            "denial survives loss of in-memory flags");
        db.FailProvider = false;
        db.ConfirmProviderStillPresent(Guid.NewGuid());
        Check((int)(await Act(player, new("delete"))).StatusCode == 409 &&
            (int)(await Act(player, new("unmark"))).StatusCode == 409, "ambiguous removal requires exact reconciliation");
        db.ConfirmProviderStillPresent(operation!.Value);
        Check((int)(await Act(player, concurrent)).StatusCode == 409, "pre-failure preview stays invalid after reconciliation");
        await Commit(player, "delete");
        Check(await DirectoryFixture.Retirement(db.Store, player.Id) == operation,
            "confirmed cleanup preserves the original retirement operation");
        var replacement = db.Register(player.Email);
        using var newUser = client(replacement);
        Check(db.Revoked.Contains(player.Id) && db.Tombstones.Contains(player.Id) && !db.Accounts.ContainsKey(player.Id)
            && await db.Store.DownloadAsync(DirectoryFixture.PathFor(player.Id, "ridge"), default) == null, "retry removed scoped fixture data");
        Check(replacement.Id != player.Id && !replacement.Test && !replacement.IsAdmin && replacement.ShortName == null &&
            (await newUser.GetFromJsonAsync<WorldMemoryDocument>(forest))?.StoryScreens == null, "same address gets independent subject");
        using var refreshed = client(player);
        Check((int)(await refreshed.GetAsync(forest)).StatusCode == 401 && await Save(late, tab2, "both") == 401, "even a newly signed cookie for a retired subject fails");
        Check(db.Worlds.Count == 2 && otherPlayer == await owner.GetStringAsync(forest), "other player and authored worlds preserved");
        Check(db.Events.Any(e => e.Outcome == "recovery-required") && db.Events.Any(e => e.Action == "revoke-admin")
            && !JsonSerializer.Serialize(db.Events).Contains('@'), "redacted audit includes role and recovery events");
    }
}
