using System.Text.Json;
using KingdomStackServer.Api.Storage;

namespace KingdomStackServer.Api.Admin;

// Private store, separate from user-controlled preferences. One conditional document
// is the serialization boundary for a small internal directory and its name index.
public sealed record Member(string Id, string Email, bool Verified, string? ShortName = null,
    bool Admin = false, bool Test = false, long Version = 0);
public sealed record DirectoryEvent(DateTimeOffset At, string Actor, string Target, string Action,
    string? World, string Outcome, Guid Operation);
public sealed record DirectoryState(string Realm, Guid Revision, Dictionary<string, Member> Members,
    List<DirectoryEvent> Events, Dictionary<string, Guid[]>? Sessions = null)
{
    // #195 pilot: a privileged proof only counts while its session is listed here. Sign-out, revoke and regrant
    // remove it, so a copied cookie stops working for Admin even though the ticket itself is still valid.
    public bool SessionActive(string subject, Guid session) =>
        session != Guid.Empty && Sessions?.GetValueOrDefault(subject)?.Contains(session) == true;
}

public sealed class AdminDirectory(IBlobStore store, string realm) : IPlayerNames
{
    private const string Key = "directory/v1.json";
    public string Realm { get; } = realm is "dev" or "fixture" ? realm : throw new ArgumentException("Unsupported realm.");

    private async Task<(DirectoryState State, string? ETag)> Load(CancellationToken ct)
    {
        var blob = await store.DownloadAsync(Key, ct);
        if (blob == null) return (new(Realm, Guid.Empty, [], [], []), null);
        var state = blob.Content.ToObjectFromJson<DirectoryState>() ?? throw new InvalidDataException();
        if (state.Realm != Realm || state.Revision == Guid.Empty || string.IsNullOrWhiteSpace(blob.Properties.ETag))
            throw new InvalidDataException("Directory binding mismatch.");
        return (state.Sessions == null ? state with { Sessions = [] } : state, blob.Properties.ETag);
    }

    public async Task<DirectoryState> Read(CancellationToken ct = default) => (await Load(ct)).State;
    public async Task<string?> ReservedNameAsync(string subject, CancellationToken ct) =>
        (await Read(ct)).Members.GetValueOrDefault(subject)?.ShortName;

