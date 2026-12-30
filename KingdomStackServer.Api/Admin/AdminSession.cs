using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;

namespace KingdomStackServer.Api.Admin;

// Only a trusted server-side step-up verifier may stamp protected ticket properties.
// The ordinary OIDC login never stamps them. No browser endpoint issues this proof.
public sealed record AdminSession(string Realm, string Subject, long Grant, Guid Session, DateTimeOffset VerifiedAt)
{
    private const string Property = "ks.admin.step-up.v1";

    public void Stamp(AuthenticationProperties properties) => properties.Items[Property] = JsonSerializer.Serialize(this);

    internal static AdminSession? Read(AuthenticationProperties? properties, string realm, Member actor)
    {
        if (properties == null || !properties.Items.TryGetValue(Property, out var value) || value == null) return null;
        AdminSession? proof;
        try { proof = JsonSerializer.Deserialize<AdminSession>(value); }
        catch (JsonException) { return null; }
        return proof != null && proof.ValidFor(realm, actor) ? proof : null;
    }

    // Sign-out only: which operator session the ticket names, so it can be ended. Never authorizes anything.
    internal static AdminSession? Peek(AuthenticationProperties? properties)
    {
        if (properties == null || !properties.Items.TryGetValue(Property, out var value) || value == null) return null;
        try { return JsonSerializer.Deserialize<AdminSession>(value); }
        catch (JsonException) { return null; }
    }

    internal bool ValidFor(string realm, Member actor)
    {
        var now = DateTimeOffset.UtcNow;
        return Realm == realm && Subject == actor.Id && Grant == actor.Version &&
            Session != Guid.Empty && VerifiedAt <= now && VerifiedAt > now.AddMinutes(-10);
    }

    internal static bool Bound(ClaimsPrincipal user, string realm, string subject)
    {
        bool Exact(string key, string value) => user.FindAll(key).Select(c => c.Value).SequenceEqual([value]);
        return Exact("sub", subject) && Exact("token_use", "id") && realm switch
        {
            "fixture" => Exact("iss", "https://fixture.invalid") && Exact("aud", "fixture-client"),
            "dev" => Exact("iss", "https://cognito-idp.us-east-1.amazonaws.com/us-east-1_1mHZH5Kn6")
                && Exact("aud", "4v0ndv46h41s4gojcbfou39njl"),
            _ => false
        };
    }
}
