using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ledger.Api.Accounts;
using Ledger.Api.Audit;
using Ledger.Api.Logging;
using Ledger.Api.Transactions;

namespace Ledger.Tests.Integration.Support;

/// <summary>Small helpers for calling the API from tests, using the API's own request and response types.</summary>
internal static class ApiClient
{
    /// <summary>The same JSON conventions as the API: camelCase names, and enums as words.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static Task<HttpResponseMessage> PostJsonAsync(
    this HttpClient client, string path, object? body, string? idempotencyKey = null, string? correlationId = null) =>
    client.SendJsonAsync(HttpMethod.Post, path, body, idempotencyKey, correlationId);

    /// <summary>Sends a request with an optional JSON body and optional Idempotency-Key and X-Correlation-Id headers.</summary>
    public static Task<HttpResponseMessage> SendJsonAsync(
        this HttpClient client, HttpMethod method, string path, object? body, string? idempotencyKey = null, string? correlationId = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (correlationId is not null)
        {
            request.Headers.Add(CorrelationIds.HeaderName, correlationId);
        }

        return client.SendAsync(request);
    }

    /// <summary>A GET that names its own correlation ID, so a test can look its audit row up afterwards.</summary>
    public static Task<HttpResponseMessage> GetWithCorrelationIdAsync(this HttpClient client, string path, string correlationId) =>
        client.SendJsonAsync(HttpMethod.Get, path, body: null, correlationId: correlationId);

    /// <summary>The X-Correlation-Id the API sent back with a response.</summary>
    public static string CorrelationIdOf(this HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues(CorrelationIds.HeaderName));

    /// <summary>Every audit row for one request, read through GET /audit.</summary>
    public static async Task<IReadOnlyList<AuditEntryResponse>> AuditTrailAsync(this HttpClient client, string correlationId)
    {
        var response = await client.GetAsync($"/audit?correlationId={Uri.EscapeDataString(correlationId)}");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return (await response.ReadJsonAsync<AuditTrailResponse>()).Entries;
    }


    /// <summary>Fails the test with the response body if the status isn't the expected one, so the reason is right there.</summary>
    public static async Task ShouldBeAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            Assert.Fail($"Expected {(int)expected} {expected}, got {(int)response.StatusCode} {response.StatusCode}: "
                + await response.Content.ReadAsStringAsync());
        }
    }

    public static async Task<T> ReadJsonAsync<T>(this HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(Json)
        ?? throw new InvalidOperationException("The response body was empty.");

    /// <summary>The "code" of a Problem Details response, such as "Unbalanced".</summary>
    public static async Task<string?> ProblemCodeAsync(this HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        return problem.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    /// <summary>Posts a transaction with a new Idempotency-Key, and checks it was created.</summary>
    public static async Task<TransactionResponse> PostTransactionAsync(this HttpClient client, PostTransactionRequest request)
    {
        var response = await client.PostJsonAsync("/transactions", request, Guid.NewGuid().ToString());
        await response.ShouldBeAsync(HttpStatusCode.Created);
        return await response.ReadJsonAsync<TransactionResponse>();
    }

    public static async Task<AccountResponse> GetAccountAsync(this HttpClient client, long id)
    {
        var response = await client.GetAsync($"/accounts/{id}");
        await response.ShouldBeAsync(HttpStatusCode.OK);
        return await response.ReadJsonAsync<AccountResponse>();
    }

    /// <summary>An account's balance read the way a person would, in minor units: a wallet holding R500 is 50000.</summary>
    public static async Task<long> BalanceOnNormalSideAsync(this HttpClient client, long accountId) =>
        (await client.GetAccountAsync(accountId)).Balance.OnNormalSideMinor;
}