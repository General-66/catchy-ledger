# 8. Keep every version of an account, and report by effective date

Date: 2026-11-26

## Status

Accepted

## Context

Phase 5 lets an account be renamed and its overdraft switched on or off. Those changes matter later: "was this
wallet allowed to go negative when that bet went through?" can only be answered if the old setting is kept.

The reports (a balance on a date, a statement, a trial balance) need to agree with each other and with themselves,
however many postings arrive while they run.

The options considered for account history:

1. **A trigger that copies the old row to an AccountsHistory table.** It works, but it's code to get right, and it
   can be disabled.
2. **Make Accounts an updatable ledger table.** It would keep tamper-evident history, but as ADR 0003 notes, an
   existing table can't become a ledger table: it would mean a new Accounts table, every account copied across, and
   every foreign key moved. Ledger history is also built for proving nothing changed, not for "as of" queries.
3. **A system-versioned temporal table.** SQL Server keeps every old version in AccountsHistory with the time it was
   current, and FOR SYSTEM_TIME answers "as of" questions directly.

## Decision

- Option 3, in db/0012. Accounts gains ChangedBy and the hidden period columns ValidFrom and ValidTo, and keeps its
  old versions in dbo.AccountsHistory. Changes go only through usp_UpdateAccount, which changes nothing, and so
  writes no history, when the request asks for what's already there.
- usp_UpdateAccount takes the account's balance lock first, the same UPDLOCK, HOLDLOCK as postings, so switching
  the overdraft off can't slip between a posting's check and its write.
- Reports go by a transaction's effective date, the date the money moved, not the time the row was written. A
  correction posted today for last month changes last month's statement, which is what an accountant expects.
- The statement is read by usp_GetAccountStatement under SNAPSHOT isolation, so the opening balance and every line
  come from the same moment. A statement covers at most 366 days.

## Consequences

- GET /accounts/{id}/history shows every version of an account, who made it and when.
- The period columns use the database's UTC clock, so history times are database times, not app times.
- The temporal history is an ordinary table that the database writes for us. Unlike AuditLog, it isn't tamper-
  evident: a DBA who turns system versioning off can change it.
- "As of" reports by effective date can change after the fact, when a back-dated posting arrives. Reports by the
  time rows were written would never change, but wouldn't match the accounts' real periods. This ledger chooses
  the accountant's view.
