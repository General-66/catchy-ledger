using System.Net;
using Ledger.Api.Errors;
using Ledger.Infrastructure;
using Ledger.Tests.Integration.Support;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// Each computer gets RateLimits:RequestsPerMinute requests a minute; over that is a 429. Write keys, the docs and the
/// health check are never limited. Every test starts its own copy of the API with a limit of 3, so no test uses up
/// another's allowance.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RateLimitTests(SqlServerFixture sqlServer)
{
    private const int Limit = 3;

    [Fact]
    public async Task A_read_key_over_the_limit_gets_a_429_saying_when_to_try_again()
    {
        await using var api = await ApiWithALimitAsync();
        using var reader = api.ClientWith(TestApiKeys.Reader);
        using var writer = api.ClientWith(TestApiKeys.Writer);

        for (var i = 0; i < Limit; i++)
        {
            await (await reader.GetAsync("/accounts/1")).ShouldBeAsync(HttpStatusCode.OK);
        }

        var correlationId = $"test-{Guid.NewGuid():N}";
        var refused = await reader.GetWithCorrelationIdAsync("/accounts/1", correlationId);

        await refused.ShouldBeAsync(HttpStatusCode.TooManyRequests);
        Assert.Equal(ProblemCodes.TooManyRequests, await refused.ProblemCodeAsync());
        Assert.True(refused.Headers.RetryAfter?.Delta > TimeSpan.Zero);

        // A refusal is still a request to a real endpoint, so it has its audit row. The writer reads it: no limit.
        var entry = Assert.Single(await writer.AuditTrailAsync(correlationId));
        Assert.Equal((TestApiKeys.ReaderName, 429, AuditOutcome.Rejected, ProblemCodes.TooManyRequests),
            (entry.Actor, entry.StatusCode, entry.Outcome, entry.ProblemCode));
    }

    [Fact]
    public async Task Requests_without_a_key_count_against_the_same_allowance()
    {
        await using var api = await ApiWithALimitAsync();
        using var stranger = api.ClientWith(apiKey: null);

        for (var i = 0; i < Limit; i++)
        {
            await (await stranger.GetAsync("/accounts/1")).ShouldBeAsync(HttpStatusCode.Unauthorized);
        }

        await (await stranger.GetAsync("/accounts/1")).ShouldBeAsync(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_write_key_is_never_limited()
    {
        await using var api = await ApiWithALimitAsync();
        using var writer = api.ClientWith(TestApiKeys.Writer);

        for (var i = 0; i < Limit * 3; i++)
        {
            await (await writer.GetAsync("/accounts/1")).ShouldBeAsync(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_docs_and_the_health_check_are_never_limited()
    {
        await using var api = await ApiWithALimitAsync();
        using var stranger = api.ClientWith(apiKey: null);

        for (var i = 0; i < Limit * 2; i++)
        {
            await (await stranger.GetAsync("/health")).ShouldBeAsync(HttpStatusCode.OK);
            await (await stranger.GetAsync("/openapi/v1.json")).ShouldBeAsync(HttpStatusCode.OK);
        }
    }

    private async Task<LedgerApiFactory> ApiWithALimitAsync()
    {
        var database = await sqlServer.DatabaseForAsync(nameof(RateLimitTests));
        return new LedgerApiFactory(database.AppConnectionString, new Dictionary<string, string?>
        {
            ["RateLimits:RequestsPerMinute"] = Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }
}