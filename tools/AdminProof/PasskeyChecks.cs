using KingdomStackServer.Api.Admin;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AdminProof;

// #195 operator passkey step-up (Specter), with the dev realm's issuer, client, RP ID and origin, synthetic signed
// cookies, a software authenticator and fake private storage. Fido2NetLib verifies every attestation and assertion.
internal static class PasskeyChecks
{
    private const string Origin = AdminComposition.DevOrigin;
    private static readonly string RpId = new Uri(Origin).Host;

    // A browser session: one cookie, replaced when the server rotates it.
    private sealed class Browser(HttpClient http, string cookie)
    {
        public string Cookie { get; private set; } = cookie;
        public async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Cookie", "fixture_session=" + Cookie);
            request.Headers.Add("Origin", Origin);
            if (body != null) request.Content = JsonContent.Create(body);
            var response = await http.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var value in set)
                    if (value.StartsWith("fixture_session=", StringComparison.Ordinal) && value.Split(';')[0]["fixture_session=".Length..] is { Length: > 0 } next)
                        Cookie = next;
            return response;
        }
        public Task<HttpResponseMessage> Get(string path) => Send(HttpMethod.Get, path);
        public Task<HttpResponseMessage> Post(string path, object body) => Send(HttpMethod.Post, path, body);
        public async Task<JsonElement> Options(string purpose)
        {
            var r = await Post("/api/admin/passkey/options", new { purpose });
            if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"options {purpose}: {(int)r.StatusCode}");
            return await r.Content.ReadFromJsonAsync<JsonElement>();
        }
        public Task<HttpResponseMessage> Verify(string purpose, JsonObject response) =>
            Post("/api/admin/passkey/verify", new JsonObject { ["purpose"] = purpose, ["response"] = response.DeepClone() });
    }

    internal static async Task Run(Account admin, Account guest, Func<Account?, HttpClient> client, AdminDirectory members,
        Func<Account, string, string> cookie)
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"ok {++count} {label}");
        }
        static int Code(HttpResponseMessage r) => (int)r.StatusCode;
        var http = client(null);
        Browser As(Account a, string scenario) => new(http, cookie(a, scenario));
        long Version() => members.Read().GetAwaiter().GetResult().Members[admin.Id].Version;
        const string users = "/api/admin/users";

        var player = As(guest, "login-only");
        Check(Code(await player.Get("/api/admin/session")) == 403 && Code(await player.Post("/api/admin/passkey/options", new { purpose = "enroll" })) == 403 &&
            Code(await player.Post("/api/admin/passkey/options", new { purpose = "step-up" })) == 403, "a player is never offered a passkey (403 on every step-up route)");
        Check(Code(await As(admin, "stale-login").Post("/api/admin/passkey/options", new { purpose = "step-up" })) == 401 &&
            Code(await As(admin, "no-login").Post("/api/admin/passkey/options", new { purpose = "enroll" })) == 401,
            "an operator whose sign-in is older than 15 minutes (or unmarked) must sign in again");
        var op = As(admin, "login-only");
        Check(Code(await op.Post("/api/admin/passkey/options", new { purpose = "enroll" })) == 403 &&
            Code(await op.Post("/api/admin/passkey/options", new { purpose = "step-up" })) == 403 && Code(await op.Get(users)) == 403,
            "no public bootstrap: without an owner-issued enrollment there is nothing to enroll, verify or open");
        Check(!await members.IssueEnrollment("owner", "dev", admin.Id, Version() + 1, false) &&
            !await members.IssueEnrollment("owner", "prod", admin.Id, Version(), false) &&
            !await members.IssueEnrollment("owner", "dev", guest.Id, 0, false) &&
            await members.IssueEnrollment("owner", "dev", admin.Id, Version(), false),
            "owner enrollment needs the exact realm, the current grant version and an Admin target");
        var session = await (await op.Get("/api/admin/session")).Content.ReadFromJsonAsync<JsonElement>();
        Check(session.GetProperty("enrollmentOpen").GetBoolean() && !session.GetProperty("verified").GetBoolean(), "the operator sees an open enrollment");

        var phone = new SoftAuthenticator();
        var created = phone.Create(await op.Options("enroll"), "https://foreign.invalid");
        Check(Code(await op.Verify("enroll", created)) == 403, "enrollment from another origin is rejected");
        Check(Code(await op.Verify("enroll", phone.Create(await op.Options("enroll"), Origin, userVerified: false))) == 403,
            "enrollment without user verification is rejected");
        var good = phone.Create(await op.Options("enroll"), Origin);
        Check(Code(await op.Verify("enroll", good)) == 204, "a real passkey is enrolled (Fido2NetLib: none attestation, P-256, UV)");
        Check(Code(await op.Verify("enroll", good)) == 409, "the enrollment challenge is one use");
        Check(Code(await op.Post("/api/admin/passkey/options", new { purpose = "enroll" })) == 403 && Code(await op.Get(users)) == 403,
            "the owner's enrollment is consumed, and enrolling alone does not open Admin");

        var assertion = phone.Get(await op.Options("step-up"), Origin, RpId);
        var before = op.Cookie;
        Check(Code(await op.Verify("step-up", assertion)) == 204 && op.Cookie != before, "step-up verifies the passkey and rotates the cookie");
        var list = await op.Get(users);
        Check(Code(list) == 200 && (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("readOnly").GetBoolean(),
            "the rotated cookie opens the read-only pilot");
        var stale = new Browser(http, before);
        var staleResponse = await stale.Get(users);
        Check(Code(staleResponse) == 403 && (await staleResponse.Content.ReadAsStringAsync()).Contains("stepUp"),
            "the pre-step-up cookie still needs step-up");
        Check(Code(await op.Verify("step-up", assertion)) == 409, "a step-up challenge is one use (replay refused)");

        foreach (var (label, make) in new (string, Func<JsonElement, JsonObject>)[]
        {
            ("without user verification", o => phone.Get(o, Origin, RpId, userVerified: false)),
            ("for another RP ID", o => phone.Get(o, Origin, "kingdomstack.org")),
            ("from another origin", o => phone.Get(o, "https://kingdomstack.org", RpId)),
            ("with another user handle", o => phone.Get(o, Origin, RpId, userHandle: new byte[16])),
            ("from an unenrolled authenticator", o => new SoftAuthenticator().Get(o, Origin, RpId)),
            ("with a counter that didn't increase (a cloned key)", o => { phone.Counter = 0; return phone.Get(o, Origin, RpId); }),
        })
        {
            var b = As(admin, "login-only");
            Check(Code(await b.Verify("step-up", make(await b.Options("step-up")))) == 403 && Code(await b.Get(users)) == 403, "step-up refused " + label);
        }
        phone.Counter += 5;
        var first = As(admin, "login-only");
        var second = As(admin, "login-only");
        var crossed = phone.Get(await first.Options("step-up"), Origin, RpId);
        Check(Code(await second.Verify("step-up", crossed)) == 409 && Code(await second.Get(users)) == 403,
            "a challenge issued to one login can't be used by another login of the same operator");
        var racer = As(admin, "login-only");
        var raced = phone.Get(await racer.Options("step-up"), Origin, RpId);
        var results = await Task.WhenAll(racer.Verify("step-up", raced), new Browser(http, racer.Cookie).Verify("step-up", raced));
        Check(results.Count(r => Code(r) == 204) == 1, "two concurrent verifications of one assertion: exactly one succeeds");

        var copy = new Browser(http, op.Cookie);
        Check(Code(await copy.Get(users)) == 200, "a copy of the verified cookie works until sign-out");
        await op.Get("/api/auth/logout");
        Check(Code(await copy.Get(users)) == 403, "after sign-out the copied cookie needs step-up again");

        // Recovery: a second passkey from a verified session, then the owner replacing everything after a lost device.
        var laptop = new SoftAuthenticator();
        var recovering = As(admin, "login-only");
        Check(Code(await recovering.Verify("step-up", phone.Get(await recovering.Options("step-up"), Origin, RpId))) == 204 &&
            Code(await recovering.Verify("enroll", laptop.Create(await recovering.Options("enroll"), Origin))) == 204,
            "a verified operator can add a second passkey for recovery (no owner needed)");
        var other = As(admin, "login-only");
        Check(Code(await other.Verify("step-up", laptop.Get(await other.Options("step-up"), Origin, RpId))) == 204, "the second passkey verifies");
        Check(await members.IssueEnrollment("owner", "dev", admin.Id, Version(), replaceExisting: true) &&
            Code(await other.Get(users)) == 403 && Code(await recovering.Get(users)) == 403, "lost device: the owner's replacement ends every operator session");
        var lost = As(admin, "login-only");
        Check(Code(await lost.Post("/api/admin/passkey/options", new { purpose = "step-up" })) == 403 && Code(await lost.Get(users)) == 403,
            "the replaced passkeys are gone: nothing to verify until re-enrollment");
        var fresh = new SoftAuthenticator();
        var renewed = As(admin, "login-only");
        Check(Code(await renewed.Verify("enroll", fresh.Create(await renewed.Options("enroll"), Origin))) == 204 &&
            Code(await renewed.Verify("step-up", fresh.Get(await renewed.Options("step-up"), Origin, RpId))) == 204 &&
            Code(await renewed.Get(users)) == 200, "owner-verified re-enrollment restores access with the new passkey");

        Check(await members.Provision("owner", "dev", admin.Id, Version(), false) && Code(await renewed.Get(users)) == 403 &&
            Code(await renewed.Get("/api/admin/session")) == 403, "revoking the grant ends the session and closes step-up");
        var events = (await members.Read()).Events;
        Check(events.Any(e => e.Action == "step-up" && e.Outcome == "ok") && events.Any(e => e.Action.StartsWith("passkey-") && e.Outcome == "denied") &&
            events.Any(e => e.Action == "enrollment-replace") && !JsonSerializer.Serialize(events).Contains('@'),
            "step-ups, refusals and owner enrollments are audited, with no email");
    }
}
