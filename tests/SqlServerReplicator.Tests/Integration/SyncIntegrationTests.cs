using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

[Collection(SqlServerFixture.Collection)]
public sealed class SyncIntegrationTests(SqlServerFixture sql)
{
    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    [Fact]
    public async Task The_sync_agent_on_the_servers_computer_is_let_into_its_databases()
    {
        sql.RequireServer();
        if (sql.Info.HostPlatform is { } platform && !platform.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("NT AUTHORITY\\SYSTEM only exists for SQL Server on Windows.");
        }

        var database = UniqueName("Access");
        try
        {
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(database)};");

            // Twice, as a wizard run again would: the second run finds everything in place.
            var step = SyncScriptBuilder.GrantAgentAccess(sql.Target, database, SyncScriptBuilder.LocalSystemAccount);
            var script = new ReplicationScript("Let the Sync Agent in");
            script.Add(step);
            script.Add(step);
            await sql.RunAsync(script);

            Assert.Equal(1, await sql.ScalarAsync<int>(
                """
                SELECT CASE WHEN IS_SRVROLEMEMBER(N'sysadmin', N'NT AUTHORITY\SYSTEM') = 1 THEN 1
                            ELSE IS_ROLEMEMBER(N'db_owner', (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(N'NT AUTHORITY\SYSTEM'))) END;
                """, database));
        }
        finally
        {
            await sql.DropDatabaseAsync(database);
        }
    }

    /// <summary>Tables with the awkward parts: identity, rowversion, computed and CLR columns, composite and descending keys, odd names.</summary>
    private const string SourceSchema =
        """
        CREATE TABLE dbo.Customers
        (
            Id int IDENTITY(1, 1) PRIMARY KEY,
            Name nvarchar(100) COLLATE Latin1_General_CI_AS NOT NULL,
            Region nchar(2) NOT NULL CONSTRAINT DF_Customers_Region DEFAULT N'EU',
            Created datetime2(3) NOT NULL CONSTRAINT DF_Customers_Created DEFAULT SYSUTCDATETIME(),
            Version rowversion
        );
        CREATE TABLE dbo.Orders
        (
            Id int PRIMARY KEY,
            CustomerId int NOT NULL REFERENCES dbo.Customers (Id),
            Amount decimal(10, 2) NOT NULL,
            Doubled AS (Amount * 2) PERSISTED,
            Note varchar(max) NULL
        );
        CREATE TABLE dbo.Places
        (
            Code varchar(10) COLLATE Latin1_General_BIN2 NOT NULL,
            Node hierarchyid NOT NULL,
            Location geography NULL,
            PRIMARY KEY (Code, Node)
        );
        EXEC (N'CREATE SCHEMA sales');
        CREATE TABLE sales.[Order Lines] ([Order Id] int NOT NULL, Line int NOT NULL, Qty int NULL, PRIMARY KEY ([Order Id], Line DESC));

        INSERT dbo.Customers (Name, Region) VALUES (N'Ada', N'EU'), (N'Linus', N'EU'), (N'Grace', N'US');
        INSERT dbo.Orders (Id, CustomerId, Amount, Note) VALUES (1, 1, 10.50, 'first'), (2, 2, 99.00, NULL), (3, 3, 5.00, 'us');
        INSERT dbo.Places VALUES ('HQ', hierarchyid::Parse('/1/'), geography::Point(47.6, -122.3, 4326)), ('HQ', hierarchyid::Parse('/1/2/'), NULL);
        INSERT sales.[Order Lines] VALUES (1, 1, 5), (1, 2, 7), (2, 1, NULL);
        """;

    private static readonly IReadOnlyList<ArticleSelection> Tables =
    [
        new("dbo", "Customers") { RowFilter = "[Region] = N'EU'", HasIdentity = true },
        new("dbo", "Orders") { Columns = ["Id", "CustomerId", "Amount"] },
        new("dbo", "Places"),
        new("sales", "Order Lines"),
    ];

    // What each destination table must match: the source rows through the group's filters.
    private static readonly (string Source, string Destination)[] Comparisons =
    [
        ("SELECT Id, Name, Region, Created FROM {0}.dbo.Customers WHERE Region = N'EU'", "SELECT Id, Name, Region, Created FROM {0}.dbo.Customers"),
        ("SELECT Id, CustomerId, Amount FROM {0}.dbo.Orders", "SELECT Id, CustomerId, Amount FROM {0}.dbo.Orders"),
        ("SELECT Code, Node.ToString() AS Node, Location.STAsText() AS Location FROM {0}.dbo.Places", "SELECT Code, Node.ToString() AS Node, Location.STAsText() AS Location FROM {0}.dbo.Places"),
        ("SELECT [Order Id], Line, Qty FROM {0}.sales.[Order Lines]", "SELECT [Order Id], Line, Qty FROM {0}.sales.[Order Lines]"),
    ];

    [Fact]
    public async Task One_way_sync_copies_the_data_then_only_the_changes()
    {
        sql.RequireServer();
        var source = UniqueName("SyncSrc");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpOneWayAsync(source, destination);
            var engine = new SyncEngine(sql.Connections);

            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.Equal(2 + 3 + 2 + 3, first.RowsToMember); // Grace (US) is filtered out.
            await AssertInSyncAsync(source, destination);

            // The destination got the source's definitions: identity, rowversion, the computed column, the descending key.
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.identity_columns WHERE object_id = OBJECT_ID(N'dbo.Customers')", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Customers') AND TYPE_NAME(system_type_id) = 'timestamp'", destination));
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders') AND name IN (N'Note', N'Doubled')", destination));
            Assert.True(await sql.ScalarAsync<bool>("SELECT is_descending_key FROM sys.index_columns AS ic JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = OBJECT_ID(N'sales.[Order Lines]') AND c.name = N'Line'", destination));

            // Inserts, updates, deletes, a row leaving the filter, a key change and CLR values.
            await sql.ExecAsync(
                """
                INSERT dbo.Customers (Name, Region) VALUES (N'Barbara', N'EU'), (N'Ken', N'US');
                UPDATE dbo.Customers SET Name = N'Ada L.' WHERE Name = N'Ada';
                UPDATE dbo.Customers SET Region = N'US' WHERE Name = N'Linus';
                INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (4, 1, 1.25);
                UPDATE dbo.Orders SET Amount = 12.00, Note = 'changed' WHERE Id = 1;
                DELETE dbo.Orders WHERE Id = 2;
                UPDATE dbo.Places SET Location = geography::Point(1, 2, 4326) WHERE Node = hierarchyid::Parse('/1/2/');
                DELETE dbo.Places WHERE Node = hierarchyid::Parse('/1/');
                INSERT dbo.Places VALUES ('BRANCH', hierarchyid::Parse('/2/'), NULL);
                UPDATE sales.[Order Lines] SET Line = 3 WHERE [Order Id] = 1 AND Line = 2;
                """, source);
            var changes = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changes.Succeeded, changes.Error);
            Assert.True(changes.RowsToMember > 0);
            await AssertInSyncAsync(source, destination);

            var idle = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(idle.Succeeded, idle.Error);
            Assert.Equal(0, idle.RowsToMember);

            // A column added at the source: the next run adds it at the destination and fills it in.
            await sql.ExecAsync("ALTER TABLE dbo.Places ADD Extra int NOT NULL CONSTRAINT DF_Places_Extra DEFAULT 7;", source);
            var drift = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(drift.Succeeded, drift.Error);
            Assert.Contains("Added column Extra to dbo.Places", drift.TableChanges);
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Places WHERE Extra IS NULL OR Extra <> 7", destination));
            await AssertInSyncAsync(source, destination);

            // A copy with the tables recreated still works and leaves nothing to change.
            var recreated = await engine.InitializeAsync(group, member, sql.Servers, recreateTables: true);
            Assert.True(recreated.Succeeded, recreated.Error);
            Assert.Empty(recreated.TableChanges);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Places') AND name = N'Extra'", destination));
            await AssertInSyncAsync(source, destination);

            // Change history the destination still needs is gone (here: tracking restarted on a table).
            await sql.ExecAsync(
                """
                ALTER TABLE sales.[Order Lines] DISABLE CHANGE_TRACKING;
                ALTER TABLE sales.[Order Lines] ENABLE CHANGE_TRACKING;
                INSERT sales.[Order Lines] VALUES (9, 1, 1);
                """, source);
            var expired = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(expired.NeedsReinitialization, expired.Error);
            Assert.Contains("turned off and on again", expired.Error);
            var copied = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(copied.Succeeded, copied.Error);
            await AssertInSyncAsync(source, destination);
            Assert.Equal(0, (await engine.SyncAsync(group, member, sql.Servers)).RowsToMember);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task A_destination_already_in_sync_only_receives_later_changes()
    {
        sql.RequireServer();
        var source = UniqueName("SyncSrc");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpOneWayAsync(source, destination);
            var engine = new SyncEngine(sql.Connections);
            Assert.True((await engine.InitializeAsync(group, member, sql.Servers)).Succeeded);

            // A second destination that already holds the data (a restored copy, say) starts from "now".
            var second = new SyncMember { ServerId = sql.Server!.Id, Database = destination, Initialization = SyncInitialization.AlreadyInSync, Index = 2 };
            group = group with { Members = [member, second] };
            var marked = await engine.InitializeAsync(group, second, sql.Servers);
            Assert.True(marked.Succeeded, marked.Error);
            Assert.Equal(0, marked.RowsToMember);

            await sql.ExecAsync("INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (50, 1, 2.00);", source);
            var run = await engine.SyncAsync(group, second, sql.Servers);
            Assert.True(run.Succeeded, run.Error);
            Assert.Equal(1, run.RowsToMember);
            Assert.Equal(2, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM replicator.sync_state", destination));

            // The engine's own table isn't offered for replication.
            var tables = await sql.Inspector.GetTablesAsync(sql.Server!, destination, TestContext.Current.CancellationToken);
            Assert.Equal(4, tables.Count);
            Assert.DoesNotContain(tables, t => t.Schema == SyncSql.StateSchema);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task A_group_moved_to_another_agent_carries_on_where_it_was()
    {
        sql.RequireServer();
        var source = UniqueName("SyncSrc");
        var destination = source + "_Dst";
        var fresh = source + "_New";
        try
        {
            var (group, member) = await SetUpOneWayAsync(source, destination);
            var engine = new SyncEngine(sql.Connections);
            Assert.True((await engine.InitializeAsync(group, member, sql.Servers)).Succeeded);

            // Changes made while the group moves (after the old agent's last run) must not be lost.
            await sql.ExecAsync("INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (60, 1, 3.00);", source);
            var moved = member with { Initialization = SyncInitialization.Resume };
            var resumed = await new SyncEngine(sql.Connections).InitializeAsync(group with { Members = [moved] }, moved, sql.Servers);
            Assert.True(resumed.Succeeded, resumed.Error);
            Assert.Equal(0, resumed.RowsToMember);

            var run = await engine.SyncAsync(group with { Members = [moved] }, moved, sql.Servers);
            Assert.True(run.Succeeded, run.Error);
            Assert.Equal(1, run.RowsToMember);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE Id = 60", destination));

            // A destination with nothing to carry on from must be copied instead.
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(fresh)};");
            var unknown = new SyncMember { ServerId = sql.Server!.Id, Database = fresh, Initialization = SyncInitialization.Resume, Index = 2 };
            var refused = await engine.InitializeAsync(group with { Members = [member, unknown] }, unknown, sql.Servers);
            Assert.False(refused.Succeeded);
            Assert.True(refused.NeedsReinitialization);
            Assert.Contains("Reinitialize", refused.Error);
        }
        finally
        {
            await sql.DropDatabaseAsync(fresh);
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    private async Task<(SyncGroup Group, SyncMember Member)> SetUpOneWayAsync(string source, string destination)
    {
        await sql.DropDatabaseAsync(source);
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
        await sql.ExecAsync(SourceSchema, source);
        var target = sql.Target;
        await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = target,
            Database = source,
            Tables = Tables,
            RetentionDays = 2,
        })));

        var schemas = await ReadSchemasAsync(source);
        await sql.RunAsync(new ReplicationScript("Prepare destination", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
        {
            Server = target,
            Database = destination,
            CreateDatabase = true,
            Tables = Tables.Select(t => new SyncDestinationTable(schemas.Single(s => t.IsSameTable(s.Schema, s.Name)), t)).ToList(),
        })));

        var member = new SyncMember { ServerId = sql.Server!.Id, Database = destination };
        var group = new SyncGroup
        {
            Name = "Test sync",
            SourceServerId = sql.Server.Id,
            SourceDatabase = source,
            Tables = Tables,
            Members = [member],
        };
        return (group, member);
    }

    private async Task<IReadOnlyList<SyncTableSchema>> ReadSchemasAsync(string database)
    {
        await using var connection = sql.Connections.Create(sql.Server!, database);
        await connection.OpenAsync();
        return await SyncSchemaReader.ReadAsync(connection, Tables.Select(t => (t.Schema, t.Table)).ToList());
    }

    private async Task AssertInSyncAsync(string source, string destination)
    {
        foreach (var (sourceQuery, destinationQuery) in Comparisons)
        {
            var left = string.Format(sourceQuery, TSql.QuoteName(source));
            var right = string.Format(destinationQuery, TSql.QuoteName(destination));
            var missing = await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM ({left} EXCEPT {right}) AS x;");
            var extra = await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM ({right} EXCEPT {left}) AS x;");
            Assert.True(missing == 0 && extra == 0, $"{destinationQuery}: {missing} source rows missing at the destination, {extra} rows there that shouldn't be.");
        }
    }
}
