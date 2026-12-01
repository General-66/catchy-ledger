using System.Data;
using Dapper;
using Ledger.Domain;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure;

/// <summary>
/// The ledger in SQL Server. Money only moves through the two stored procedures; this class turns
/// domain objects into procedure calls and reads the results back. It opens a short-lived connection
/// per call: connection pooling makes that cheap. A write that SQL Server picks as a deadlock victim
/// is run again, as its <see cref="SqlRetryPolicy"/> says.
/// </summary>
public sealed class SqlLedger
{
    /// <summary>The longest description the Transactions table stores (nvarchar(200)).</summary>
    public const int MaxDescriptionLength = 200;

    /// <summary>The longest account code the Accounts table stores (varchar(20)).</summary>
    public const int MaxAccountCodeLength = 20;

    /// <summary>The longest account name the Accounts table stores (nvarchar(100)).</summary>
    public const int MaxAccountNameLength = 100;

    private readonly string _connectionString;
    private readonly SqlRetryPolicy _retryPolicy;

    public SqlLedger(string connectionString, SqlRetryPolicy? retryPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _retryPolicy = retryPolicy ?? SqlRetryPolicy.Default;
    }

    /// <summary>
    /// Opens an account, with a stored balance of zero, through dbo.usp_CreateAccount, and returns it with the Id
    /// SQL Server gave it. <paramref name="changedBy"/> is the caller opening it, recorded with the account's first
    /// version. A code already in use fails with error 2627 on UQ_Accounts_Code.
    /// </summary>
    public async Task<Account> CreateAccountAsync(
        string code, string name, AccountType type, Currency currency, bool allowOverdraft, string changedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(currency);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        // A stored procedure silently cuts a too-long value down to its parameter's size, as RequestInfo explains.
        ArgumentOutOfRangeException.ThrowIfGreaterThan(code.Length, MaxAccountCodeLength, nameof(code));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, MaxAccountNameLength, nameof(name));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(changedBy.Length, RequestInfo.MaxLength, nameof(changedBy));

        var parameters = new DynamicParameters();
        parameters.Add("@Code", code);
        parameters.Add("@Name", name);
        parameters.Add("@Type", type.ToString());
        parameters.Add("@Currency", currency.Code);
        parameters.Add("@AllowOverdraft", allowOverdraft);
        parameters.Add("@ChangedBy", changedBy);
        parameters.Add("@AccountId", dbType: DbType.Int64, direction: ParameterDirection.Output);

        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.usp_CreateAccount", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

