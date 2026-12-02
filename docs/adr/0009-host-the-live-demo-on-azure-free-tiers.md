# 9. Host the live demo on Azure's free tiers, deployed on every merge

Date: 2026-12-01

## Status

Accepted

## Context

The ledger needs a public home: live API docs that anyone can try with a read-only key, on the Microsoft stack the
project targets. It has to cost nothing, because it runs on an Azure for Students subscription, and it has to stay
honest: the deployed ledger must keep every guarantee the tests prove on a laptop, including the ledger tables, the
temporal table and the database permissions.

The options considered for hosting:

1. **App Service B1 and Azure SQL Basic,** about $18 a month. Nothing ever sleeps, but the student credit runs out
   in about five months.
2. **App Service F1 and Azure SQL Basic,** about $5 a month. The database never sleeps; the app does.
3. **App Service F1 and the Azure SQL Database free offer,** $0. Both sleep when unused: the app after about
   20 idle minutes, the database after 15. The free database gets 100,000 vCore seconds a month, and
   pauses until the next month if it uses them up.

For deploying: by hand from Visual Studio's Publish, or automatically from GitHub Actions after CI passes.

For the API's database sign-in: a password, as on a laptop, or the App Service's managed identity, with no password.

## Decision

- **Option 3: everything free.** App Service F1 on Linux runs Ledger.Api; the free serverless offer of Azure SQL
  Database holds the books, set to pause rather than bill when its free time runs out.
- **The connection string waits for a paused database.** `ConnectRetryCount=6;ConnectRetryInterval=10;
  Connect Timeout=90` lets SqlClient keep retrying the first sign-in for over a minute while the database resumes,
  instead of failing the request. No code changed for it.
- **Nothing pings the database on a schedule.** App Service's health check and Always On stay off; /health is only
  called by the deploy. Anything that called it every few minutes would keep the database awake and use up its free
  month in days.
- **Deployed on every merge to main.** A Deploy workflow runs when CI passes on main: it runs Ledger.Migration
  against Azure SQL, then deploys the API with azure/webapps-deploy, then checks /health. Scripts only ever add, so
  migrating before deploying leaves the old code working in between. GitHub signs in to Azure with OpenID Connect
  through a managed identity that can deploy this one app, so no Azure credential is stored in GitHub.
- **The API signs in with a password,** as a contained database user, `ledger_api`, made by Ledger.Migration. On
  Azure SQL Database a server login can only be made in master, which the migrator's database-level connection can't
  reach; a contained user lives in the database itself. Its password is in an App Service connection string and a
  GitHub secret, never in Git. The migrator never runs CREATE DATABASE on Azure, because a database made that way
  would be a paid one.
- **Visitors get a read-only key,** which the docs page fills in for them. The API refuses to start if that key
  has the Write role. Each IP address gets 60 requests a minute; Write keys aren't limited.
- **Logs go to the console,** which App Service's log stream shows live. No Application Insights.
- **The firewall allows Azure services,** so both the App Service and GitHub's Azure-hosted runners can reach the
  database.

## Consequences

- The demo costs nothing, and every guarantee holds: Azure SQL Database has the same ledger tables, temporal
  tables, snapshot isolation and permissions as SQL Server 2022.
- The first request after a quiet spell can take up to a minute while the app starts and the database resumes.
  The README says so.
- If something uses up the database's free month, the demo is down until the 1st. The Free amount remaining metric
  on the database's Overview shows how close it is.
- "Allow Azure services" lets any Azure customer's machines try to connect; only the password and TLS stop them. A
  real deployment would use a private endpoint, the managed identity instead of a password, and Key Vault.
- Logs can be watched live but not searched later by CorrelationId, as Seq allows on a laptop. Application Insights
  would add that.
- Database digests aren't stored automatically. Azure SQL can write them to immutable Azure Blob Storage, which a
  real ledger would turn on to prove nothing was changed.