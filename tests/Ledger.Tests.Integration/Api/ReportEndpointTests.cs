using System.Net;
using Ledger.Api;
using Ledger.Api.Errors;
using Ledger.Api.Reports;
using Ledger.Api.Transactions;
using Ledger.Domain;
using Ledger.Tests.Integration.Support;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// The reports: a balance as of a date, a statement with its running balance, and the trial balance. Each test dates
/// its transactions on purpose, because every report goes by effective date.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class ReportEndpointTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly DateOnly November1 = new(2026, 11, 1);

    private HttpClient _writer = null!;
    private ApiBooks _books = null!;

    public async Task InitializeAsync()
    {
        _writer = (await sqlServer.ApiForAsync(nameof(ReportEndpointTests))).ClientWith(TestApiKeys.Writer);
        _books = await ApiBooks.OpenAsync(_writer);
    }

    public Task DisposeAsync()
    {
        _writer.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_balance_as_of_a_date_counts_only_what_was_effective_by_the_end_of_that_day()
    {
        await _writer.PostTransactionAsync(_books.Deposit(500_00) with { EffectiveDate = November1 });
        await _writer.PostTransactionAsync(_books.PlaceBet(100_00) with { EffectiveDate = November1.AddDays(4) });

        Assert.Equal(0, await WalletBalanceAsOfAsync("2026-10-31"));
        Assert.Equal(500_00, await WalletBalanceAsOfAsync("2026-11-01"));
        Assert.Equal(500_00, await WalletBalanceAsOfAsync("2026-11-04"));
        Assert.Equal(400_00, await WalletBalanceAsOfAsync("2026-11-05"));
        Assert.Equal(400_00, await WalletBalanceAsOfAsync(null)); // today in South Africa
    }

    [Fact]
    public async Task A_transaction_dated_into_the_past_changes_that_past_day_s_balance()
    {
        await _writer.PostTransactionAsync(_books.Deposit(500_00) with { EffectiveDate = November1.AddDays(9) });
        Assert.Equal(0, await WalletBalanceAsOfAsync("2026-11-05"));

        // Posted later, but dated earlier: the books for 5 November now include it. That's what an effective date means.
        await _writer.PostTransactionAsync(_books.Deposit(200_00) with { EffectiveDate = November1.AddDays(2) });

        Assert.Equal(200_00, await WalletBalanceAsOfAsync("2026-11-05"));
        Assert.Equal(700_00, await WalletBalanceAsOfAsync("2026-11-10"));
    }

    [Fact]
    public async Task A_statement_shows_the_opening_balance_each_line_with_the_balance_after_it_and_the_closing_balance()
    {
        await _writer.PostTransactionAsync(_books.Deposit(500_00) with { EffectiveDate = November1.AddDays(-2) });
        var topUp = await _writer.PostTransactionAsync(_books.Deposit(200_00) with { EffectiveDate = November1.AddDays(1) });
        var bet = await _writer.PostTransactionAsync(_books.PlaceBet(100_00) with { EffectiveDate = November1.AddDays(2) });
        var win = await _writer.PostTransactionAsync(_books.BetWins(stake: 100_00, payout: 250_00) with { EffectiveDate = November1.AddDays(3) });

        var statement = await StatementAsync(_books.CustomerWallet, "?from=2026-11-01&to=2026-11-30");

        // The wallet read on its normal side: R500 before November, then +R200, -R100, +R250.
        Assert.Equal(500_00, statement.Opening.OnNormalSideMinor);
        Assert.Collection(
            statement.Lines,
            line => Assert.Equal((topUp.Id, PostingSide.Credit, 200_00L, 700_00L), (line.TransactionId, line.Side, line.AmountMinor, line.BalanceAfter.OnNormalSideMinor)),
            line => Assert.Equal((bet.Id, PostingSide.Debit, 100_00L, 600_00L), (line.TransactionId, line.Side, line.AmountMinor, line.BalanceAfter.OnNormalSideMinor)),
            line => Assert.Equal((win.Id, PostingSide.Credit, 250_00L, 850_00L), (line.TransactionId, line.Side, line.AmountMinor, line.BalanceAfter.OnNormalSideMinor)));
        Assert.Equal(850_00, statement.Closing.OnNormalSideMinor);
        Assert.Equal("ZAR 850.00", statement.Closing.Formatted);
        Assert.Equal(850_00, await WalletBalanceAsOfAsync("2026-11-30"));
    }

    [Fact]
    public async Task Lines_with_the_same_effective_date_come_in_the_order_they_were_posted()
    {
        var first = await _writer.PostTransactionAsync(_books.Deposit(100_00) with { EffectiveDate = November1 });
        var second = await _writer.PostTransactionAsync(_books.Deposit(200_00) with { EffectiveDate = November1 });

        var statement = await StatementAsync(_books.CustomerWallet, "?from=2026-11-01&to=2026-11-01");

        Assert.Equal(new[] { first.Id, second.Id }, statement.Lines.Select(line => line.TransactionId));
        Assert.Equal(new[] { 100_00L, 300_00L }, statement.Lines.Select(line => line.BalanceAfter.OnNormalSideMinor));
    }

    [Fact]
    public async Task A_statement_for_a_quiet_period_opens_and_closes_at_the_same_balance()
    {
        await _writer.PostTransactionAsync(_books.Deposit(500_00) with { EffectiveDate = November1 });

        var statement = await StatementAsync(_books.CustomerWallet, "?from=2026-12-01&to=2026-12-31");

        Assert.Empty(statement.Lines);
        Assert.Equal((500_00L, 500_00L), (statement.Opening.OnNormalSideMinor, statement.Closing.OnNormalSideMinor));
    }

    [Fact]
    public async Task A_statement_without_dates_runs_from_the_first_of_this_month_to_today()
    {
        var statement = await StatementAsync(_books.CustomerWallet, "");
        var today = new BusinessCalendar(TimeProvider.System).Today;

        Assert.Equal((new DateOnly(today.Year, today.Month, 1), today), (statement.From, statement.To));
    }

    [Theory]
    [InlineData("?from=2026-11-30&to=2026-11-01")] // backwards
    [InlineData("?from=2025-01-01&to=2026-11-30")] // more than 366 days
    [InlineData("?from=30/11/2026")]               // not yyyy-MM-dd
    [InlineData("?to=2026-13-01")]                 // no thirteenth month
    public async Task A_statement_with_impossible_dates_is_a_400(string query)
    {
        var response = await _writer.GetAsync($"/accounts/{_books.CustomerWallet}/statement{query}");

        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.ValidationFailed, await response.ProblemCodeAsync());
    }

    [Theory]
    [InlineData("balance")]
    [InlineData("statement")]
    public async Task A_report_on_an_account_that_does_not_exist_is_a_404(string report)
    {
        var response = await _writer.GetAsync($"/accounts/{long.MaxValue}/{report}");

        await response.ShouldBeAsync(HttpStatusCode.NotFound);
        Assert.Equal(ProblemCodes.AccountNotFound, await response.ProblemCodeAsync());
    }

    [Fact]
    public async Task The_trial_balance_shows_each_balance_in_its_column_and_the_columns_are_equal()
    {
        await _writer.PostTransactionAsync(_books.Deposit(500_00));
        await _writer.PostTransactionAsync(_books.PlaceBet(100_00));
        await _writer.PostTransactionAsync(_books.BetWins(stake: 100_00, payout: 250_00));

        // No asOf: today in South Africa, the day the three transactions above count for.
        var trialBalance = await TrialBalanceAsync("");

        // Every test in this class shares one database, so look for this test's accounts among the others.
        Assert.True(trialBalance.Balanced);
        Assert.Equal(trialBalance.TotalDebitsMinor, trialBalance.TotalCreditsMinor);
        Assert.Equal(trialBalance.Accounts.Sum(line => line.DebitMinor), trialBalance.TotalDebitsMinor);
        HashSet<long> myAccounts = [_books.Bank, _books.CustomerWallet, _books.OpenBets, _books.Payouts];
        var mine = trialBalance.Accounts.Where(line => myAccounts.Contains(line.AccountId)).ToDictionary(line => line.AccountId);
        Assert.Equal((500_00L, 0L), (mine[_books.Bank].DebitMinor, mine[_books.Bank].CreditMinor));
        Assert.Equal((0L, 650_00L), (mine[_books.CustomerWallet].DebitMinor, mine[_books.CustomerWallet].CreditMinor));
        Assert.Equal((150_00L, 0L), (mine[_books.Payouts].DebitMinor, mine[_books.Payouts].CreditMinor));
        Assert.False(mine.ContainsKey(_books.OpenBets)); // back to zero, so left off
    }

    [Fact]
    public async Task The_trial_balance_as_of_an_earlier_day_leaves_out_everything_dated_after_it()
    {
        // Dated long before any other test's transactions, so this test's two accounts are the only ones on it.
        await _writer.PostTransactionAsync(_books.Deposit(300_00) with { EffectiveDate = new DateOnly(2025, 1, 15) });
        await _writer.PostTransactionAsync(_books.Deposit(900_00) with { EffectiveDate = new DateOnly(2025, 2, 15) });

        var trialBalance = await TrialBalanceAsync("?asOf=2025-01-31");

        Assert.Equal(new DateOnly(2025, 1, 31), trialBalance.AsOf);
        Assert.Equal(2, trialBalance.Accounts.Count);
        Assert.Equal((300_00L, 300_00L, true), (trialBalance.TotalDebitsMinor, trialBalance.TotalCreditsMinor, trialBalance.Balanced));
    }

    [Fact]
    public async Task A_trial_balance_in_a_currency_with_no_postings_is_empty_and_still_balanced()
    {
        var trialBalance = await TrialBalanceAsync("?currency=USD");

        Assert.Equal("USD", trialBalance.Currency);
        Assert.Empty(trialBalance.Accounts);
        Assert.True(trialBalance.Balanced);
    }

    [Fact]
    public async Task A_trial_balance_in_an_unknown_currency_is_a_400()
    {
        var response = await _writer.GetAsync("/reports/trial-balance?currency=zar");

        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.ValidationFailed, await response.ProblemCodeAsync());
    }

    private async Task<long> WalletBalanceAsOfAsync(string? asOf)
    {
        var response = await _writer.GetAsync($"/accounts/{_books.CustomerWallet}/balance{(asOf is null ? "" : $"?asOf={asOf}")}");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return (await response.ReadJsonAsync<BalanceAsOfResponse>()).Balance.OnNormalSideMinor;
    }

    private async Task<StatementResponse> StatementAsync(long accountId, string query)
    {
        var response = await _writer.GetAsync($"/accounts/{accountId}/statement{query}");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return await response.ReadJsonAsync<StatementResponse>();
    }

    private async Task<TrialBalanceResponse> TrialBalanceAsync(string query)
    {
        var response = await _writer.GetAsync($"/reports/trial-balance{query}");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return await response.ReadJsonAsync<TrialBalanceResponse>();
    }
}
