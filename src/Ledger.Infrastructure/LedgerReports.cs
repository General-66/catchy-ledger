using Ledger.Domain;

namespace Ledger.Infrastructure;

/// <summary>
/// An account's statement for a period: the balance before its first day, every posting in it with the balance after
/// that posting, and the balance at the end of its last day. Every amount is stored-sign, like the postings themselves.
/// </summary>
public sealed record AccountStatement(
    Account Account, DateOnly From, DateOnly To, Money Opening, IReadOnlyList<StatementLine> Lines, Money Closing);

/// <summary>One posting on a statement, and the account's balance straight after it.</summary>
public sealed record StatementLine(
    long TransactionId,
    DateOnly EffectiveDate,
    string Description,
    long? ReversesTransactionId,
    long PostingId,
    Money Amount,
    Money BalanceAfter);

/// <summary>
/// Every account's balance in one currency as of the end of a day. The balances always add up to zero: that's the
/// double-entry rule, checked across the whole set of books at once.
/// </summary>
public sealed record TrialBalance(DateOnly AsOf, Currency Currency, IReadOnlyList<TrialBalanceLine> Lines)
{
    /// <summary>The total of the balances on the debit side: the positive ones.</summary>
    public Money TotalDebits => Lines.Where(line => line.Balance.IsPositive)
        .Aggregate(Money.Zero(Currency), (total, line) => total + line.Balance);

    /// <summary>The total of the balances on the credit side, as a positive amount.</summary>
    public Money TotalCredits => -Lines.Where(line => line.Balance.IsNegative)
        .Aggregate(Money.Zero(Currency), (total, line) => total + line.Balance);

    /// <summary>True when debits equal credits: the sum of every balance is zero.</summary>
    public bool IsBalanced => TotalDebits == TotalCredits;
}

/// <summary>One account on a trial balance, with its balance as stored: positive is a debit balance, negative a credit.</summary>
public sealed record TrialBalanceLine(long AccountId, string Code, string Name, AccountType Type, Money Balance);