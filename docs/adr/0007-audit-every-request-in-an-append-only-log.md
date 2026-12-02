# 7. Audit every request in an append-only log, written before the response

Date: 2026-11-26

## Status

Accepted. Amended by [ADR 0010](0010-leave-scanner-noise-out-of-the-audit-log.md): scanners' requests for paths that don't exist, sent with no API key, aren't audited.

## Context

The books say what happened to the money. They don't say who asked for what and was turned down: a refused bet, a
retry with the wrong body, a read of someone's wallet. A regulator, an auditor or a customer dispute needs both, and
needs to find them from the one thing the caller has, the response they got.

The options considered:

1. **Logs only.** Serilog already writes every request. But log files rotate, are deleted after 14 days, and anyone
   with access to the server can edit them. They're for finding problems, not for proving what happened.
2. **Audit rows written inside each endpoint.** Each endpoint knows best what it did, but every new endpoint must
   remember to do it, and a request that never reaches an endpoint (a missing key, an unknown path, a crash) is
   never recorded.
3. **One middleware that writes one row per request** into an append-only ledger table, with the endpoints only
   adding facts (the account, the transaction, the Idempotency-Key) for it to record.

## Decision

Option 3, in db/0011 and Ledger.Api/Audit:

- dbo.AuditLog is an append-only ledger table. The app can't insert, update or delete it; it writes only through
  usp_WriteAuditEntry, and the database, not the app, sets OccurredAt.
- AuditMiddleware runs outside the exception handler, so it sees every request: accepted, replayed, rejected or
  failed. /health, /openapi and /scalar aren't audited.
- The row is written in Response.OnStarting, before the first byte of the response leaves. When a caller holds a
  response, its audit row already exists.
- Every request carries a correlation ID, the caller's own X-Correlation-Id when it's safe, otherwise a new one. It's
  in the response header, every Problem Details body, every log line and the audit row, and GET /audit finds the
  row by it.
- Reads are audited too: who looked at which wallet is part of the record.

## Consequences

- Every request can be traced from the response the caller got to the audit row, the log lines and, through
  AuditLog_Ledger, to the database user who wrote it.
- The audit row is a separate database transaction from the posting. A crash between the two can leave a posting
  with no audit row, but never an audit row for a posting that didn't happen; the transaction's CreatedBy and
  IdempotencyKey still say who posted it.
- Audit writes fail open: if the audit log can't be written, the request still gets its answer and the whole entry
  is logged as an error. A stricter system would fail closed and refuse to answer; that's a decision to revisit if
  the ledger ever handles real money.
- Every request costs one more database round trip, and the table grows forever. Ledger tables can't be trimmed, so
  a real system would plan for archiving by date.