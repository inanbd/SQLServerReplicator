using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// Destinations following column changes at the source without copying the data again: added,
/// changed, renamed and dropped columns, with the indexes, constraints and views that use them.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class SyncColumnChangeIntegrationTests(SqlServerFixture sql)
{
    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    private static readonly string[] SourceBatches =
    [
        """
        CREATE TABLE dbo.Customers
        (
            Id int IDENTITY(1, 1) PRIMARY KEY,
            Name nvarchar(50) NOT NULL,
            Fax varchar(20) NULL,
            Code varchar(10) NOT NULL CONSTRAINT UQ_Customers_Code UNIQUE,
            Score int NULL CONSTRAINT DF_Customers_Score DEFAULT 0,
            Region varchar(10) NULL
        );
        CREATE INDEX IX_Customers_Fax ON dbo.Customers (Fax);
        CREATE TABLE dbo.Orders
        (
            Id int NOT NULL PRIMARY KEY,
            CustomerCode varchar(10) NOT NULL CONSTRAINT FK_Orders_Code REFERENCES dbo.Customers (Code),
            Amount decimal(10, 2) NOT NULL,
            Note varchar(20) NULL,
            Total AS (Amount * 2)
        );
        CREATE INDEX IX_Orders_Note ON dbo.Orders (Id) WHERE Note IS NOT NULL;
        """,
        """
        CREATE VIEW dbo.OrderView WITH SCHEMABINDING AS SELECT Id, Amount FROM dbo.Orders;
        """,
        """
        INSERT dbo.Customers (Name, Fax, Code, Score, Region) VALUES (N'Ada', '555-1', 'A', 5, 'North'), (N'Linus', NULL, 'L', 7, 'South'), (N'Grace', '555-3', 'G', NULL, NULL);
        INSERT dbo.Orders (Id, CustomerCode, Amount, Note) VALUES (1, 'A', 10, 'first'), (2, 'L', 20, NULL), (3, 'G', 30, 'rush');
        """,
    ];

    private static readonly IReadOnlyList<ArticleSelection> Tables =
    [
        new("dbo", "Orders"),
        new("dbo", "Customers") { HasIdentity = true },
    ];

    [Fact]
    public async Task One_way_destinations_follow_column_changes_without_a_new_copy()
    {
        sql.RequireServer();
        var source = UniqueName("ColSrc");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.Empty(first.TableChanges);

            // The destination's own column, index and statistics.
            await sql.ExecAsync(
                """
                ALTER TABLE dbo.Customers ADD Mine int NULL;
                CREATE INDEX IX_Mine_Region ON dbo.Customers (Region);
                CREATE STATISTICS ST_Mine ON dbo.Customers (Score);
                """, destination);
            var idle = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(idle.Succeeded, idle.Error);
            Assert.Empty(idle.TableChanges);

            // Round 1: a new column with a value of its own in every row, a NOT NULL column filled in
            // by an update, a wider column under a filtered index, a rename, a drop, a new type.
            await sql.ExecAsync(
                """
                ALTER TABLE dbo.Orders ADD Token uniqueidentifier NOT NULL CONSTRAINT DF_Orders_Token DEFAULT NEWID();
                ALTER TABLE dbo.Customers ADD Tier tinyint NULL;
                """, source);
            await sql.ExecAsync(
                """
                UPDATE dbo.Customers SET Tier = Id % 3;
                ALTER TABLE dbo.Customers ALTER COLUMN Tier tinyint NOT NULL;
                DROP INDEX IX_Orders_Note ON dbo.Orders;
                ALTER TABLE dbo.Orders ALTER COLUMN Note varchar(50) NULL;
                CREATE INDEX IX_Orders_Note ON dbo.Orders (Id) WHERE Note IS NOT NULL;
                EXEC sp_rename 'dbo.Customers.Fax', 'FaxNumber', 'COLUMN';
                ALTER TABLE dbo.Customers DROP COLUMN Region;
                ALTER TABLE dbo.Customers DROP CONSTRAINT DF_Customers_Score;
                ALTER TABLE dbo.Customers ALTER COLUMN Score bigint NULL;
                ALTER TABLE dbo.Customers ADD CONSTRAINT DF_Customers_Score DEFAULT 0 FOR Score;
                UPDATE dbo.Orders SET Note = REPLICATE('n', 40) WHERE Id = 2;
                """, source);

            var round1 = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(round1.Succeeded, round1.Error);
            AssertChanges(round1,
                "Added column Token to dbo.Orders", "Added column Tier to dbo.Customers", "Changed column Note in dbo.Orders (now varchar(50))",
                "Renamed column Fax to FaxNumber in dbo.Customers", "Dropped column Region from dbo.Customers", "Changed column Score in dbo.Customers (now bigint)",
                "Dropped index IX_Mine_Region on dbo.Customers, which used column Region");
            Assert.True(round1.Objects is null || round1.Objects.Failed.Count == 0, string.Join("\n", round1.Objects?.Failed ?? []));

            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerCode, Amount, Note, Token, Total");
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, FaxNumber, Code, Score, Tier");
            Assert.Equal("bigint", await TypeAsync(destination, "Customers", "Score"));
            Assert.False(await sql.ScalarAsync<bool>("SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'Tier'", destination),
                "Tier is NOT NULL once it's filled in.");
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'Mine'", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.stats WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'ST_Mine'", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'IX_Customers_Fax'", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_Orders_Note' AND has_filter = 1", destination));
            Assert.Equal("((0))", await sql.ScalarAsync<string>(
                "SELECT dc.definition FROM sys.default_constraints AS dc JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id WHERE c.name = N'Score'", destination));

            var after1 = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(after1.Succeeded, after1.Error);
            Assert.Empty(after1.TableChanges);
            Assert.Equal(0, after1.RowsToMember);

            // Round 2: a key that other tables point at gets a new type in both tables, and a column
            // under a schema-bound view and a computed column changes along with that computed column.
            await sql.ExecAsync(
                """
                ALTER TABLE dbo.Orders DROP CONSTRAINT FK_Orders_Code;
                ALTER TABLE dbo.Customers DROP CONSTRAINT UQ_Customers_Code;
                ALTER TABLE dbo.Customers ALTER COLUMN Code varchar(12) NOT NULL;
                ALTER TABLE dbo.Orders ALTER COLUMN CustomerCode varchar(12) NOT NULL;
                ALTER TABLE dbo.Customers ADD CONSTRAINT UQ_Customers_Code UNIQUE (Code);
                ALTER TABLE dbo.Orders ADD CONSTRAINT FK_Orders_Code FOREIGN KEY (CustomerCode) REFERENCES dbo.Customers (Code);
                DROP VIEW dbo.OrderView;
                ALTER TABLE dbo.Orders DROP COLUMN Total;
                ALTER TABLE dbo.Orders ALTER COLUMN Amount decimal(12, 2) NOT NULL;
                ALTER TABLE dbo.Orders ADD Total AS (Amount * 3);
                """, source);
            await sql.ExecAsync("CREATE VIEW dbo.OrderView WITH SCHEMABINDING AS SELECT Id, Amount FROM dbo.Orders;", source);

            var round2 = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(round2.Succeeded, round2.Error);
            AssertChanges(round2,
                "Changed column Code in dbo.Customers (now varchar(12) NOT NULL)", "Changed column CustomerCode in dbo.Orders (now varchar(12) NOT NULL)",
                "Changed column Amount in dbo.Orders (now decimal(12,2) NOT NULL)", "Changed column Total in dbo.Orders (now computed as ([Amount]*(3)))");
            Assert.True(round2.Objects is { Failed.Count: 0 }, string.Join("\n", round2.Objects?.Failed ?? []));
            Assert.Equal("varchar", await TypeAsync(destination, "Customers", "Code"));
            Assert.Equal(12, await sql.ScalarAsync<int>("SELECT CONVERT(int, max_length) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders') AND name = N'CustomerCode'", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_Orders_Code' AND is_not_trusted = 0", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.key_constraints WHERE name = N'UQ_Customers_Code'", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.views WHERE name = N'OrderView'", destination));
            Assert.Equal(90, await sql.ScalarAsync<int>("SELECT CONVERT(int, Total) FROM dbo.Orders WHERE Id = 3", destination));
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerCode, Amount, Note, Token, Total");

            // Rows keep syncing.
            await sql.ExecAsync("INSERT dbo.Customers (Name, Code, Tier) VALUES (N'Edsger', 'EDSGER-1234', 1); INSERT dbo.Orders (Id, CustomerCode, Amount) VALUES (4, 'EDSGER-1234', 12.5);", source);
            var rows = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(rows.Succeeded, rows.Error);
            Assert.Equal(2, rows.RowsToMember);
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, FaxNumber, Code, Score, Tier");

            // A new identity column can't be followed: the destination has to be copied again.
            await sql.ExecAsync("ALTER TABLE dbo.Orders ADD Seq int IDENTITY(1, 1);", source);
            var identity = await engine.SyncAsync(group, member, sql.Servers);
            Assert.False(identity.Succeeded);
            Assert.True(identity.NeedsReinitialization);
            Assert.Contains("identity", identity.Error);
            var recopy = await engine.InitializeAsync(group, member, sql.Servers, recreateTables: true);
            Assert.True(recopy.Succeeded, recopy.Error);
            Assert.Empty(recopy.TableChanges);
            var afterCopy = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(afterCopy.Succeeded, afterCopy.Error);
            Assert.Empty(afterCopy.TableChanges);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Two_way_members_follow_column_changes_and_send_their_own_values_back()
    {
        sql.RequireServer();
        var source = UniqueName("ColTwo");
        var destination = source + "_Mbr";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.TwoWay);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);

            await sql.ExecAsync(
                """
                ALTER TABLE dbo.Orders ADD Token uniqueidentifier NOT NULL CONSTRAINT DF_Orders_Token DEFAULT NEWID();
                EXEC sp_rename 'dbo.Customers.Fax', 'FaxNumber', 'COLUMN';
                ALTER TABLE dbo.Customers DROP COLUMN Region;
                """, source);
            var run = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(run.Succeeded, run.Error);
            AssertChanges(run, "Added column Token to dbo.Orders", "Renamed column Fax to FaxNumber in dbo.Customers", "Dropped column Region from dbo.Customers");
            Assert.Equal(0, run.RowsToSource);
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerCode, Amount, Note, Token");

            // Filling in the member's new column isn't a change to send back.
            var idle = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(idle.Succeeded, idle.Error);
            Assert.Equal(0, idle.RowsToSource);
            Assert.Equal(0, idle.RowsToMember);

            // The member's own values in the new columns reach the source.
            var token = Guid.NewGuid();
            await sql.ExecAsync($"UPDATE dbo.Orders SET Token = '{token}' WHERE Id = 2; UPDATE dbo.Customers SET FaxNumber = '555-9' WHERE Id = 2;", destination);
            var up = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(up.Succeeded, up.Error);
            Assert.Equal(2, up.RowsToSource);
            Assert.Equal(token, await sql.ScalarAsync<Guid>("SELECT Token FROM dbo.Orders WHERE Id = 2", source));
            Assert.Equal("555-9", await sql.ScalarAsync<string>("SELECT FaxNumber FROM dbo.Customers WHERE Id = 2", source));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    private static void AssertChanges(SyncRunResult run, params string[] expected)
    {
        foreach (var change in expected)
        {
            Assert.True(run.TableChanges.Contains(change), $"Missing \"{change}\" in:\n{string.Join("\n", run.TableChanges)}");
        }

        Assert.True(run.TableChanges.Count == expected.Length, $"Expected {expected.Length} changes, got:\n{string.Join("\n", run.TableChanges)}");
    }

    private async Task AssertSameAsync(string source, string destination, string table, string columns)
    {
        foreach (var (from, to) in new[] { (source, destination), (destination, source) })
        {
            var difference = await sql.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM (SELECT {columns} FROM {TSql.QuoteName(from)}.{table} EXCEPT SELECT {columns} FROM {TSql.QuoteName(to)}.{table}) AS d");
            Assert.True(difference == 0, $"{table} differs: {difference} row(s) in {from} aren't in {to}.");
        }
    }

    private Task<string?> TypeAsync(string database, string table, string column) =>
        sql.ScalarAsync<string>($"SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.{table}') AND name = N'{column}'", database);

    private async Task<(SyncGroup Group, SyncMember Member)> SetUpAsync(string source, string destination, SyncDirection direction)
    {
        var server = sql.Server!;
        await sql.DropDatabaseAsync(source);
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
        foreach (var batch in SourceBatches)
        {
            await sql.ExecAsync(batch, source);
        }

        await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = sql.Target,
            Database = source,
            Tables = Tables,
            Direction = direction,
            RetentionDays = 2,
        })));

        IReadOnlyList<SyncTableSchema> schemas;
        await using (var connection = sql.Connections.Create(server, source))
        {
            await connection.OpenAsync();
            schemas = await SyncSchemaReader.ReadAsync(connection, Tables.Select(t => (t.Schema, t.Table)).ToList());
        }

        await sql.DropDatabaseAsync(destination);
        await sql.RunAsync(new ReplicationScript("Prepare destination", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
        {
            Server = ScriptTarget.For(server),
            Database = destination,
            CreateDatabase = true,
            Direction = direction,
            Tables = Tables.Select(t => new SyncDestinationTable(schemas.Single(s => t.IsSameTable(s.Schema, s.Name)), t)).ToList(),
        })));

        var member = new SyncMember { ServerId = server.Id, Database = destination, Index = 1 };
        var group = new SyncGroup
        {
            Name = "Column changes test",
            Direction = direction,
            SourceServerId = server.Id,
            SourceDatabase = source,
            Tables = Tables,
            Members = [member],
            Objects = direction == SyncDirection.OneWay ? SyncObjectOptions.Everything : null,
        };
        return (group, member);
    }
}
