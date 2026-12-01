-- 0013: an account statement: the balance it started with, every posting in the period with the balance after it,
-- and the balance it ended with.
--
-- A statement reads the books twice: once for the opening balance and once for the lines. Under read-committed
-- snapshot each statement sees the books at its own moment, so a posting that commits between the two reads would
-- leave the closing balance matching neither moment. SNAPSHOT isolation gives the whole transaction one view of the
-- database, taken when it first reads. Script 0001 allowed it. Set inside a procedure, the level lasts only until
-- the procedure returns.

CREATE PROCEDURE dbo.usp_GetAccountStatement
    @AccountId bigint,
    @From      date,
    @To        date
AS
BEGIN
    SET NOCOUNT ON;
    SET TRANSACTION ISOLATION LEVEL SNAPSHOT;

    BEGIN TRANSACTION;

    -- Everything that counted for the account before the first day of the statement.
    SELECT COALESCE(SUM(p.AmountMinor), 0) AS OpeningMinor
    FROM dbo.Postings AS p
    JOIN dbo.Transactions AS t ON t.Id = p.TransactionId
    WHERE p.AccountId = @AccountId AND t.EffectiveDate < @From;

    -- Every posting in the period, in the order it counts: by effective date, then in the order it was recorded.
    -- RunningMinor adds each line to the ones before it. ROWS UNBOUNDED PRECEDING says "this row and every row before
    -- it", which SQL Server can total as it goes. Without it the frame is RANGE, which is slower.
    SELECT t.Id AS TransactionId,
           t.EffectiveDate,
           t.Description,
           t.ReversesTransactionId,
           p.Id AS PostingId,
           p.AmountMinor,
           SUM(p.AmountMinor) OVER (ORDER BY t.EffectiveDate, t.Id, p.Id ROWS UNBOUNDED PRECEDING) AS RunningMinor
    FROM dbo.Postings AS p
    JOIN dbo.Transactions AS t ON t.Id = p.TransactionId
    WHERE p.AccountId = @AccountId AND t.EffectiveDate BETWEEN @From AND @To
    ORDER BY t.EffectiveDate, t.Id, p.Id;

    COMMIT TRANSACTION;
END;
GO

GRANT EXECUTE ON dbo.usp_GetAccountStatement TO ledger_app;