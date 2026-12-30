using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace KingdomStackServer.Api.Admin;

// #195 pilot: signing out ends the operator's server-side Admin session, so a copy of the cookie taken earlier no
// longer opens Admin. Ordinary play with a copied cookie is unchanged (that needs provider-side revocation, out of
// scope). With no Admin directory registered (every deployment today) this does nothing.
public static class AdminSignOut
{
    public static async Task Handle(CookieSigningOutContext context)
    {
        var directory = context.HttpContext.RequestServices.GetService<AdminDirectory>();
        if (directory == null) return;
        var ticket = await context.HttpContext.AuthenticateAsync(context.Scheme.Name);
        var subject = ticket.Principal?.FindFirst("sub")?.Value;
        if (AdminSession.Peek(ticket.Properties) is { } proof && proof.Subject == subject)
            await directory.EndSession(proof.Subject, proof.Session, CancellationToken.None);
    }
}
