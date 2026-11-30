namespace Ledger.Infrastructure;

/// <summary>What the system decided about a request.</summary>
public enum AuditOutcome
{
    /// <summary>Done as asked: a 1xx, 2xx or 3xx answer.</summary>
    Accepted,

    /// <summary>A retry with an Idempotency-Key already used: answered with the original, nothing posted again.</summary>
    Replayed,

    /// <summary>Refused because of the request: a 4xx answer, such as 401, 404 or 422.</summary>
    Rejected,

    /// <summary>Our fault: a 5xx answer.</summary>
    Failed,
}

/// <summary>
/// One request, as the audit log records it: who asked, for what, and what the system decided. Only Actor and the
/// facts that apply to the request can be null; a GET has no Idempotency-Key, and an accepted request no problem code.
/// </summary>
public sealed record AuditEntry(
    string CorrelationId,
    string? Actor,
    string Action,
    string Method,
    string Path,
    int StatusCode,
    AuditOutcome Outcome,
    string? ProblemCode,
    string? IdempotencyKey,
    IReadOnlyList<byte>? RequestHash,
    long? TransactionId,
    long? AccountId,
    int DurationMs,
    string? Detail);

/// <summary>An audit entry as stored, with the Id and the time the database gave it.</summary>
public sealed record RecordedAuditEntry(long Id, DateTime OccurredAtUtc, AuditEntry Entry);
