# 10. Leave internet scanners' requests out of the audit log

Date: 2026-12-01

## Status

Accepted. Amends [ADR 0007](0007-audit-every-request-in-an-append-only-log.md).

## Context

ADR 0007 audits every request except /health and the docs. Once the API has a public address, most of its traffic
isn't from callers at all: automated scanners request made-up paths such as /wp-login.php, /.env and /phpmyadmin
all day, looking for software that isn't there. They never send an API key.

On the free Azure SQL database (ADR 0009) each of those audit rows has a real cost. Writing one wakes a paused
database, which then stays awake for at least 15 minutes, using up its 100,000 free vCore seconds a month. Scanners
calling every few minutes would keep it awake around the clock and use up the month in two or three days, taking the
demo down until the 1st. And the rows record nothing about the ledger: nobody asked it for anything.

## Decision

A request is left out of the audit log when both are true:

- no named endpoint answered it, so its action would be Unmatched, and
- it has no X-Api-Key header.

It still gets its 404, its X-Correlation-Id and its log line, so it can be traced in the logs. Everything else is
audited exactly as before: every request to a real endpoint, even with no key or a wrong one, and every request with
a key, even to a path that doesn't exist. The root, /, joins /health and the docs as unaudited, since it only sends a
browser to /scalar.

## Consequences

- Scanner traffic no longer wakes the database or fills an audit log that can never be trimmed.
- A refused attempt on the ledger itself is still audited: a request for GET /accounts/1 with no key leaves its
  Rejected row, ApiKeyMissing, as before.
- Requests for unknown paths with no key are only in the logs, which App Service keeps for a few days. If they ever
  mattered, say to study an attack, they'd need a log store kept longer, not the audit log.