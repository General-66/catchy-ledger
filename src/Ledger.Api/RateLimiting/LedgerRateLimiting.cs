using System.Globalization;
using System.Threading.RateLimiting;
using Ledger.Api.Authentication;
using Ledger.Api.Errors;
using Microsoft.AspNetCore.RateLimiting;

namespace Ledger.Api.RateLimiting;

/// <summary>
/// How often one computer may call the API: RateLimits:RequestsPerMinute, 60 unless set, and 0 to switch it off.
/// The live demo's read-only key is public, so without a limit one script could use up the free app's daily CPU time,
/// or the free database's monthly time, for every visitor. Callers with a Write key are the operator's own systems and
/// are never limited, and neither are the docs and the health check.
/// </summary>
public static class LedgerRateLimiting
{
    public const string SettingName = "RateLimits:RequestsPerMinute";

    public const int DefaultRequestsPerMinute = 60;

    public static IServiceCollection AddLedgerRateLimiting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = RejectAsync;
        });

        // Read once the app is built, from its final configuration, so a test can set a limit of its own.
        services.AddOptions<RateLimiterOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            var perMinute = configuration.GetValue(SettingName, DefaultRequestsPerMinute);
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => PartitionFor(http, perMinute));
        });

        return services;
    }

    /// <summary>Which allowance a request counts against. Each partition is one computer's allowance for the minute.</summary>
    private static RateLimitPartition<string> PartitionFor(HttpContext http, int perMinute)
    {
        if (perMinute <= 0 || PublicPaths.IsDocsOrHealth(http.Request.Path) || http.User.IsInRole(nameof(ApiRole.Write)))
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        // One allowance per IP address. Everyone shares the visitor key, so limiting the key itself would let one busy
        // visitor lock out the rest. On Azure this is the caller's own address, which App Service passes on in the
        // X-Forwarded-For header, read because ASPNETCORE_FORWARDEDHEADERS_ENABLED is true there.
        var address = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = perMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0, // over the limit is answered at once, not kept waiting
        });
    }

    /// <summary>The answer over the limit: a 429 in Problem Details, and a Retry-After header saying when to try again.</summary>
    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var http = context.HttpContext;
        var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : TimeSpan.FromMinutes(1);
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        var problem = Problems.Create(StatusCodes.Status429TooManyRequests, ProblemCodes.TooManyRequests, "Too many requests",
            $"This computer has sent more than its share of requests this minute. Try again in {seconds} seconds.");

        // Through the same Problem Details service as every other error, so it carries the correlation ID, and its
        // code goes into the request's audit row.
        await http.RequestServices.GetRequiredService<IProblemDetailsService>()
            .TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
    }
}