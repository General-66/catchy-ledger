using Ledger.Api.Audit;
using Ledger.Api.Authentication;
using Ledger.Api.Errors;
using Ledger.Domain;
using Ledger.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Ledger.Api.Accounts;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/accounts").WithTags("Accounts");

        accounts.MapPost("", CreateAsync)
            .RequireAuthorization(LedgerPolicies.Write)
            .WithName("CreateAccount")
            .WithSummary("Open an account")
            .WithDescription("Adds an account to the chart of accounts. The code is the account's natural key: "
                + "retrying a request that timed out can't open a second account, it gets a 409 instead.")
            .Produces<AccountResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        accounts.MapGet("", FindByCodeAsync)
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("FindAccountByCode")
            .WithSummary("Find an account by its code")
            .WithDescription("People know accounts by their codes, such as 1000 for Bank or 2000-0001 for a wallet. Look "
                + "one up here, as in ?code=1000, to learn the account's Id, which every other endpoint takes.")
            .Produces<AccountResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapGet("/{id:long}", GetAsync)
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetAccount")
            .WithSummary("An account and its current balance")
            .WithDescription("The balance is stored, and updated in the same database transaction as every posting, "
                + "so it always equals the sum of the account's postings.")
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapPatch("/{id:long}", UpdateAsync)
            .RequireAuthorization(LedgerPolicies.Write)
            .WithName("UpdateAccount")
            .WithSummary("Rename an account, or change whether it may be overdrawn")
            .WithDescription("Send name, allowOverdraft or both; a field left out stays as it is. Code, type and currency "
                + "never change. Every change is kept, with who made it: see GET /accounts/{id}/history. Sending the "
                + "same values again changes nothing, so a retry is safe without an Idempotency-Key.")
            .Produces<AccountResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapGet("/{id:long}/history", HistoryAsync)
            .RequireAuthorization(LedgerPolicies.Read)
            .WithName("GetAccountHistory")
            .WithSummary("Every version of an account's details")
            .WithDescription("Each name and overdraft setting the account has had, who set it, and when it was in force, "
                + "kept by SQL Server's temporal table. Balances aren't here: they come from the postings.")
            .Produces<AccountHistoryResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> CreateAsync(
        CreateAccountRequest request, HttpContext http, SqlLedger ledger, CancellationToken cancellationToken)
    {
        var errors = request.Validate();
        if (errors.Any)
        {
            return Problems.Validation(errors);
        }

        try
        {
            var account = await ledger.CreateAccountAsync(
                request.Code, request.Name, request.Type, Currency.FromCode(request.Currency), request.AllowOverdraft,
                CallerOf(http), cancellationToken);

            http.Audit().AccountId = account.Id;
            return TypedResults.Created($"/accounts/{account.Id}", AccountResponse.From(account, Money.Zero(account.Currency)));
        }
        catch (SqlException error) when (error.Number == LedgerErrors.DuplicateKey && error.Message.Contains("UQ_Accounts_Code"))
        {
            return Problems.Result(StatusCodes.Status409Conflict, ProblemCodes.DuplicateAccountCode,
                "Account code already in use", $"An account with code '{request.Code}' already exists.");
        }
    }

    private static async Task<IResult> FindByCodeAsync(string? code, HttpContext http, SqlLedger ledger, CancellationToken cancellationToken)
    {
        if (!AccountValidation.IsValidCode(code))
        {
            var errors = new ValidationErrors();
            errors.Add("code", AccountValidation.CodeRule);
            return Problems.Validation(errors);
        }

        var account = await ledger.FindAccountByCodeAsync(code, cancellationToken);
        if (account is null)
        {
            return Problems.Result(StatusCodes.Status404NotFound, ProblemCodes.AccountNotFound,
                "Account not found", $"No account has the code '{code}'.");
        }

        http.Audit().AccountId = account.Id;
        var storedBalance = await ledger.GetStoredBalanceAsync(account, cancellationToken);
        return TypedResults.Ok(AccountResponse.From(account, storedBalance));
    }

    private static async Task<IResult> GetAsync(long id, HttpContext http, SqlLedger ledger, CancellationToken cancellationToken)
    {
        http.Audit().AccountId = id;

        var account = await ledger.GetAccountAsync(id, cancellationToken);
        if (account is null)
        {
            return Problems.AccountNotFound(id);
        }

        var storedBalance = await ledger.GetStoredBalanceAsync(account, cancellationToken);
        return TypedResults.Ok(AccountResponse.From(account, storedBalance));
    }

    private static async Task<IResult> UpdateAsync(
        long id, UpdateAccountRequest request, HttpContext http, SqlLedger ledger, CancellationToken cancellationToken)
    {
        http.Audit().AccountId = id;

        var errors = request.Validate();
        if (errors.Any)
        {
            return Problems.Validation(errors);
        }

        // An account that doesn't exist makes the procedure throw 50014, which LedgerExceptionHandler answers with a 404.
        await ledger.UpdateAccountAsync(id, request.Name, request.AllowOverdraft, CallerOf(http), cancellationToken);

        var account = await ledger.GetAccountAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"Account {id} was changed but can't be read back.");
        var storedBalance = await ledger.GetStoredBalanceAsync(account, cancellationToken);
        return TypedResults.Ok(AccountResponse.From(account, storedBalance));
    }

    private static async Task<IResult> HistoryAsync(long id, HttpContext http, SqlLedger ledger, CancellationToken cancellationToken)
    {
        http.Audit().AccountId = id;

        var account = await ledger.GetAccountAsync(id, cancellationToken);
        if (account is null)
        {
            return Problems.AccountNotFound(id);
        }

        var versions = await ledger.GetAccountHistoryAsync(id, cancellationToken);
        return TypedResults.Ok(AccountHistoryResponse.From(account, versions));
    }

    // The caller named by the API key. Only authenticated callers reach these endpoints.
    private static string CallerOf(HttpContext http) =>
        http.User.Identity?.Name ?? throw new InvalidOperationException("Only callers with an API key reach this endpoint.");
}
