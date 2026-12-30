using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.Authentication;
using Base64Url = KingdomStackServer.Api.Admin.B64;

namespace KingdomStackServer.Api.Admin;

/// <summary>
/// #195 operator step-up: a server-verified passkey (WebAuthn, Fido2NetLib). Only operators (a current, verified Admin
/// grant) ever see it; ordinary players are never asked. Every challenge is one-use, expires after two minutes and is
/// bound to the realm's RP ID and origin, the immutable subject, the current login (a fresh one, at most 15 minutes old)
/// and the current grant version. User verification is required. A verified assertion starts a server-side session and
/// re-issues the cookie with the stamped proof. Enrollment needs an owner-issued, expiring enrollment (no public
/// bootstrap, no email or SMS fallback) or, to add a second passkey for recovery, an already verified session.
/// </summary>
public sealed class PasskeyStepUp : IAdminStepUp
{
    public static readonly TimeSpan FreshLogin = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ChallengeLife = TimeSpan.FromMinutes(2);
    public const int MaxPasskeys = 5;

    public sealed record OptionsRequest(string Purpose);

    private static (string RpId, string Origin) Party(AdminDirectory directory, HttpContext c) => directory.Realm switch
    {
        "dev" => (new Uri(AdminComposition.DevOrigin).Host, AdminComposition.DevOrigin),
        "fixture" => ("localhost", "http://" + c.Request.Host),
        _ => throw new InvalidOperationException("Unsupported realm."),
    };

    private static Fido2 Fido(AdminDirectory directory, HttpContext c)
    {
        var (rpId, origin) = Party(directory, c);
        return new Fido2(new Fido2Configuration
        {
            ServerDomain = rpId,
            ServerName = "KS Admin",
            Origins = new HashSet<string> { origin },
            TimestampDriftTolerance = 300000,
        }, null!);
    }

