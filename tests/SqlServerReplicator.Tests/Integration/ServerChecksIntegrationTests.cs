using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>What the app asks a server about itself, where the answer depends on its version, its time zone, its owners or the login's rights.</summary>
[Collection(SqlServerFixture.Collection)]
public sealed class ServerChecksIntegrationTests(SqlServerFixture sql)
{
    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    [Fact]
    public async Task Snapshot_folder_check_works_on_versions_without_the_host_info_view()
    {
        sql.RequireServer();
        const string view = "sys.dm_os_host_info";

        Assert.Equal(sql.Info.HostPlatform ?? "Windows", await sql.ScalarAsync<string>(SnapshotFolderChecker.ReadServerSql), ignoreCase: true);

        // SQL Server 2016 doesn't have the view. A name no version has makes this server react the same way.
        Assert.Equal("Windows", await sql.ScalarAsync<string>(SnapshotFolderChecker.ReadServerSql.Replace(view, "sys.dm_no_such_view")));
    }

    [Fact]
    public async Task Server_times_become_the_right_moments()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = sql.Connections.Create(sql.Server!, "master");
        await connection.OpenAsync(ct);

        var clock = await ServerClock.ReadAsync(connection, ct);
        await using var command = new SqlCommand("SELECT GETDATE(), SYSUTCDATETIME();", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));

        var utc = new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero);
        Assert.InRange((clock.At(reader.GetDateTime(0))!.Value - utc).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_database_owner_without_rights_in_msdb_can_start_a_snapshot()
    {
        sql.RequireServer();
        if (await sql.ScalarAsync<int>("SELECT CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly'))") == 1)
        {
            Assert.Skip("Needs a server that accepts SQL logins.");
        }

        var source = UniqueName("SnapOwner");
        var publication = source + "_Pub";
        var owner = new ServerRegistration
        {
            DisplayName = "A database owner",
            Address = sql.Server!.Address,
            Authentication = AuthenticationKind.SqlLogin,
            UserName = source + "_login",
            Password = $"Aa1!{Guid.NewGuid():N}",
            TrustServerCertificate = true,
        };
        var login = TSql.QuoteName(owner.UserName!);
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            await sql.ExecAsync($"CREATE LOGIN {login} WITH PASSWORD = {TSql.Literal(owner.Password)}, CHECK_POLICY = OFF;");
            await sql.ExecAsync($"CREATE USER {login} FOR LOGIN {login}; ALTER ROLE db_owner ADD MEMBER {login};", source);
            await sql.RunAsync(PublicationScriptBuilder.Build(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Snapshot,
                Articles = await sql.EligibleArticlesAsync(source, ReplicationType.Snapshot),
                StartSnapshotNow = false,
            }));
            var refused = await Assert.ThrowsAsync<SqlException>(() => sql.ExecAsync("SELECT COUNT(*) FROM msdb.dbo.sysjobactivity;", source, owner));
            Assert.Equal(229, refused.Number);

            try
            {
                await sql.ExecAsync(PublicationScriptBuilder.StartSnapshot(ScriptTarget.For(owner), source, publication).Sql, source, owner);
            }
            catch (SqlException ex) when (ex.Message.Contains("repl_distributor"))
            {
                // SQL Server 2025 encrypts its own link to the distributor. If that was set up without trusting the server's
                // certificate, only sysadmins can start a snapshot, whatever the script does. The step got as far as asking.
                return;
            }

            await SqlServerFixture.WaitUntilAsync(async () => await sql.ScalarAsync<int>(
                $"""
                SELECT COUNT(*) FROM dbo.MSsnapshot_history AS h JOIN dbo.MSsnapshot_agents AS a ON a.id = h.agent_id
                WHERE a.publisher_db = {TSql.Literal(source)} AND h.runstatus = 2
                """, sql.Info.Distributor.LocalDistributionDatabases[0]) > 0, TimeSpan.FromMinutes(2), "the snapshot");
        }
        finally
        {
            await sql.DropDatabaseAsync(source);
            await sql.ExecAsync($"IF SUSER_ID({TSql.Literal(owner.UserName)}) IS NOT NULL DROP LOGIN {login};");
        }
    }

    [Fact]
    public async Task A_restored_database_with_an_unknown_owner_is_found_and_repaired()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var source = UniqueName("Owner");
        var copy = source + "_Copy";
        var login = TSql.QuoteName(source + "_login");
        var folder = await sql.Inspector.GetDefaultBackupFolderAsync(sql.Server!, ct) ?? sql.Info.DefaultDataPath
            ?? throw new InvalidOperationException("The server reported no backup or data folder.");
        var backupFile = folder.TrimEnd('/', '\\') + (folder.Contains('/') ? "/" : "\\") + source + ".bak";
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            await sql.ExecAsync(
                $"CREATE LOGIN {login} WITH PASSWORD = N'Aa1!{Guid.NewGuid():N}', CHECK_POLICY = OFF;\n" +
                $"ALTER AUTHORIZATION ON DATABASE::{TSql.QuoteName(source)} TO {login};");

            // The backup and restore steps of a peer-to-peer topology work on every edition.
            var steps = PeerToPeerScriptBuilder.Build(new PeerToPeerRequest
            {
                PublicationName = source + "_Pub",
                Articles = await sql.EligibleArticlesAsync(source, ReplicationType.PeerToPeer),
                Source = new PeerNode { Server = sql.Target, ReplicationName = sql.Info.ServerName, Database = source, NodeId = 1 },
                NewNodes = [new PeerNode { Server = sql.Target, ReplicationName = sql.Info.ServerName, Database = copy, NodeId = 2 }],
                BackupFile = backupFile,
                SourceFiles = await sql.Inspector.GetDatabaseFilesAsync(sql.Server!, source, ct),
            }).Steps;
            var restore = steps.Single(s => s.Sql.Contains("RESTORE DATABASE"));
            await sql.RunAsync(new ReplicationScript("Back up", [steps.Single(s => s.Sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal))]));

            // A server that doesn't know the owner: here because the login is gone after the backup was made.
            await sql.DropDatabaseAsync(source);
            await sql.ExecAsync($"DROP LOGIN {login};");

            // Restored by hand. In master the owner is whoever restored it, which hides the problem inside.
            await sql.ExecAsync(restore.Sql[..restore.Sql.IndexOf("IF DATABASEPROPERTYEX", StringComparison.Ordinal)]);
            var info = await sql.Inspector.InspectAsync(sql.Server!, ct);
            Assert.True(info.FindDatabase(copy)!.OwnerIsValid);
            var looked = await sql.Inspector.CheckDatabaseOwnerAsync(sql.Server!, info, copy, ct);
            Assert.False(looked.FindDatabase(copy)!.OwnerIsValid);
            Assert.Equal(info.Databases.Count, looked.Databases.Count);
            var check = Assert.Single(PrerequisiteChecker.CheckPublisher(looked, sql.Target, copy, ReplicationType.Transactional, sql.Info.ServerName), c => c.Title.Contains("invalid owner"));
            Assert.True(check.IsBlocking);

            await sql.RunAsync(new ReplicationScript("Fix the owner", [check.Fix!]));
            await AssertOwnedByTheBuiltInAdministratorAsync();

            // The app's own restore leaves nothing to repair.
            await sql.DropDatabaseAsync(copy);
            await sql.RunAsync(new ReplicationScript("Restore", [restore]));
            Assert.Equal(3, await sql.CountRowsAsync(copy, "dbo.Customers"));
            await AssertOwnedByTheBuiltInAdministratorAsync();

            async Task AssertOwnedByTheBuiltInAdministratorAsync()
            {
                Assert.True((await sql.Inspector.CheckDatabaseOwnerAsync(sql.Server!, await sql.Inspector.InspectAsync(sql.Server!, ct), copy, ct)).FindDatabase(copy)!.OwnerIsValid);
                Assert.Equal(2, await sql.ScalarAsync<int>(
                    "SELECT (SELECT COUNT(*) FROM sys.databases WHERE name = DB_NAME() AND owner_sid = 0x01) + (SELECT COUNT(*) FROM sys.database_principals WHERE name = N'dbo' AND sid = 0x01)", copy));
            }
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
            await sql.ExecAsync($"IF SUSER_ID({TSql.Literal(source + "_login")}) IS NOT NULL DROP LOGIN {login};");
            await sql.ExecAsync($"EXEC master.sys.xp_delete_file 0, {TSql.Literal(backupFile)};");
        }
    }

    [Fact]
    public async Task Conflicts_in_tables_with_spatial_and_hierarchy_columns_can_be_shown()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var database = UniqueName("Spatial");
        await sql.CreateSourceDatabaseAsync(database);
        try
        {
            // Merge replication's conflict table has the same columns, and says which server the losing version came from.
            await sql.ExecAsync(
                """
                CREATE TABLE dbo.Places (Id int PRIMARY KEY, Name nvarchar(50), Position geography, Outline geometry, Branch hierarchyid,
                    rowguid uniqueidentifier ROWGUIDCOL NOT NULL);
                CREATE TABLE dbo.MSmerge_conflict_Test_Places (Id int, Name nvarchar(50), Position geography, Outline geometry, Branch hierarchyid,
                    rowguid uniqueidentifier ROWGUIDCOL NOT NULL, origin_datasource_id uniqueidentifier);
                INSERT dbo.Places VALUES (1, N'Dam', geography::Point(52.373, 4.893, 4326), geometry::STGeomFromText('LINESTRING (0 0, 1 1)', 0), '/1/2/',
                    '11111111-1111-1111-1111-111111111111');
                INSERT dbo.MSmerge_conflict_Test_Places VALUES (1, N'Dam', geography::Point(51.924, 4.478, 4326), NULL, '/1/3/',
                    '11111111-1111-1111-1111-111111111111', '22222222-2222-2222-2222-222222222222');
                """, database);
            var conflict = new MergeConflict("Places", "dbo", "Places", "MSmerge_conflict_Test_Places", Guid.Parse("11111111-1111-1111-1111-111111111111"),
                "SUB.Copy", Guid.Parse("22222222-2222-2222-2222-222222222222"), 1, null, null);

            var detail = await new MergeConflictReader(sql.Connections).GetDetailAsync(sql.Server!, database, conflict, ct);

            Assert.True(detail.CanApplyLosingVersion);
            (string?, string?) Values(string column)
            {
                var value = detail.Columns.Single(c => c.Column == column);
                return (value.WinningValue, value.LosingValue);
            }

            Assert.Equal(("POINT (4.893 52.373)", "POINT (4.478 51.924)"), Values("Position"));
            Assert.Equal(("LINESTRING (0 0, 1 1)", null), Values("Outline"));
            Assert.Equal(("/1/2/", "/1/3/"), Values("Branch"));
            Assert.Equal(["Position", "Outline", "Branch"], detail.Columns.Where(c => c.Differs).Select(c => c.Column));
        }
        finally
        {
            await sql.DropDatabaseAsync(database);
        }
    }
}
