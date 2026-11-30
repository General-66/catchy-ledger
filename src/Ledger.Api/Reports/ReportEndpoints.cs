using Ledger.Api.Accounts;
using Ledger.Api.Audit;
using Ledger.Api.Authentication;
using Ledger.Api.Errors;
using Ledger.Domain;
using Ledger.Infrastructure;

namespace Ledger.Api.Reports;

/// <summary>
/// The reports: an account's balance as of a date, its statement, and the trial balance. Dates are effective dates,
/// the day a transaction counts for, written yyyy-MM-dd. Every report adds up postings, so it works for any past day.
/// </summary>
public static class ReportEndpoints
{
    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/accounts").WithTags("Reports");

        accounts.MapGet("/{id:long}/balance", BalanceAsync)
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetBalanceAsOf")
            .WithSummary("An account's balance at the end of a day")
            .WithDescription("Adds up every posting whose effective date is on or before asOf (yyyy-MM-dd; today in "
                + "South Africa if left out). Nothing in the books is ever changed or deleted, so any past day can be reported.")
            .Produces<BalanceAsOfResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapGet("/{id:long}/statement", StatementAsync)
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetStatement")
            .WithSummary("An account's statement, with a running balance")
            .WithDescription("The opening balance, every posting from the start of from to the end of to with the balance "
                + "after it, and the closing balance. Leave out to for today in South Africa and from for the first of "
                + "to's month. At most 366 days.")
            .Produces<StatementResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/reports/trial-balance", TrialBalanceAsync)
            .WithTags("Reports")
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetTrialBalance")
            .WithSummary("The trial balance")
            .WithDescription("Every account with a balance in one currency (ZAR if left out) at the end of asOf, in debit "
                + "and credit columns. The two totals are always equal: that's double entry, checked across all the books.")
            .Produces<TrialBalanceResponse>()
            .ProducesValidationProblem();

        return app;
    }

    private static async Task<IResult> BalanceAsync(
        long id, string? asOf, HttpContext http, SqlLedger ledger, SqlReports reports, BusinessCalendar calendar, CancellationToken cancellationToken)
    {
        http.Audit().AccountId = id;

        var errors = new ValidationErrors();
        var date = ReportDates.Read(errors, "asOf", asOf, calendar.Today);
        if (errors.Any)
        {
            return Problems.Validation(errors);
        }

        var account = await ledger.GetAccountAsync(id, cancellationToken);
        if (account is null)
        {
            return Problems.AccountNotFound(id);
        }

        var balance = await reports.BalanceAsOfAsync(account, date, cancellationToken);
        return TypedResults.Ok(new BalanceAsOfResponse(account.Id, account.Code, date, BalanceResponse.Of(account, balance)));
    }

    private static async Task<IResult> StatementAsync(
        long id, string? from, string? to, HttpContext http, SqlLedger ledger, SqlReports reports, BusinessCalendar calendar,
        CancellationToken cancellationToken)
    {
        http.Audit().AccountId = id;

        var errors = new ValidationErrors();
        var toDate = ReportDates.Read(errors, "to", to, calendar.Today);
        var fromDate = ReportDates.Read(errors, "from", from, new DateOnly(toDate.Year, toDate.Month, 1));
        if (!errors.Any && fromDate > toDate)
        {
            errors.Add("from", "Must be on or before to.");
        }
        else if (!errors.Any && toDate.DayNumber - fromDate.DayNumber >= ReportDates.MaxStatementDays)
        {
            errors.Add("to", $"A statement covers at most {ReportDates.MaxStatementDays} days.");
        }

        if (errors.Any)
        {
            return Problems.Validation(errors);
        }

        var account = await ledger.GetAccountAsync(id, cancellationToken);
        if (account is null)
        {
            return Problems.AccountNotFound(id);
        }

        var statement = await reports.StatementAsync(account, fromDate, toDate, cancellationToken);
        return TypedResults.Ok(StatementResponse.Of(statement));
    }

    private static async Task<IResult> TrialBalanceAsync(
        string? asOf, string? currency, SqlReports reports, BusinessCalendar calendar, CancellationToken cancellationToken)
    {
        var errors = new ValidationErrors();
        var date = ReportDates.Read(errors, "asOf", asOf, calendar.Today);
        // The operator's books are in rand. A trial balance adds up one currency: rand and dollars don't sum.
        var code = string.IsNullOrEmpty(currency) ? Currency.ZAR.Code : currency;
        errors.RequireCurrency("currency", code);
        if (errors.Any)
        {
            return Problems.Validation(errors);
        }

        var trialBalance = await reports.TrialBalanceAsync(Currency.FromCode(code), date, cancellationToken);
        return TypedResults.Ok(TrialBalanceResponse.Of(trialBalance));
    }
}