    // The WebAuthn user handle: stable per realm and subject, and reveals neither.
    internal static byte[] Handle(string realm, string subject) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("ks-admin-user|" + realm + "|" + subject))[..16];

    public void Map(IEndpointRouteBuilder app, AdminDirectory directory)
    {
        // Operator gate without a step-up proof: signed in, exact realm claims, same-origin JSON for POST, and a
        // current verified Admin grant. Players get 403 and never a passkey prompt.
        async ValueTask<object?> Operator(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
        {
            var c = call.HttpContext;
            c.Response.Headers.CacheControl = "private, no-store";
            if (c.User.Identity?.IsAuthenticated != true || c.User.FindFirst("sub")?.Value is not string id)
                return Results.Unauthorized();
            if (!AdminSession.Bound(c.User, directory.Realm, id)) return Results.Unauthorized();
            var (_, origin) = Party(directory, c);
            if (!HttpMethods.IsGet(c.Request.Method) && (!c.Request.HasJsonContentType()
                || c.Request.Headers["X-KS-Action"] != "1" || c.Request.Headers.Origin != origin))
                return Results.StatusCode(403);
            var state = await directory.Read(c.RequestAborted);
            if (!state.Members.TryGetValue(id, out var actor) || !actor.Admin || !actor.Verified) return Results.StatusCode(403);
            c.Items[typeof(Member)] = actor;
            c.Items[typeof(DirectoryState)] = state;
            return await next(call);
        }
        var group = app.MapGroup("/api/admin").AddEndpointFilter(Operator);

        group.MapGet("/session", async (HttpContext c) =>
        {
            var actor = (Member)c.Items[typeof(Member)]!;
            var state = (DirectoryState)c.Items[typeof(DirectoryState)]!;
            var ticket = await c.AuthenticateAsync();
            var proof = AdminSession.Read(ticket.Properties, directory.Realm, actor);
            var verified = proof != null && state.SessionActive(actor.Id, proof.Session)
                && proof.Login == AdminLogin.Read(ticket.Properties).Id;
            return Results.Ok(new
            {
                operatorAccess = true,
                verified,
                freshLogin = AdminLogin.Fresh(ticket.Properties, FreshLogin),
                passkeys = state.Passkeys!.GetValueOrDefault(actor.Id)?.Length ?? 0,
                enrollmentOpen = state.EnrollmentOpen(actor),
            });
        });

        group.MapPost("/passkey/options", async (HttpContext c, OptionsRequest input, CancellationToken ct) =>
        {
            var actor = (Member)c.Items[typeof(Member)]!;
            var state = (DirectoryState)c.Items[typeof(DirectoryState)]!;
            var ticket = await c.AuthenticateAsync();
            var login = AdminLogin.Read(ticket.Properties).Id;
            if (login == null || !AdminLogin.Fresh(ticket.Properties, FreshLogin))
                return Results.Json(new { reauthenticate = true, message = "Sign in again to verify." }, statusCode: 401);
            var fido = Fido(directory, c);
            var existing = (state.Passkeys!.GetValueOrDefault(actor.Id) ?? [])
                .Select(k => new PublicKeyCredentialDescriptor(Base64Url.Decode(k.Id))).ToArray();
            string options;
            if (input.Purpose == "step-up")
            {
                if (existing.Length == 0) return Results.Json(new { message = "No passkey is enrolled." }, statusCode: 403);
                options = fido.GetAssertionOptions(new GetAssertionOptionsParams
                {
                    AllowedCredentials = existing,
                    UserVerification = UserVerificationRequirement.Required,
                }).ToJson();
            }
            else if (input.Purpose == "enroll")
            {
                var proof = AdminSession.Read(ticket.Properties, directory.Realm, actor);
                var verified = proof != null && state.SessionActive(actor.Id, proof.Session) && proof.Login == login;
                if (!state.EnrollmentOpen(actor) && !verified)
                    return Results.Json(new { message = "Passkey enrollment needs an owner-issued enrollment." }, statusCode: 403);
                if (existing.Length >= MaxPasskeys) return Results.Json(new { message = "Too many passkeys." }, statusCode: 403);
                options = fido.RequestNewCredential(new RequestNewCredentialParams
                {
                    User = new Fido2User { Id = Handle(directory.Realm, actor.Id), Name = "KS Admin operator", DisplayName = "KS Admin operator" },
                    ExcludeCredentials = existing,
                    AuthenticatorSelection = new AuthenticatorSelection
                    {
                        UserVerification = UserVerificationRequirement.Required,
                        ResidentKey = ResidentKeyRequirement.Preferred,
                    },
                    AttestationPreference = AttestationConveyancePreference.None,
                }).ToJson();
            }
            else return Results.BadRequest();
            var challenge = new PendingChallenge(Guid.NewGuid(), input.Purpose, options, login, actor.Version,
                DateTimeOffset.UtcNow.Add(ChallengeLife));
            if (!await directory.StoreChallenge(actor.Id, challenge, ct)) return Results.StatusCode(403);
            return Results.Text(options, "application/json");
        });

        group.MapPost("/passkey/verify", async (HttpContext c, JsonElement body, CancellationToken ct) =>
        {
            var actor = (Member)c.Items[typeof(Member)]!;
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("purpose", out var purposeValue)
                || !body.TryGetProperty("response", out var response)) return Results.BadRequest();
            var purpose = purposeValue.GetString();
            var ticket = await c.AuthenticateAsync();
            var login = AdminLogin.Read(ticket.Properties).Id;
            // One use: the challenge is removed before it is checked, whatever the outcome.
            var pending = await directory.TakeChallenge(actor.Id, ct);
            if (pending == null || pending.Purpose != purpose || pending.Login != login || login == null ||
                pending.Grant != actor.Version || pending.Expires <= DateTimeOffset.UtcNow ||
                !AdminLogin.Fresh(ticket.Properties, FreshLogin))
            {
                await directory.Denied(actor.Id, actor.Id, "passkey-challenge", ct);
                return Results.Conflict(new { message = "The verification expired. Try again." });
            }
            var fido = Fido(directory, c);
            try
            {
                if (purpose == "enroll")
                {
                    var raw = response.Deserialize<AuthenticatorAttestationRawResponse>()!;
                    var result = await fido.MakeNewCredentialAsync(new MakeNewCredentialParams
                    {
                        AttestationResponse = raw,
                        OriginalOptions = CredentialCreateOptions.FromJson(pending.Options),
                        IsCredentialIdUniqueToUserCallback = async (args, token) =>
                            !(await directory.Read(token)).Passkeys!.Values.SelectMany(k => k).Any(k => k.Id == Base64Url.Encode(args.CredentialId)),
                    }, ct);
                    var state = await directory.Read(ct);
                    var proof = AdminSession.Read(ticket.Properties, directory.Realm, actor);
                    var viaSession = proof != null && state.SessionActive(actor.Id, proof.Session) && proof.Login == login;
                    if (!await directory.AddPasskey(actor, new PasskeyCredential(Base64Url.Encode(result.Id), result.PublicKey,
                            result.SignCount, DateTimeOffset.UtcNow), viaSession, ct))
                        return Results.Conflict(new { message = "The enrollment changed. Ask the owner again." });
                    return Results.NoContent();
                }
                if (purpose != "step-up") return Results.BadRequest();
                var assertion = response.Deserialize<AuthenticatorAssertionRawResponse>()!;
                var keys = (await directory.Read(ct)).Passkeys!.GetValueOrDefault(actor.Id) ?? [];
                var key = keys.SingleOrDefault(k => k.Id == assertion.Id);
                if (key == null)
                {
                    await directory.Denied(actor.Id, actor.Id, "passkey-unknown", ct);
                    return Results.StatusCode(403);
                }
                var verified = await fido.MakeAssertionAsync(new MakeAssertionParams
                {
                    AssertionResponse = assertion,
                    OriginalOptions = AssertionOptions.FromJson(pending.Options),
                    StoredPublicKey = key.PublicKey,
                    StoredSignatureCounter = key.SignCount,
                    IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(
                        args.UserHandle.AsSpan().SequenceEqual(Handle(directory.Realm, actor.Id)) &&
                        Base64Url.Encode(args.CredentialId) == key.Id),
                }, ct);
                var session = new AdminSession(directory.Realm, actor.Id, actor.Version, Guid.NewGuid(), DateTimeOffset.UtcNow, login);
                if (!await directory.CompleteStepUp(session, key.Id, key.SignCount, verified.SignCount, ct))
                {
                    await directory.Denied(actor.Id, actor.Id, "passkey-counter", ct);
                    return Results.StatusCode(403);
                }
                // Rotate the cookie: same principal, same login, now carrying the stamped proof.
                session.Stamp(ticket.Properties!);
                await c.SignInAsync(ticket.Principal!, ticket.Properties);
                return Results.NoContent();
            }
            catch (Fido2VerificationException)
            {
                await directory.Denied(actor.Id, actor.Id, "passkey-" + purpose, ct);
                return Results.StatusCode(403);
            }
        });
    }
}

internal static class B64
{
    public static string Encode(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    public static byte[] Decode(string text) => System.Buffers.Text.Base64Url.DecodeFromChars(text);
}
