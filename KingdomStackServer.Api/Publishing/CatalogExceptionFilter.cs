using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace KingdomStackServer.Api.Publishing;

/// <summary>
/// Maps catalog and fence outcomes from controller actions to their HTTP status instead of 500: a stale or fenced write
/// is 409, a refused source is 400, an over-limit write is 422 and an unknown or unavailable catalog outcome is 503.
/// These exceptions are only thrown when the isolated registry or catalog sources are composed, so ordinary requests
/// are unaffected.
/// </summary>
internal sealed class CatalogExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var (status, message) = context.Exception switch
        {
            PublicationConflict => (StatusCodes.Status409Conflict, "The stored object changed or writes are fenced. Reload and retry."),
            SourceRejected rejected => (StatusCodes.Status400BadRequest, rejected.Message),
            CatalogLimit limit => (StatusCodes.Status422UnprocessableEntity, limit.Message),
            CatalogAmbiguous or CatalogTransient => (StatusCodes.Status503ServiceUnavailable, "The catalog outcome is not known yet. Retry the same request."),
            _ => (0, null),
        };
        if (status == 0) return;
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = message }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
