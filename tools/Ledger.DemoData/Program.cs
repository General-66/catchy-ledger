using Ledger.DemoData;
using Microsoft.Extensions.Configuration;

// Fills the books with a month of betting-wallet activity: three customers' deposits, bets, wins and losses, a bet
// settled wrongly and reversed, a withdrawal, a renamed wallet, and a bet refused for insufficient funds. Everything
// goes through the API, as a betting app would send it, so every transaction has its audit row.
//
// It's safe to run again. Wallets are looked up by their codes before any is opened, and every posting has a fixed
// Idempotency-Key, so a second run gets the first run's transactions back instead of posting them twice.
//
// Two settings, from this project's User Secrets or from environment variables (DemoData__BaseUrl and so on):
//   DemoData:BaseUrl   where the API is, such as https://localhost:7216 or the Azure address
//   DemoData:WriteKey  a key with the Write role on that API
var configuration = new ConfigurationBuilder()
    .AddUserSecrets<Program>(optional: true)
    .AddEnvironmentVariables()
    .Build();

var baseUrl = configuration["DemoData:BaseUrl"]
    ?? throw new InvalidOperationException("DemoData:BaseUrl is missing. Add it with Manage User Secrets on Ledger.DemoData.");
var writeKey = configuration["DemoData:WriteKey"]
    ?? throw new InvalidOperationException("DemoData:WriteKey is missing. Add it with Manage User Secrets on Ledger.DemoData.");

using var ledger = new LedgerClient(new Uri(baseUrl), writeKey);
Console.WriteLine($"Filling the demo books at {baseUrl}");
await ledger.WakeUpAsync();

// The house accounts every database has, seeded by db/0007 with these Ids.
const long Bank = 1, OpenBets = 2, BettingRevenue = 3, Payouts = 4;

Console.WriteLine();
Console.WriteLine("Wallets");
var thandi = await ledger.OpenWalletAsync("2000-THANDI", "Thandi's wallet");
var sipho = await ledger.OpenWalletAsync("2000-SIPHO", "Sipho's wallet");
var naledi = await ledger.OpenWalletAsync("2000-NALEDI", "Naledi's wallet");

Console.WriteLine();
Console.WriteLine("November 2026");
await ledger.PostAsync("demo-01", Day(2), "Deposit: Thandi", Debit(Bank, 500_00), Credit(thandi, 500_00));
await ledger.PostAsync("demo-02", Day(3), "Deposit: Sipho", Debit(Bank, 300_00), Credit(sipho, 300_00));
await ledger.PostAsync("demo-03", Day(5), "Deposit: Naledi", Debit(Bank, 1_000_00), Credit(naledi, 1_000_00));
await ledger.PostAsync("demo-04", Day(6), "Bet placed: Thandi", Debit(thandi, 100_00), Credit(OpenBets, 100_00));
await ledger.PostAsync("demo-05", Day(6), "Bet placed: Sipho", Debit(sipho, 50_00), Credit(OpenBets, 50_00));
await ledger.PostAsync("demo-06", Day(8), "Bet settled: Thandi wins R250",
    Debit(OpenBets, 100_00), Debit(Payouts, 150_00), Credit(thandi, 250_00));
await ledger.PostAsync("demo-07", Day(8), "Bet settled: Sipho loses", Debit(OpenBets, 50_00), Credit(BettingRevenue, 50_00));
await ledger.PostAsync("demo-08", Day(12), "Bet placed: Naledi", Debit(naledi, 200_00), Credit(OpenBets, 200_00));

// Settled as a win by mistake: the match result was entered wrongly. Nothing is ever edited or deleted, so the
// mistake is reversed with a mirror-image transaction, then settled again correctly.
var wrongSettlement = await ledger.PostAsync("demo-09", Day(14), "Bet settled: Naledi wins R600 (wrong result)",
    Debit(OpenBets, 200_00), Debit(Payouts, 400_00), Credit(naledi, 600_00));
await ledger.ReverseAsync("demo-10", wrongSettlement, Day(14));
await ledger.PostAsync("demo-11", Day(14), "Bet settled: Naledi loses", Debit(OpenBets, 200_00), Credit(BettingRevenue, 200_00));

await ledger.PostAsync("demo-12", Day(20), "Withdrawal: Thandi", Debit(thandi, 300_00), Credit(Bank, 300_00));

// Sipho has R250 and tries to bet R400. The database refuses it, and the audit log keeps the attempt.
await ledger.ExpectRefusalAsync("demo-13", "demo-refused-bet", Day(21), "Bet placed: Sipho, R400 with R250",
    Debit(sipho, 400_00), Credit(OpenBets, 400_00));

await ledger.RenameAsync(naledi, "Naledi's wallet (VIP)");

Console.WriteLine();
await ledger.ShowBooksAsync(Day(30), thandi, sipho, naledi);

static DateOnly Day(int dayOfNovember) => new(2026, 11, dayOfNovember);

static Line Debit(long accountId, long amountMinor) => new(accountId, "Debit", amountMinor);

static Line Credit(long accountId, long amountMinor) => new(accountId, "Credit", amountMinor);