        return new Account(parameters.Get<long>("@AccountId"), code, name, type, currency, allowOverdraft);
    }

    /// <summary>Finds an account by its Id, or returns null if there's none.</summary>
    public async Task<Account?> GetAccountAsync(long id, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT Id, Code, Name, Type, Currency, AllowOverdraft
            FROM dbo.Accounts
            WHERE Id = @Id;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var row = await connection.QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
            sql, new { Id = id }, cancellationToken: cancellationToken));

        return row is null
            ? null
            : new Account(row.Id, row.Code, row.Name, Enum.Parse<AccountType>(row.Type), Currency.FromCode(row.Currency), row.AllowOverdraft);
    }

    /// <summary>Finds an account by its code, such as 2000-0001, or returns null if there's none.</summary>
    public async Task<Account?> FindAccountByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(code.Length, MaxAccountCodeLength, nameof(code));

        const string sql = """
            SELECT Id, Code, Name, Type, Currency, AllowOverdraft
            FROM dbo.Accounts
            WHERE Code = @Code;
            """;

        // Sent as varchar(20), the column's own type, so SQL Server can seek UQ_Accounts_Code. A plain string goes as
        // nvarchar, and comparing nvarchar with a varchar column can turn that seek into a scan of every account.
        var parameters = new { Code = new DbString { Value = code, IsAnsi = true, Length = MaxAccountCodeLength } };

        await using var connection = new SqlConnection(_connectionString);
        var row = await connection.QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
            sql, parameters, cancellationToken: cancellationToken));

        return row is null
            ? null
            : new Account(row.Id, row.Code, row.Name, Enum.Parse<AccountType>(row.Type), Currency.FromCode(row.Currency), row.AllowOverdraft);
    }

    /// <summary>
    /// Changes an account's name, its overdraft setting, or both, through dbo.usp_UpdateAccount. Null leaves that one
    /// as it is. Returns false if nothing actually changed, and then no new version is written. An account that
    /// doesn't exist fails with error 50014.
    /// </summary>
    public async Task<bool> UpdateAccountAsync(
        long accountId, string? name, bool? allowOverdraft, string changedBy, CancellationToken cancellationToken = default)
    {
        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, MaxAccountNameLength, nameof(name));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(changedBy.Length, RequestInfo.MaxLength, nameof(changedBy));

        // The procedure takes the account's balance lock, like a posting, so it's retried after a deadlock like one.
        // Running it again is safe: it sets values, it doesn't add to them.
        return await _retryPolicy.ExecuteAsync(async () =>
        {
            var parameters = new DynamicParameters();
            parameters.Add("@AccountId", accountId);
            parameters.Add("@Name", name);
            parameters.Add("@AllowOverdraft", allowOverdraft);
            parameters.Add("@ChangedBy", changedBy);
            parameters.Add("@Changed", dbType: DbType.Boolean, direction: ParameterDirection.Output);

            await using var connection = new SqlConnection(_connectionString);
            await connection.ExecuteAsync(new CommandDefinition(
                "dbo.usp_UpdateAccount", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

            return parameters.Get<bool>("@Changed");
        }, cancellationToken);
    }

    /// <summary>
    /// Every version of an account, oldest first, from its temporal table: its name and overdraft setting, who made
    /// the version, and when it was in force. The current version has no end, so its ValidToUtc is null.
    /// </summary>
    public async Task<IReadOnlyList<AccountVersion>> GetAccountHistoryAsync(long accountId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT Name, AllowOverdraft, ChangedBy, ValidFrom, ValidTo
            FROM dbo.Accounts
            WHERE Id = @Id
            UNION ALL
            SELECT Name, AllowOverdraft, ChangedBy, ValidFrom, ValidTo
            FROM dbo.AccountsHistory
            WHERE Id = @Id
            ORDER BY ValidFrom, ValidTo;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var rows = await connection.QueryAsync<AccountVersionRow>(new CommandDefinition(
            sql, new { Id = accountId }, cancellationToken: cancellationToken));

        // The current version's ValidTo is the largest datetime2 there is, 9999-12-31: "no end yet".
        return [.. rows.Select(row => new AccountVersion(
            row.Name, row.AllowOverdraft, row.ChangedBy, row.ValidFrom, row.ValidTo.Year == 9999 ? null : row.ValidTo))];
    }


    /// <summary>
    /// Posts a balanced transaction through dbo.usp_PostTransaction and returns its new Id.
    /// The database checks every rule again, and that no account goes below zero that mustn't; if one fails,
    /// the SqlException's Number is one of <see cref="LedgerErrors"/>, such as InsufficientFunds.
    /// </summary>
    public async Task<long> PostAsync(Transaction transaction, RequestInfo request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            transaction.Description.Length, MaxDescriptionLength, nameof(transaction) + ".Description");

        using var lines = ToPostingLines(transaction);

        // Every attempt gets fresh parameters, because the output parameter belongs to the attempt that set it.
        return await _retryPolicy.ExecuteAsync(async () =>
        {
            var parameters = WithRequest(request);
            parameters.Add("@Description", transaction.Description);
            parameters.Add("@EffectiveDate", transaction.EffectiveDate.ToDateTime(TimeOnly.MinValue), DbType.Date);
            parameters.Add("@Lines", lines.AsTableValuedParameter("dbo.PostingLineList"));
            parameters.Add("@TransactionId", dbType: DbType.Int64, direction: ParameterDirection.Output);

            await using var connection = new SqlConnection(_connectionString);
            await connection.ExecuteAsync(new CommandDefinition(
                "dbo.usp_PostTransaction", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

            return parameters.Get<long>("@TransactionId");
        }, cancellationToken);
    }

    /// <summary>
    /// Posts the mirror image of a transaction through dbo.usp_ReverseTransaction and returns the reversal's Id.
    /// A transaction can be reversed only once, and a reversal can't be reversed.
    /// </summary>
    public async Task<long> ReverseAsync(
        long originalTransactionId, DateOnly effectiveDate, RequestInfo request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await _retryPolicy.ExecuteAsync(async () =>
        {
            var parameters = WithRequest(request);
            parameters.Add("@OriginalTransactionId", originalTransactionId);
            parameters.Add("@EffectiveDate", effectiveDate.ToDateTime(TimeOnly.MinValue), DbType.Date);
            parameters.Add("@TransactionId", dbType: DbType.Int64, direction: ParameterDirection.Output);

            await using var connection = new SqlConnection(_connectionString);
            await connection.ExecuteAsync(new CommandDefinition(
                "dbo.usp_ReverseTransaction", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));

            return parameters.Get<long>("@TransactionId");
        }, cancellationToken);
    }

    /// <summary>Reads a stored transaction and its lines, in the order they were posted, or returns null if there's none.</summary>
    public async Task<PostedTransaction?> GetTransactionAsync(long id, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT Id, CreatedBy, Description, EffectiveDate, CreatedAt, ReversesTransactionId
            FROM dbo.Transactions
            WHERE Id = @Id;

            SELECT Id, AccountId, AmountMinor, Currency
            FROM dbo.Postings
            WHERE TransactionId = @Id
            ORDER BY Id;
            """;

        await using var connection = new SqlConnection(_connectionString);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { Id = id }, cancellationToken: cancellationToken));

        var header = await results.ReadSingleOrDefaultAsync<TransactionRow>();
        var lines = await results.ReadAsync<PostingRow>();
        if (header is null)
        {
            return null;
        }

        return new PostedTransaction(
            header.Id,
            header.CreatedBy,
            header.Description,
            DateOnly.FromDateTime(header.EffectiveDate),
            header.CreatedAt,
            header.ReversesTransactionId,
            [.. lines.Select(line => new PostedLine(line.Id, line.AccountId, line.AmountMinor, line.Currency))]);
    }

    /// <summary>
    /// An account's balance as stored, from dbo.AccountBalances: the sum of every posting on it, signs included, kept
    /// up to date in the same database transaction as each posting. Read it the way a person would with
    /// <see cref="Account.BalanceOnNormalSide"/>. Under read-committed snapshot this never waits for a posting.
    /// </summary>
    public async Task<Money> GetStoredBalanceAsync(Account account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        const string sql = """
            SELECT BalanceMinor
            FROM dbo.AccountBalances
            WHERE AccountId = @AccountId;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var amountMinor = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            sql, new { AccountId = account.Id }, cancellationToken: cancellationToken));

        return amountMinor is { } stored
            ? new Money(stored, account.Currency)
            : throw new InvalidOperationException($"Account {account.Id} has no stored balance. Open accounts with usp_CreateAccount.");
    }

    /// <summary>
    /// Finds several accounts in one round trip, keyed by Id. An Id with no account is simply missing from the result,
    /// which is how the API spots a posting line that names an account that doesn't exist.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, Account>> GetAccountsAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        long[] distinctIds = [.. ids.Distinct()];
        if (distinctIds.Length == 0)
        {
            return new Dictionary<long, Account>();
        }

        // Dapper expands "IN @Ids" into one parameter per Id: IN (@Ids1, @Ids2, ...).
        const string sql = """
            SELECT Id, Code, Name, Type, Currency, AllowOverdraft
            FROM dbo.Accounts
            WHERE Id IN @Ids;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var rows = await connection.QueryAsync<AccountRow>(new CommandDefinition(
            sql, new { Ids = distinctIds }, cancellationToken: cancellationToken));

        return rows.ToDictionary(
            row => row.Id,
            row => new Account(row.Id, row.Code, row.Name, Enum.Parse<AccountType>(row.Type), Currency.FromCode(row.Currency), row.AllowOverdraft));
    }

    /// <summary>
    /// Finds the transaction a caller already posted with this Idempotency-Key, or returns null if the key is new.
    /// The request hash comes with it, so the API can tell a retry from a different request that reuses the key.
    /// </summary>
    public async Task<IdempotencyRecord?> FindByIdempotencyKeyAsync(
        string createdBy, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(createdBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        // UQ_Transactions_CreatedBy_IdempotencyKey makes this an index seek, and guarantees at most one row.
        const string sql = """
            SELECT Id, RequestHash
            FROM dbo.Transactions
            WHERE CreatedBy = @CreatedBy AND IdempotencyKey = @IdempotencyKey;
            """;

        await using var connection = new SqlConnection(_connectionString);
        var row = await connection.QuerySingleOrDefaultAsync<IdempotencyRow>(new CommandDefinition(
            sql, new { CreatedBy = createdBy, IdempotencyKey = idempotencyKey }, cancellationToken: cancellationToken));

        return row is null ? null : new IdempotencyRecord(row.Id, row.RequestHash);
    }

    /// <summary>Proves the app can reach the books with its own login. The /health endpoint calls this.</summary>
    public async Task CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT TOP (1) 1 FROM dbo.Postings;", cancellationToken: cancellationToken));
    }

    // The three values every write carries, as procedure parameters.
    private static DynamicParameters WithRequest(RequestInfo request)
    {
        var parameters = new DynamicParameters();
        parameters.Add("@CreatedBy", request.CreatedBy);
        parameters.Add("@IdempotencyKey", request.IdempotencyKey);
        parameters.Add("@RequestHash", request.RequestHash.ToArray(), DbType.Binary, size: 32);
        return parameters;
    }

    // Builds the table-valued parameter. Its columns must be in the same order as dbo.PostingLineList,
    // because SQL Server matches them by position, not by name.
    private static DataTable ToPostingLines(Transaction transaction)
    {
        var table = new DataTable();
        table.Columns.Add("LineNumber", typeof(int));
        table.Columns.Add("AccountId", typeof(long));
        table.Columns.Add("AmountMinor", typeof(long));
        table.Columns.Add("Currency", typeof(string));

        var lineNumber = 1;
        foreach (var posting in transaction.Postings)
        {
            table.Rows.Add(lineNumber++, posting.Account.Id, posting.Amount.AmountMinor, posting.Amount.Currency.Code);
        }

        return table;
    }

    // Rows exactly as SQL Server returns them. Dapper fills these by column name.
    private sealed class AccountRow
    {
        public long Id { get; init; }

        public string Code { get; init; } = "";

        public string Name { get; init; } = "";

        public string Type { get; init; } = "";

        public string Currency { get; init; } = "";

        public bool AllowOverdraft { get; init; }
    }

    private sealed class TransactionRow
    {
        public long Id { get; init; }

        public string CreatedBy { get; init; } = "";

        public string Description { get; init; } = "";

        public DateTime EffectiveDate { get; init; }

        public DateTime CreatedAt { get; init; }

        public long? ReversesTransactionId { get; init; }
    }

    private sealed class PostingRow
    {
        public long Id { get; init; }

        public long AccountId { get; init; }

        public long AmountMinor { get; init; }

        public string Currency { get; init; } = "";
    }

    private sealed class IdempotencyRow
    {
        public long Id { get; init; }

        public byte[] RequestHash { get; init; } = [];
    }

    private sealed class AccountVersionRow
    {
        public string Name { get; init; } = "";

        public bool AllowOverdraft { get; init; }

        public string? ChangedBy { get; init; }

        public DateTime ValidFrom { get; init; }

        public DateTime ValidTo { get; init; }
    }
}