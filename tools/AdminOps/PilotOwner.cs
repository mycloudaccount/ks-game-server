using KingdomStackServer.Api.Admin;

internal static class PilotOwner
{
    internal static async Task<bool> Apply(AdminDirectory directory, string actor, string subject,
        long version, string action)
    {
        if (directory.Realm != "dev" || !Guid.TryParseExact(subject, "D", out var id) ||
            id.ToString("D") != subject || actor == subject || string.IsNullOrWhiteSpace(actor)) return false;
        var state = await directory.Read();
        if (!state.Members.TryGetValue(subject, out var m) || m.Version != version ||
            (action != "revoke" && (!m.Verified || m.Test))) return false;
        // A reviewed regrant keeps the original passkey. Never open replacement enrollment.
        bool Ready(DirectoryState snapshot, Member member) => member.Admin && member.Verified && !member.Test &&
            member.Version == version && (snapshot.EnrollmentOpen(member) ||
                (version >= 3 && snapshot.Passkeys?.GetValueOrDefault(subject)?.Length == 1 &&
                 !snapshot.Enrollments!.ContainsKey(subject)));
        var ok = action switch
        {
            "provision" => await directory.Provision(actor, "dev", subject, version, true),
            "revoke" => await directory.Provision(actor, "dev", subject, version, false),
            "enroll" when m.Admin && !state.EnrollmentOpen(m) &&
                state.Passkeys?.GetValueOrDefault(subject)?.Length is null or 0 =>
                await directory.IssueEnrollment(actor, "dev", subject, version, false),
            "activate" => Ready(state, m),
            _ => false
        };
        if (!ok) return false;
        state = await directory.Read();
        var current = state.Members[subject];
        return action switch
        {
            "provision" => current.Admin && current.Version == version + 1,
            "activate" => Ready(state, current),
            "revoke" => !current.Admin && current.Version == version + 1 &&
                !state.Sessions!.ContainsKey(subject) && !state.Enrollments!.ContainsKey(subject),
            _ => current.Admin && current.Version == version && state.EnrollmentOpen(current)
        };
    }
}
