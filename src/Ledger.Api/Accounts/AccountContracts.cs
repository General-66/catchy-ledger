using System.Diagnostics.CodeAnalysis;
using Ledger.Api.Errors;
using Ledger.Domain;
using Ledger.Infrastructure;

namespace Ledger.Api.Accounts;

/// <summary>The body of POST /accounts. Every field is required: a wallet must say out loud that it can't be overdrawn.</summary>
public sealed record CreateAccountRequest(string Code, string Name, AccountType Type, string Currency, bool AllowOverdraft);

/// <summary>
/// The body of PATCH /accounts/{id}: a new name, a new overdraft setting, or both. A field left out, or sent as null,
/// stays as it is. Code, type and currency can't be changed: every posting on the account was made on their meaning.
/// </summary>
public sealed record UpdateAccountRequest(string? Name = null, bool? AllowOverdraft = null);

/// <summary>An account, with its balance as stored and as a person would read it.</summary>
public sealed record AccountResponse(
    long Id,
    string Code,
    string Name,
    AccountType Type,
    NormalSide NormalSide,
    string Currency,
    bool AllowOverdraft,
    BalanceResponse Balance)
{
    public static AccountResponse From(Account account, Money storedBalance) => new(
        account.Id,
        account.Code,
        account.Name,
        account.Type,
        account.NormalSide,
        account.Currency.Code,
        account.AllowOverdraft,
        BalanceResponse.Of(account, storedBalance));
}

/// <summary>
/// A balance three ways. StoredMinor is the sum of the postings, signs and all: a funded wallet is -50000.
/// OnNormalSideMinor and Formatted read it on the account's normal side: 50000 and "ZAR 500.00".
/// </summary>
public sealed record BalanceResponse(long StoredMinor, long OnNormalSideMinor, string Formatted)
{
    public static BalanceResponse Of(Account account, Money storedBalance)
    {
        ArgumentNullException.ThrowIfNull(account);
        var onNormalSide = account.BalanceOnNormalSide(storedBalance);
        return new BalanceResponse(storedBalance.AmountMinor, onNormalSide.AmountMinor, onNormalSide.ToString());
    }
}

/// <summary>Every version of an account's details, oldest first.</summary>
public sealed record AccountHistoryResponse(long AccountId, string Code, IReadOnlyList<AccountVersionResponse> Versions)
{
    public static AccountHistoryResponse From(Account account, IReadOnlyList<AccountVersion> versions) =>
        new(account.Id, account.Code, [.. versions.Select(AccountVersionResponse.From)]);
}

/// <summary>
/// One version of an account's details: in force from ValidFrom until ValidTo, or still in force when ValidTo is null.
/// ChangedBy is the caller who made it; null for a version from before Phase 5, when nobody recorded it.
/// </summary>
public sealed record AccountVersionResponse(string Name, bool AllowOverdraft, string? ChangedBy, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo)
{
    public static AccountVersionResponse From(AccountVersion version) => new(
        version.Name,
        version.AllowOverdraft,
        version.ChangedBy,
        Utc(version.ValidFromUtc),
        version.ValidToUtc is { } validTo ? Utc(validTo) : null);

    // SQL Server keeps temporal periods in UTC, without a time zone. Say so in the JSON: +00:00.
    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}

public static class AccountValidation
{
    /// <summary>The longest code the Accounts table stores (varchar(20)).</summary>
    public const int MaxCodeLength = 20;

    /// <summary>The longest name the Accounts table stores (nvarchar(100)).</summary>
    public const int MaxNameLength = 100;

    /// <summary>What an account code may look like, as an error message says it.</summary>
    public static readonly string CodeRule = $"Use 1 to {MaxCodeLength} letters, digits or hyphens, such as 2000-0001.";

    /// <summary>
    /// True for a code the Accounts table can hold: 1 to 20 letters, digits or hyphens. Code is a varchar column, which
    /// holds plain ASCII only: SQL Server would quietly turn any other character into '?'. So those are refused here.
    /// </summary>
    public static bool IsValidCode([NotNullWhen(true)] string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.Length <= MaxCodeLength && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static ValidationErrors Validate(this CreateAccountRequest request)
    {
        var errors = new ValidationErrors();
        if (!IsValidCode(request.Code))
        {
            errors.Add("code", CodeRule);
        }

        errors.RequireText("name", request.Name, MaxNameLength);
        if (!Enum.IsDefined(request.Type))
        {
            errors.Add("type", "Use Asset, Liability, Equity, Income or Expense.");
        }

        errors.RequireCurrency("currency", request.Currency);
        return errors;
    }

    public static ValidationErrors Validate(this UpdateAccountRequest request)
    {
        var errors = new ValidationErrors();
        if (request.Name is null && request.AllowOverdraft is null)
        {
            errors.Add("body", "Send name, allowOverdraft or both.");
        }
        else if (request.Name is not null)
        {
            errors.RequireText("name", request.Name, MaxNameLength);
        }

        return errors;
    }
}
