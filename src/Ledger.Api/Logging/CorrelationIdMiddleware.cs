using Serilog.Context;

namespace Ledger.Api.Logging;

/// <summary>
/// The first step every request passes through. It settles the request's correlation ID, sends it back in the
/// X-Correlation-Id header, and attaches it to every log line written while the request runs.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        // The caller's own ID if it sent an acceptable one, so its logs and ours line up; otherwise a new one.
        // A header sent twice reads as "first,second", which isn't acceptable, so it gets a new one too.
        var sent = http.Request.Headers[CorrelationIds.HeaderName].ToString();
        var id = CorrelationIds.IsAcceptable(sent) ? sent : CorrelationIds.New();
        CorrelationIds.Set(http, id);

        // Added just as the response starts. A header set any earlier would be lost on an error: the exception
        // handler clears the response, headers and all, before it writes the error.
        http.Response.OnStarting(() =>
        {
            http.Response.Headers[CorrelationIds.HeaderName] = id;
            return Task.CompletedTask;
        });

        // Serilog's LogContext adds a CorrelationId property to every log event written inside this block, from any
        // class, without each one having to pass it along.
        using (LogContext.PushProperty("CorrelationId", id))
        {
            await next(http);
        }
    }
}