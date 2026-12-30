using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>Backups and restores on a real server, in a folder of the test's own that SQL Server may write to.</summary>
[Collection(SqlServerFixture.Collection)]
[Trait("Category", "Integration")]
public sealed class BackupIntegrationTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly string _database = "ReplTest_Bk_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ReplTest_Backup_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<string> _logins = [];
    private string Copy => _database + "_copy";
    private BackupRunner Runner => new(sql.Connections);
    private BackupReader Reader => new(sql.Connections);

    public async ValueTask InitializeAsync()
    {
        if (sql.Server is null)
        {
            return;
        }

        Directory.CreateDirectory(_folder);
        if (OperatingSystem.IsWindows())
        {
            await AllowSqlServerAsync();
        }

        await sql.CreateSourceDatabaseAsync(_database);
        await sql.ExecAsync($"ALTER DATABASE [{_database}] SET RECOVERY FULL;");
    }

    [SupportedOSPlatform("windows")]
    private async Task AllowSqlServerAsync()
    {
        var account = await sql.ScalarAsync<string>("SELECT TOP (1) service_account FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server (%';");
        var folder = new DirectoryInfo(_folder);
        var security = folder.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new NTAccount(account!), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    public async ValueTask DisposeAsync()
    {
        if (sql.Server is null)
        {
            return;
        }

        foreach (var database in new[] { _database, Copy })
        {
            await sql.DropDatabaseAsync(database);
            await sql.ExecAsync($"EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{database}';");
        }

        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools(); // The login can't go while a connection kept for later still uses it.
        foreach (var login in _logins)
        {
            await sql.ExecAsync($"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];");
        }

        Directory.Delete(_folder, recursive: true);
    }

    private BackupPlan Plan(Func<BackupPlan, BackupPlan>? change = null)
    {
        var plan = new BackupPlan
        {
            Name = "Test",
            Databases = [new BackupTarget { ServerId = sql.Server!.Id, Database = _database }],
            Location = new BackupLocation { Path = _folder },
        };
        return change?.Invoke(plan) ?? plan;
    }

    private async Task<BackupOutcome> RunAsync(BackupPlan plan, BackupFile? lastFull = null, ServerRegistration? server = null, List<string>? activity = null) =>
        await Runner.RunAsync(new BackupRequest(plan, plan.Databases[0], server ?? sql.Server!, lastFull, FullDue: lastFull is null, TimeZoneInfo.Local),
            new Activity(activity ?? []), TestContext.Current.CancellationToken);

    /// <summary>What the wizard gets to see of the database.</summary>
    private async Task<BackupCandidate> CandidateAsync() =>
        (await Reader.GetDatabasesAsync(sql.Server!, TestContext.Current.CancellationToken)).Single(d => d.Database == _database);

    private static BackupFile Good(BackupOutcome outcome, BackupKind kind)
    {
        Assert.Null(outcome.Run.Error);
        Assert.Equal(kind, outcome.Run.Kind);
        return outcome.Run.Files[0];
    }

    [Fact]
    public async Task A_full_and_a_differential_backup_restore_as_a_new_database()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var plan = Plan();
        var activity = new List<string>();
        var first = await RunAsync(plan, activity: activity);
        var full = Good(first, BackupKind.Full);
        Assert.Null(first.Run.Warning);
        Assert.Equal([BackupKind.Full, BackupKind.Log], first.Run.Files.Select(f => f.Kind));
        Assert.All(first.Run.Files, f => Assert.True(File.Exists(f.Path), f.Path));
        Assert.True(full.IsVerified);
        Assert.Equal(new FileInfo(full.Path).Length, full.SizeBytes, tolerance: 200_000);
        Assert.Contains("Full backup, 100%", activity);
        Assert.Contains("Checking the full backup", activity);
        Assert.StartsWith(Path.Combine(_folder, _database) + @"\", full.Path.Replace('/', '\\'));

        await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Later');", _database);
        var differential = Good(await RunAsync(plan, full), BackupKind.Differential);
        Assert.Equal(full.SetId, differential.BaseSetId);
        await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Too late');", _database);

        // The history the wizard shows knows it, and doesn't take it for another tool's.
        var known = (await Reader.GetDatabasesAsync(sql.Server!, ct)).Single(d => d.Database == _database);
        Assert.NotNull(known.LastFull);
        Assert.Null(known.LastFullByOthers);
        Assert.False(known.HasOtherLogBackups);
        Assert.InRange(known.LastFull.Value, full.FinishedUtc.AddMinutes(-1), full.FinishedUtc.AddMinutes(1));

        var point = RestorePoint.From([full, differential])[0];
        var script = BackupSql.Restore(sql.Target, point, Copy,
            await Reader.GetFileListAsync(sql.Server!, full, ct), await Reader.GetFileListAsync(sql.Server!, differential, ct));
        await sql.RunAsync(script);
        Assert.Equal(4, await sql.CountRowsAsync(Copy, "dbo.Customers"));
        Assert.Equal(5, await sql.CountRowsAsync(_database, "dbo.Customers"));
        Assert.Equal("sa", await sql.ScalarAsync<string>($"SELECT SUSER_SNAME(owner_sid) FROM sys.databases WHERE name = N'{Copy}';"), ignoreCase: true);
        Assert.Equal(0, await sql.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM sys.master_files a JOIN sys.master_files b ON a.physical_name = b.physical_name AND a.database_id <> b.database_id WHERE a.database_id = DB_ID(N'{Copy}');"));

        // The name is taken now, and what has it isn't touched.
        await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Mine');", Copy);
        var again = await sql.Runner.RunAsync(script, sql.Servers, cancellationToken: ct);
        Assert.False(again.Succeeded);
        Assert.Contains("already a database named", again.ErrorMessage);
        Assert.Equal(5, await sql.CountRowsAsync(Copy, "dbo.Customers"));
    }

    [Fact]
    public async Task A_full_backup_of_another_tool_gets_a_full_one_after_it()
    {
        sql.RequireServer();
        var plan = Plan();
        Assert.Null((await CandidateAsync()).LastFull);

        // A copy is a backup too, but no other tool's series to keep out of.
        await sql.ExecAsync($"BACKUP DATABASE [{_database}] TO DISK = N'{Path.Combine(_folder, "first.bak")}' WITH INIT, COPY_ONLY;");
        var candidate = await CandidateAsync();
        Assert.NotNull(candidate.LastFull);
        Assert.Null(candidate.LastFullByOthers);

        var full = Good(await RunAsync(plan), BackupKind.Full);
        await sql.ExecAsync($"BACKUP DATABASE [{_database}] TO DISK = N'{Path.Combine(_folder, "other.bak")}' WITH INIT;");
        var next = Good(await RunAsync(plan, full), BackupKind.Full);
        Assert.Contains("another tool", next.Note);
        Assert.NotNull((await CandidateAsync()).LastFullByOthers);

        // A copy doesn't get in the way.
        await sql.ExecAsync($"BACKUP DATABASE [{_database}] TO DISK = N'{Path.Combine(_folder, "copy.bak")}' WITH INIT, COPY_ONLY;");
        Assert.Null(Good(await RunAsync(plan, next), BackupKind.Differential).Note);
    }

    [Fact]
    public async Task A_full_backup_whose_file_is_gone_is_made_again()
    {
        sql.RequireServer();
        var plan = Plan();
        var full = Good(await RunAsync(plan), BackupKind.Full);
        File.Delete(full.Path);
        var outcome = await RunAsync(plan, full);
        Assert.True(outcome.IsLastFullMissing);
        Assert.Contains("gone", Good(outcome, BackupKind.Full).Note);
    }

    [Fact]
    public async Task The_log_is_left_alone_when_another_tool_backs_it_up_or_nothing_keeps_it()
    {
        sql.RequireServer();
        var plan = Plan();
        var full = Good(await RunAsync(plan), BackupKind.Full);
        for (var i = 0; i < 2; i++)
        {
            await sql.ExecAsync($"BACKUP LOG [{_database}] TO DISK = N'{Path.Combine(_folder, $"other{i}.trn")}' WITH INIT;");
        }

        var outcome = await RunAsync(plan, full);
        Assert.Contains("other tool", Good(outcome, BackupKind.Differential).Note);
        Assert.Single(outcome.Run.Files);
        Assert.True((await CandidateAsync()).HasOtherLogBackups);

        await sql.ExecAsync($"ALTER DATABASE [{_database}] SET RECOVERY SIMPLE;");
        outcome = await RunAsync(plan, full);
        Good(outcome, BackupKind.Differential);
        Assert.Single(outcome.Run.Files);
        Assert.Null(outcome.Run.Warning);
    }

    [Fact]
    public async Task The_log_stops_growing_once_the_plan_backs_it_up()
    {
        sql.RequireServer();
        var plan = Plan();
        var full = Good(await RunAsync(plan), BackupKind.Full);
        async Task<double> UsedAsync() => Convert.ToDouble(await sql.ScalarAsync<object>("SELECT log_since_last_log_backup_mb FROM sys.dm_db_log_stats(DB_ID());", _database), System.Globalization.CultureInfo.InvariantCulture);
        await sql.ExecAsync("CREATE TABLE dbo.Big (Id int IDENTITY, Data char(8000) NOT NULL); INSERT dbo.Big (Data) SELECT TOP (4000) 'x' FROM sys.all_columns a CROSS JOIN sys.all_columns b;", _database);
        var before = await UsedAsync();
        await RunAsync(plan, full);
        Assert.True(before > 30, $"{before} MB");
        Assert.True(await UsedAsync() < 1, $"{before} MB before, {await UsedAsync()} MB after");
        Assert.Null(await sql.ScalarAsync<string>($"SELECT log_reuse_wait_desc FROM sys.databases WHERE name = N'{_database}' AND log_reuse_wait_desc = 'LOG_BACKUP';"));
    }

    [Fact]
    public async Task Old_files_are_deleted_and_only_backups()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var full = Good(await RunAsync(Plan()), BackupKind.Full);
        Assert.Null(await Runner.DeleteAsync(sql.Server!, full, ct));
        Assert.False(File.Exists(full.Path));
        Assert.Null(await Runner.DeleteAsync(sql.Server!, full, ct)); // Gone already.

        var other = Path.Combine(_folder, "letter.bak");
        await File.WriteAllTextAsync(other, "Dear reader, this isn't a backup.", ct);
        Assert.NotNull(await Runner.DeleteAsync(sql.Server!, full with { Path = other }, ct));
        Assert.True(File.Exists(other));
        Assert.NotNull(await Runner.DeleteAsync(sql.Server!, full with { Storage = BackupStorage.AzureBlob, Path = "https://x.blob.core.windows.net/b/f.bak" }, ct));
    }

    [Fact]
    public async Task Whenever_a_backup_is_stopped_the_files_there_are_the_files_it_tells_of()
    {
        sql.RequireServer();
        await sql.ExecAsync("CREATE TABLE dbo.Big (Id int IDENTITY, Data binary(8000) NOT NULL); INSERT dbo.Big (Data) SELECT TOP (40000) CRYPT_GEN_RANDOM(8000) FROM sys.all_columns a CROSS JOIN sys.all_columns b;", _database);
        var plan = Plan(p => p with { Verify = true });
        var stopped = 0;
        for (var i = 0; i < 12; i++)
        {
            // From right after the backup starts to somewhere in the check that follows it.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var delay = TimeSpan.FromMilliseconds(i * 40);
            var activity = new Activity([], onReport: text =>
            {
                if (text == "Full backup")
                {
                    stop.CancelAfter(delay);
                }
            });
            IEnumerable<string> told = [];
            try
            {
                var outcome = await Runner.RunAsync(new BackupRequest(plan, plan.Databases[0], sql.Server!, null, FullDue: true, TimeZoneInfo.Local), activity, stop.Token);
                Assert.Null(outcome.Run.Error);
                told = outcome.Run.Files.Select(f => f.Path);
            }
            catch (OperationCanceledException)
            {
                stopped++;
            }

            var there = Directory.GetFiles(_folder, "*", SearchOption.AllDirectories);
            Assert.True(told.Order().SequenceEqual(there.Order()), $"Stopped after {delay.TotalMilliseconds} ms: told of {string.Join(", ", told)}, there are {string.Join(", ", there)}");
            foreach (var file in there)
            {
                File.Delete(file);
            }
        }

        Assert.InRange(stopped, 1, 12);
        TestContext.Current.TestOutputHelper?.WriteLine($"{stopped} of 12 were stopped before there was a backup.");
    }

    [Fact]
    public async Task What_goes_wrong_is_said_in_words()
    {
        sql.RequireServer();
        var gone = Plan(p => p with { Databases = [p.Databases[0] with { Database = "ReplTest_NotThere" }] });
        Assert.Contains("no database ReplTest_NotThere", (await RunAsync(gone)).Run.Error);

        var file = Path.Combine(_folder, "file.txt");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);
        var nowhere = (await RunAsync(Plan(p => p with { Location = new BackupLocation { Path = Path.Combine(file, "sub") } }))).Run;
        Assert.Contains("folder", nowhere.Error);
        Assert.Empty(nowhere.Files);

        var share = Plan(p => p with { Location = new BackupLocation { Storage = BackupStorage.SharedFolder, Path = @"\\127.0.0.1\ReplTest_NoSuchShare" } });
        Assert.Contains("can't reach the network folder", (await RunAsync(share)).Run.Error);

        await sql.ExecAsync($"ALTER DATABASE [{_database}] SET OFFLINE WITH ROLLBACK IMMEDIATE;");
        try
        {
            Assert.Contains("while it's offline", (await RunAsync(Plan())).Run.Error);
        }
        finally
        {
            await sql.ExecAsync($"ALTER DATABASE [{_database}] SET ONLINE;");
        }
    }

    [Fact]
    public async Task A_sign_in_that_may_only_back_up_is_enough()
    {
        sql.RequireServer();
        var login = "ReplTest_low_" + Guid.NewGuid().ToString("N")[..8];
        var password = "Aa1!" + Guid.NewGuid().ToString("N");
        _logins.Add(login);
        await sql.ExecAsync($"CREATE LOGIN [{login}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF;");
        var access = BackupSql.GrantAccess(sql.Target, _database, login);
        await sql.RunAsync(new ReplicationScript("Test", [access, access])); // A plan that's edited runs it again.
        var server = sql.Server!.Clone();
        server.Authentication = AuthenticationKind.SqlLogin;
        server.UserName = login;
        server.Password = password;

        // SQL Server doesn't make folders for it. This computer can, being the server.
        var outcome = await RunAsync(Plan(), server: server);
        var full = Good(outcome, BackupKind.Full);
        Assert.Equal(2, outcome.Run.Files.Count);
        Assert.False(full.IsVerified);
        Assert.Contains("CREATE ANY DATABASE", outcome.Run.Warning);
        Good(await RunAsync(Plan(), full, server), BackupKind.Differential);

        var verify = BackupSql.GrantVerify(sql.Target, login);
        await sql.RunAsync(new ReplicationScript("Test", [verify, verify]));
        outcome = await RunAsync(Plan(), full, server);
        Assert.True(Good(outcome, BackupKind.Differential).IsVerified);
        Assert.Null(outcome.Run.Warning);
        Assert.Null(await Runner.DeleteAsync(server, full, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(full.Path));
    }

    [Fact]
    public async Task The_wizards_steps_run_and_leave_nothing_behind()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var facts = await Reader.GetFactsAsync(sql.Server!, ct);
        Assert.NotNull(facts.DefaultFolder);
        Assert.Equal(sql.Info.ServerName, facts.ServerName);
        var location = new BackupLocation { Path = _folder };
        var folder = BackupPaths.Folder(location, _folder, facts.ServerName, _database);
        var second = BackupPaths.Folder(location, _folder, facts.ServerName, "Another one");
        await sql.RunAsync(new ReplicationScript("Test", [BackupSql.Test(sql.Target, location, [folder, second], facts.Compresses)]));
        Assert.True(Directory.Exists(second));
        Assert.Empty(Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
        Assert.True(Directory.Exists(folder));

        var wrong = await sql.Runner.RunAsync(
            new ReplicationScript("Test", [BackupSql.Test(sql.Target, new BackupLocation { Storage = BackupStorage.SharedFolder }, [@"\\127.0.0.1\ReplTest_NoSuchShare\x"], facts.Compresses)]),
            sql.Servers, cancellationToken: ct);
        Assert.False(wrong.Succeeded);
        Assert.Contains("can't reach the network folder", wrong.ErrorMessage);

        // A key for a place that doesn't exist: saved, replaced, and refused by the storage, not by the T-SQL.
        var cloud = new BackupLocation { Storage = BackupStorage.AzureBlob, Path = $"https://repltest{Guid.NewGuid().ToString("N")[..8]}.blob.core.windows.net/backups" };
        try
        {
            await sql.RunAsync(new ReplicationScript("Test", [BackupSql.SaveCredential(sql.Target, cloud, "?sv=2024&sig=it's")]));
            await sql.RunAsync(new ReplicationScript("Test", [BackupSql.SaveCredential(sql.Target, cloud, "sv=2025&sig=new")]));
            Assert.Equal("SHARED ACCESS SIGNATURE", await sql.ScalarAsync<string>($"SELECT credential_identity FROM sys.credentials WHERE name = N'{BackupSql.CredentialName(cloud)}';"));
        }
        finally
        {
            await sql.ExecAsync($"IF EXISTS (SELECT 1 FROM sys.credentials WHERE name = N'{BackupSql.CredentialName(cloud)}') DROP CREDENTIAL [{BackupSql.CredentialName(cloud)}];");
        }
    }

    [Fact]
    public async Task A_file_someone_picks_says_what_it_is()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var plan = Plan();
        var full = Good(await RunAsync(plan), BackupKind.Full);
        var differential = Good(await RunAsync(plan, full), BackupKind.Differential);
        var one = await Reader.GetHeaderAsync(sql.Server!, plan.Location, full.Path, ct);
        var two = await Reader.GetHeaderAsync(sql.Server!, plan.Location, differential.Path, ct);
        Assert.Equal((_database, BackupKind.Full, full.SetId), (one.File.Database, one.File.Kind, one.File.SetId));
        Assert.Equal((BackupKind.Differential, full.SetId), (two.File.Kind, two.File.BaseSetId));
        Assert.Equal(sql.Info.ServerName, one.ServerName);
        Assert.Equal(2, RestorePoint.From([one.File, two.File]).Count);
        Assert.InRange(one.File.StartedUtc, full.StartedUtc.AddMinutes(-1), full.StartedUtc.AddMinutes(1));
    }

    private sealed class Activity(List<string> seen, Action<string>? onReport = null) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (seen)
            {
                seen.Add(value);
            }

            onReport?.Invoke(value);
        }
    }
}
