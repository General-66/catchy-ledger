using DbUp;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure;

/// <summary>
/// Brings a database up to date by running the numbered scripts from db/, each one once, in order.
/// DbUp records every script it has run in a dbo.SchemaVersions table, so running this again only
/// runs the scripts added since. It works the same on SQL Server (your laptop, the tests) and on Azure SQL Database,
/// apart from the two differences <see cref="IsAzureSqlDatabase"/> explains.
/// </summary>
public static class LedgerMigrator
{
    /// <summary>Every script's resource name starts with this. See the EmbeddedResource line in the .csproj.</summary>
    public const string ScriptPrefix = "Ledger.Migrations.";

    /// <summary>SQL Server's own error for a sign-in that failed, such as one with the wrong password.</summary>
    private const int LoginFailed = 18456;

    /// <summary>
    /// True when the connection string points at Azure SQL Database, whose servers are all named
    /// something.database.windows.net. Two things work differently there. A database is made in the Azure portal,
    /// never by CREATE DATABASE. And the API's user is a contained database user with its own password, because a
    /// server login can only be made in the master database.
    /// </summary>
    public static bool IsAzureSqlDatabase(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var server = new SqlConnectionStringBuilder(connectionString).DataSource;
        return server.Contains(".database.windows.net", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Makes sure the database exists, then runs every script it hasn't run yet.</summary>
    public static void Migrate(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (IsAzureSqlDatabase(connectionString))
        {
            // Never CREATE DATABASE on Azure. A database made that way gets Azure's default size, which is a paid one,
            // not the free offer. You make it once in the portal; this only checks it's there.
            RequireAzureDatabase(connectionString);
        }
        else
        {
            EnsureDatabase.For.SqlDatabase(connectionString);
        }

        var upgrader = DeployChanges.To
            .SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(
                typeof(LedgerMigrator).Assembly,
                name => name.StartsWith(ScriptPrefix, StringComparison.Ordinal))
            // DbUp normally replaces $name$ in scripts with variables. The scripts use none, so switch it off
            // rather than risk a $ in a comment or string being read as one.
            .WithVariablesDisabled()
            .LogToConsole()
            .Build();

        var result = upgrader.PerformUpgrade();
        if (!result.Successful)
        {
            throw new InvalidOperationException(
                $"Database migration failed in script {result.ErrorScript?.Name}. Nothing after it ran.",
                result.Error);
        }
    }

    /// <summary>
    /// Makes sure the application's own user exists with the password in its connection string, and belongs to the
    /// ledger_app role from db/0006. Passwords never go in the scripts, so this runs after them, from C#. It's safe to
    /// run again: it creates only what's missing, and changes the password only if it differs.
    /// On SQL Server the user belongs to a server login. On Azure SQL Database it's a contained user.
    /// </summary>
    public static void EnsureAppUser(string adminConnectionString, string appConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(appConnectionString);

        var admin = new SqlConnectionStringBuilder(adminConnectionString);
        var app = new SqlConnectionStringBuilder(appConnectionString);
        var login = app.UserID;

        if (!string.Equals(admin.InitialCatalog, app.InitialCatalog, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The two connection strings name different databases, '{admin.InitialCatalog}' and '{app.InitialCatalog}'. Use the same Database= in both.");
        }

        // The login's name ends up inside dynamic SQL, so allow only plain names. QUOTENAME below is the second guard.
        if (login.Length is 0 or > 128 || !char.IsAsciiLetter(login[0]) || !login.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new InvalidOperationException(
                $"The app's User Id '{login}' must be letters, digits and underscores, starting with a letter, such as ledger_api.");
        }

        if (string.Equals(login, admin.UserID, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The app must not connect as the administrator. Give it its own User Id, such as ledger_api.");
        }

        if (app.Password.Length is 0 or > 128)
        {
            throw new InvalidOperationException("The app's Password must be 1 to 128 characters.");
        }

        if (IsAzureSqlDatabase(adminConnectionString))
        {
            EnsureContainedAppUser(admin, app);
            return;
        }

        // CREATE LOGIN, CREATE USER and ALTER ROLE can't take parameters, so each is built as a string and run with
        // sp_executesql. QUOTENAME wraps the name in [brackets] and the password in 'quotes', escaping anything inside,
        // so neither can break out of the statement.
        const string sql = """
            DECLARE @Sql nvarchar(max) = NULL;

            -- PWDCOMPARE checks a password against the stored hash, so an unchanged password is left alone.
            IF NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE name = @Login)
                SET @Sql = N'CREATE LOGIN ' + QUOTENAME(@Login) + N' WITH PASSWORD = ' + QUOTENAME(@Password, N'''') + N';';
            ELSE IF NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE name = @Login AND PWDCOMPARE(@Password, password_hash) = 1)
                SET @Sql = N'ALTER LOGIN ' + QUOTENAME(@Login) + N' WITH PASSWORD = ' + QUOTENAME(@Password, N'''') + N';';

            IF @Sql IS NOT NULL
                EXECUTE sys.sp_executesql @Sql;

            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @Login)
            BEGIN
                SET @Sql = N'CREATE USER ' + QUOTENAME(@Login) + N' FOR LOGIN ' + QUOTENAME(@Login) + N';';
                EXECUTE sys.sp_executesql @Sql;
            END;

            IF NOT EXISTS (
                SELECT 1
                FROM sys.database_role_members AS m
                JOIN sys.database_principals AS r ON r.principal_id = m.role_principal_id
                JOIN sys.database_principals AS u ON u.principal_id = m.member_principal_id
                WHERE r.name = N'ledger_app' AND u.name = @Login)
            BEGIN
                SET @Sql = N'ALTER ROLE ledger_app ADD MEMBER ' + QUOTENAME(@Login) + N';';
                EXECUTE sys.sp_executesql @Sql;
            END;
            """;

        using var connection = new SqlConnection(admin.ConnectionString);
        connection.Execute(sql, new { Login = login, app.Password });
    }

    /// <summary>Stops with a clear message if the Azure database hasn't been made yet, or its name is misspelled.</summary>
    private static void RequireAzureDatabase(string connectionString)
    {
        var target = new SqlConnectionStringBuilder(connectionString);
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };

        // master lists every database on the server, and asking it doesn't wake a paused database.
        using var connection = new SqlConnection(master.ConnectionString);
        var found = connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM sys.databases WHERE name = @Name;", new { Name = target.InitialCatalog });

        if (found == 0)
        {
            throw new InvalidOperationException(
                $"There's no database called '{target.InitialCatalog}' on {target.DataSource}. Make it in the Azure portal, "
                + "with the free offer applied, then run this again.");
        }
    }

    /// <summary>
    /// Azure SQL Database: the API's user is a contained database user, whose password lives in the database itself.
    /// A contained user's password can't be checked with PWDCOMPARE, so this tries signing in with it instead.
    /// </summary>
    private static void EnsureContainedAppUser(SqlConnectionStringBuilder admin, SqlConnectionStringBuilder app)
    {
        using var connection = new SqlConnection(admin.ConnectionString);
        var exists = connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM sys.database_principals WHERE name = @Login;", new { Login = app.UserID }) > 0;
        var passwordWorks = exists && CanSignIn(app);

        const string sql = """
            DECLARE @Sql nvarchar(max) = NULL;

            -- WITH PASSWORD makes a contained user: it signs in to this database alone, with no server login.
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @Login)
                SET @Sql = N'CREATE USER ' + QUOTENAME(@Login) + N' WITH PASSWORD = ' + QUOTENAME(@Password, N'''') + N';';
            ELSE IF @PasswordWorks = 0
                SET @Sql = N'ALTER USER ' + QUOTENAME(@Login) + N' WITH PASSWORD = ' + QUOTENAME(@Password, N'''') + N';';

            IF @Sql IS NOT NULL
                EXECUTE sys.sp_executesql @Sql;

            IF NOT EXISTS (
                SELECT 1
                FROM sys.database_role_members AS m
                JOIN sys.database_principals AS r ON r.principal_id = m.role_principal_id
                JOIN sys.database_principals AS u ON u.principal_id = m.member_principal_id
                WHERE r.name = N'ledger_app' AND u.name = @Login)
            BEGIN
                SET @Sql = N'ALTER ROLE ledger_app ADD MEMBER ' + QUOTENAME(@Login) + N';';
                EXECUTE sys.sp_executesql @Sql;
            END;
            """;

        connection.Execute(sql, new { Login = app.UserID, app.Password, PasswordWorks = passwordWorks });
    }

    /// <summary>True if the app's connection string can sign in as it stands: its user exists and the password is right.</summary>
    private static bool CanSignIn(SqlConnectionStringBuilder app)
    {
        // One try, no retries and no pooled connection: a wrong password won't come right by waiting.
        var probe = new SqlConnectionStringBuilder(app.ConnectionString) { ConnectRetryCount = 0, Pooling = false };

        try
        {
            using var connection = new SqlConnection(probe.ConnectionString);
            connection.Open();
            return true;
        }
        catch (SqlException error) when (error.Number == LoginFailed)
        {
            return false;
        }
    }
}