using System.Diagnostics;
using Ledger.Api.Logging;
using Ledger.Infrastructure;

namespace Ledger.Api.Audit;

/// <summary>
/// Writes one audit row for every request: accepted, replayed, rejected or failed. It sits outside the exception
/// handler in the pipeline, so it sees the answer the caller really got. The row is written just before the answer
/// starts, so no caller ever holds a response the audit log doesn't know about yet.
/// </summary>
public sealed class AuditMiddleware(RequestDelegate next, SqlAuditLog auditLog, ILogger<AuditMiddleware> logger)
{
    /// <summary>What the audit log leaves out: Azure's health probe and the API docs, which change nothing and name no one.</summary>
    private static readonly PathString[] NotAudited = ["/health", "/openapi", "/scalar"];

    public async Task InvokeAsync(HttpContext http)
    {
        if (Array.Exists(NotAudited, path => http.Request.Path.StartsWithSegments(path)))
        {
            await next(http);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var facts = new AuditFacts();
        http.Features.Set(facts);

        // Routing has already chosen the endpoint, so read its name now: the exception handler clears it later.
        var action = http.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? "Unmatched";

        // Either path below may get here first; this makes sure only one of them writes.
        var written = 0;
        async Task WriteOnceAsync(bool failed)
        {
            if (Interlocked.Exchange(ref written, 1) == 1)
            {
                return;
            }

            var entry = Describe(http, action, facts, failed, Stopwatch.GetElapsedTime(started));
            try
            {
                // CancellationToken.None: a caller that hangs up still gets its audit row.
                await auditLog.WriteAsync(entry, CancellationToken.None);
            }
            catch (Exception error)
            {
                // The answer is already decided and can't be taken back, so a failed audit write doesn't fail the
                // request. The log keeps the whole entry instead, with the request's CorrelationId, so nothing is lost
                // without a trace. {@AuditEntry} logs the entry's properties, not just its name.
                logger.LogError(error, "Couldn't write this request's audit row: {@AuditEntry}", entry);
            }
        }

        // The usual path: the endpoint writes its answer, and just before the first byte goes out, the row is written.
        http.Response.OnStarting(() => WriteOnceAsync(failed: false));

        try
        {
            await next(http);
        }
        catch
        {
            // Only an error the exception handler couldn't answer gets this far.
            await WriteOnceAsync(failed: true);
            throw;
        }

        // An answer with no body hasn't started yet. Write its row now, still before it's sent.
        if (!http.Response.HasStarted)
        {
            await WriteOnceAsync(failed: false);
        }
    }

    private static AuditEntry Describe(HttpContext http, string action, AuditFacts facts, bool failed, TimeSpan elapsed)
    {
        var status = failed ? StatusCodes.Status500InternalServerError : http.Response.StatusCode;
        var outcome = status switch
        {
            >= 500 => AuditOutcome.Failed,
            >= 400 => AuditOutcome.Rejected,
            _ when facts.Replayed => AuditOutcome.Replayed,
            _ => AuditOutcome.Accepted,
        };

        return new AuditEntry(
            CorrelationIds.Of(http),
            http.User.Identity?.Name, // null when no valid API key was sent
            action,
            http.Request.Method,
            http.Request.Path + http.Request.QueryString,
            status,
            outcome,
            facts.ProblemCode,
            facts.IdempotencyKey,
            facts.RequestHash,
            facts.TransactionId,
            facts.AccountId,
            (int)Math.Min(elapsed.TotalMilliseconds, int.MaxValue),
            facts.Detail);
    }
}