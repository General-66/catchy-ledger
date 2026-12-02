using System.Net;
using Ledger.Tests.Integration.Support;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// The front door of the live demo: the root sends a browser to the docs, and the docs can come with the public
/// visitor key filled in, but never with a key that can write.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class DocsTests(SqlServerFixture sqlServer)
{
    [Fact]
    public async Task The_root_sends_a_browser_to_the_docs_and_leaves_no_audit_row()
    {
        var api = await sqlServer.ApiForAsync(nameof(DocsTests));
        using var browser = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var reader = api.ClientWith(TestApiKeys.Reader);
        var correlationId = $"test-{Guid.NewGuid():N}";

        var response = await browser.GetWithCorrelationIdAsync("/", correlationId);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/scalar", response.Headers.Location?.OriginalString);
        Assert.Empty(await reader.AuditTrailAsync(correlationId));
    }

    [Fact]
    public async Task The_docs_come_with_the_visitor_key_filled_in()
    {
        await using var api = await ApiWithVisitorKeyAsync(TestApiKeys.Reader);
        using var browser = api.ClientWith(apiKey: null);

        var response = await browser.GetAsync("/scalar");

        await response.ShouldBeAsync(HttpStatusCode.OK);
        Assert.Contains(TestApiKeys.Reader, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_api_refuses_to_start_if_the_visitor_key_can_write()
    {
        await using var api = await ApiWithVisitorKeyAsync(TestApiKeys.Writer);

        var error = Assert.ThrowsAny<Exception>(() => api.CreateClient());

        Assert.Contains("Docs:VisitorApiKey", error.ToString(), StringComparison.Ordinal);
    }

    private async Task<LedgerApiFactory> ApiWithVisitorKeyAsync(string visitorKey)
    {
        var database = await sqlServer.DatabaseForAsync(nameof(DocsTests));
        return new LedgerApiFactory(database.AppConnectionString, new Dictionary<string, string?>
        {
            ["Docs:VisitorApiKey"] = visitorKey,
        });
    }
}