    // Re-evaluate every predicate after a racing update. Never replay side effects here.
    private async Task<bool> Update(Func<DirectoryState, DirectoryEvent?> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var (state, tag) = await Load(ct);
            var audit = change(state);
            if (audit == null) return false;
            state.Events.RemoveAll(e => e.At < DateTimeOffset.UtcNow.AddDays(-30) && e.Outcome != "started");
            state.Events.Add(audit);
            var json = JsonSerializer.Serialize(state with { Revision = Guid.NewGuid() });
            try
            {
                await store.UploadAsync(Key, json, new BlobWriteOptions("application/json", null,
                    tag == null ? BlobWriteCondition.IfNotExists : BlobWriteCondition.IfMatch, tag), ct);
                return true;
            }
            catch (BlobConditionFailedException) { }
        }
        throw new IOException("Directory busy. Retry after a fresh read.");
    }

    // Trusted identity import only. No public account creation or role-grant endpoint.
    public Task<bool> Register(string subject, string email, bool verified, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(subject, "D", out var id) || subject != id.ToString("D") || string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Invalid identity record.");
        return Update(s => s.Members.TryAdd(subject, new(subject, email, verified))
            ? new(DateTimeOffset.UtcNow, "identity", subject, "register", null, "ok", Guid.NewGuid()) : null, ct);
    }

    public Task<bool> Provision(string ownerId, string expectedRealm, string subject, long expectedVersion,
        bool grant, CancellationToken ct = default) => Update(s =>
    {
        if (string.IsNullOrWhiteSpace(ownerId) || expectedRealm != Realm || ownerId == subject ||
            !s.Members.TryGetValue(subject, out var m) || m.Version != expectedVersion ||
            m.Admin == grant || (grant && (!m.Verified || m.Test))) return null;
        s.Members[subject] = m with { Admin = grant, Version = m.Version + 1 };
        s.Sessions?.Remove(subject);
        return new(DateTimeOffset.UtcNow, ownerId, subject, grant ? "grant" : "revoke", null, "ok", Guid.NewGuid());
    }, ct);

    public Task<bool> Choose(string subject, string name, CancellationToken ct = default) => Update(s =>
    {
        var normalized = PlayerNames.Normalize(name);
        if (normalized == null || !s.Members.TryGetValue(subject, out var m) || m.ShortName != null ||
            s.Members.Values.Any(a => PlayerNames.Normalize(a.ShortName) == normalized)) return null;
        s.Members[subject] = m with { ShortName = name, Version = m.Version + 1 };
        return new(DateTimeOffset.UtcNow, subject, subject, "choose-name", null, "ok", Guid.NewGuid());
    }, ct);

    internal Task<bool> Denied(string actor, string target, string reason, CancellationToken ct) =>
        Update(s => s.Members.ContainsKey(actor) && s.Members.ContainsKey(target)
            ? new(DateTimeOffset.UtcNow, actor, target, reason, null, "denied", Guid.NewGuid()) : null, ct);

    internal Task<bool> Admit(Member actor, AdminSession proof, Member target, string action, string? world, Guid operation,
        CancellationToken ct) => Update(s =>
    {
        if (!actor.Admin || !actor.Verified || !proof.ValidFor(Realm, actor) || target.Admin || actor.Id == target.Id ||
            s.Members.GetValueOrDefault(actor.Id) != actor || s.Members.GetValueOrDefault(target.Id) != target ||
            action is not ("mark" or "unmark" or "reset") || (action == "mark" ? target.Test : !target.Test) ||
            s.Events.Any(e => e.Outcome == "started" && e.Target == target.Id) ||
            (action == "reset") != (world != null)) return null;
        s.Members[target.Id] = target with { Test = action != "unmark", Version = target.Version + 1 };
        return new(DateTimeOffset.UtcNow, actor.Id, target.Id, action, world,
            action == "reset" ? "started" : "ok", operation);
    }, ct);

    // Called only by the trusted server-side step-up verifier, after it has verified the operator's second factor
    // for this exact login. At most eight concurrent sessions per operator; the oldest is dropped.
    public Task<bool> StartSession(AdminSession proof, CancellationToken ct = default) => Update(s =>
    {
        if (!s.Members.TryGetValue(proof.Subject, out var m) || !m.Admin || !m.Verified || !proof.ValidFor(Realm, m))
            return null;
        var current = s.Sessions!.GetValueOrDefault(proof.Subject) ?? [];
        if (current.Contains(proof.Session)) return null;
        s.Sessions![proof.Subject] = [.. current.TakeLast(7), proof.Session];
        return new(DateTimeOffset.UtcNow, proof.Subject, proof.Subject, "session-start", null, "ok", proof.Session);
    }, ct);

    public Task<bool> EndSession(string subject, Guid session, CancellationToken ct = default) => Update(s =>
    {
        var current = s.Sessions?.GetValueOrDefault(subject);
        if (current == null || !current.Contains(session)) return null;
        s.Sessions![subject] = current.Where(x => x != session).ToArray();
        return new(DateTimeOffset.UtcNow, subject, subject, "session-end", null, "ok", session);
    }, ct);

    internal async Task Backup(Guid operation, byte[] protectedMemory, CancellationToken ct)
    {
        await store.UploadAsync($"recovery/{operation:N}", protectedMemory,
            new BlobWriteOptions("application/octet-stream", null, BlobWriteCondition.IfNotExists), ct);
    }

    internal Task<bool> Finish(Guid operation, string outcome, CancellationToken ct) => Update(s =>
    {
        var entry = s.Events.SingleOrDefault(e => e.Operation == operation && e.Outcome == "started");
        if (entry == null) return null;
        s.Events.Remove(entry);
        return entry with { Outcome = outcome };
    }, ct);
}
