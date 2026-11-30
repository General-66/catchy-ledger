using System.Diagnostics.CodeAnalysis;
using Ledger.Infrastructure;

namespace Ledger.Api.Logging;

/// <summary>
/// A correlation ID names one request everywhere it leaves a trace: the X-Correlation-Id response header, every log
/// line, the audit row, and the correlationId in an error response. A caller may send its own, so its logs and ours
/// share one ID; otherwise the API makes one up.
/// </summary>
public static class CorrelationIds
{
    public const string HeaderName = "X-Correlation-Id";

    /// <summary>The longest ID the audit log stores.</summary>
    public const int MaxLength = SqlAuditLog.MaxCorrelationIdLength;

    private const string ItemKey = "Ledger.CorrelationId";

    /// <summary>
    /// True for an ID worth keeping: 1 to 64 letters, digits, hyphens, underscores or dots. Anything else could break a
    /// log search or smuggle text into one, so it's replaced rather than trusted.
    /// </summary>
    public static bool IsAcceptable([NotNullWhen(true)] string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxLength && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>A new, unique ID, such as 3f2a9c1e-5b7d-4e8a-9c21-7d4e5f6a8b90.</summary>
    public static string New() => Guid.NewGuid().ToString();

    /// <summary>The ID of the request being handled. CorrelationIdMiddleware sets it first thing.</summary>
    public static string Of(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.Items[ItemKey] is string id)
        {
            return id;
        }

        // Only if the middleware didn't run, such as in a test that builds its own pipeline.
        id = New();
        http.Items[ItemKey] = id;
        return id;
    }

    internal static void Set(HttpContext http, string id) => http.Items[ItemKey] = id;
}
