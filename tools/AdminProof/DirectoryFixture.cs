using System.Text.Json;
using KingdomStack.World;
using KingdomStackServer.Api.Admin;
using KingdomStackServer.Api.Chunks;
using KingdomStackServer.Api.Storage;

namespace AdminProof;

internal sealed record Account(string Id, string Email, bool Verified = true)
{
    internal string? ShortName;
    internal bool IsAdmin, Test, Fenced, UnknownDependencies;
    internal int Version;
    internal HashSet<string> Played = [];
}
internal sealed record World(string Id, string Name, string Owner);
internal sealed record Audit(DateTimeOffset At, string Actor, string Target, string Action, string? World, string Outcome);
internal sealed record Command(string Action, string? World = null, string? Ticket = null, string? Confirm = null);
internal sealed record Preview(string Actor, int GrantVersion, string Target, int Version, string Action, string? World, string? ETag,
    string Phrase, DateTimeOffset Until);
internal sealed record Progress(string Scene, int Facts, int Checkpoints, int Seen, int JournalEntries);

// One isolated process emulates a serializable writer boundary. No network storage,
// pool adapter, client-provided roles, or environment selector exists here.
internal sealed class DirectoryFixture : IPlayerNames
{
    internal readonly SemaphoreSlim Gate = new(1);
    internal readonly S3BlobStore Store = new(MemoryS3.Create(), "synthetic", null);
    internal readonly Dictionary<string, Account> Accounts = [];
    internal readonly List<World> Worlds = [];
    internal readonly List<Audit> Events = [];
    internal readonly HashSet<string> Tombstones = [];
    internal readonly Dictionary<string, string> Rooms = [];
    internal readonly HashSet<string> Revoked = [];
    internal readonly Dictionary<string, StoredBlob> Backups = [];
    internal bool IsolatedPool, FailProvider;
    // A timeout is ambiguous. Only an explicit fixture reconciliation for this exact
    // operation permits a fresh preview. There is no HTTP route for reconciliation.
    private readonly HashSet<Guid> reconciled = [];
    internal void ConfirmProviderStillPresent(Guid operation) => reconciled.Add(operation);

    private static string FenceKey(string subject) => "retired/fixture/" + Guid.ParseExact(subject, "D").ToString("N");
    internal static async Task<Guid?> Retirement(IBlobStore store, string subject)
    {
        var blob = await store.DownloadAsync(FenceKey(subject), default);
        return blob == null ? null : Guid.ParseExact(blob.Content.ToString(), "D");
    }

    internal async Task<bool> CanEnter(string subject) =>
        Active(subject) && await Retirement(Store, subject) == null;

    private readonly Dictionary<string, Preview> pending = [];
    private readonly Dictionary<string, string> reservations = [];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    internal static string PathFor(string subject, string world) => $"preferences/users/{subject}/world-memory/{world}.json";
    public Task<string?> ReservedNameAsync(string subject, CancellationToken ct) =>
        Task.FromResult(Accounts.GetValueOrDefault(subject)?.ShortName);
    internal bool Active(string id) => Accounts.TryGetValue(id, out var a) && !a.Fenced && !Tombstones.Contains(id);

