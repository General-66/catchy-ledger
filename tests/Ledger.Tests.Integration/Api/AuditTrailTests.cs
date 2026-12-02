using System.Net;
using Ledger.Api.Errors;
using Ledger.Domain;
using Ledger.Infrastructure;
using Ledger.Tests.Integration.Support;

namespace Ledger.Tests.Integration.Api;

/// <summary>
/// Every request leaves exactly one audit row, accepted or not, that names who asked, for what, and what the API
/// decided. Each test sends its own correlation ID, then looks its request up through GET /audit.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class AuditTrailTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private LedgerApiFactory _api = null!;
    private HttpClient _writer = null!;
    private HttpClient _reader = null!;
    private ApiBooks _books = null!;

    public async Task InitializeAsync()
    {
        _api = await sqlServer.ApiForAsync(nameof(AuditTrailTests));
        _writer = _api.ClientWith(TestApiKeys.Writer);
        _reader = _api.ClientWith(TestApiKeys.Reader);
        _books = await ApiBooks.OpenAsync(_writer);
    }

    public Task DisposeAsync()
    {
        _writer.Dispose();
        _reader.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_posted_transaction_leaves_one_audit_row_saying_who_asked_for_what_and_the_outcome()
    {
        var correlationId = NewCorrelationId();
        var key = Guid.NewGuid().ToString();

        var response = await _writer.PostJsonAsync("/transactions", _books.Deposit(500_00), key, correlationId);
        await response.ShouldBeAsync(HttpStatusCode.Created);
        var posted = await response.ReadJsonAsync<Ledger.Api.Transactions.TransactionResponse>();

        // Read straight after the answer: the row was written before the answer started.
        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Equal(TestApiKeys.WriterName, entry.Actor);
        Assert.Equal(("PostTransaction", "POST", "/transactions", 201), (entry.Action, entry.Method, entry.Path, entry.StatusCode));
        Assert.Equal(AuditOutcome.Accepted, entry.Outcome);
        Assert.Equal(key, entry.IdempotencyKey);
        Assert.Equal(64, entry.RequestHash?.Length); // a SHA-256 fingerprint, written as hex
        Assert.Equal(posted.Id, entry.TransactionId);
        Assert.Null(entry.ProblemCode);
        Assert.InRange(entry.OccurredAt, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task A_retry_is_audited_as_replayed_with_the_same_fingerprint_and_transaction()
    {
        var key = Guid.NewGuid().ToString();
        var first = NewCorrelationId();
        var retry = NewCorrelationId();

        await (await _writer.PostJsonAsync("/transactions", _books.Deposit(500_00), key, first)).ShouldBeAsync(HttpStatusCode.Created);
        await (await _writer.PostJsonAsync("/transactions", _books.Deposit(500_00), key, retry)).ShouldBeAsync(HttpStatusCode.Created);

        var original = Assert.Single(await _reader.AuditTrailAsync(first));
        var replay = Assert.Single(await _reader.AuditTrailAsync(retry));
        Assert.Equal((AuditOutcome.Accepted, AuditOutcome.Replayed), (original.Outcome, replay.Outcome));
        Assert.Equal(original.TransactionId, replay.TransactionId);
        Assert.Equal(original.RequestHash, replay.RequestHash);
    }

    [Fact]
    public async Task An_unbalanced_transaction_is_audited_as_rejected_with_its_rule_and_its_fingerprint()
    {
        var correlationId = NewCorrelationId();
        var oneCentShort = _books.Deposit(500_00) with
        {
            Lines = [ApiBooks.Debit(_books.Bank, 500_00), ApiBooks.Credit(_books.CustomerWallet, 499_99)],
        };

        var response = await _writer.PostJsonAsync("/transactions", oneCentShort, Guid.NewGuid().ToString(), correlationId);
        await response.ShouldBeAsync(HttpStatusCode.UnprocessableEntity);

        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Equal((AuditOutcome.Rejected, 422, nameof(LedgerRule.Unbalanced)), (entry.Outcome, entry.StatusCode, entry.ProblemCode));
        Assert.Contains("sum to ZAR 0.01", entry.Detail);
        Assert.NotNull(entry.RequestHash); // so this refusal can be matched to its corrected retry
        Assert.Null(entry.TransactionId);  // nothing was posted
    }

    [Fact]
    public async Task A_bet_the_wallet_cannot_cover_is_audited_as_rejected_for_insufficient_funds()
    {
        var correlationId = NewCorrelationId();

        var response = await _writer.PostJsonAsync("/transactions", _books.PlaceBet(80_00), Guid.NewGuid().ToString(), correlationId);
        await response.ShouldBeAsync(HttpStatusCode.UnprocessableEntity);

        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Equal((AuditOutcome.Rejected, ProblemCodes.InsufficientFunds), (entry.Outcome, entry.ProblemCode));
        Assert.Contains("Insufficient funds", entry.Detail);
    }

    [Fact]
    public async Task A_request_without_an_api_key_is_audited_with_no_actor()
    {
        using var stranger = _api.ClientWith(apiKey: null);
        var correlationId = NewCorrelationId();

        var response = await stranger.GetWithCorrelationIdAsync($"/accounts/{_books.CustomerWallet}", correlationId);
        await response.ShouldBeAsync(HttpStatusCode.Unauthorized);

        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Null(entry.Actor);
        Assert.Equal(("GetAccount", AuditOutcome.Rejected, ProblemCodes.ApiKeyMissing), (entry.Action, entry.Outcome, entry.ProblemCode));
    }

    [Fact]
    public async Task A_read_is_audited_too_with_the_account_it_read()
    {
        var correlationId = NewCorrelationId();

        await (await _reader.GetWithCorrelationIdAsync($"/accounts/{_books.CustomerWallet}", correlationId)).ShouldBeAsync(HttpStatusCode.OK);

        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Equal((TestApiKeys.ReaderName, "GetAccount", AuditOutcome.Accepted), (entry.Actor, entry.Action, entry.Outcome));
        Assert.Equal(_books.CustomerWallet, entry.AccountId);
    }

    [Fact]
    public async Task A_route_that_does_not_exist_is_audited_as_unmatched()
    {
        var correlationId = NewCorrelationId();

        await (await _writer.GetWithCorrelationIdAsync("/nowhere?x=1", correlationId)).ShouldBeAsync(HttpStatusCode.NotFound);

        var entry = Assert.Single(await _reader.AuditTrailAsync(correlationId));
        Assert.Equal(("Unmatched", "/nowhere?x=1", ProblemCodes.NotFound), (entry.Action, entry.Path, entry.ProblemCode));
    }

    [Fact]
    public async Task A_made_up_path_with_no_api_key_gets_its_404_but_no_audit_row()
    {
        // What an internet scanner sends all day. ADR 0010: answered and logged, but not audited.
        using var scanner = _api.ClientWith(apiKey: null);
        var correlationId = NewCorrelationId();

        var response = await scanner.GetWithCorrelationIdAsync("/wp-login.php", correlationId);

        await response.ShouldBeAsync(HttpStatusCode.NotFound);
        Assert.Equal(correlationId, response.CorrelationIdOf()); // its log line still carries the ID
        Assert.Empty(await _reader.AuditTrailAsync(correlationId));
    }

    [Fact]
    public async Task The_health_check_and_the_docs_leave_no_audit_rows()
    {
        var health = NewCorrelationId();
        var docs = NewCorrelationId();

        await (await _reader.GetWithCorrelationIdAsync("/health", health)).ShouldBeAsync(HttpStatusCode.OK);
        await (await _reader.GetWithCorrelationIdAsync("/openapi/v1.json", docs)).ShouldBeAsync(HttpStatusCode.OK);

        Assert.Empty(await _reader.AuditTrailAsync(health));
        Assert.Empty(await _reader.AuditTrailAsync(docs));
    }

    [Fact]
    public async Task Reading_the_audit_log_is_itself_audited()
    {
        var lookup = NewCorrelationId();

        await (await _reader.GetWithCorrelationIdAsync($"/audit?correlationId={NewCorrelationId()}", lookup)).ShouldBeAsync(HttpStatusCode.OK);

        var entry = Assert.Single(await _reader.AuditTrailAsync(lookup));
        Assert.Equal((TestApiKeys.ReaderName, "GetAuditTrail"), (entry.Actor, entry.Action));
    }

    [Fact]
    public async Task The_audit_log_is_looked_up_by_a_correlation_id_and_nothing_else()
    {
        var response = await _reader.GetAsync("/audit");

        await response.ShouldBeAsync(HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.ValidationFailed, await response.ProblemCodeAsync());
    }

    [Fact]
    public async Task Twenty_requests_at_once_each_have_their_audit_row_by_the_time_they_are_answered()
    {
        string[] correlationIds = [.. Enumerable.Range(0, 20).Select(_ => NewCorrelationId())];

        var responses = await Race.AllAtOnceAsync(correlationIds.Length, runner =>
            _reader.GetWithCorrelationIdAsync($"/accounts/{_books.Bank}", correlationIds[runner]));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        foreach (var correlationId in correlationIds)
        {
            Assert.Single(await _reader.AuditTrailAsync(correlationId));
        }
    }

    private static string NewCorrelationId() => $"test-{Guid.NewGuid():N}";
}
