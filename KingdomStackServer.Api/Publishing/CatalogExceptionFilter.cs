using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace KingdomStackServer.Api.Publishing;

/// <summary>
/// Maps catalog and fence outcomes from controller actions to their HTTP status instead of 500, with a machine-readable
/// outcome in the problem body ("outcome") and the X-Ks-Outcome header: stale, retry and fenced writes answer 409, a reused
/// idempotency key 422, a refused source 400, an over-limit write 422 and an unknown or unavailable catalog outcome 503.
/// These exceptions are only thrown when the isolated registry or catalog sources are composed, so ordinary requests
/// are unaffected.
/// </summary>
internal sealed class CatalogExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var (status, outcome, message) = context.Exception switch
        {
            CatalogRefused { Outcome: CatalogOutcomes.KeyReused } refused => (StatusCodes.Status422UnprocessableEntity, refused.Outcome, refused.Message),
            CatalogRefused { Outcome: CatalogOutcomes.RevisionRequired } refused => (StatusCodes.Status428PreconditionRequired, refused.Outcome, refused.Message),
            CatalogRefused { Outcome: CatalogOutcomes.SourceMissing } refused => (StatusCodes.Status404NotFound, refused.Outcome, refused.Message),
            CatalogRefused refused => (StatusCodes.Status409Conflict, refused.Outcome, refused.Message),
            // RequireLegacyWriter: a legacy writer while the isolated registry is injected.
            PublicationConflict => (StatusCodes.Status409Conflict, CatalogOutcomes.Fenced, "Writes to this store are fenced. Refresh and retry later."),
            SourceRejected rejected => (StatusCodes.Status400BadRequest, null, rejected.Message),
            CatalogLimit limit => (StatusCodes.Status422UnprocessableEntity, null, limit.Message),
            CatalogAmbiguous => (StatusCodes.Status503ServiceUnavailable, CatalogOutcomes.Unknown, "The outcome is not known yet. Resend the same request with the same Idempotency-Key."),
            CatalogTransient => (StatusCodes.Status503ServiceUnavailable, CatalogOutcomes.Retry, "The catalog was unavailable and nothing was committed. Retry the same request."),
            _ => (0, null, null),
        };
        if (status == 0) return;
        var response = context.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        var problem = new ProblemDetails { Status = status, Title = message };
        if (outcome != null)
        {
            response.Headers[CatalogOutcomes.Header] = outcome;
            problem.Extensions["outcome"] = outcome;
        }
        context.Result = new ObjectResult(problem) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
