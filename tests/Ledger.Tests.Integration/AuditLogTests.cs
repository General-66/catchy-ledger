using Dapper;
using Ledger.Infrastructure;
using Ledger.Tests.Integration.Support;
using Microsoft.Data.SqlClient;

namespace Ledger.Tests.Integration;

/// <summary>
/// The audit log, straight against the database: the app writes it only through the procedure, the database sets the
/// time, and nobody can change or delete a row, not even the administrator.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class AuditLogTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private LedgerDatabase _database = null!;
    private SqlAuditLog _auditLog = null!;

    public async Task InitializeAsync()
    {
        _database = await sqlServer.DatabaseForAsync(nameof(AuditLogTests));
        _auditLog = _database.AuditLogAsApp();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task An_entry_reads_back_as_it_was_written_with_a_time_the_database_set()
    {
        var entry = NewEntry() with { ProblemCode = "InsufficientFunds", RequestHash = RequestInfo.HashOf("{}"), TransactionId = 42 };

        await _auditLog.WriteAsync(entry);

        var recorded = Assert.Single(await _auditLog.FindByCorrelationIdAsync(entry.CorrelationId));
        Assert.Equal(entry with { RequestHash = null }, recorded.Entry with { RequestHash = null });
        Assert.Equal(entry.RequestHash, recorded.Entry.RequestHash);
        Assert.InRange(recorded.OccurredAtUtc, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task A_path_or_detail_too_long_for_its_column_is_cut_short_not_refused()
    {
        var entry = NewEntry() with { Path = "/accounts/" + new string('9', 1_000), Detail = new string('x', 5_000) };

        await _auditLog.WriteAsync(entry);

        var recorded = Assert.Single(await _auditLog.FindByCorrelationIdAsync(entry.CorrelationId)).Entry;
        Assert.Equal(SqlAuditLog.MaxPathLength, recorded.Path.Length);
        Assert.EndsWith("…", recorded.Path);
        Assert.Equal(SqlAuditLog.MaxDetailLength, recorded.Detail?.Length);
    }

    [Fact]
    public async Task The_app_cannot_write_an_audit_row_except_through_the_procedure()
    {
        // A direct INSERT could set its own OccurredAt and backdate an entry. The DENY in db/0011 refuses it.
        var error = await Assert.ThrowsAsync<SqlException>(() => _database.ExecuteAsAppAsync(
            """
            INSERT INTO dbo.AuditLog (OccurredAt, CorrelationId, Action, Method, Path, StatusCode, Outcome, DurationMs)
            VALUES ('2020-01-01', 'backdated', 'PostTransaction', 'POST', '/transactions', 201, 'Accepted', 1);
            """));

        Assert.Equal(LedgerErrors.PermissionDenied, error.Number);
    }

    [Fact]
    public async Task No_one_can_change_or_delete_an_audit_row_not_even_the_administrator()
    {
        var entry = NewEntry();
        await _auditLog.WriteAsync(entry);

        var update = await Assert.ThrowsAsync<SqlException>(() => _database.ExecuteAsAppAsync(
            "UPDATE dbo.AuditLog SET Actor = N'someone-else' WHERE CorrelationId = @Id;", new { Id = entry.CorrelationId }));
        var delete = await Assert.ThrowsAsync<SqlException>(() => _database.ExecuteAsAdminAsync(
            "DELETE FROM dbo.AuditLog WHERE CorrelationId = @Id;", new { Id = entry.CorrelationId }));

        Assert.Equal(LedgerErrors.AppendOnlyLedgerTable, update.Number);
        Assert.Equal(LedgerErrors.AppendOnlyLedgerTable, delete.Number);
        Assert.Equal(entry.Actor, Assert.Single(await _auditLog.FindByCorrelationIdAsync(entry.CorrelationId)).Entry.Actor);
    }

    [Fact]
    public async Task The_ledger_records_which_database_user_wrote_each_audit_row()
    {
        var entry = NewEntry();
        await _auditLog.WriteAsync(entry);

        await using var connection = new SqlConnection(_database.AdminConnectionString);
        var writtenBy = await connection.QueryAsync<string>(
            """
            SELECT t.principal_name
            FROM dbo.AuditLog_Ledger AS a
            JOIN sys.database_ledger_transactions AS t ON t.transaction_id = a.ledger_transaction_id
            WHERE a.CorrelationId = @Id;
            """,
            new { Id = entry.CorrelationId });

        Assert.Equal(SqlServerFixture.AppLogin, Assert.Single(writtenBy));
    }

    private static AuditEntry NewEntry() => new(
        CorrelationId: Guid.NewGuid().ToString(),
        Actor: "test-writer",
        Action: "PostTransaction",
        Method: "POST",
        Path: "/transactions",
        StatusCode: 422,
        Outcome: AuditOutcome.Rejected,
        ProblemCode: null,
        IdempotencyKey: "key-1",
        RequestHash: null,
        TransactionId: null,
        AccountId: null,
        DurationMs: 12,
        Detail: "Insufficient funds in account 2000-0001.");
}
