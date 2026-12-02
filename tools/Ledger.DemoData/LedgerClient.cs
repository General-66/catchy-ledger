using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ledger.DemoData;

/// <summary>One line of a transaction: an account, Debit or Credit, and a positive amount in cents.</summary>
internal sealed record Line(long AccountId, string Side, long AmountMinor);

/// <summary>
/// The few API calls the demo needs, each sent with the Write key and checked. It talks to the API over HTTP, the
/// way any client would, so it needs nothing from the ledger's own projects.
/// </summary>
internal sealed class LedgerClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    public LedgerClient(Uri baseAddress, string writeKey)
    {
        // Three minutes: on Azure's free tiers the first request after a quiet spell waits for the app to start and
        // the database to resume, which can take more than a minute.
        _http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromMinutes(3) };
        _http.DefaultRequestHeaders.Add("X-Api-Key", writeKey);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Asks /health until the API and its database both answer.</summary>
    public async Task WakeUpAsync()
    {
        Console.Write("Waking the API and its database. On the free tiers this can take a couple of minutes ");

        for (var attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                using var response = await _http.GetAsync("/health");
                if (response.IsSuccessStatusCode)
                {
                    Console.WriteLine(" awake.");
                    return;
                }
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                // Not answering yet: try again shortly.
            }

            Console.Write('.');
            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        throw new InvalidOperationException("/health never said Healthy. On Azure, the app's log stream says why.");
    }

    /// <summary>Finds a customer wallet by its code, or opens it if there's none. Returns its Id.</summary>
    public async Task<long> OpenWalletAsync(string code, string name)
    {
        using var found = await _http.GetAsync($"/accounts?code={Uri.EscapeDataString(code)}");
        if (found.StatusCode == HttpStatusCode.OK)
        {
            var existing = await ReadAsync<AccountReply>(found);
            Console.WriteLine($"  {code,-12} {existing.Name}: already open, account {existing.Id}");
            return existing.Id;
        }

        await ExpectAsync(found, HttpStatusCode.NotFound);

        using var opened = await _http.PostAsJsonAsync(
            "/accounts", new { code, name, type = "Liability", currency = "ZAR", allowOverdraft = false }, Json);
        await ExpectAsync(opened, HttpStatusCode.Created);

        var account = await ReadAsync<AccountReply>(opened);
        Console.WriteLine($"  {code,-12} {name}: opened as account {account.Id}");
        return account.Id;
    }

    /// <summary>Posts a transaction, or gets it back if this Idempotency-Key already posted it. Returns its Id.</summary>
    public async Task<long> PostAsync(string idempotencyKey, DateOnly effectiveDate, string description, params Line[] lines)
    {
        using var request = TransactionRequest(idempotencyKey, effectiveDate, description, lines, correlationId: null);
        using var response = await _http.SendAsync(request);
        await ExpectAsync(response, HttpStatusCode.Created);

        var transaction = await ReadAsync<TransactionReply>(response);
        Report(effectiveDate, description, response, transaction.Id);
        return transaction.Id;
    }

    /// <summary>Reverses a transaction, or gets the reversal back if this Idempotency-Key already made it.</summary>
    public async Task ReverseAsync(string idempotencyKey, long transactionId, DateOnly effectiveDate)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/transactions/{transactionId}/reverse")
        {
            Content = JsonContent.Create(new { effectiveDate }, options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await _http.SendAsync(request);
        await ExpectAsync(response, HttpStatusCode.Created);

        var reversal = await ReadAsync<TransactionReply>(response);
        Report(effectiveDate, $"Reversal of transaction {transactionId}", response, reversal.Id);
    }

    /// <summary>Sends a bet the wallet can't cover, and checks the API refuses it for insufficient funds.</summary>
    public async Task ExpectRefusalAsync(
        string idempotencyKey, string correlationId, DateOnly effectiveDate, string description, params Line[] lines)
    {
        using var request = TransactionRequest(idempotencyKey, effectiveDate, description, lines, correlationId);
        using var response = await _http.SendAsync(request);
        await ExpectAsync(response, HttpStatusCode.UnprocessableEntity);

        var problem = await ReadAsync<ProblemReply>(response);
        if (problem.Code != "InsufficientFunds")
        {
            throw new InvalidOperationException($"Expected InsufficientFunds, got {problem.Code}: {problem.Detail}");
        }

        Console.WriteLine($"  {DayOf(effectiveDate)}  {description,-44} refused: InsufficientFunds, as intended");
        Console.WriteLine($"          Its audit row: GET /audit?correlationId={correlationId}");
    }

    /// <summary>Renames an account. Sending the name it already has changes nothing, so this is safe to repeat.</summary>
    public async Task RenameAsync(long accountId, string name)
    {
        using var response = await _http.PatchAsJsonAsync($"/accounts/{accountId}", new { name }, Json);
        await ExpectAsync(response, HttpStatusCode.OK);

        Console.WriteLine($"  Account {accountId} is now called \"{name}\". Every name it's had: GET /accounts/{accountId}/history");
    }

    /// <summary>Prints each wallet's balance and the trial balance at the end of a day.</summary>
    public async Task ShowBooksAsync(DateOnly asOf, params long[] wallets)
    {
        var date = asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Console.WriteLine($"The books at the end of {date}");

        foreach (var wallet in wallets)
        {
            using var response = await _http.GetAsync($"/accounts/{wallet}/balance?asOf={date}");
            await ExpectAsync(response, HttpStatusCode.OK);

            var balance = await ReadAsync<BalanceAsOfReply>(response);
            Console.WriteLine($"  {balance.Code,-12} {balance.Balance.Formatted}");
        }

        using var trial = await _http.GetAsync($"/reports/trial-balance?asOf={date}");
        await ExpectAsync(trial, HttpStatusCode.OK);

        var report = await ReadAsync<TrialBalanceReply>(trial);
        Console.WriteLine($"  Trial balance: debits {Rand(report.TotalDebitsMinor)}, credits {Rand(report.TotalCreditsMinor)}, "
            + (report.Balanced ? "balanced." : "NOT BALANCED: something is wrong."));
    }

    private static HttpRequestMessage TransactionRequest(
        string idempotencyKey, DateOnly effectiveDate, string description, Line[] lines, string? correlationId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/transactions")
        {
            Content = JsonContent.Create(new { description, currency = "ZAR", lines, effectiveDate }, options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-Id", correlationId);
        }

        return request;
    }

    private static void Report(DateOnly effectiveDate, string description, HttpResponseMessage response, long transactionId)
    {
        // Idempotent-Replayed: true means this key had already posted, and the API sent the original back.
        var what = response.Headers.Contains("Idempotent-Replayed") ? "already in the books as" : "posted as";
        Console.WriteLine($"  {DayOf(effectiveDate)}  {description,-44} {what} transaction {transactionId}");
    }

    private static string DayOf(DateOnly date) => date.ToString("dd MMM", CultureInfo.InvariantCulture);

    private static string Rand(long minor) => "ZAR " + (minor / 100m).ToString("N2", CultureInfo.InvariantCulture);

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} answered {(int)response.StatusCode}, not {(int)expected}: {body}");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(Json)
        ?? throw new InvalidOperationException("The response body was empty.");

    // Just the parts of the API's answers this program reads. Anything else in them is ignored.
    private sealed record AccountReply(long Id, string Code, string Name);

    private sealed record TransactionReply(long Id);

    private sealed record BalanceReply(string Formatted);

    private sealed record BalanceAsOfReply(string Code, BalanceReply Balance);

    private sealed record TrialBalanceReply(long TotalDebitsMinor, long TotalCreditsMinor, bool Balanced);

    private sealed record ProblemReply(string? Code, string? Detail);
}