using System.Text.Json.Serialization;
using Ledger.Api;
using Ledger.Api.Accounts;
using Ledger.Api.Audit;
using Ledger.Api.Authentication;
using Ledger.Api.Errors;
using Ledger.Api.Logging;
using Ledger.Api.OpenApi;
using Ledger.Api.RateLimiting;
using Ledger.Api.Reports;
using Ledger.Api.Transactions;
using Ledger.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// Structured logs: the console always; in Development also a daily file and Seq (Logging/LedgerLogging.cs).
// On Azure the console is what App Service's log stream shows.
builder.AddLedgerLogging();

// JSON reads strictly: a missing, misspelled or null field is a 400, never a silent default, and a number must be
// a JSON number, not a string. Enums travel as words: "Debit", "Liability".
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.RespectRequiredConstructorParameters = true;
    options.SerializerOptions.RespectNullableAnnotations = true;
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});

// Every error is Problem Details JSON with a "code" (see Errors/Problems.cs), whatever produced it. Errors ASP.NET
// Core answers by itself, such as a 404 for an unknown route, get a code here. Every error also carries the
// request's correlation ID, and its code and reason go into the request's audit row.
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    var http = context.HttpContext;
    context.ProblemDetails.Instance ??= http.Request.Path;
    context.ProblemDetails.Extensions.TryAdd("code", Problems.CodeFor(context.ProblemDetails.Status));
    context.ProblemDetails.Extensions["correlationId"] = CorrelationIds.Of(http);
    http.Audit().RecordProblem(context.ProblemDetails);
});
builder.Services.AddExceptionHandler<LedgerExceptionHandler>();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

// The books, the audit log and the reports. All three connect as the API's own login, a member of the ledger_app
// role, never as sa.
builder.Services.AddSingleton(services => new SqlLedger(LedgerConnectionString(services)));
builder.Services.AddSingleton(services => new SqlAuditLog(LedgerConnectionString(services)));
builder.Services.AddSingleton(services => new SqlReports(LedgerConnectionString(services)));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BusinessCalendar>();

// API keys: X-Api-Key names the caller, whose role decides what they may do.
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, configureOptions: null);
builder.Services.AddAuthorizationBuilder()
    // Secure by default: an endpoint that forgets to name a policy still needs a valid key.
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(LedgerPolicies.Read, policy => policy.RequireRole(nameof(ApiRole.Read), nameof(ApiRole.Write)))
    .AddPolicy(LedgerPolicies.Write, policy => policy.RequireRole(nameof(ApiRole.Write)));

// A fair share for everyone: each computer gets RateLimits:RequestsPerMinute (RateLimiting/LedgerRateLimiting.cs).
builder.Services.AddLedgerRateLimiting();

// OpenAPI describes every endpoint as JSON at /openapi/v1.json; Scalar shows it as browsable docs at /scalar.
builder.Services.AddOpenApi(options => options
    .AddDocumentTransformer<LedgerOpenApiTransformer>()
    .AddOperationTransformer<LedgerOpenApiTransformer>());

// /health is Healthy only when the database answers too.
builder.Services.AddHealthChecks().AddCheck<LedgerDatabaseHealthCheck>("database");

var app = builder.Build();

// Stop at startup, with a clear message, if the API keys or the connection string are missing or wrong.
var apiKeys = app.Services.GetRequiredService<ApiKeyStore>();
app.Services.GetRequiredService<SqlLedger>();

// The live docs can come with a key already filled in, so a visitor can press Send straight away. The page is
// public, so the key must be a Read key: never let a key that can post money into it.
var visitorKey = app.Configuration["Docs:VisitorApiKey"];
if (!string.IsNullOrEmpty(visitorKey) && apiKeys.Find(visitorKey) is not { Role: ApiRole.Read })
{
    throw new InvalidOperationException(
        "Docs:VisitorApiKey must be the key of a caller with the Read role. The docs page is public: never put a Write key in it.");
}

// The order matters: each step wraps every step after it.
app.UseMiddleware<CorrelationIdMiddleware>(); // 1. Settle the correlation ID first, so everything after it can use it.
app.UseLedgerRequestLogging();                // 2. One log line per request as it finishes, carrying that ID.
app.UseMiddleware<AuditMiddleware>();         // 3. One audit row per request. Outside the exception handler, so it
                                              //    sees the answer the caller really gets, errors included.
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseRateLimiter();                         // After authentication, so it knows a Write caller, who isn't limited.
// A path no endpoint answers is a 404, with or without a key. Without this, the fallback policy would answer a made-up
// path sent with no key with a 401, as if it existed and only needed a key. Scanners get their 404 (ADR 0010).
app.Use(async (http, next) =>
{
    if (http.GetEndpoint() is null)
    {
        http.Response.StatusCode = StatusCodes.Status404NotFound; // UseStatusCodePages turns it into Problem Details
        return;
    }

    await next(http);
});
app.UseAuthorization();

// Public: the docs and the health check. Everything else needs an API key.
app.MapGet("/", () => TypedResults.Redirect("/scalar")).AllowAnonymous().ExcludeFromDescription(); // a browser at the root goes to the docs
app.MapOpenApi().AllowAnonymous();
app.MapScalarApiReference(options =>
{
    options.WithTitle("Catchy Ledger API").AddPreferredSecuritySchemes(ApiKeyAuthenticationHandler.SchemeName);
    if (!string.IsNullOrEmpty(visitorKey))
    {
        options.AddApiKeyAuthentication(ApiKeyAuthenticationHandler.SchemeName, scheme => scheme.Value = visitorKey);
    }
})
    .AllowAnonymous();
app.MapHealthChecks("/health").AllowAnonymous();

app.MapAccountEndpoints();
app.MapTransactionEndpoints();
app.MapReportEndpoints();
app.MapAuditEndpoints();

app.Run();

// The API's own connection string, from User Secrets on your laptop and App Service settings in Azure.
static string LedgerConnectionString(IServiceProvider services) =>
    services.GetRequiredService<IConfiguration>().GetConnectionString("Ledger")
    ?? throw new InvalidOperationException("ConnectionStrings:Ledger is missing. Add it with Manage User Secrets on Ledger.Api.");