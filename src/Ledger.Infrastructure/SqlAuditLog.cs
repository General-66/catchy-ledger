using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure;

/// <summary>
/// The audit log in SQL Server: an append-only ledger table that the app writes through dbo.usp_WriteAuditEntry
/// and reads by correlation ID. Nobody can change or delete a row once it's written.
/// </summary>
public sealed class SqlAuditLog
{
    /// <summary>The longest correlation ID the AuditLog table stores (varchar(64)).</summary>
    public const int MaxCorrelationIdLength = 64;

    /// <summary>The longest path and query string the AuditLog table stores (nvarchar(400)).</summary>
    public const int MaxPathLength = 400;

    /// <summary>The longest detail the AuditLog table stores (nvarchar(1000)).</summary>
    public const int MaxDetailLength = 1000;

    private readonly string _connectionString;

    public SqlAuditLog(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>Writes one entry. The database stamps it with the time.</summary>
    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(entry.CorrelationId.Length, MaxCorrelationIdLength, nameof(entry));

        var parameters = new DynamicParameters();
        parameters.Add("@CorrelationId", entry.CorrelationId);
        parameters.Add("@Actor", entry.Actor);
        parameters.Add("@Action", entry.Action[..Math.Min(entry.Action.Length, 100)]);
        parameters.Add("@Method", entry.Method[..Math.Min(entry.Method.Length, 10)]);
        // The audit row must always be written, so free text that's too long is cut short here, and marked with an
        // ellipsis, rather than refused. A key or a hash is never cut: the API refuses those before they get here.
        parameters.Add("@Path", Shorten(entry.Path, MaxPathLength));
        parameters.Add("@StatusCode", (short)entry.StatusCode);
        parameters.Add("@Outcome", entry.Outcome.ToString());
        parameters.Add("@ProblemCode", entry.ProblemCode);
        parameters.Add("@IdempotencyKey", entry.IdempotencyKey);
        parameters.Add("@RequestHash", entry.RequestHash?.ToArray(), DbType.Binary, size: 32);
        parameters.Add("@TransactionId", entry.TransactionId);
        parameters.Add("@AccountId", entry.AccountId);
        parameters.Add("@DurationMs", entry.DurationMs);
        parameters.Add("@Detail", entry.Detail is null ? null : Shorten(entry.Detail, MaxDetailLength));

        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.usp_WriteAuditEntry", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    /// <summary>Every entry with this correlation ID, oldest first. Usually one: a correlation ID names one request.</summary>
    public async Task<IReadOnlyList<RecordedAuditEntry>> FindByCorrelationIdAsync(
        string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);

        const string sql = """
            SELECT Id, OccurredAt, CorrelationId, Actor, Action, Method, Path, StatusCode, Outcome, ProblemCode,
                   IdempotencyKey, RequestHash, TransactionId, AccountId, DurationMs, Detail
            FROM dbo.AuditLog
            WHERE CorrelationId = @CorrelationId
            ORDER BY Id;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            sql, new { CorrelationId = correlationId }, cancellationToken: cancellationToken));

        return
        [
            .. rows.Select(row => new RecordedAuditEntry(
                row.Id,
                row.OccurredAt,
                new AuditEntry(
                    row.CorrelationId, row.Actor, row.Action, row.Method, row.Path, row.StatusCode, Enum.Parse<AuditOutcome>(row.Outcome),
                    row.ProblemCode, row.IdempotencyKey, row.RequestHash, row.TransactionId, row.AccountId, row.DurationMs, row.Detail))),
        ];
    }

    private static string Shorten(string text, int maxLength) =>
        text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength - 1), "…");

    // A row exactly as SQL Server returns it. Dapper fills it by column name.
    private sealed class AuditRow
    {
        public long Id { get; init; }

        public DateTime OccurredAt { get; init; }

        public string CorrelationId { get; init; } = "";

        public string? Actor { get; init; }

        public string Action { get; init; } = "";

        public string Method { get; init; } = "";

        public string Path { get; init; } = "";

        public short StatusCode { get; init; }

        public string Outcome { get; init; } = "";

        public string? ProblemCode { get; init; }

        public string? IdempotencyKey { get; init; }

        public byte[]? RequestHash { get; init; }

        public long? TransactionId { get; init; }

        public long? AccountId { get; init; }

        public int DurationMs { get; init; }

        public string? Detail { get; init; }
    }
}