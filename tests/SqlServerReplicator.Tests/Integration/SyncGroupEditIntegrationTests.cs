using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// Changing a group that already runs: tables added and removed, new row and column filters, and a
/// destination's own row filters reach the destinations without copying everything again.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class SyncGroupEditIntegrationTests(SqlServerFixture sql)
{
    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    private const string SourceTables =
        """
        CREATE TABLE dbo.Customers
        (
            Id int IDENTITY(1, 1) PRIMARY KEY,
            Name nvarchar(50) NOT NULL,
            Fax varchar(20) NULL,
            Region varchar(10) NULL
        );
        CREATE TABLE dbo.Orders
        (
            Id int NOT NULL PRIMARY KEY,
            CustomerId int NOT NULL,
            Amount decimal(10, 2) NOT NULL
        );
        INSERT dbo.Customers (Name, Fax, Region) VALUES (N'Ada', '555-1', 'North'), (N'Linus', NULL, 'South'), (N'Grace', '555-3', 'North'), (N'Alan', '555-4', NULL);
        INSERT dbo.Orders VALUES (1, 1, 10), (2, 2, 20), (3, 3, 30), (4, 1, 40);
        """;

    private static readonly ArticleSelection Orders = new("dbo", "Orders");
    private static readonly ArticleSelection Customers = new("dbo", "Customers") { HasIdentity = true };

    [Fact]
    public async Task One_way_edits_copy_only_the_tables_that_need_it()
    {
        sql.RequireServer();
        var source = UniqueName("EditSrc");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.Equal(4, await sql.CountRowsAsync(destination, "dbo.Orders"));

            // A table added to the group is created and copied by the next run; the others carry on.
            await sql.ExecAsync("INSERT dbo.Orders VALUES (5, 4, 50);", source);
            group = group with { Tables = [Orders, Customers] };
            await PrepareSourceAsync(source, group.Tables, SyncDirection.OneWay);
            var added = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Customers, which was added to the group"], added.TableChanges);
            Assert.Equal(1 + 4, added.RowsToMember);
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, Fax, Region");
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerId, Amount");

            // Ordinary changes to the new table follow.
            await sql.ExecAsync("INSERT dbo.Customers (Name, Region) VALUES (N'Barbara', 'South'); UPDATE dbo.Customers SET Fax = '555-0' WHERE Name = N'Linus';", source);
            var after = await SyncAsync(engine, group, member);
            Assert.Empty(after.TableChanges);
            Assert.Equal(2, after.RowsToMember);
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, Fax, Region");

            // A new row filter: rows that no longer match go, the rest stay as they are.
            group = group with { Tables = [Orders with { RowFilter = "Amount >= 30" }, Customers] };
            var narrowed = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Orders again for its new row filter"], narrowed.TableChanges);
            Assert.Equal([3, 4, 5], await IdsAsync(destination, "dbo.Orders"));

            // Rows changed meanwhile under the filter follow too.
            await sql.ExecAsync("UPDATE dbo.Orders SET Amount = 35 WHERE Id = 2; UPDATE dbo.Orders SET Amount = 5 WHERE Id = 3;", source);
            await SyncAsync(engine, group, member);
            Assert.Equal([2, 4, 5], await IdsAsync(destination, "dbo.Orders"));

            // Without the filter every row comes back.
            group = group with { Tables = [Orders, Customers] };
            var widened = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Orders again for its new row filter"], widened.TableChanges);
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerId, Amount");

            // The destination's own row filter, on top of the group's.
            group = group with { Tables = [Orders, Customers with { RowFilter = "Fax IS NOT NULL" }] };
            member = member with { RowFilters = [new SyncRowFilter("dbo", "Customers", "Region = 'North' OR Region IS NULL")] };
            group = group with { Members = [member] };
            var own = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Customers again for its new row filter"], own.TableChanges);
            Assert.Equal(["Ada", "Alan", "Grace"], await NamesAsync(destination));

            await sql.ExecAsync("INSERT dbo.Customers (Name, Fax, Region) VALUES (N'Edsger', '555-9', 'North'), (N'Ken', '555-8', 'South');", source);
            await SyncAsync(engine, group, member);
            Assert.Equal(["Ada", "Alan", "Edsger", "Grace"], await NamesAsync(destination));

            // A column taken out of the column filter is dropped at the destination; put back, it's filled in.
            group = group with { Tables = [Orders, Customers with { RowFilter = "Fax IS NOT NULL", Columns = ["Id", "Name", "Region"] }] };
            var narrower = await SyncAsync(engine, group, member);
            Assert.Equal(["Dropped column Fax from dbo.Customers"], narrower.TableChanges);
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Customers') AND name = N'Fax'", destination));
            group = group with { Tables = [Orders, Customers with { RowFilter = "Fax IS NOT NULL" }] };
            var wider = await SyncAsync(engine, group, member);
            Assert.Equal(["Added column Fax to dbo.Customers"], wider.TableChanges);
            Assert.Equal(0, await sql.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM dbo.Customers AS d JOIN {TSql.QuoteName(source)}.dbo.Customers AS s ON s.Id = d.Id WHERE ISNULL(s.Fax, '') <> ISNULL(d.Fax, '')", destination));

            // A table taken out of the group stays at the destination as it is and no longer syncs.
            group = group with { Tables = [Customers with { RowFilter = "Fax IS NOT NULL" }] };
            await sql.ExecAsync("INSERT dbo.Orders VALUES (6, 1, 60);", source);
            var removed = await SyncAsync(engine, group, member);
            Assert.Empty(removed.TableChanges);
            Assert.Equal(5, await sql.CountRowsAsync(destination, "dbo.Orders"));

            // Put back, it's copied again, and a dropped destination table is made again.
            group = group with { Tables = [Orders, Customers with { RowFilter = "Fax IS NOT NULL" }] };
            await sql.ExecAsync("DROP TABLE dbo.Customers;", destination);
            var back = await SyncAsync(engine, group, member);
            Assert.Equal(
                ["Copied dbo.Orders, which was added to the group", "Created dbo.Customers again and copied its rows, because the table was missing"],
                back.TableChanges.Order(StringComparer.Ordinal));
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerId, Amount");
            Assert.Equal(["Ada", "Alan", "Edsger", "Grace"], await NamesAsync(destination));

            var idle = await SyncAsync(engine, group, member);
            Assert.Empty(idle.TableChanges);
            Assert.Equal(0, idle.RowsToMember);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Two_way_groups_copy_an_added_table_and_sync_it_both_ways()
    {
        sql.RequireServer();
        var source = UniqueName("EditTwo");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.TwoWay);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);

            await sql.ExecAsync("INSERT dbo.Orders VALUES (9, 1, 90);", destination);
            group = group with { Tables = [Orders, Customers] };
            await PrepareSourceAsync(source, group.Tables, SyncDirection.TwoWay);
            var added = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Customers, which was added to the group"], added.TableChanges);
            Assert.Equal(1, added.RowsToSource);
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, Fax, Region");
            await AssertSameAsync(source, destination, "dbo.Orders", "Id, CustomerId, Amount");

            // Nothing echoes back, and the new table syncs both ways, with the destination's own identity range.
            var idle = await SyncAsync(engine, group, member);
            Assert.Equal(0, idle.RowsToMember);
            Assert.Equal(0, idle.RowsToSource);

            await sql.ExecAsync("INSERT dbo.Customers (Name, Region) VALUES (N'Branch', 'East');", destination);
            await sql.ExecAsync("INSERT dbo.Customers (Name, Region) VALUES (N'Head office', 'West');", source);
            var both = await SyncAsync(engine, group, member);
            Assert.Equal(1, both.RowsToMember);
            Assert.Equal(1, both.RowsToSource);
            await AssertSameAsync(source, destination, "dbo.Customers", "Id, Name, Fax, Region");
            Assert.True(await sql.ScalarAsync<int>("SELECT Id FROM dbo.Customers WHERE Name = N'Branch'", source) > 1_000_000,
                "A row inserted at the destination gets a number from the destination's own range.");
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    /// <summary>
    /// Found on Windows: a destination's own row filter on a parent table made every run fail on the foreign key the
    /// agent had copied from the child table, because the run copied the table before the objects pass dropped the key.
    /// </summary>
    [Fact]
    public async Task A_destinations_own_filter_on_a_parent_table_takes_the_foreign_key_to_it_away_there()
    {
        sql.RequireServer();
        var source = UniqueName("EditFk");
        var destination = source + "_Dst";
        try
        {
            var (group, member) = await SetUpAsync(source, destination, SyncDirection.OneWay);
            await sql.ExecAsync("ALTER TABLE dbo.Orders ADD CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES dbo.Customers (Id);", source);
            group = group with { Tables = [Customers, Orders], Objects = SyncObjectOptions.Everything };
            await PrepareSourceAsync(source, group.Tables, SyncDirection.OneWay);
            var engine = new SyncEngine(sql.Connections);
            var first = await engine.InitializeAsync(group, member, sql.Servers);
            Assert.True(first.Succeeded, first.Error);
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_Orders_Customers'", destination));

            // Linus (South) has an order, and the destination now only takes the North's customers.
            member = member with { RowFilters = [new SyncRowFilter("dbo", "Customers", "Region = 'North'")] };
            group = group with { Members = [member] };
            var own = await SyncAsync(engine, group, member);
            Assert.Equal(["Copied dbo.Customers again for its new row filter"], own.TableChanges);
            Assert.Equal(["Ada", "Grace"], await NamesAsync(destination));
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys", destination));
            Assert.Contains(own.Objects?.Skipped ?? [], s => s.Object.Contains("FK_Orders_Customers") && s.Reason.Contains("filtered"));
            Assert.Equal(4, await sql.CountRowsAsync(destination, "dbo.Orders"));

            // Without the filter the customers come back, and so does the key.
            member = member with { RowFilters = [] };
            group = group with { Members = [member] };
            var all = await SyncAsync(engine, group, member);
            Assert.True(all.Objects is { Failed.Count: 0 }, string.Join("\n", all.Objects?.Failed ?? []));
            Assert.Equal(["Ada", "Alan", "Grace", "Linus"], await NamesAsync(destination));
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_Orders_Customers'", destination));
            Assert.Equal(0, (await SyncAsync(engine, group, member)).ObjectsChanged);
        }
        finally
        {
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
        }
    }

    private async Task<SyncRunResult> SyncAsync(SyncEngine engine, SyncGroup group, SyncMember member)
    {
        var result = await engine.SyncAsync(group, member, sql.Servers);
        Assert.True(result.Succeeded, result.Error);
        return result;
    }

    private async Task<IReadOnlyList<int>> IdsAsync(string database, string table)
    {
        var text = await sql.ScalarAsync<string>($"SELECT STRING_AGG(CONVERT(varchar(10), Id), ',') WITHIN GROUP (ORDER BY Id) FROM {table}", database);
        return string.IsNullOrEmpty(text) ? [] : text.Split(',').Select(int.Parse).ToList();
    }

    private async Task<IReadOnlyList<string>> NamesAsync(string database)
    {
        var text = await sql.ScalarAsync<string>("SELECT STRING_AGG(Name, ',') WITHIN GROUP (ORDER BY Name) FROM dbo.Customers", database);
        return string.IsNullOrEmpty(text) ? [] : text.Split(',');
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

    private Task PrepareSourceAsync(string database, IReadOnlyList<ArticleSelection> tables, SyncDirection direction) =>
        sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = sql.Target,
            Database = database,
            Tables = tables,
            Direction = direction,
            RetentionDays = 2,
        })));

    /// <summary>A group that starts with Orders only.</summary>
    private async Task<(SyncGroup Group, SyncMember Member)> SetUpAsync(string source, string destination, SyncDirection direction)
    {
        var server = sql.Server!;
        await sql.DropDatabaseAsync(source);
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
        await sql.ExecAsync(SourceTables, source);
        await PrepareSourceAsync(source, [Orders], direction);

        IReadOnlyList<SyncTableSchema> schemas;
        await using (var connection = sql.Connections.Create(server, source))
        {
            await connection.OpenAsync();
            schemas = await SyncSchemaReader.ReadAsync(connection, [("dbo", "Orders")]);
        }

        await sql.DropDatabaseAsync(destination);
        await sql.RunAsync(new ReplicationScript("Prepare destination", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
        {
            Server = ScriptTarget.For(server),
            Database = destination,
            CreateDatabase = true,
            Direction = direction,
            Tables = [new SyncDestinationTable(schemas.Single(), Orders)],
        })));

        var member = new SyncMember { ServerId = server.Id, Database = destination, Index = 1 };
        var group = new SyncGroup
        {
            Name = "Edit test",
            Direction = direction,
            SourceServerId = server.Id,
            SourceDatabase = source,
            Tables = [Orders],
            Members = [member],
        };
        return (group, member);
    }
}
