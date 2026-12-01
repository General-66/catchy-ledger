using Ledger.Api.Authentication;
using Ledger.Api.Errors;
using Ledger.Api.Logging;
using Ledger.Infrastructure;

namespace Ledger.Api.Audit;

public static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/audit", GetAsync)
            .WithTags("Audit")
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetAuditTrail")
            .WithSummary("The audit trail of one request")
            .WithDescription("Every request leaves an audit row: who asked, for what, and what the API decided, whether it "
                + "was accepted or not. Look a request up by the X-Correlation-Id header its response carried.")
            .Produces<AuditTrailResponse>()
            .ProducesValidationProblem();

        return app;
    }

    private static async Task<IResult> GetAsync(string? correlationId, SqlAuditLog auditLog, CancellationToken cancellationToken)
    {
        if (!CorrelationIds.IsAcceptable(correlationId))
        {
            var errors = new ValidationErrors();
            errors.Add("correlationId",
                $"Required: the request's X-Correlation-Id, 1 to {CorrelationIds.MaxLength} letters, digits, hyphens, underscores or dots.");
            return Problems.Validation(errors);
        }

        // No rows isn't an error: an ID nobody used, or one from a request the audit log doesn't cover.
        var entries = await auditLog.FindByCorrelationIdAsync(correlationId, cancellationToken);
        return TypedResults.Ok(new AuditTrailResponse(correlationId, [.. entries.Select(AuditEntryResponse.From)]));
    }
}