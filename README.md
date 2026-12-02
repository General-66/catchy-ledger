# Catchy Ledger

[![CI](https://github.com/General-66/catchy-ledger/actions/workflows/ci.yml/badge.svg)](https://github.com/General-66/catchy-ledger/actions/workflows/ci.yml)
[![Deploy](https://github.com/General-66/catchy-ledger/actions/workflows/deploy.yml/badge.svg)](https://github.com/General-66/catchy-ledger/actions/workflows/deploy.yml)

A double-entry ledger engine: a C# API that records money movements as balanced transactions, where every transaction's lines sum to exactly zero. It's built the way real financial systems are: nothing is ever edited or deleted, every request is audited, a retried request never moves money twice, and two bets racing for the same R100 can't both win.

> **Status:** complete, and live on Azure. Phases 0 to 6 of the [build plan](#how-it-was-built) are done: the domain model, append-only ledger tables, the API with idempotency, concurrency control, audit and reporting, and deployment.

## Try it live

**[Open the live API docs](https://catchy-ledger-gsf7ecbgaub4h5bd.uaenorth-01.azurewebsites.net/scalar)**. The read-only visitor key is already filled in, so you can press **Send** on any GET request. If you need it elsewhere, it's:

```text
4cf8c05e-9792-4ca5-ae51-5dbcbac1d707
```

It can read everything and change nothing. The books hold a month of demo activity on a betting operator's wallets: three customers' deposits, bets, wins and losses, a bet settled wrongly and reversed, and a bet refused for insufficient funds. Five things to try:

| Try | What it shows |
| --- | --- |
| `GET /reports/trial-balance?asOf=2026-11-30` | Every account's balance in debit and credit columns. The totals are equal, and `balanced` is `true` |
| `GET /accounts?code=2000-NALEDI` | Naledi's wallet, and its Id for the next two |
| `GET /accounts/{id}/statement?from=2026-11-01&to=2026-11-30` | Her November, with a running balance: a win settled by mistake, then its reversal |
| `GET /accounts/{id}/history` | Every name the wallet has had, and who changed it |
| `GET /audit?correlationId=demo-refused-bet` | A bet the database refused for insufficient funds: who sent it, when, and why it was refused |

Then try `POST /transactions`: the visitor key gets a 403, because it can only read.

It runs on Azure's free tiers, which sleep when nobody's using them. If the first request takes up to a minute, that's the database waking up; the next ones are quick.

## Why it exists

Real financial systems never "edit a balance". They record movements between accounts, keep every record forever, and prove the books balance. This project builds that from scratch to learn immutability, audit trails, idempotency and transaction isolation.

## How it works

Every transaction moves value between at least two accounts, and its lines sum to zero: debits are stored as positive cents, credits as negative. A customer's wallet is a **liability** for the operator, because that money is owed back to the customer.

```mermaid
flowchart LR
    C["Client<br/>X-Api-Key<br/>Idempotency-Key"] --> A["Ledger.Api<br/>1. Correlation ID, audit row<br/>2. API key and role<br/>3. Domain check: sum = 0"]
    A -->|valid| P["usp_PostTransaction<br/>Lock balances in Id order<br/>Re-check every rule in SQL<br/>Insert all lines or none"]
    subgraph DB["SQL Server / Azure SQL Database"]
        AL[("AuditLog<br/>append-only ledger table")]
        T[("Transactions and Postings<br/>append-only ledger tables")]
        AB[("AccountBalances<br/>row locked on every post")]
        AC[("Accounts<br/>temporal: keeps every version")]
    end
    A -->|every request| AL
    P -->|one database transaction| T & AB
    A -.->|reports read| T & AC
```

The rule that the books balance is enforced twice: by `Transaction.Create` in C#, and again by the stored procedure inside the database transaction. Transactions, Postings and the AuditLog are SQL Server append-only **ledger tables**, so nobody, not even an administrator, can change or delete a row, and the database can prove it with a digest.

### Where it runs

```mermaid
flowchart LR
    V["Visitor's browser"] -->|/scalar docs, read-only key| APP
    subgraph Azure["Azure, free tiers"]
        APP["App Service F1, Linux<br/>Ledger.Api on .NET 10"]
        SQL[("Azure SQL Database<br/>free serverless offer")]
    end
    APP -->|ledger_api: read, and write only through the procedures| SQL
    subgraph GitHub["GitHub Actions"]
        CI["CI<br/>build and 220 tests"] --> DEP["Deploy<br/>on merge to main"]
    end
    DEP -->|1. Ledger.Migration runs new scripts| SQL
    DEP -->|2. deploys the API| APP
```

Merging a pull request into `main` runs CI. When CI passes, the Deploy workflow brings Azure SQL up to date with the same migrator used on a laptop, deploys the API, and checks its `/health`. GitHub signs in to Azure with OpenID Connect, so no Azure password is stored anywhere. [ADR 0009](docs/adr/0009-host-the-live-demo-on-azure-free-tiers.md) explains the hosting choices.

## How this system prevents double-spending

A wallet holds R100 and two R80 bets arrive at the same moment. A naive "read the balance, check it, then post" lets both through: both read R100 before either writes, and the wallet ends R60 overdrawn. It's a check-then-act race, and READ COMMITTED allows it.

Here, every posting and reversal goes through one stored procedure, `usp_WriteTransaction` ([db/0009](db/0009_lock_balances_when_posting.sql)), which:

1. **Locks** the stored balance of every account it moves, `WITH (UPDLOCK, HOLDLOCK)`, one at a time in ascending account Id order. A second posting to the same wallet waits until the first commits, and because everyone locks in the same order, two postings can't deadlock each other.
2. **Then checks** the insufficient-funds rule against the balance it now holds.
3. **Then writes** the transaction, its postings and the new balances, in one database transaction.

Reads never wait: with read-committed snapshot, `GET /accounts/{id}` sees the last committed balance.

The race lab ([tools/Ledger.RaceLab](tools/Ledger.RaceLab)) fired a hundred R80 bets at once against a R100 wallet with each approach:

- **Where it ran:** Laptop: SQL Server 2022 in Docker

| Approach | Accepted | Refused | Gave up | Other errors | Deadlocks | Conflicts | Time | Wallet ends at | Balances agree |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| READ COMMITTED | 27 | 73 | 0 | 0 | 0 | 0 | 0.10 s | ZAR -2,060.00, overdrawn | Yes |
| SERIALIZABLE | 1 | 99 | 0 | 0 | 249 | 0 | 13.01 s | ZAR 20.00 | Yes |
| UPDLOCK, HOLDLOCK | 1 | 99 | 0 | 0 | 0 | 0 | 0.03 s | ZAR 20.00 | Yes |
| rowversion + retry | 1 | 99 | 0 | 0 | 0 | 90 | 0.07 s | ZAR 20.00 | Yes |
| dbo.usp_PostTransaction | 1 | 99 | 0 | 0 | 0 | 0 | 0.18 s | ZAR 20.00 | Yes |

Every result, with where it ran, is in [docs/race-lab](docs/race-lab), and [ADR 0006](docs/adr/0006-lock-balances-in-ascending-account-order.md) explains the choice. The same race runs five times on every CI build, in `RaceTests`.

## Reproduce the race yourself

You need Git, Docker Desktop and the [.NET 10 SDK](https://dotnet.microsoft.com/download). In PowerShell:

```powershell
git clone https://github.com/General-66/catchy-ledger.git
cd catchy-ledger
Copy-Item .env.example .env
docker compose up -d --wait sqlserver
$env:ConnectionStrings__LedgerAdmin = "Server=127.0.0.1,14330;User Id=sa;Password=Change_Me_Dev_2026;TrustServerCertificate=True"
dotnet run --project tools/Ledger.RaceLab
```

If you changed the password in `.env`, use yours in the connection string. The lab builds a throwaway database, runs the race against every approach in the table above, writes a new results file to `docs/race-lab`, and drops the database again. Watch READ COMMITTED let a crowd of bets through, and the real procedure let exactly one. To run the race as a test instead, five rounds of it:

```powershell
dotnet test --filter RaceTests
```

## Tracing a request

Every request, accepted or refused, can be traced by its correlation ID:

1. **The response.** Every answer carries an `X-Correlation-Id` header: the caller's own if it sent an acceptable one, otherwise a new one. Every error carries the same ID in its body as `correlationId`.
2. **The logs.** Every log line written for the request carries the same `CorrelationId`: in the console, in Seq and a daily file on a laptop, and in App Service's log stream on Azure.
3. **The audit log.** Every request to a real endpoint leaves exactly one row in `dbo.AuditLog` ([db/0011](db/0011_create_audit_log.sql)), written before its answer is sent: who asked, the endpoint, the status, and why it was refused. `GET /audit?correlationId=` reads it back. The table is an append-only ledger table, so nobody, not even `sa`, can change or delete a row, and SQL Server records which database user wrote each one. The one exception, requests with no API key for paths that don't exist, is explained in [ADR 0010](docs/adr/0010-leave-scanner-noise-out-of-the-audit-log.md).

Accounts are a temporal table ([db/0012](db/0012_keep_account_history.sql)): `GET /accounts/{id}/history` shows every name and overdraft setting an account has had, and who set it. The reports go by effective date: `GET /accounts/{id}/balance?asOf=`, `GET /accounts/{id}/statement` with a running balance, and `GET /reports/trial-balance`, whose debit and credit totals are always equal.

## Run it locally

You need the .NET 10 SDK, Docker Desktop and Git.

```powershell
git clone https://github.com/General-66/catchy-ledger.git
cd catchy-ledger
Copy-Item .env.example .env      # then edit the password in .env
docker compose up -d --wait      # starts SQL Server on port 14330 and Seq on 5380, and waits for both
dotnet test                      # builds the solution and runs every test (Docker must be running)
```

To run the API itself:

1. Give `Ledger.Migration` two connection strings in its User Secrets: `ConnectionStrings:LedgerAdmin` (the `sa` login from `.env`) and `ConnectionStrings:Ledger` (a new login for the API, such as `ledger_api`, with a password you choose). Run it once: it builds the `CatchyLedger` database and creates the API's login.
2. Give `Ledger.Api` the same `ConnectionStrings:Ledger` and at least one API key in its User Secrets, under `ApiKeys:<caller name>:Key` and `ApiKeys:<caller name>:Role` (`Read` or `Write`).
3. Run `Ledger.Api`. The docs open at `/scalar`, and `src/Ledger.Api/Ledger.Api.http` walks through the betting example.
4. Optionally, fill the books with the demo month: give `tools/Ledger.DemoData` `DemoData:BaseUrl` and a Write key as `DemoData:WriteKey`, and run it.
5. Search the API's logs in Seq at `http://localhost:5380`. Every response carries an `X-Correlation-Id`: search Seq for it, or look the request's audit row up with `GET /audit?correlationId=...`.

## Design decisions

Each choice that isn't obvious from the code has an architecture decision record in [docs/adr](docs/adr):

| ADR | Decision |
| --- | --- |
| [0001](docs/adr/0001-record-architecture-decisions.md) | Record architecture decisions |
| [0002](docs/adr/0002-store-money-as-integer-minor-units.md) | Store money as integer cents, never floating point |
| [0003](docs/adr/0003-use-append-only-ledger-tables.md) | Make Transactions and Postings append-only ledger tables |
| [0004](docs/adr/0004-make-retries-safe-with-idempotency-keys.md) | Make retries safe with an Idempotency-Key stored on the transaction |
| [0005](docs/adr/0005-store-balances-in-their-own-table.md) | Store each account's balance, updated in the same transaction as its postings |
| [0006](docs/adr/0006-lock-balances-in-ascending-account-order.md) | Lock balances with UPDLOCK, HOLDLOCK in ascending account order: serializable vs row locks vs optimistic |
| [0007](docs/adr/0007-audit-every-request-in-an-append-only-log.md) | Audit every request in an append-only log, written before the response |
| [0008](docs/adr/0008-keep-account-history-and-report-by-effective-date.md) | Keep every version of an account, and report by effective date |
| [0009](docs/adr/0009-host-the-live-demo-on-azure-free-tiers.md) | Host the live demo on Azure's free tiers, deployed on every merge |
| [0010](docs/adr/0010-leave-scanner-noise-out-of-the-audit-log.md) | Leave internet scanners' requests out of the audit log |

## How it was built

In seven phases, each ending with a check that had to pass before the next began: the domain model with no database; persistence in append-only ledger tables; the API with API keys and idempotency; concurrency, with the race lab; audit and reporting; and deployment. Every phase was merged through a pull request with CI green.

## Project layout

| Path | What lives there |
| --- | --- |
| `src/Ledger.Domain` | Money, Account, Transaction. No dependencies on anything else. |
| `src/Ledger.Infrastructure` | Database access, and the migrator that runs `db/` |
| `src/Ledger.Api` | HTTP endpoints, API-key authentication, idempotency, Problem Details, the audit log, the reports and the rate limit |
| `src/Ledger.Migration` | Builds or upgrades the database and creates the API's database user, on a laptop and in the Deploy workflow |
| `tools/Ledger.RaceLab` | The race lab: the same race against four ways of handling concurrency, with the results written to `docs/race-lab` |
| `tools/Ledger.DemoData` | Fills the books with the demo month through the API, safely repeatable |
| `tests/Ledger.Tests.Unit` | Fast tests with no database |
| `tests/Ledger.Tests.Integration` | Tests that start the API or a real database |
| `db/` | SQL schema scripts and stored procedures |
| `docs/adr/` | Architecture decision records |
| `.github/workflows` | CI on every push and pull request; Deploy after CI passes on `main` |

## Licence

MIT. See [LICENSE](LICENSE).