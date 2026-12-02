using Ledger.Infrastructure;

namespace Ledger.Tests.Integration;

/// <summary>
/// How the migrator tells Azure SQL Database from SQL Server. On Azure it never creates a database, and it makes the
/// API's user a contained user. Those two paths only run against Azure, in the deploy workflow; this checks the choice.
/// </summary>
public sealed class LedgerMigratorTests
{
    [Theory]
    [InlineData("Server=tcp:catchy-ledger-sql.database.windows.net,1433;Initial Catalog=CatchyLedger", true)]
    [InlineData("Server=CATCHY-LEDGER-SQL.DATABASE.WINDOWS.NET;Database=CatchyLedger", true)]
    [InlineData("Server=127.0.0.1,14330;Database=CatchyLedger;User Id=sa;Password=x", false)]
    [InlineData("Server=localhost;Database=CatchyLedger;Integrated Security=true", false)]
    public void Azure_SQL_Database_is_recognised_by_its_server_name(string connectionString, bool isAzure)
    {
        Assert.Equal(isAzure, LedgerMigrator.IsAzureSqlDatabase(connectionString));
    }
}