using Microsoft.Data.SqlClient;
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
    public async Task A_destination_can_have_a_choice_of_its_own()
    {
        sql.RequireServer();
        var source = UniqueName("OwnSrc");
        var (first, second) = (source + "_Dst", source + "_Own");
        const string Objects = "SELECT STRING_AGG(CONVERT(varchar(max), name), ',') WITHIN GROUP (ORDER BY name) FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('P', 'V', 'FN', 'TR', 'F', 'SN') AND SCHEMA_NAME(schema_id) <> 'replicator'";
        try
        {
            var (group, follows) = await SetUpAsync(source, first, SyncDirection.OneWay, sql.Server!);
            await sql.DropDatabaseAsync(second);
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(second)};");
            await sql.ExecAsync("CREATE PROCEDURE dbo.TheirOwn AS SELECT 1 AS One;", second);
            var own = new SyncMember
            {
                ServerId = sql.Server!.Id, Database = second, Index = 2,
                Objects = new SyncObjectOptions { Included = [new SyncObjectName(SyncObjectKind.Procedure, "dbo", "Unrelated")], Triggers = true },
            };
            group = group with { Members = [follows, own] };
            var engine = new SyncEngine(sql.Connections);
            const string Everything = "AddOrders,BigCustomers,Clients,FK_Orders_Customers,Orders_Audit,OrderTotal,Unrelated";

            await RunAsync(follows, copy: true);
            await RunAsync(own, copy: true);
            Assert.Equal(Everything, await sql.ScalarAsync<string>(Objects, first));
            Assert.Equal("Orders_Audit,TheirOwn,Unrelated", await sql.ScalarAsync<string>(Objects, second));

            // Another choice: only this destination changes, and what it made itself stays.
            own = own with { Objects = new SyncObjectOptions { Included = [new SyncObjectName(SyncObjectKind.Function, "dbo", "OrderTotal")] } };
            await RunAsync(own);
            await RunAsync(follows);
            Assert.Equal("OrderTotal,TheirOwn", await sql.ScalarAsync<string>(Objects, second));
            Assert.Equal(Everything, await sql.ScalarAsync<string>(Objects, first));

            // Nothing but the rows, although the group copies everything. The rows go on.
            own = own with { Objects = new SyncObjectOptions() };
            await RunAsync(own);
            Assert.Equal("TheirOwn", await sql.ScalarAsync<string>(Objects, second));
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Alan'); EXEC (N'ALTER PROCEDURE dbo.Unrelated AS SELECT 2 AS Two;');", source);
            Assert.Equal(1, (await RunAsync(own)).RowsToMember);
            Assert.Equal("TheirOwn", await sql.ScalarAsync<string>(Objects, second));

            // The same as the group again.
            own = own with { Objects = null };
            await RunAsync(own);
            Assert.Equal("AddOrders,BigCustomers,Clients,FK_Orders_Customers,Orders_Audit,OrderTotal,TheirOwn,Unrelated", await sql.ScalarAsync<string>(Objects, second));

            // A choice of its own in a group that copies only the rows.
            group = group with { Objects = null };
            own = own with { Objects = new SyncObjectOptions { ForeignKeys = true } };
            await RunAsync(own);
            await RunAsync(follows);
            Assert.Equal("FK_Orders_Customers,TheirOwn", await sql.ScalarAsync<string>(Objects, second));
            Assert.Null(await sql.ScalarAsync<string>(Objects, first));

            async Task<SyncRunResult> RunAsync(SyncMember member, bool copy = false)
            {
                var now = group with { Members = [follows, own] };
                var run = copy ? await engine.InitializeAsync(now, member, sql.Servers) : await engine.SyncAsync(now, member, sql.Servers);
                Assert.True(run.Succeeded, run.Error);
                Assert.True(run.Objects is not { Failed.Count: > 0 }, string.Join("\n", run.Objects?.Failed ?? []));
                return run;
            }
        }
        finally
        {
            await sql.DropDatabaseAsync(second);
            await sql.DropDatabaseAsync(first);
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

    [Fact]
    public async Task Copies_stay_when_their_source_cant_be_read_any_more()
    {
        sql.RequireServer();
        var source = UniqueName("ObjKeep") + ".v1 x"; // A name that T-SQL reads as several parts without its brackets.
        var destination = source + "_Dst";
        IReadOnlyList<ArticleSelection> tables = [new("dbo", "Orders")];
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!, tables,
            [
                "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, Amount int NOT NULL CONSTRAINT CK_Orders_Amount CHECK (Amount > 0)); INSERT dbo.Orders VALUES (1, 10);",
                "CREATE INDEX IX_Orders_Amount ON dbo.Orders (Amount);",
                "CREATE PROCEDURE dbo.Secret AS SELECT 1 AS V;",
                "CREATE PROCEDURE dbo.Old AS SELECT 1 AS V;",
                "CREATE FUNCTION dbo.Twice (@v int) RETURNS int AS BEGIN RETURN @v * 2; END",
                "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;",
                "CREATE USER limited WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER limited; GRANT EXECUTE TO limited;",
            ]);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 6 }, Describe(first.Objects));
            await sql.ExecAsync("CREATE USER reader WITHOUT LOGIN; GRANT EXECUTE ON dbo.Secret TO reader;", destination);

            // Encrypted, switched off and dropped at the source: only the dropped one goes.
            await sql.ExecAsync("ALTER PROCEDURE dbo.Secret WITH ENCRYPTION AS SELECT 2 AS V;", source);
            await sql.ExecAsync("ALTER INDEX IX_Orders_Amount ON dbo.Orders DISABLE; DROP PROCEDURE dbo.Old;", source);
            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Succeeded, changed.Error);
            Assert.True(changed.Objects is { Failed.Count: 0, Dropped: 1, Applied: 0, Wanted: 3 }, Describe(changed.Objects));
            Assert.Equal(["index IX_Orders_Amount on dbo.Orders", "procedure dbo.Secret"], changed.Objects!.Skipped.Select(s => s.Object).Order(StringComparer.Ordinal));
            await AssertObjectsAsync();

            // The source's sign-in loses VIEW DEFINITION: SQL Server then hides objects and their T-SQL without an error.
            IReadOnlyList<SyncTableSchema> schemas;
            await using (var connection = sql.Connections.Create(sql.Server!, source))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                schemas = await SyncSchemaReader.ReadAsync(connection, [("dbo", "Orders")]);
            }

            List<SyncTablePlan> plans = [new SyncTablePlan { Source = schemas.Single(), Selection = tables[0], Index = 0 }];
            await using var limited = sql.Connections.Create(sql.Server!, source);
            await using var target = sql.Connections.Create(sql.Server!, destination);
            await limited.OpenAsync(TestContext.Current.CancellationToken);
            await target.OpenAsync(TestContext.Current.CancellationToken);
            Assert.True(await SyncObjectReader.CanReadDefinitionsAsync(limited, null, TestContext.Current.CancellationToken));
            await using (var impersonate = new SqlCommand("EXECUTE AS USER = 'limited';", limited))
            {
                await impersonate.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            Assert.False(await SyncObjectReader.CanReadDefinitionsAsync(limited, null, TestContext.Current.CancellationToken));
            var status = await engine.Objects.RunAsync(limited, target, group, member, plans, force: true, TestContext.Current.CancellationToken);
            Assert.True(status is { Dropped: 0, Applied: 0, Skipped.Count: 0, Failed.Count: 1 }, Describe(status));
            Assert.Contains("VIEW DEFINITION", status!.Failed[0].Reason);
            await AssertObjectsAsync();

            // A new copy would move the check constraint aside and couldn't make it again.
            var refused = await Assert.ThrowsAsync<SyncSetupException>(() =>
                engine.Objects.PrepareForCopyAsync(limited, target, group, member, plans, TestContext.Current.CancellationToken));
            Assert.Contains("VIEW DEFINITION", refused.Message);
            await AssertObjectsAsync();

            // Readable again: the change arrives in place, so the permission granted at the destination is still there.
            await sql.ExecAsync("ALTER PROCEDURE dbo.Secret AS SELECT 3 AS V;", source);
            await sql.ExecAsync("ALTER INDEX IX_Orders_Amount ON dbo.Orders REBUILD;", source);
            var again = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(again.Objects is { Failed.Count: 0, Skipped.Count: 0, Applied: 1, Dropped: 0, Wanted: 5 }, Describe(again.Objects));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.database_permissions WHERE major_id = OBJECT_ID(N'dbo.Secret') AND permission_name = 'EXECUTE'", destination));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }

        async Task AssertObjectsAsync()
        {
            foreach (var name in new[] { "Secret", "Twice", "Orders_Audit", "CK_Orders_Amount" })
            {
                Assert.True(await sql.ScalarAsync<int?>($"SELECT OBJECT_ID(N'dbo.{name}')", destination) is not null, $"{name} was dropped at the destination.");
            }

            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_Orders_Amount'", destination));
        }
    }

    [Fact]
    public async Task The_destinations_own_objects_with_the_same_names_are_left_alone()
    {
        sql.RequireServer();
        var source = UniqueName("ObjOwn");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!, [new("dbo", "Orders")],
            [
                "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, D date NOT NULL, Amount int NOT NULL); INSERT dbo.Orders VALUES (1, '2026-01-01', 10);",
                "CREATE INDEX IX_Orders_D ON dbo.Orders (D); CREATE SYNONYM dbo.Billing FOR SourceBilling.dbo.X; CREATE SEQUENCE dbo.Numbers AS int START WITH 5;",
                "CREATE PROCEDURE dbo.GetOrders AS SELECT 'source' AS V;",
                "CREATE PROCEDURE dbo.Same AS SELECT 1 AS V;",
                "CREATE FUNCTION dbo.Twice (@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v * 2; END",
                "CREATE VIEW dbo.Doubled WITH SCHEMABINDING AS SELECT Id, dbo.Twice(Amount) AS Amount FROM dbo.Orders",
            ]);
            foreach (var batch in new[]
                     {
                         "CREATE INDEX IX_Orders_D ON dbo.Orders (D) INCLUDE (Amount); CREATE SYNONYM dbo.Billing FOR LocalBilling.dbo.X; CREATE SEQUENCE dbo.Numbers AS int START WITH 1;",
                         "CREATE PROCEDURE dbo.GetOrders AS SELECT 'the destination''s own' AS V;",
                         "CREATE PROCEDURE dbo.Same AS SELECT 1 AS V;",
                     })
            {
                await sql.ExecAsync(batch, destination);
            }

            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0, Dropped: 0, Wanted: 2, Skipped.Count: 5 }, Describe(first.Objects));
            Assert.All(first.Objects!.Skipped, s => Assert.Contains("Drop it there", s.Reason));
            await AssertOwnAsync();

            // The view made there under a name the source has too stops the function under it from changing.
            await sql.ExecAsync("DROP VIEW dbo.Doubled;", destination);
            await sql.ExecAsync($"DELETE FROM {SyncObjectSql.RecordTable} WHERE object_name = N'Doubled';", destination);
            await sql.ExecAsync("CREATE VIEW dbo.Doubled WITH SCHEMABINDING AS SELECT Id, dbo.Twice(Amount) + 1 AS Mine FROM dbo.Orders", destination);
            foreach (var batch in new[]
                     {
                         "DROP VIEW dbo.Doubled;",
                         "ALTER FUNCTION dbo.Twice (@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v + @v; END",
                         "CREATE VIEW dbo.Doubled WITH SCHEMABINDING AS SELECT Id, dbo.Twice(Amount) AS Amount FROM dbo.Orders",
                     })
            {
                await sql.ExecAsync(batch, source);
            }

            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Objects is { Failed.Count: 0, Applied: 0, Dropped: 0, Skipped.Count: 7 }, Describe(changed.Objects));
            Assert.Contains("Mine", await sql.ScalarAsync<string>("SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.Doubled')", destination));

            // Dropped there as the message says, it's copied and followed from then on.
            await sql.ExecAsync("DROP PROCEDURE dbo.GetOrders;", destination);
            var copied = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(copied.Objects is { Failed.Count: 0, Applied: 1, Dropped: 0, Skipped.Count: 6 }, Describe(copied.Objects));
            Assert.Equal("source", await sql.ScalarAsync<string>("EXEC dbo.GetOrders", destination));
            await sql.ExecAsync("DROP PROCEDURE dbo.GetOrders;", destination);
            await sql.ExecAsync("CREATE PROCEDURE dbo.GetOrders AS SELECT 'the destination''s own' AS V;", destination);
            await sql.ExecAsync($"DELETE FROM {SyncObjectSql.RecordTable} WHERE object_name = N'GetOrders';", destination);

            // Copying no objects any more: only the agent's function goes, and it can't while their view uses it.
            var removed = await engine.SyncAsync(group with { Objects = null }, member, sql.Servers);
            Assert.True(removed.Objects is { Failed.Count: 0, Dropped: 0, Skipped.Count: 1 }, Describe(removed.Objects));
            await sql.ExecAsync("DROP VIEW dbo.Doubled;", destination);
            var last = await engine.SyncAsync(group with { Objects = null }, member, sql.Servers);
            Assert.True(last.Objects is { Failed.Count: 0, Dropped: 1, Skipped.Count: 0 }, Describe(last.Objects));
            await AssertOwnAsync();
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }

        async Task AssertOwnAsync()
        {
            Assert.Equal("the destination's own", await sql.ScalarAsync<string>("EXEC dbo.GetOrders", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("EXEC dbo.Same", destination));
            Assert.Equal("[LocalBilling].[dbo].[X]", await sql.ScalarAsync<string>("SELECT base_object_name FROM sys.synonyms WHERE name = N'Billing'", destination));
            Assert.Equal(2, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.index_columns WHERE object_id = OBJECT_ID(N'dbo.Orders') AND index_id = (SELECT index_id FROM sys.indexes WHERE name = N'IX_Orders_D')", destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT CONVERT(int, current_value) FROM sys.sequences WHERE name = N'Numbers'", destination));
        }
    }

    [Fact]
    public async Task A_destination_that_already_had_the_data_keeps_its_objects_and_they_follow_the_source()
    {
        sql.RequireServer();
        var source = UniqueName("ObjBackup");
        var destination = source + "_Dst";
        try
        {
            // As a restored backup: everything is the same, but for a procedure somebody changed there.
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!);
            await sql.DropDatabaseAsync(destination);
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(destination)};");
            foreach (var batch in SourceBatches)
            {
                await sql.ExecAsync(batch, destination);
            }

            await sql.ExecAsync("ALTER PROCEDURE dbo.Unrelated AS SELECT 2 AS Two;", destination);
            member = member with { Initialization = SyncInitialization.AlreadyInSync };
            group = group with { Members = [member] };

            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);

            // Nothing was made: the trigger was switched off, as one-way copies are.
            Assert.True(first.Objects is { Failed.Count: 0, Applied: 1, Dropped: 0, Skipped.Count: 1 }, Describe(first.Objects));
            Assert.Equal("procedure dbo.Unrelated", first.Objects!.Skipped[0].Object);
            Assert.Equal(first.Objects.Wanted, await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM {SyncObjectSql.RecordTable}", destination));
            Assert.True(await sql.ScalarAsync<bool>("SELECT is_disabled FROM sys.triggers WHERE name = N'Orders_Audit'", destination));

            await sql.ExecAsync("ALTER PROCEDURE dbo.AddOrders @customers dbo.IdList READONLY, @amount decimal(10, 2) AS SELECT 'changed' AS V;", source);
            await sql.ExecAsync("ALTER PROCEDURE dbo.Unrelated AS SELECT 3 AS Three;", source);
            await sql.ExecAsync("DROP INDEX IX_Orders_Open ON dbo.Orders;", source);
            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Objects is { Failed.Count: 0, Applied: 1, Dropped: 1, Skipped.Count: 1 }, Describe(changed.Objects));
            Assert.Contains("changed", await sql.ScalarAsync<string>("SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.AddOrders')", destination));
            Assert.Equal(2, await sql.ScalarAsync<int>("EXEC dbo.Unrelated", destination));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Renamed_and_moved_modules_are_followed()
    {
        sql.RequireServer();
        var source = UniqueName("ObjRename");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!, [new("dbo", "Orders")],
            [
                "EXEC (N'CREATE SCHEMA sales');",
                "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, Amount int NOT NULL); INSERT dbo.Orders VALUES (1, 10);",
                "CREATE PROCEDURE dbo.GetOrders AS SELECT 'orders' AS V;",
                "CREATE PROCEDURE Lookup AS SELECT 'first' AS V;",
                "CREATE FUNCTION dbo.Moved () RETURNS int AS BEGIN RETURN 7; END",
                "CREATE VIEW dbo.Lines AS SELECT Id FROM dbo.Orders",
                "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;",
            ]);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 5 }, Describe(first.Objects));

            foreach (var batch in new[]
                     {
                         "EXEC sp_rename N'dbo.GetOrders', N'FetchOrders';",
                         "EXEC sp_rename N'dbo.Lookup', N'Lookup_old';",
                         "CREATE PROCEDURE dbo.Lookup_new AS SELECT 'second' AS V;",
                         "EXEC sp_rename N'dbo.Lookup_new', N'Lookup';",
                         "ALTER SCHEMA sales TRANSFER dbo.Moved;",
                         "EXEC sp_rename N'dbo.Lines', N'OrderLines';",
                         "EXEC sp_rename N'dbo.Orders_Audit', N'Orders_Log';",
                     })
            {
                await sql.ExecAsync(batch, source);
            }

            var renamed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(renamed.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 6 }, Describe(renamed.Objects));
            Assert.Equal(
                "dbo.FetchOrders, dbo.Lookup, dbo.Lookup_old, dbo.OrderLines, dbo.Orders_Log, sales.Moved",
                await sql.ScalarAsync<string>("SELECT STRING_AGG(SCHEMA_NAME(o.schema_id) + '.' + o.name, ', ') WITHIN GROUP (ORDER BY SCHEMA_NAME(o.schema_id), o.name) FROM sys.sql_modules AS m JOIN sys.objects AS o ON o.object_id = m.object_id", destination));
            Assert.Equal("orders", await sql.ScalarAsync<string>("EXEC dbo.FetchOrders", destination));
            Assert.Equal("first", await sql.ScalarAsync<string>("EXEC dbo.Lookup_old", destination));
            Assert.Equal("second", await sql.ScalarAsync<string>("EXEC dbo.Lookup", destination));
            Assert.Equal(7, await sql.ScalarAsync<int>("SELECT sales.Moved()", destination));

            // The copies' own text has the right names, so they compare equal from now on.
            engine.Objects.Forget(group.Id, member.Id);
            var idle = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(idle.Objects is { Failed.Count: 0, Applied: 0, Dropped: 0, Wanted: 6 }, Describe(idle.Objects));

            // A change to a renamed one is made to its copy.
            await sql.ExecAsync("ALTER PROCEDURE dbo.FetchOrders AS SELECT 'changed' AS V;", source);
            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Objects is { Failed.Count: 0, Applied: 1, Dropped: 0 }, Describe(changed.Objects));
            Assert.Equal("changed", await sql.ScalarAsync<string>("EXEC dbo.FetchOrders", destination));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Functions_and_sequences_that_constraints_and_defaults_use_are_followed()
    {
        sql.RequireServer();
        var source = UniqueName("ObjUsed");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!, [new("dbo", "Orders"), new("dbo", "Lines")],
            [
                "CREATE SEQUENCE dbo.Num AS int START WITH 10;",
                "CREATE FUNCTION dbo.IsOk (@v int) RETURNS bit AS BEGIN RETURN 1; END",
                "CREATE FUNCTION dbo.Twice (@v int) RETURNS int AS BEGIN RETURN @v * 2; END",
                "CREATE FUNCTION dbo.Today () RETURNS int AS BEGIN RETURN 1; END",
                "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, V int NOT NULL CONSTRAINT CK_V CHECK (dbo.IsOk(V) = 1)); INSERT dbo.Orders VALUES (1, 10);",
                "CREATE TABLE dbo.Lines (Id int NOT NULL PRIMARY KEY, N bigint NOT NULL CONSTRAINT DF_N DEFAULT (NEXT VALUE FOR dbo.Num)); INSERT dbo.Lines (Id) VALUES (1);",
            ]);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 6 }, Describe(first.Objects));

            // Tables of the destination's own use two of the functions.
            await sql.ExecAsync("CREATE TABLE dbo.Mine (Id int NOT NULL, Twofold AS dbo.Twice(Id)); CREATE TABLE dbo.Mine2 (Id int NOT NULL CONSTRAINT DF_Mine DEFAULT (dbo.Today()));", destination);

            foreach (var batch in new[]
                     {
                         "ALTER TABLE dbo.Orders DROP CONSTRAINT CK_V; ALTER TABLE dbo.Lines DROP CONSTRAINT DF_N; DROP SEQUENCE dbo.Num;",
                         "ALTER FUNCTION dbo.IsOk (@v int) RETURNS bit AS BEGIN RETURN IIF(@v < 100, 1, 0); END",
                         "ALTER FUNCTION dbo.Twice (@v int) RETURNS int AS BEGIN RETURN @v + @v; END",
                         "ALTER FUNCTION dbo.Today () RETURNS int AS BEGIN RETURN 2; END",
                         "CREATE SEQUENCE dbo.Num AS bigint START WITH 5000000000;",
                         "ALTER TABLE dbo.Orders WITH CHECK ADD CONSTRAINT CK_V CHECK (dbo.IsOk(V) = 1); ALTER TABLE dbo.Lines ADD CONSTRAINT DF_N DEFAULT (NEXT VALUE FOR dbo.Num) FOR N;",
                     })
            {
                await sql.ExecAsync(batch, source);
            }

            var changed = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(changed.Objects is { Failed.Count: 0, Skipped.Count: 2, Wanted: 4 }, Describe(changed.Objects));
            Assert.Contains("computed column Twofold on dbo.Mine depends on it", changed.Objects!.Skipped.Single(s => s.Object == "function dbo.Twice").Reason);
            Assert.Contains("default DF_Mine on dbo.Mine2 depends on it", changed.Objects.Skipped.Single(s => s.Object == "function dbo.Today").Reason);

            // The constraint and the default are back, over the new function and sequence.
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.check_constraints WHERE name = N'CK_V' AND is_not_trusted = 0", destination));
            Assert.False(await sql.ScalarAsync<bool>("SELECT dbo.IsOk(200)", destination));
            await sql.ExecAsync("INSERT dbo.Lines (Id) VALUES (100);", destination);
            Assert.True(await sql.ScalarAsync<long>("SELECT N FROM dbo.Lines WHERE Id = 100", destination) >= 5_000_000_000);

            // The function that was in the way changes once their table is gone.
            await sql.ExecAsync("DROP TABLE dbo.Mine, dbo.Mine2;", destination);
            var later = await engine.SyncAsync(group, member, sql.Servers);
            Assert.True(later.Objects is { Failed.Count: 0, Skipped.Count: 0, Applied: 2, Wanted: 6 }, Describe(later.Objects));
            Assert.Equal(2, await sql.ScalarAsync<int>("SELECT dbo.Today()", destination));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task A_view_made_again_keeps_the_destinations_own_index_and_trigger()
    {
        sql.RequireServer();
        var source = UniqueName("ObjView");
        var destination = source + "_Dst";
        const string view = "WITH SCHEMABINDING AS SELECT Id, Amount, dbo.Twice(Amount) AS Twofold FROM dbo.Orders";
        const string index = "CREATE UNIQUE CLUSTERED INDEX IX_Lines ON dbo.Lines (Id);";
        const string trigger = "CREATE TRIGGER dbo.Lines_Insert ON dbo.Lines INSTEAD OF INSERT AS SET NOCOUNT ON;";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay, sql.Server!, [new("dbo", "Orders")],
            [
                "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, Amount int NOT NULL); INSERT dbo.Orders VALUES (1, 10);",
                "CREATE FUNCTION dbo.Twice (@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v * 2; END",
                $"CREATE VIEW dbo.Lines {view}", index, trigger,
            ]);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.True(first.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 4 }, Describe(first.Objects));
            await sql.ExecAsync("CREATE INDEX IX_Own ON dbo.Lines (Amount);", destination);
            await sql.ExecAsync("CREATE TRIGGER dbo.Lines_Own ON dbo.Lines INSTEAD OF DELETE AS SET NOCOUNT ON;", destination);

            // ALTER VIEW drops the view's indexes, but not its triggers.
            await sql.ExecAsync($"ALTER VIEW dbo.Lines {view} WHERE Id > 0", source);
            await sql.ExecAsync(index, source);
            await AssertAllAsync(await engine.SyncAsync(group, member, sql.Servers), "Id > 0");

            // To change the function the view has to go, with its indexes and triggers.
            await sql.ExecAsync("DROP VIEW dbo.Lines;", source);
            foreach (var batch in new[]
                     {
                         "ALTER FUNCTION dbo.Twice (@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v + @v; END",
                         $"CREATE VIEW dbo.Lines {view}", index, trigger,
                     })
            {
                await sql.ExecAsync(batch, source);
            }

            await AssertAllAsync(await engine.SyncAsync(group, member, sql.Servers), "FROM dbo.Orders");
            Assert.Contains("@v + @v", await sql.ScalarAsync<string>("SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.Twice'))", destination));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }

        async Task AssertAllAsync(SyncRunResult run, string text)
        {
            Assert.True(run.Succeeded, run.Error);
            Assert.True(run.Objects is { Failed.Count: 0, Skipped.Count: 0, Wanted: 4 }, Describe(run.Objects));
            Assert.Contains(text, await sql.ScalarAsync<string>("SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.Lines'))", destination));
            Assert.Equal("IX_Lines, IX_Own", await sql.ScalarAsync<string>("SELECT STRING_AGG(name, ', ') WITHIN GROUP (ORDER BY name) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Lines')", destination));
            Assert.Equal("Lines_Insert, Lines_Own", await sql.ScalarAsync<string>("SELECT STRING_AGG(name, ', ') WITHIN GROUP (ORDER BY name) FROM sys.triggers WHERE parent_id = OBJECT_ID(N'dbo.Lines')", destination));
            Assert.Equal(0, await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM {SyncObjectSql.RecordTable} WHERE object_name IN (N'IX_Own', N'Lines_Own')", destination));
        }
    }

    private static string Describe(SyncObjectStatus? status) =>
        status is null
            ? "No objects."
            : $"{status.Headline}; {status.Applied} applied, {status.Dropped} dropped\nskipped:\n{string.Join("\n", status.Skipped)}\nfailed:\n{string.Join("\n", status.Failed)}";

    private async Task<(SyncGroup Group, SyncMember Member)> SetUpAsync(
        string source, string destination, SyncDirection direction, ServerRegistration server, IReadOnlyList<ArticleSelection>? tables = null, IReadOnlyList<string>? batches = null)
    {
        tables ??= Tables;
        await sql.DropDatabaseAsync(source);
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
        foreach (var batch in batches ?? SourceBatches)
        {
            await sql.ExecAsync(batch, source);
        }

        await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = sql.Target,
            Database = source,
            Tables = tables,
            Direction = direction,
            RetentionDays = 2,
        })));

        IReadOnlyList<SyncTableSchema> schemas;
        await using (var connection = sql.Connections.Create(sql.Server!, source))
        {
            await connection.OpenAsync();
            schemas = await SyncSchemaReader.ReadAsync(connection, tables.Select(t => (t.Schema, t.Table)).ToList());
        }

        await sql.DropDatabaseAsync(destination, server);
        await sql.RunAsync(new ReplicationScript("Prepare destination", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
        {
            Server = ScriptTarget.For(server),
            Database = destination,
            CreateDatabase = true,
            Direction = direction,
            Tables = tables.Select(t => new SyncDestinationTable(schemas.Single(s => t.IsSameTable(s.Schema, s.Name)), t)).ToList(),
        })));

        var member = new SyncMember { ServerId = server.Id, Database = destination, Index = 1 };
        var group = new SyncGroup
        {
            Name = "Objects test",
            Direction = direction,
            SourceServerId = sql.Server!.Id,
            SourceDatabase = source,
            Tables = tables,
            Members = [member],
            Objects = SyncObjectOptions.Everything,
        };
        return (group, member);
    }
}
