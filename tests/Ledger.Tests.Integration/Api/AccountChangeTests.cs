using System.Net;
using Ledger.Api.Accounts;
using Ledger.Api.Errors;
using Ledger.Tests.Integration.Support;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// PATCH /accounts/{id} and GET /accounts/{id}/history: an account's name and overdraft setting can change, and every
/// version is kept, with who made it and when it was in force.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class AccountChangeTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private LedgerApiFactory _api = null!;
    private HttpClient _writer = null!;
    private ApiBooks _books = null!;

    public async Task InitializeAsync()
    {
        _api = await sqlServer.ApiForAsync(nameof(AccountChangeTests));
        _writer = _api.ClientWith(TestApiKeys.Writer);
        _books = await ApiBooks.OpenAsync(_writer);
    }

    public Task DisposeAsync()
    {
        _writer.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Renaming_an_account_keeps_its_old_name_in_its_history()
    {
        var renamed = await PatchAsync(_books.CustomerWallet, new UpdateAccountRequest(Name: "Thandi's wallet"));

        Assert.Equal("Thandi's wallet", renamed.Name);
        var versions = await HistoryAsync(_books.CustomerWallet);
        Assert.Equal(new[] { "Customer Wallet", "Thandi's wallet" }, versions.Select(version => version.Name));
        Assert.All(versions, version => Assert.Equal(TestApiKeys.WriterName, version.ChangedBy));
        Assert.Equal(versions[0].ValidTo, versions[1].ValidFrom); // one ends exactly where the next begins
        Assert.Null(versions[1].ValidTo);                         // the current version has no end yet
    }

    [Fact]
    public async Task Sending_the_values_the_account_already_has_adds_no_version()
    {
        await PatchAsync(_books.CustomerWallet, new UpdateAccountRequest(Name: "Customer Wallet", AllowOverdraft: false));

        Assert.Single(await HistoryAsync(_books.CustomerWallet));
    }

    [Fact]
    public async Task Allowing_an_overdraft_lets_a_wallet_go_below_zero_and_the_history_shows_when()
    {
        await _writer.PostTransactionAsync(_books.Deposit(100_00));
        var tooBig = await _writer.PostJsonAsync("/transactions", _books.PlaceBet(150_00), Guid.NewGuid().ToString());
        await tooBig.ShouldBeAsync(HttpStatusCode.UnprocessableEntity);

        await PatchAsync(_books.CustomerWallet, new UpdateAccountRequest(AllowOverdraft: true));
        await _writer.PostTransactionAsync(_books.PlaceBet(150_00));
        await PatchAsync(_books.CustomerWallet, new UpdateAccountRequest(AllowOverdraft: false));

        // Back to no overdraft: R50 overdrawn now, and nothing more may come out.
        Assert.Equal(-50_00, await _writer.BalanceOnNormalSideAsync(_books.CustomerWallet));
        var more = await _writer.PostJsonAsync("/transactions", _books.PlaceBet(10_00), Guid.NewGuid().ToString());
        await more.ShouldBeAsync(HttpStatusCode.UnprocessableEntity);
        Assert.Equal(new[] { false, true, false }, (await HistoryAsync(_books.CustomerWallet)).Select(version => version.AllowOverdraft));
    }

    [Fact]
    public async Task A_change_that_changes_nothing_is_a_400()
    {
        var response = await _writer.SendJsonAsync(HttpMethod.Patch, $"/accounts/{_books.CustomerWallet}", new { });

        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.ValidationFailed, await response.ProblemCodeAsync());
    }

    [Fact]
    public async Task A_blank_name_is_a_400()
    {
        var response = await _writer.SendJsonAsync(HttpMethod.Patch, $"/accounts/{_books.CustomerWallet}", new UpdateAccountRequest(Name: "  "));

        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.ValidationFailed, await response.ProblemCodeAsync());
    }

    [Theory]
    [InlineData("code")]
    [InlineData("type")]
    [InlineData("currency")]
    public async Task An_account_s_code_type_and_currency_cannot_be_changed(string field)
    {
        var response = await _writer.SendJsonAsync(
            HttpMethod.Patch, $"/accounts/{_books.CustomerWallet}", new Dictionary<string, string> { [field] = "Asset" });

        // Strict JSON: a field PATCH doesn't know is refused, never ignored.
        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.MalformedRequest, await response.ProblemCodeAsync());
    }

    [Fact]
    public async Task A_read_key_cannot_change_an_account()
    {
        using var reader = _api.ClientWith(TestApiKeys.Reader);

        var response = await reader.SendJsonAsync(HttpMethod.Patch, $"/accounts/{_books.CustomerWallet}", new UpdateAccountRequest(Name: "Nope"));

        await response.ShouldBeAsync(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("PATCH")]
    [InlineData("GET")]
    public async Task Changing_or_reading_the_history_of_an_account_that_does_not_exist_is_a_404(string method)
    {
        // PATCH reaches the procedure, which throws 50014; GET finds no account first. Both answer the same way.
        var response = method == "PATCH"
            ? await _writer.SendJsonAsync(HttpMethod.Patch, $"/accounts/{long.MaxValue}", new UpdateAccountRequest(Name: "Ghost"))
            : await _writer.GetAsync($"/accounts/{long.MaxValue}/history");

        await response.ShouldBeAsync(HttpStatusCode.NotFound);
        Assert.Equal(ProblemCodes.AccountNotFound, await response.ProblemCodeAsync());
    }

    [Fact]
    public async Task A_seeded_house_account_has_one_version_from_before_anyone_recorded_who_made_it()
    {
        var version = Assert.Single(await HistoryAsync(1));

        Assert.Equal(("Bank", true, (string?)null), (version.Name, version.AllowOverdraft, version.ChangedBy));
    }

    private async Task<AccountResponse> PatchAsync(long accountId, UpdateAccountRequest change)
    {
        var response = await _writer.SendJsonAsync(HttpMethod.Patch, $"/accounts/{accountId}", change);
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return await response.ReadJsonAsync<AccountResponse>();
    }

    private async Task<IReadOnlyList<AccountVersionResponse>> HistoryAsync(long accountId)
    {
        var response = await _writer.GetAsync($"/accounts/{accountId}/history");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return (await response.ReadJsonAsync<AccountHistoryResponse>()).Versions;
    }
}
