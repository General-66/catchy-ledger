-- 0011: the audit log. The books say what happened to the money; the audit log says who asked for what, and what the
-- system decided: one row for every request, whether it was accepted, replayed, rejected or failed.
--
-- It's an append-only ledger table, like the books. Nobody can change or delete an audit row, not even sa, and every
-- row is hashed into the same tamper-evident database ledger. An audit trail that someone could edit would prove
-- nothing. A column added to a ledger table later can only be nullable, so every column is here from the start.
--
-- There are no foreign keys to Accounts or Transactions on purpose: a refused request can name an account that
-- doesn't exist, and the audit log must still record that it was asked for.

CREATE TABLE dbo.AuditLog
(
    Id             bigint         IDENTITY(1, 1) NOT NULL,
    OccurredAt     datetime2(7)   NOT NULL CONSTRAINT DF_AuditLog_OccurredAt DEFAULT SYSUTCDATETIME(),
    CorrelationId  varchar(64)    NOT NULL, -- the request's X-Correlation-Id; every log line for the request carries it too
    Actor          nvarchar(100)  NULL,     -- the caller named by the API key; NULL when no valid key was sent
    Action         varchar(100)   NOT NULL, -- the endpoint's name, such as PostTransaction; Unmatched if no endpoint matched
    Method         varchar(10)    NOT NULL, -- GET, POST, PATCH
    Path           nvarchar(400)  NOT NULL, -- the path and query string as sent, such as /accounts/5/statement?from=2026-11-01
    StatusCode     smallint       NOT NULL,
    Outcome        varchar(10)    NOT NULL, -- Accepted, Replayed, Rejected or Failed
    ProblemCode    varchar(50)    NULL,     -- the code of a refusal, such as InsufficientFunds
    IdempotencyKey nvarchar(100)  NULL,
    RequestHash    binary(32)     NULL,     -- the request's fingerprint, the same value Transactions.RequestHash holds
    TransactionId  bigint         NULL,     -- the transaction the request posted, replayed or read
    AccountId      bigint         NULL,     -- the account the request opened, changed or read
    DurationMs     int            NOT NULL, -- from the request arriving to its answer starting
    Detail         nvarchar(1000) NULL,     -- why a request was refused, in words

    CONSTRAINT PK_AuditLog PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT CK_AuditLog_Outcome CHECK (Outcome IN ('Accepted', 'Replayed', 'Rejected', 'Failed'))
)
WITH (LEDGER = ON (APPEND_ONLY = ON));

-- GET /audit?correlationId= finds a request's rows with one index seek.
CREATE NONCLUSTERED INDEX IX_AuditLog_CorrelationId ON dbo.AuditLog (CorrelationId);
GO

-- The only way an audit row is written. OccurredAt isn't a parameter: the database sets it, so the app can't backdate
-- an entry. SQL Server's own ledger also records which database user inserted each row, and when it committed.
CREATE PROCEDURE dbo.usp_WriteAuditEntry
    @CorrelationId  varchar(64),
    @Actor          nvarchar(100),
    @Action         varchar(100),
    @Method         varchar(10),
    @Path           nvarchar(400),
    @StatusCode     smallint,
    @Outcome        varchar(10),
    @ProblemCode    varchar(50),
    @IdempotencyKey nvarchar(100),
    @RequestHash    binary(32),
    @TransactionId  bigint,
    @AccountId      bigint,
    @DurationMs     int,
    @Detail         nvarchar(1000)
AS
BEGIN
    SET NOCOUNT ON;

    INSERT INTO dbo.AuditLog (CorrelationId, Actor, Action, Method, Path, StatusCode, Outcome, ProblemCode,
        IdempotencyKey, RequestHash, TransactionId, AccountId, DurationMs, Detail)
    VALUES (@CorrelationId, @Actor, @Action, @Method, @Path, @StatusCode, @Outcome, @ProblemCode,
        @IdempotencyKey, @RequestHash, @TransactionId, @AccountId, @DurationMs, @Detail);
END;
GO

-- The app reads the audit log (GET /audit) and writes it only through the procedure.
GRANT SELECT ON dbo.AuditLog TO ledger_app;
GRANT EXECUTE ON dbo.usp_WriteAuditEntry TO ledger_app;
DENY INSERT, UPDATE, DELETE ON dbo.AuditLog TO ledger_app;