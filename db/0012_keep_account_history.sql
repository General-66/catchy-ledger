-- 0012: Accounts keeps every version of itself.
--
-- A system-versioned temporal table: whenever a row changes, SQL Server copies the old version into
-- dbo.AccountsHistory, stamped with the moments it was valid from and to. The app never writes the history; it can't
-- forget to. So "was this wallet allowed to go overdrawn on 3 December, and who changed that?" always has an answer.
--
-- Accounts is an ordinary table (0002), so it can become temporal now. A ledger table never could.

-- Who made each version of an account: the caller named by the API key. NULL for accounts opened before this script.
ALTER TABLE dbo.Accounts ADD ChangedBy nvarchar(100) NULL;
GO

-- The two period columns, filled in by SQL Server itself from now on. HIDDEN keeps them out of SELECT *, so nothing
-- that reads Accounts today notices them. Every existing row starts its history now.
ALTER TABLE dbo.Accounts ADD
    ValidFrom datetime2(7) GENERATED ALWAYS AS ROW START HIDDEN NOT NULL
        CONSTRAINT DF_Accounts_ValidFrom DEFAULT SYSUTCDATETIME(),
    ValidTo   datetime2(7) GENERATED ALWAYS AS ROW END HIDDEN NOT NULL
        CONSTRAINT DF_Accounts_ValidTo DEFAULT CONVERT(datetime2(7), '9999-12-31 23:59:59.9999999'),
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo);
GO

ALTER TABLE dbo.Accounts SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.AccountsHistory));
GO

-- Opening an account now records who opened it. Otherwise the same as 0008; CREATE OR ALTER keeps its GRANT EXECUTE.
CREATE OR ALTER PROCEDURE dbo.usp_CreateAccount
    @Code           varchar(20),
    @Name           nvarchar(100),
    @Type           varchar(10),
    @Currency       char(3),
    @AllowOverdraft bit,
    @ChangedBy      nvarchar(100),
    @AccountId      bigint OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF NULLIF(@ChangedBy, N'') IS NULL
        THROW 50020, N'ChangedBy is required: the caller opening the account.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        INSERT INTO dbo.Accounts (Code, Name, Type, Currency, AllowOverdraft, ChangedBy)
        VALUES (@Code, @Name, @Type, @Currency, @AllowOverdraft, @ChangedBy);

        SET @AccountId = SCOPE_IDENTITY();

        -- Every account starts at zero: money only ever arrives through a posting.
        INSERT INTO dbo.AccountBalances (AccountId, BalanceMinor)
        VALUES (@AccountId, 0);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        THROW; -- a code already in use arrives as error 2627 on UQ_Accounts_Code, as before
    END CATCH;
END;
GO

-- Changes an account's name, its overdraft setting, or both. NULL leaves that one as it is. Code, Type and Currency
-- never change: every posting already on the account was made on their meaning.
CREATE PROCEDURE dbo.usp_UpdateAccount
    @AccountId      bigint,
    @Name           nvarchar(100),
    @AllowOverdraft bit,
    @ChangedBy      nvarchar(100),
    @Changed        bit OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Message nvarchar(2048), @Rows int;

    IF NULLIF(@ChangedBy, N'') IS NULL
        THROW 50020, N'ChangedBy is required: the caller changing the account.', 1;

    IF @Name IS NOT NULL AND TRIM(@Name) = N''
        THROW 50020, N'An account''s name can''t be blank.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Take the lock every posting to this account takes, as usp_WriteTransaction does. Whether a posting is
        -- refused for insufficient funds depends on AllowOverdraft, so a change to it waits for any posting on the
        -- account to commit, and a posting that comes later waits for the change. Nobody decides on a stale flag.
        IF NOT EXISTS (SELECT 1 FROM dbo.AccountBalances WITH (UPDLOCK, HOLDLOCK) WHERE AccountId = @AccountId)
        BEGIN
            SET @Message = CONCAT(N'Account ', @AccountId, N' does not exist.');
            THROW 50014, @Message, 1;
        END;

        -- Changes the row only if something really changes: every UPDATE of a temporal table writes a history row,
        -- even one that sets the same values. The binary collation makes "bank" and "Bank" count as different names.
        UPDATE dbo.Accounts
        SET Name = COALESCE(@Name, Name),
            AllowOverdraft = COALESCE(@AllowOverdraft, AllowOverdraft),
            ChangedBy = @ChangedBy
        WHERE Id = @AccountId
          AND (Name COLLATE Latin1_General_BIN2 <> COALESCE(@Name, Name) COLLATE Latin1_General_BIN2
               OR AllowOverdraft <> COALESCE(@AllowOverdraft, AllowOverdraft));

        SET @Rows = @@ROWCOUNT;
        SET @Changed = CASE WHEN @Rows = 1 THEN 1 ELSE 0 END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        THROW;
    END CATCH;
END;
GO

-- The app changes accounts only through usp_UpdateAccount, and reads their history. It can't touch the history
-- itself; SQL Server wouldn't let anyone while system-versioning is on, and the DENY says so where a reviewer looks.
GRANT EXECUTE ON dbo.usp_UpdateAccount TO ledger_app;
GRANT SELECT ON dbo.AccountsHistory TO ledger_app;
DENY UPDATE, DELETE ON dbo.Accounts TO ledger_app;
DENY INSERT, UPDATE, DELETE ON dbo.AccountsHistory TO ledger_app;