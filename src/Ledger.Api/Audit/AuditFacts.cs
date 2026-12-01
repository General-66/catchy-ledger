using Microsoft.AspNetCore.Mvc;

namespace Ledger.Api.Audit;

/// <summary>
/// What a request's audit row needs that only the endpoint knows: which account or transaction it was about, its
/// Idempotency-Key and fingerprint, whether it was a replay, and why it was refused. AuditMiddleware gives every
/// request a fresh set, and the endpoints fill in what applies.
/// </summary>
public sealed class AuditFacts
{
    /// <summary>The account the request opened, changed or read.</summary>
    public long? AccountId { get; set; }

    /// <summary>The transaction the request posted, replayed or read.</summary>
    public long? TransactionId { get; set; }

    public string? IdempotencyKey { get; set; }

    /// <summary>The request's SHA-256 fingerprint, as IdempotentPosting worked it out.</summary>
    public IReadOnlyList<byte>? RequestHash { get; set; }

    /// <summary>True when a retry was answered with the original transaction.</summary>
    public bool Replayed { get; set; }

    /// <summary>The code of the error response, such as InsufficientFunds.</summary>
    public string? ProblemCode { get; private set; }

    /// <summary>The reason for the error, in words.</summary>
    public string? Detail { get; private set; }

    /// <summary>Notes an error response's code and reason. Program.cs calls this for every Problem Details response.</summary>
    public void RecordProblem(ProblemDetails problem)
    {
        ArgumentNullException.ThrowIfNull(problem);

        ProblemCode = problem.Extensions.TryGetValue("code", out var code) ? code as string : null;
        Detail = problem.Detail
            ?? (problem is HttpValidationProblemDetails { Errors.Count: > 0 } invalid
                ? "Invalid: " + string.Join(", ", invalid.Errors.Keys.Order(StringComparer.Ordinal))
                : problem.Title);
    }
}

public static class AuditHttpContextExtensions
{
    /// <summary>This request's audit facts. A request the audit log doesn't cover, such as /health, gets a throwaway set.</summary>
    public static AuditFacts Audit(this HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        return http.Features.Get<AuditFacts>() ?? new AuditFacts();
    }
}