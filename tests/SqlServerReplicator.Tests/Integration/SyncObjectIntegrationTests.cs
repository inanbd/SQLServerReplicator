using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// The Sync Engine copying procedures, functions, views, triggers, types, sequences, synonyms and
/// the tables' indexes and constraints, and keeping them up to date.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class SyncObjectIntegrationTests(SqlServerFixture sql)
{
    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>The source: one object of each kind, related to the tables in the ways that make the order matter.</summary>
    private static readonly string[] SourceBatches =
    [
        """
        EXEC (N'CREATE SCHEMA sales');
        CREATE TYPE dbo.Phone FROM varchar(20) NULL;
        CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL PRIMARY KEY);
        CREATE SEQUENCE dbo.OrderNumbers AS int START WITH 1000 INCREMENT BY 1;
        """,
        """
        CREATE TABLE dbo.Customers
        (
            Id int IDENTITY(1, 1) PRIMARY KEY,
            Name nvarchar(100) NOT NULL CONSTRAINT UQ_Customers_Name UNIQUE,
            Phone dbo.Phone NULL,
            Credit decimal(10, 2) NOT NULL CONSTRAINT CK_Customers_Credit CHECK (Credit >= 0) DEFAULT 0
        );
        CREATE TABLE dbo.Orders
        (
            Id int NOT NULL PRIMARY KEY CONSTRAINT DF_Orders_Id DEFAULT (NEXT VALUE FOR dbo.OrderNumbers),
            CustomerId int NOT NULL CONSTRAINT FK_Orders_Customers REFERENCES dbo.Customers (Id),
            Amount decimal(10, 2) NOT NULL,
            Shipped bit NOT NULL DEFAULT 0
        );
        CREATE INDEX IX_Orders_Open ON dbo.Orders (CustomerId) INCLUDE (Amount) WHERE Shipped = 0;
        CREATE TABLE dbo.AuditLog (Id int IDENTITY PRIMARY KEY, OrderId int NOT NULL);
        CREATE SYNONYM dbo.Clients FOR dbo.Customers;
        """,
        """
        CREATE FUNCTION dbo.OrderTotal (@customer int) RETURNS decimal(12, 2) WITH SCHEMABINDING AS
        BEGIN
            RETURN (SELECT SUM(Amount) FROM dbo.Orders WHERE CustomerId = @customer);
        END
        """,
        """
        CREATE VIEW sales.BigCustomers WITH SCHEMABINDING AS
            SELECT c.Id, c.Name, dbo.OrderTotal(c.Id) AS Total FROM dbo.Customers AS c
        """,
        """
        -- Adds an order for each customer in the list.
        CREATE PROCEDURE dbo.AddOrders @customers dbo.IdList READONLY, @amount decimal(10, 2) AS
        INSERT dbo.Orders (CustomerId, Amount) SELECT Id, @amount FROM @customers;
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.Unrelated AS SELECT 1 AS One;
        """,
        """
        CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS
        BEGIN
            SET NOCOUNT ON;
            INSERT dbo.AuditLog (OrderId) SELECT i.Id FROM inserted AS i;
        END
        """,
        """
        INSERT dbo.Customers (Name, Phone) VALUES (N'Ada', '555-1'), (N'Linus', NULL), (N'Grace', '555-3');
        INSERT dbo.Orders (CustomerId, Amount) VALUES (1, 10), (2, 20), (3, 30), (3, 31);
        """,
    ];

    private static readonly IReadOnlyList<ArticleSelection> Tables =
    [
        new("dbo", "Orders"),
        new("dbo", "Customers") { HasIdentity = true },
    ];

    [Fact]
    public async Task Objects_are_copied_after_the_first_copy_and_kept_up_to_date()
    {
        sql.RequireServer();
        var source = UniqueName("ObjSrc");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!);
            var engine = new SyncEngine(sql.Connections);

            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            var status = Assert.IsType<SyncObjectStatus>(first.Objects);
            Assert.True(status.Failed.Count == 0, string.Join("\n", status.Failed));
            Assert.True(first.ObjectsChanged > 10, $"{first.ObjectsChanged} objects made");

            // Everything arrived, in an order that worked.
            foreach (var (name, type) in new[]
                     {
                         ("dbo.AddOrders", "P"), ("dbo.Unrelated", "P"), ("dbo.OrderTotal", "FN"), ("sales.BigCustomers", "V"), ("dbo.Orders_Audit", "TR"),
                         ("dbo.OrderNumbers", "SO"), ("dbo.Clients", "SN"), ("dbo.FK_Orders_Customers", "F"), ("dbo.CK_Customers_Credit", "C"),
                         ("dbo.UQ_Customers_Name", "UQ"), ("dbo.DF_Orders_Id", "D"),
                     })
            {
                Assert.True(await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.objects WHERE object_id = OBJECT_ID(N'{name}') AND type = '{type}'", destination) == 1,
                    $"{name} ({type}) is missing at the destination.");
            }

            Assert.Equal(2, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1 AND name IN (N'Phone', N'IdList')", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_Orders_Open' AND has_filter = 1", destination));
            Assert.True(await sql.ScalarAsync<bool>("SELECT is_disabled FROM sys.triggers WHERE name = N'Orders_Audit'", destination), "One-way copies get triggers switched off.");
            Assert.StartsWith("-- Adds an order", (await sql.ScalarAsync<string>("SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.AddOrders')", destination))!.TrimStart());
            Assert.Equal(1004, await sql.ScalarAsync<int>("SELECT CONVERT(int, current_value) FROM sys.sequences WHERE name = N'OrderNumbers'", destination));
            Assert.Equal(61, await sql.ScalarAsync<int>("SELECT CONVERT(int, Total) FROM sales.BigCustomers WHERE Name = N'Grace'", destination));

            // A second run has nothing to do.
            var idle = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(idle.Succeeded, idle.Error);
            Assert.Equal(0, idle.ObjectsChanged);

            // Orders moved to another customer, then that customer deleted: the foreign key copied
            // to the destination must not stop the delete, which arrives in the same run.
            await sql.ExecAsync("UPDATE dbo.Orders SET CustomerId = 1 WHERE CustomerId = 3; DELETE dbo.Customers WHERE Id = 3;", source);
            var moved = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(moved.Succeeded, moved.Error);
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Customers WHERE Id = 3", destination));
            Assert.Equal(3, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = 1", destination));

            // Changes at the source: a procedure dropped, one added, one changed, and a function under a
            // schema-bound view changed (the source drops and makes the view again around it).
            // The destination's own procedure must be left alone.
            await sql.ExecAsync("CREATE PROCEDURE dbo.Mine AS SELECT 'mine' AS Mine;", destination);
            foreach (var batch in new[]
                     {
                         "DROP PROCEDURE dbo.Unrelated;",
                         "CREATE PROCEDURE dbo.Added AS SELECT COUNT(*) AS Customers FROM dbo.Clients;",
                         "ALTER PROCEDURE dbo.AddOrders @customers dbo.IdList READONLY, @amount decimal(10, 2) AS INSERT dbo.Orders (CustomerId, Amount, Shipped) SELECT Id, @amount, 1 FROM @customers;",
                         "DROP VIEW sales.BigCustomers;",
                         "ALTER FUNCTION dbo.OrderTotal (@customer int) RETURNS decimal(12, 2) WITH SCHEMABINDING AS BEGIN RETURN (SELECT SUM(Amount) * 2 FROM dbo.Orders WHERE CustomerId = @customer); END",
                         "CREATE VIEW sales.BigCustomers WITH SCHEMABINDING AS SELECT c.Id, c.Name, dbo.OrderTotal(c.Id) AS Total FROM dbo.Customers AS c",
                     })
            {
                await sql.ExecAsync(batch, source);
            }

            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Succeeded, changed.Error);
            Assert.True(changed.Objects is { Failed.Count: 0 }, string.Join("\n", changed.Objects?.Failed ?? []));
            Assert.True(changed.ObjectsChanged >= 4, $"{changed.ObjectsChanged} objects changed");
            Assert.Null(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.Unrelated')", destination));
            Assert.NotNull(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.Added')", destination));
            Assert.NotNull(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.Mine')", destination));
            Assert.Contains("Shipped", await sql.ScalarAsync<string>("SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.AddOrders')", destination));
            Assert.Equal(2 * 71, await sql.ScalarAsync<int>("SELECT CONVERT(int, Total) FROM sales.BigCustomers WHERE Name = N'Ada'", destination));

            // A new copy with the tables recreated: the keys and the schema-bound view are moved out of
            // the way and made again.
            var recreated = await engine.InitializeAsync(group, member, sql.Servers, recreateTables: true);
            Assert.True(recreated.Succeeded, recreated.Error);
            Assert.True(recreated.Objects is { Failed.Count: 0 }, string.Join("\n", recreated.Objects?.Failed ?? []));
            Assert.NotNull(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.FK_Orders_Customers')", destination));
            Assert.NotNull(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'sales.BigCustomers')", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_Orders_Open'", destination));

            // Copying no objects any more: what the agent made goes, the destination's own stays.
            var plain = group with { Objects = null };
            var removed = await engine.SyncAsync(plain, member, sql.Servers);
            Assert.True(removed.Succeeded, removed.Error);
            Assert.Null(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.AddOrders')", destination));
            Assert.Null(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'sales.BigCustomers')", destination));
            Assert.Null(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.FK_Orders_Customers')", destination));
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1", destination));
            Assert.NotNull(await sql.ScalarAsync<int?>("SELECT OBJECT_ID(N'dbo.Mine')", destination));
            Assert.Equal(0, await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM {SyncObjectSql.RecordTable}", destination));

            // The rows still sync.
            await sql.ExecAsync("INSERT dbo.Orders (CustomerId, Amount) VALUES (2, 5);", source);
            var rows = await engine.SyncAsync(plain, member, sql.Servers);
            Assert.True(rows.Succeeded, rows.Error);
            Assert.Equal(1, rows.RowsToMember);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Two_way_triggers_run_for_local_changes_but_not_for_synced_ones()
    {
        sql.RequireServer();
        var source = UniqueName("ObjTwoWay");
        var server = sql.Server2 ?? sql.Server!;
        var destination = source + "_M1";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.TwoWay, server);

            // The audit table isn't synced; each database keeps its own.
            await sql.ExecAsync("CREATE TABLE dbo.AuditLog (Id int IDENTITY PRIMARY KEY, OrderId int NOT NULL);", destination, server);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0 }, string.Join("\n", first.Objects?.Failed ?? []));
            Assert.False(await sql.ScalarAsync<bool>("SELECT is_disabled FROM sys.triggers WHERE name = N'Orders_Audit'", destination, server));

            // The destination's sequence hands out numbers from its own range.
            var next = await sql.ScalarAsync<int>("SELECT NEXT VALUE FOR dbo.OrderNumbers", destination, server);
            Assert.True(next > int.MaxValue - 100_000_000, $"{next} is in the source's range.");

            // A row from the source: its trigger ran there; the copy's trigger doesn't run again.
            await sql.ExecAsync("INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (500, 1, 5);", source);
            var down = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(down.Succeeded, down.Error);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE Id = 500", destination, server));
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AuditLog", destination, server));

            // A row added at the destination: its trigger runs there.
            await sql.ExecAsync("INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (600, 2, 6);", destination, server);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AuditLog WHERE OrderId = 600", destination, server));
            var up = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(up.Succeeded, up.Error);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE Id = 600", source));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AuditLog", destination, server));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination, server);
            await sql.DropDatabaseAsync(source);
        }
    }

    private async Task<(SyncGroup Group, SyncMember Member)> SetUpAsync(string source, string destination, SyncDirection direction, ServerRegistration server)
    {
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
        await using (var connection = sql.Connections.Create(sql.Server!, source))
        {
            await connection.OpenAsync();
            schemas = await SyncSchemaReader.ReadAsync(connection, Tables.Select(t => (t.Schema, t.Table)).ToList());
        }

        await sql.DropDatabaseAsync(destination, server);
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
            Name = "Objects test",
            Direction = direction,
            SourceServerId = sql.Server!.Id,
            SourceDatabase = source,
            Tables = Tables,
            Members = [member],
            Objects = SyncObjectOptions.Everything,
        };
        return (group, member);
    }
}
