using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// Integration tests run against a real SQL Server (Developer/Enterprise/Standard with SQL Server Agent running).
/// They are skipped unless REPLICATOR_TEST_SQL_SERVER is set. The server is configured as its own distributor
/// if needed, and every test creates and removes its own databases (named ReplTest_*).
///
///   REPLICATOR_TEST_SQL_SERVER    address, e.g. localhost or SQL01\DEV
///   REPLICATOR_TEST_SQL_USER      SQL login (omit for Windows authentication)
///   REPLICATOR_TEST_SQL_PASSWORD  its password
///   REPLICATOR_TEST_SQL_SERVER2   optional second server for multi-server tests (remote distributor);
///                                 it uses the same login, and must not have distribution set up
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string Collection = "SQL Server";

    public SqlServerFixture()
    {
        var address = Environment.GetEnvironmentVariable("REPLICATOR_TEST_SQL_SERVER");
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        var user = Environment.GetEnvironmentVariable("REPLICATOR_TEST_SQL_USER");
        Server = new ServerRegistration
        {
            DisplayName = "Integration test server",
            Address = address,
            Authentication = string.IsNullOrWhiteSpace(user) ? AuthenticationKind.Windows : AuthenticationKind.SqlLogin,
            UserName = user,
            Password = Environment.GetEnvironmentVariable("REPLICATOR_TEST_SQL_PASSWORD"),
            TrustServerCertificate = true,
        };

        var address2 = Environment.GetEnvironmentVariable("REPLICATOR_TEST_SQL_SERVER2");
        if (!string.IsNullOrWhiteSpace(address2))
        {
            Server2 = new ServerRegistration
            {
                DisplayName = "Second integration test server",
                Address = address2,
                Authentication = Server.Authentication,
                UserName = Server.UserName,
                Password = Server.Password,
                TrustServerCertificate = true,
            };
        }
    }

    public ServerRegistration? Server { get; }

    /// <summary>The optional second server; null unless REPLICATOR_TEST_SQL_SERVER2 is set.</summary>
    public ServerRegistration? Server2 { get; }
    public SqlConnectionFactory Connections { get; } = new();
    public ServerInspector Inspector => new(Connections);
    public ScriptRunner Runner => new(Connections);
    public ServerInfo Info { get; private set; } = null!;
    public ScriptTarget Target => ScriptTarget.For(Server!);
    public ScriptTarget Target2 => ScriptTarget.For(Server2!);

    public IReadOnlyDictionary<Guid, ServerRegistration> Servers =>
        new[] { Server, Server2 }.OfType<ServerRegistration>().ToDictionary(s => s.Id);

    public async ValueTask InitializeAsync()
    {
        if (Server is null)
        {
            return;
        }

        Info = await Inspector.InspectAsync(Server);
        if (!Info.Distributor.IsInstalled)
        {
            var setup = DistributionScriptBuilder.Build(new DistributionSetupRequest
            {
                Server = Target,
                ReplicationName = Info.ServerName,
                SnapshotFolder = DistributionScriptBuilder.SuggestSnapshotFolder(Info.DefaultDataPath),
            });
            var result = await Runner.RunAsync(setup, Servers);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("Distribution setup failed: " + result.ErrorMessage);
            }

            Info = await Inspector.InspectAsync(Server);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Skips the calling test when no server is configured.</summary>
    public void RequireServer()
    {
        if (Server is null)
        {
            Assert.Skip("Set REPLICATOR_TEST_SQL_SERVER (and optionally REPLICATOR_TEST_SQL_USER / REPLICATOR_TEST_SQL_PASSWORD) to run integration tests.");
        }

        if (Info.AgentState != AgentServiceState.Running)
        {
            Assert.Skip("SQL Server Agent isn't running on the test server.");
        }
    }

    /// <summary>Skips the calling test unless a second server is configured too.</summary>
    public void RequireSecondServer()
    {
        RequireServer();
        if (Server2 is null)
        {
            Assert.Skip("Set REPLICATOR_TEST_SQL_SERVER2 to run tests that need two servers.");
        }
    }

    /// <summary>
    /// Runs a script and asserts it succeeded. Steps that may fail without stopping the script
    /// (best-effort guards) must still succeed here unless <paramref name="allowWarnings"/> is set,
    /// so a guard with broken T-SQL cannot hide behind ContinueOnError.
    /// </summary>
    public async Task<ScriptRunResult> RunAsync(ReplicationScript script, bool allowWarnings = false)
    {
        var result = await Runner.RunAsync(script, Servers);
        Assert.True(result.Succeeded, $"{script.Title} failed: {result.ErrorMessage}\n{result.Log}");
        if (!allowWarnings)
        {
            var warning = result.Steps.FirstOrDefault(s => s.State == StepState.Warning);
            Assert.True(warning is null, $"{script.Title}: step \"{warning?.Step.Description}\" failed: {warning?.Message}\n{result.Log}");
        }

        return result;
    }

    public async Task ExecAsync(string sql, string database = "master", ServerRegistration? server = null)
    {
        await using var connection = Connections.Create(server ?? Server!, database);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql, string database = "master", ServerRegistration? server = null)
    {
        await using var connection = Connections.Create(server ?? Server!, database);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    /// <summary>Polls until <paramref name="condition"/> is true or the timeout expires.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string description)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await condition())
                {
                    return;
                }
            }
            catch (SqlException)
            {
                // The object may not exist yet (e.g. before the snapshot is applied).
            }

            await Task.Delay(1000);
        }

        Assert.Fail($"Timed out after {timeout.TotalSeconds:0} s waiting for: {description}");
    }

    public Task<int> CountRowsAsync(string database, string table, ServerRegistration? server = null) =>
        ScalarAsync<int>($"SELECT COUNT(*) FROM {table};", database, server);

    public async Task CreateSourceDatabaseAsync(string database, ServerRegistration? server = null)
    {
        await DropDatabaseAsync(database, server);
        await ExecAsync($"CREATE DATABASE {TSql.QuoteName(database)};", server: server);
        await ExecAsync(
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY PRIMARY KEY, Name nvarchar(100) NOT NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, CustomerId int NOT NULL, Amount decimal(10,2) NOT NULL);
            CREATE TABLE dbo.AuditNoPk (Id int NOT NULL, Note nvarchar(50));
            INSERT dbo.Customers (Name) VALUES (N'Ada'), (N'Linus'), (N'Grace');
            INSERT dbo.Orders VALUES (1, 1, 10.50), (2, 2, 99.00);
            INSERT dbo.AuditNoPk VALUES (1, N'no key');
            EXEC (N'CREATE SCHEMA archive');
            EXEC (N'CREATE TABLE archive.Orders (Id int PRIMARY KEY, Amount decimal(10,2) NOT NULL)');
            EXEC (N'INSERT archive.Orders VALUES (100, 1.00)');
            """, database, server);
    }

    /// <summary>
    /// Removes everything a test may have left behind for a database, even after a failure part-way:
    /// its agent jobs and its replication metadata at the distributor (the main test server), its
    /// replication metadata at the publisher, and the database itself. Safe to call for databases that
    /// do not exist. <paramref name="server"/> is where the database lives (default: the main test server).
    /// </summary>
    public async Task DropDatabaseAsync(string database, ServerRegistration? server = null)
    {
        // REPLICATOR_TEST_KEEP=1 leaves everything in place, to investigate a failing test.
        if (Environment.GetEnvironmentVariable("REPLICATOR_TEST_KEEP") == "1")
        {
            return;
        }

        // Other sessions create and delete agent jobs too (the server's own, or another test run). When SQL Server
        // picks this cleanup as the victim of a deadlock with one of them, it starts over: every part can be repeated.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DropDatabaseOnceAsync(database, server ?? Server!);
                return;
            }
            catch (SqlException ex) when (ex.Number is 1205 or 3998 && attempt < 5) // 3998: what is left of a deadlock that a procedure of SQL Server's caught.
            {
                await Task.Delay(500 * attempt);
            }
        }
    }

    private async Task DropDatabaseOnceAsync(string database, ServerRegistration server)
    {
        var literal = TSql.Literal(database);
        var name = TSql.QuoteName(database);
        var publisher = TSql.Literal(await ScalarAsync<string>("SELECT @@SERVERNAME;", server: server));

        // Agents run at the distributor, which is the main test server for every test publisher. Job names hold a
        // shortened database name (ReplTest_MergeDrop_79 for ReplTest_MergeDrop_793d5f), so the steps are searched too.
        await ExecAsync(
            $"""
            DECLARE @db sysname = {literal}, @job uniqueidentifier;
            WHILE 1 = 1
            BEGIN
                SET @job = (SELECT TOP (1) j.job_id FROM msdb.dbo.sysjobs AS j
                            WHERE j.category_id BETWEEN 10 AND 20
                              AND (CHARINDEX(@db, j.name) > 0 OR EXISTS (SELECT 1 FROM msdb.dbo.sysjobsteps AS s WHERE s.job_id = j.job_id AND CHARINDEX(@db, s.command) > 0)));
                IF @job IS NULL BREAK;
                -- sp_stop_job refuses jobs that are not running, and TRY/CATCH cannot catch that refusal.
                IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity WHERE job_id = @job AND session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
                           AND start_execution_date IS NOT NULL AND stop_execution_date IS NULL)
                    EXEC msdb.dbo.sp_stop_job @job_id = @job;
                EXEC msdb.dbo.sp_delete_job @job_id = @job;
            END;
            """);

        await ExecAsync(
            $"""
            DECLARE @db sysname = {literal};
            IF DB_ID(@db) IS NOT NULL
            BEGIN
                BEGIN TRY EXEC sys.sp_removedbreplication @dbname = @db; END TRY BEGIN CATCH END CATCH;
                ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {name};
            END;
            """, server: server);

        await ExecAsync(
            $"""
            DECLARE @db sysname = {literal}, @publisher sysname = {publisher}, @distdb sysname, @sql nvarchar(max);
            IF OBJECT_ID(N'msdb.dbo.MSdistpublishers', N'U') IS NOT NULL
                SELECT @distdb = distribution_db FROM msdb.dbo.MSdistpublishers WHERE UPPER(name) = UPPER(@publisher);
            IF @distdb IS NOT NULL
            BEGIN
                SET @sql = N'EXEC ' + QUOTENAME(@distdb) + N'.sys.sp_removedistpublisherdbreplication @publisher = @publisher, @publisher_db = @db;';
                BEGIN TRY EXEC sys.sp_executesql @sql, N'@publisher sysname, @db sysname', @publisher, @db; END TRY BEGIN CATCH END CATCH;
                SET @sql = N'DELETE FROM ' + QUOTENAME(@distdb) + N'.dbo.MSlogreader_agents WHERE publisher_db = @db;';
                BEGIN TRY EXEC sys.sp_executesql @sql, N'@db sysname', @db; END TRY BEGIN CATCH END CATCH;
            END;
            """);
    }

    /// <summary>True while the named SQL Server Agent job is running.</summary>
    public async Task<bool> IsJobRunningAsync(string jobName) =>
        await ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM msdb.dbo.sysjobactivity AS ja JOIN msdb.dbo.sysjobs AS j ON j.job_id = ja.job_id
            WHERE j.name = {TSql.Literal(jobName)}
              AND ja.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
              AND ja.start_execution_date IS NOT NULL AND ja.stop_execution_date IS NULL
            """) > 0;

    /// <summary>Number of replication agent jobs whose name mentions the database.</summary>
    public async Task<int> CountAgentJobsAsync(string database) =>
        await ScalarAsync<int>($"SELECT COUNT(*) FROM msdb.dbo.sysjobs WHERE CHARINDEX({TSql.Literal(database)}, name) > 0 AND category_id BETWEEN 10 AND 20");

    public async Task<IReadOnlyList<ArticleSelection>> EligibleArticlesAsync(string database, ReplicationType type, ServerRegistration? server = null) =>
        (await Inspector.GetTablesAsync(server ?? Server!, database))
            .Where(t => Core.Capabilities.ArticleEligibility.Evaluate(t, type).IsSupported)
            .Select(ArticleSelection.From)
            .ToList();
}

[CollectionDefinition(SqlServerFixture.Collection, DisableParallelization = true)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>;
