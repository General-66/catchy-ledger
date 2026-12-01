using System.Data;
using Dapper;
using Ledger.Domain;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure;

/// <summary>
/// The reports: an account's balance as of a date, its statement for a period, and the trial balance. Every report
/// adds up postings, the source of truth, by their effective date, so any day in the past can be reported exactly as
/// the books stand now. Nothing is ever changed or deleted, so a report run twice for the same day gives the same
/// answer unless a later transaction was deliberately dated into that day.
/// </summary>
public sealed class SqlReports
{
    private readonly string _connectionString;

    public SqlReports(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>An account's balance, as stored, at the end of a day: every posting whose effective date is on or before it.</summary>
    public async Task<Money> BalanceAsOfAsync(Account account, DateOnly asOf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        // IX_Postings_AccountId (0003) finds the account's postings; each one's transaction is a seek on its primary key.
        const string sql = """
            SELECT COALESCE(SUM(p.AmountMinor), 0)
            FROM dbo.Postings AS p
            JOIN dbo.Transactions AS t ON t.Id = p.TransactionId
            WHERE p.AccountId = @AccountId AND t.EffectiveDate <= @AsOf;
            """;

        var parameters = new DynamicParameters();
        parameters.Add("@AccountId", account.Id);
        parameters.Add("@AsOf", AsDate(asOf), DbType.Date);

        await using var connection = new SqlConnection(_connectionString);
        var amountMinor = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            sql, parameters, cancellationToken: cancellationToken));

        return new Money(amountMinor, account.Currency);
    }

    /// <summary>
    /// An account's statement from the start of <paramref name="from"/> to the end of <paramref name="to"/>, through
    /// dbo.usp_GetAccountStatement, which reads both halves from one SNAPSHOT of the books.
    /// </summary>
    public async Task<AccountStatement> StatementAsync(Account account, DateOnly from, DateOnly to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(from, to, nameof(from));

        var parameters = new DynamicParameters();
        parameters.Add("@AccountId", account.Id);
        parameters.Add("@From", AsDate(from), DbType.Date);
        parameters.Add("@To", AsDate(to), DbType.Date);

        await using var connection = new SqlConnection(_connectionString);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            "dbo.usp_GetAccountStatement", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

        var openingMinor = await results.ReadSingleAsync<long>();
        var rows = await results.ReadAsync<StatementRow>();

        var currency = account.Currency;
        StatementLine[] lines =
        [
            .. rows.Select(row => new StatementLine(
                row.TransactionId,
                DateOnly.FromDateTime(row.EffectiveDate),
                row.Description,
                row.ReversesTransactionId,
                row.PostingId,
                new Money(row.AmountMinor, currency),
                new Money(checked(openingMinor + row.RunningMinor), currency))),
        ];

        var opening = new Money(openingMinor, currency);
        return new AccountStatement(account, from, to, opening, lines, lines.Length == 0 ? opening : lines[^1].BalanceAfter);
    }

    /// <summary>
    /// The trial balance in one currency at the end of a day: every account with a balance that isn't zero, ordered by
    /// code. One SELECT, so it reads the books at one moment.
    /// </summary>
    public async Task<TrialBalance> TrialBalanceAsync(Currency currency, DateOnly asOf, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currency);

        const string sql = """
            SELECT a.Id AS AccountId, a.Code, a.Name, a.Type, SUM(p.AmountMinor) AS BalanceMinor
            FROM dbo.Postings AS p
            JOIN dbo.Transactions AS t ON t.Id = p.TransactionId
            JOIN dbo.Accounts AS a ON a.Id = p.AccountId
            WHERE p.Currency = @Currency AND t.EffectiveDate <= @AsOf
            GROUP BY a.Id, a.Code, a.Name, a.Type
            HAVING SUM(p.AmountMinor) <> 0
            ORDER BY a.Code;
            """;

        var parameters = new DynamicParameters();
        parameters.Add("@Currency", currency.Code);
        parameters.Add("@AsOf", AsDate(asOf), DbType.Date);

        await using var connection = new SqlConnection(_connectionString);
        var rows = await connection.QueryAsync<TrialBalanceRow>(new CommandDefinition(
            sql, parameters, cancellationToken: cancellationToken));

        return new TrialBalance(
            asOf,
            currency,
            [.. rows.Select(row => new TrialBalanceLine(
                row.AccountId, row.Code, row.Name, Enum.Parse<AccountType>(row.Type), new Money(row.BalanceMinor, currency)))]);
    }

    // Dates go in as a DateTime marked DbType.Date, the same way SqlLedger sends them.
    private static DateTime AsDate(DateOnly date) => date.ToDateTime(TimeOnly.MinValue);

    private sealed class StatementRow
    {
        public long TransactionId { get; init; }

        public DateTime EffectiveDate { get; init; }

        public string Description { get; init; } = "";

        public long? ReversesTransactionId { get; init; }

        public long PostingId { get; init; }

        public long AmountMinor { get; init; }

        public long RunningMinor { get; init; }
    }

    private sealed class TrialBalanceRow
    {
        public long AccountId { get; init; }

        public string Code { get; init; } = "";

        public string Name { get; init; } = "";

        public string Type { get; init; } = "";

        public long BalanceMinor { get; init; }
    }
}
