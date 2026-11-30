using System.Net;
using System.Text.Json;
using Ledger.Api.Logging;
using Ledger.Tests.Integration.Support;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// Every response carries an X-Correlation-Id: the caller's own if it sent an acceptable one, otherwise a new one.
/// Error responses carry it in their body too, so whoever reads the error can find the request's audit row and logs.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class CorrelationIdTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private HttpClient _writer = null!;
    private ApiBooks _books = null!;

    public async Task InitializeAsync()
    {
        _writer = (await sqlServer.ApiForAsync(nameof(CorrelationIdTests))).ClientWith(TestApiKeys.Writer);
        _books = await ApiBooks.OpenAsync(_writer);
    }

    public Task DisposeAsync()
    {
        _writer.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_correlation_id_the_caller_sends_comes_back_with_the_answer()
    {
        var response = await _writer.GetWithCorrelationIdAsync($"/accounts/{_books.Bank}", "betting-app.order-1234");

        await response.ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("betting-app.order-1234", response.CorrelationIdOf());
    }

    [Fact]
    public async Task Without_one_the_api_makes_a_new_one_for_every_request()
    {
        var first = await _writer.GetAsync($"/accounts/{_books.Bank}");
        var second = await _writer.GetAsync($"/accounts/{_books.Bank}");

        Assert.True(Guid.TryParse(first.CorrelationIdOf(), out _));
        Assert.True(Guid.TryParse(second.CorrelationIdOf(), out _));
        Assert.NotEqual(first.CorrelationIdOf(), second.CorrelationIdOf());
    }

    [Theory]
    [InlineData("has spaces in it")]
    [InlineData("quote\"and;semicolon")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789")] // 70 characters
    public async Task An_unacceptable_correlation_id_is_replaced_not_trusted(string sent)
    {
        var response = await _writer.GetWithCorrelationIdAsync($"/accounts/{_books.Bank}", sent);

        await response.ShouldBeAsync(HttpStatusCode.OK);
        Assert.NotEqual(sent, response.CorrelationIdOf());
        Assert.True(CorrelationIds.IsAcceptable(response.CorrelationIdOf()));
    }

    [Fact]
    public async Task An_error_carries_its_correlation_id_in_the_header_and_in_the_body()
    {
        // An unbalanced transaction is refused by Transaction.Create, so the exception handler writes the error. It
        // clears every header set before it runs; the correlation ID must survive that.
        var oneCentShort = _books.Deposit(500_00) with
        {
            Lines = [ApiBooks.Debit(_books.Bank, 500_00), ApiBooks.Credit(_books.CustomerWallet, 499_99)],
        };

        var response = await _writer.PostJsonAsync("/transactions", oneCentShort, Guid.NewGuid().ToString(), "error-with-an-id");

        await response.ShouldBeAsync(HttpStatusCode.UnprocessableEntity);
        Assert.Equal("error-with-an-id", response.CorrelationIdOf());
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("error-with-an-id", problem.RootElement.GetProperty("correlationId").GetString());
    }
}