    internal Account Register(string email)
    {
        if (Accounts.Values.Any(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Address already registered.");
        var user = new Account(Guid.NewGuid().ToString(), email);
        Accounts.Add(user.Id, user);
        return user;
    }

    // Fixture provisioning only, deliberately not exposed over HTTP.
    internal void Provision(string id, bool grant)
    {
        if (!Active(id) || !Accounts[id].Verified || Accounts[id].Test) throw new InvalidOperationException();
        Accounts[id].IsAdmin = grant;
        Accounts[id].Version++;
        Record("fixture-operator", id, new(grant ? "grant-admin" : "revoke-admin"), "ok");
    }

    internal void Record(string actor, string target, Command cmd, string outcome)
    {
        Events.RemoveAll(e => e.At < DateTimeOffset.UtcNow.AddDays(-30));
        Events.Add(new(DateTimeOffset.UtcNow, actor, target, cmd.Action, cmd.World, outcome));
    }

    internal IResult Choose(Account self, string name)
    {
        var key = PlayerNames.Normalize(name);
        if (key is null) return Results.BadRequest();
        if (self.ShortName != null || !reservations.TryAdd(key, self.Id)) return Results.Conflict();
        self.ShortName = name;
        self.Version++;
        return Results.NoContent();
    }

    internal static object Summary(Account a) => new
    {
        a.Id, a.Email, a.ShortName, admin = a.IsAdmin, test = a.Test, fenced = a.Fenced, a.Verified
    };
    private static Progress Describe(StoredBlob blob)
    {
        using var doc = JsonDocument.Parse(blob.Content.ToMemory());
        var m = WorldMemory.Read(doc.RootElement) ?? throw new InvalidDataException();
        return new(m.Place?.Scene ?? "Start", m.Facts.Count, m.Checkpoints?.Count ?? 0,
            m.StoryScreens?.Seen.Count ?? 0, m.Journal?.Entries.Count ?? 0);
    }

    private string? Block(Account user)
    {
        if (!IsolatedPool) return "Shared identity pool. Account removal is disabled.";
        if (user.UnknownDependencies || user.Played.Any(id => Worlds.All(w => w.Id != id)))
            return "Dependency inventory is incomplete.";
        if (Worlds.Any(w => w.Owner == user.Id)) return "Resolve owned worlds separately.";
        return null;
    }

    internal async Task<object> Detail(Account user)
    {
        var rows = new List<object>();
        foreach (var w in Worlds.Where(w => w.Owner == user.Id || user.Played.Contains(w.Id)))
        {
            var blob = await Store.DownloadAsync(PathFor(user.Id, w.Id), default);
            rows.Add(new { w.Id, w.Name, owned = w.Owner == user.Id, played = user.Played.Contains(w.Id),
                progress = blob == null ? null : Describe(blob) });
        }
        return new { user = Summary(user), worlds = rows, deleteBlock = Block(user) };
    }

    // Called under Gate for both preview and commit. Preview tokens are one-use,
    // scoped to actor, subject, action, revision, world and the exact memory ETag.
    internal async Task<IResult> Execute(Account actor, Account target, Command input)
    {
        if (input.Action is not ("reset" or "delete" or "mark" or "unmark")) return Results.BadRequest();
        if (input.Action == "reset" ? !Worlds.Any(w => w.Id == input.World) : input.World != null)
            return Results.BadRequest();
        IResult Deny(int status, string message)
        {
            Record(actor.Id, target.Id, input, $"denied-{status}");
            return Results.Json(new { message }, statusCode: status);
        }
        if (!actor.IsAdmin || !actor.Verified || !Active(actor.Id) || !target.Verified || target.IsAdmin || actor.Id == target.Id ||
            (target.Fenced && input.Action != "delete") || (input.Action != "mark" && !target.Test))
            return Deny(403, "Not eligible for this action.");
        if (input.Action == "delete" && Block(target) is { } block) return Deny(409, block);
        var retirement = await Retirement(Store, target.Id);
        if (retirement is Guid existing && (input.Action != "delete" || !reconciled.Contains(existing)))
            return Deny(409, "Reconcile the previous removal first.");
        if (input.Action == "mark" && target.Test) return Deny(409, "Already designated.");
        var path = input.World is null ? null : PathFor(target.Id, input.World);
        var blob = path is null ? null : await Store.DownloadAsync(path, default);
        if (path != null && (blob == null || !target.Played.Contains(input.World!)))
            return Deny(409, "No verified progress for this world.");
        var phrase = input.Action == "delete" ? $"DELETE {target.Id}" : input.Action.ToUpperInvariant();
        var now = DateTimeOffset.UtcNow;
        foreach (var key in pending.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) pending.Remove(key);
        if (input.Ticket is null)
        {
            var ticket = Guid.NewGuid().ToString("N");
            pending[ticket] = new(actor.Id, actor.Version, target.Id, target.Version, input.Action, input.World, blob?.Properties.ETag, phrase, now.AddMinutes(2));
            Record(actor.Id, target.Id, input, "preview");
            return Results.Ok(new { ticket, phrase, progress = blob == null ? null : Describe(blob),
                memoryRecords = target.Played.Count, rooms = Rooms.Count(p => p.Value == target.Id) });
        }
        if (!pending.Remove(input.Ticket, out var plan) || plan.Actor != actor.Id || plan.Target != target.Id ||
            plan.GrantVersion != actor.Version || plan.Version != target.Version || plan.Action != input.Action || plan.World != input.World ||
            plan.ETag != blob?.Properties.ETag || input.Confirm != plan.Phrase)
            return Deny(409, "Confirmation expired or data changed. Review again.");
        Record(actor.Id, target.Id, input, "started");
        try
        {
            switch (input.Action)
            {
                case "mark": case "unmark":
                    target.Test = input.Action == "mark";
                    break;
                case "reset":
                    Backups[path!] = blob!;
                    await PlayerMemoryEndpoints.ResetProgressAsync(Store, path!, plan.ETag!, default);
                    break;
                case "delete":
                    // Simulated revocation only. Establish the deny record before any side effect.
                    if (retirement is Guid prior) reconciled.Remove(prior);
                    else await Store.UploadAsync(FenceKey(target.Id), Guid.NewGuid().ToString("D"),
                        new BlobWriteOptions("text/plain", null, BlobWriteCondition.IfNotExists), default);
                    target.Version++; // Invalidate outstanding previews even if the provider fails.
                    target.Fenced = true;
                    Tombstones.Add(target.Id);
                    foreach (var room in Rooms.Where(x => x.Value == target.Id).Select(x => x.Key).ToArray()) Rooms.Remove(room);
                    if (FailProvider) throw new IOException();
                    Revoked.Add(target.Id);
                    foreach (var world in target.Played)
                    {
                        var key = PathFor(target.Id, world);
                        await Store.DeleteIfExistsAsync(key, default);
                        Backups.Remove(key);
                    }
                    if (target.ShortName != null) reservations.Remove(PlayerNames.Normalize(target.ShortName)!);
                    Accounts.Remove(target.Id);
                    break;
            }
            target.Version++;
            Record(actor.Id, target.Id, input, "ok");
            return Results.NoContent();
        }
        catch (BlobConditionFailedException) { return Deny(409, "Progress changed. Review again."); }
        catch (Exception)
        {
            Record(actor.Id, target.Id, input, "recovery-required");
            return Results.Json(new { message = "Recovery required. Refresh and review before retrying." }, statusCode: 503);
        }
    }
}
