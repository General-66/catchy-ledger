using Ledger.Domain;
using Ledger.Infrastructure;
using Ledger.Tests.Integration.Support;
using Microsoft.Data.SqlClient;

namespace Ledger.Tests.Integration;

/// <summary>
/// Accounts as a temporal table, straight against the database: a change through usp_UpdateAccount keeps the old
/// version, a change that changes nothing keeps nothing, and the app can't change an account any other way.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class AccountHistoryTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private LedgerDatabase _database = null!;
    private SqlLedger _ledger = null!;
    private TestBooks _books = null!;

    public async Task InitializeAsync()
    {
        _database = await sqlServer.DatabaseForAsync(nameof(AccountHistoryTests));
        _ledger = _database.AsApp();
        _books = await TestBooks.CreateAsync(_ledger);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_change_keeps_the_old_version_in_AccountsHistory_with_who_made_each()
    {
        var changed = await _ledger.UpdateAccountAsync(_books.CustomerWallet.Id, "Renamed wallet", allowOverdraft: true, "support-desk");

        Assert.True(changed);
        var versions = await _ledger.GetAccountHistoryAsync(_books.CustomerWallet.Id);
        Assert.Collection(
            versions,
            old => Assert.Equal(("Customer Wallet", false, TestRequests.Caller), (old.Name, old.AllowOverdraft, old.ChangedBy)),
            now => Assert.Equal(("Renamed wallet", true, "support-desk"), (now.Name, now.AllowOverdraft, now.ChangedBy)));
        Assert.Equal(1, await _database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AccountsHistory WHERE Id = @Id;", new { Id = _books.CustomerWallet.Id }));
    }

    [Fact]
    public async Task A_change_that_changes_nothing_writes_no_version()
    {
        var changed = await _ledger.UpdateAccountAsync(_books.CustomerWallet.Id, "Customer Wallet", allowOverdraft: null, "support-desk");

        Assert.False(changed);
        Assert.Single(await _ledger.GetAccountHistoryAsync(_books.CustomerWallet.Id));
    }

    [Fact]
    public async Task A_change_of_case_alone_counts_as_a_change()
    {
        // The database compares text without regard to case by default. The procedure compares it byte for byte.
        Assert.True(await _ledger.UpdateAccountAsync(_books.Bank.Id, "BANK", allowOverdraft: null, "support-desk"));
        Assert.Equal(2, (await _ledger.GetAccountHistoryAsync(_books.Bank.Id)).Count);
    }

    [Fact]
    public async Task Changing_an_account_that_does_not_exist_fails_with_its_own_error()
    {
        var error = await Assert.ThrowsAsync<SqlException>(
            () => _ledger.UpdateAccountAsync(long.MaxValue, "Ghost", allowOverdraft: null, "support-desk"));

        Assert.Equal(LedgerErrors.AccountNotFound, error.Number);
    }

    [Fact]
    public async Task The_app_cannot_change_an_account_except_through_the_procedure()
    {
        // A direct UPDATE could set AllowOverdraft without taking the balance lock, or without saying who did it.
        var error = await Assert.ThrowsAsync<SqlException>(() => _database.ExecuteAsAppAsync(
            "UPDATE dbo.Accounts SET AllowOverdraft = 1 WHERE Id = @Id;", new { Id = _books.CustomerWallet.Id }));

        Assert.Equal(LedgerErrors.PermissionDenied, error.Number);
        var wallet = await _ledger.GetAccountAsync(_books.CustomerWallet.Id);
        Assert.False(wallet?.AllowOverdraft);
    }

    [Fact]
    public async Task A_new_account_records_who_opened_it()
    {
        var opened = await _ledger.CreateAccountAsync(
            $"2000-{Guid.NewGuid().ToString("N")[..8]}", "Another wallet", AccountType.Liability, Currency.ZAR, allowOverdraft: false, "onboarding");

        Assert.Equal("onboarding", Assert.Single(await _ledger.GetAccountHistoryAsync(opened.Id)).ChangedBy);
    }
}