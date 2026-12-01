using Ledger.Infrastructure;

namespace Ledger.Api.Audit;

/// <summary>The audit trail of one request: usually one row, since a correlation ID names one request.</summary>
public sealed record AuditTrailResponse(string CorrelationId, IReadOnlyList<AuditEntryResponse> Entries);

/// <summary>One audit row, as GET /audit returns it.</summary>
public sealed record AuditEntryResponse(
    long Id,
    DateTimeOffset OccurredAt,
    string? Actor,
    string Action,
    string Method,
    string Path,
    int StatusCode,
    AuditOutcome Outcome,
    string? ProblemCode,
    string? IdempotencyKey,
    string? RequestHash,
    long? TransactionId,
    long? AccountId,
    int DurationMs,
    string? Detail)
{
    public static AuditEntryResponse From(RecordedAuditEntry recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);

        var entry = recorded.Entry;
        return new AuditEntryResponse(
            recorded.Id,
            // Stored in UTC without a time zone, like Transactions.CreatedAt: say so in the JSON.
            new DateTimeOffset(DateTime.SpecifyKind(recorded.OccurredAtUtc, DateTimeKind.Utc)),
            entry.Actor,
            entry.Action,
            entry.Method,
            entry.Path,
            entry.StatusCode,
            entry.Outcome,
            entry.ProblemCode,
            entry.IdempotencyKey,
            // 64 hex characters, the way SHA-256 hashes are usually written.
            entry.RequestHash is null ? null : Convert.ToHexStringLower([.. entry.RequestHash]),
            entry.TransactionId,
            entry.AccountId,
            entry.DurationMs,
            entry.Detail);
    }
}