using Ledger.Infrastructure;
using Ledger.Tests.Integration.Support;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Ledger.Tests.Integration;

/// <summary>The migrations build the database the plan describes, and running them again changes nothing.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class SchemaTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private LedgerDatabase _database = null!;

    public async Task InitializeAsync() => _database = await sqlServer.DatabaseForAsync(nameof(SchemaTests));

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task The_books_and_the_audit_log_are_append_only_ledger_tables_and_the_others_are_not()
    {
        const string sql = "SELECT ledger_type_desc FROM sys.tables WHERE object_id = OBJECT_ID(@Table);";

        Assert.Equal("APPEND_ONLY_LEDGER_TABLE", await _database.ScalarAsync<string>(sql, new { Table = "dbo.Transactions" }));
        Assert.Equal("APPEND_ONLY_LEDGER_TABLE", await _database.ScalarAsync<string>(sql, new { Table = "dbo.Postings" }));
        Assert.Equal("NON_LEDGER_TABLE", await _database.ScalarAsync<string>(sql, new { Table = "dbo.Accounts" }));
        Assert.Equal("NON_LEDGER_TABLE", await _database.ScalarAsync<string>(sql, new { Table = "dbo.AccountBalances" }));
        Assert.Equal("APPEND_ONLY_LEDGER_TABLE", await _database.ScalarAsync<string>(sql, new { Table = "dbo.AuditLog" }));
    }

    [Fact]
    public async Task Read_committed_snapshot_and_snapshot_isolation_are_on()
    {
        Assert.True(await _database.ScalarAsync<bool>(
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID();"));
        Assert.Equal("ON", await _database.ScalarAsync<string>(
            "SELECT snapshot_isolation_state_desc FROM sys.databases WHERE database_id = DB_ID();"));
    }

    [Fact]
    public async Task Every_script_in_db_has_run_exactly_once()
    {
        // DbUp writes one row per script it has run into dbo.SchemaVersions.
        var scriptsRun = await _database.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SchemaVersions;");
        var scriptsInDb = typeof(LedgerMigrator).Assembly.GetManifestResourceNames()
            .Count(name => name.StartsWith(LedgerMigrator.ScriptPrefix, StringComparison.Ordinal));

        Assert.Equal(13, scriptsInDb);
        Assert.Equal(scriptsInDb, scriptsRun);
    }

    [Fact]
    public async Task Running_the_migrations_again_changes_nothing()
    {
        LedgerMigrator.Migrate(_database.AdminConnectionString);

        Assert.Equal(13, await _database.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SchemaVersions;"));
    }

    [Fact]
    public async Task The_four_house_accounts_are_seeded_with_ids_1_to_4()
    {
        await using var connection = new SqlConnection(_database.AdminConnectionString);
        var accounts = await connection.QueryAsync<string>(
            "SELECT CONCAT(Id, ' ', Code, ' ', Name, ' ', Type) FROM dbo.Accounts WHERE Id <= 4 ORDER BY Id;");

        Assert.Equal(
            new[] { "1 1000 Bank Asset", "2 2100 Open Bets Liability", "3 4000 Betting Revenue Income", "4 5000 Payouts Expense" },
            accounts);
    }

    [Fact]
    public async Task Every_account_has_a_stored_balance_including_the_seeded_house_accounts()
    {
        // Script 0008 worked out a balance for every account that existed before it; usp_CreateAccount adds one for each new one.
        Assert.Empty(await _database.AccountsWithWrongBalancesAsync());
        Assert.Equal(4, await _database.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AccountBalances WHERE AccountId <= 4 AND BalanceMinor = 0;"));
    }

    [Fact]
    public async Task Accounts_is_a_temporal_table_that_keeps_its_old_versions_in_AccountsHistory()
    {
        const string sql = """
            SELECT CONCAT(temporal_type_desc, ' ', OBJECT_NAME(history_table_id))
            FROM sys.tables
            WHERE object_id = OBJECT_ID(N'dbo.Accounts');
            """;

        Assert.Equal("SYSTEM_VERSIONED_TEMPORAL_TABLE AccountsHistory", await _database.ScalarAsync<string>(sql));
    }
}