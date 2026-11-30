using System.Globalization;
using Ledger.Api.Accounts;
using Ledger.Api.Errors;
using Ledger.Api.Transactions;
using Ledger.Domain;
using Ledger.Infrastructure;

namespace Ledger.Api.Reports;

/// <summary>An account's balance at the end of a day.</summary>
public sealed record BalanceAsOfResponse(long AccountId, string Code, DateOnly AsOf, BalanceResponse Balance);

/// <summary>
/// An account's statement: the balance it opened the period with, each posting with the balance straight after it,
/// and the balance it closed with. Closing is always Opening plus every line.
/// </summary>
public sealed record StatementResponse(
    long AccountId,
    string Code,
    string Name,
    string Currency,
    DateOnly From,
    DateOnly To,
    BalanceResponse Opening,
    IReadOnlyList<StatementLineResponse> Lines,
    BalanceResponse Closing)
{
    public static StatementResponse Of(AccountStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        var account = statement.Account;
        return new StatementResponse(
            account.Id,
            account.Code,
            account.Name,
            account.Currency.Code,
            statement.From,
            statement.To,
            BalanceResponse.Of(account, statement.Opening),
            [.. statement.Lines.Select(line => new StatementLineResponse(
                line.TransactionId,
                line.EffectiveDate,
                line.Description,
                line.ReversesTransactionId,
                line.Amount.IsPositive ? PostingSide.Debit : PostingSide.Credit,
                Math.Abs(line.Amount.AmountMinor),
                BalanceResponse.Of(account, line.BalanceAfter)))],
            BalanceResponse.Of(account, statement.Closing));
    }
}

/// <summary>One posting on a statement, read the way it was sent: a side and a positive amount.</summary>
public sealed record StatementLineResponse(
    long TransactionId,
    DateOnly EffectiveDate,
    string Description,
    long? ReversesTransactionId,
    PostingSide Side,
    long AmountMinor,
    BalanceResponse BalanceAfter);

/// <summary>
/// The trial balance: every account with a balance, in two columns. An account with a debit balance shows it under
/// debits, one with a credit balance under credits. The two totals are always equal; Balanced says so.
/// </summary>
public sealed record TrialBalanceResponse(
    DateOnly AsOf,
    string Currency,
    IReadOnlyList<TrialBalanceLineResponse> Accounts,
    long TotalDebitsMinor,
    long TotalCreditsMinor,
    bool Balanced)
{
    public static TrialBalanceResponse Of(TrialBalance trialBalance)
    {
        ArgumentNullException.ThrowIfNull(trialBalance);

        return new TrialBalanceResponse(
            trialBalance.AsOf,
            trialBalance.Currency.Code,
            [.. trialBalance.Lines.Select(line => new TrialBalanceLineResponse(
                line.AccountId,
                line.Code,
                line.Name,
                line.Type,
                line.Balance.IsPositive ? line.Balance.AmountMinor : 0,
                line.Balance.IsNegative ? -line.Balance.AmountMinor : 0))],
            trialBalance.TotalDebits.AmountMinor,
            trialBalance.TotalCredits.AmountMinor,
            trialBalance.IsBalanced);
    }
}

/// <summary>One account on the trial balance. One of the two amounts is always zero.</summary>
public sealed record TrialBalanceLineResponse(long AccountId, string Code, string Name, AccountType Type, long DebitMinor, long CreditMinor);

/// <summary>Reading dates from the query string, such as ?asOf=2026-11-30.</summary>
public static class ReportDates
{
    /// <summary>The longest period one statement covers. Longer ones would be slow and huge; ask for one year at a time.</summary>
    public const int MaxStatementDays = 366;

    /// <summary>
    /// The date in a query-string value written as yyyy-MM-dd, or <paramref name="fallback"/> if there's none.
    /// A value that isn't a date adds a 400 error for <paramref name="field"/>.
    /// </summary>
    public static DateOnly Read(ValidationErrors errors, string field, string? value, DateOnly fallback)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (string.IsNullOrEmpty(value))
        {
            return fallback;
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        errors.Add(field, "Use a date written as yyyy-MM-dd, such as 2026-11-30.");
        return fallback;
    }
}