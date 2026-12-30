using System.Globalization;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Tests.Unit;

public class SyncTests
{
    private static SyncColumn Column(string name, string type, int keyOrdinal = 0) => new() { Name = name, TypeName = type, KeyOrdinal = keyOrdinal, IsNullable = keyOrdinal == 0 };

    private static readonly SyncTableSchema Orders = new()
    {
        Schema = "dbo",
        Name = "Orders",
        Columns =
        [
            Column("Id", "int", 1) with { IsIdentity = true, IsNullable = false },
            Column("Customer", "nvarchar") with { MaxLength = 200, Collation = "Latin1_General_CI_AS", DefaultDefinition = "(N'')" },
            Column("Amount", "decimal") with { Precision = 10, Scale = 2 },
            Column("Doubled", "decimal") with { IsComputed = true, ComputedDefinition = "([Amount]*(2))", IsPersisted = true },
            Column("Version", "timestamp"),
            Column("Place", "geography") with { IsClrType = true, MaxLength = -1 },
            Column("Ticket", "int") with { DefaultDefinition = "(NEXT VALUE FOR [dbo].[Tickets])" },
        ],
    };

    private static SyncTablePlan Plan(SyncTableSchema schema, ArticleSelection? selection = null, int index = 0) =>
        new() { Source = schema, Selection = selection ?? new ArticleSelection(schema.Schema, schema.Name), Index = index };

    [Theory]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varbinary", 16, 0, 0, "varbinary(16)")]
    [InlineData("char", 3, 0, 0, "char(3)")]
    [InlineData("decimal", 9, 10, 2, "decimal(10,2)")]
    [InlineData("datetime2", 8, 27, 3, "datetime2(3)")]
    [InlineData("float", 8, 53, 0, "float(53)")]
    [InlineData("timestamp", 8, 0, 0, "rowversion")]
    [InlineData("int", 4, 10, 0, "int")]
    public void Columns_are_declared_like_the_source(string type, short maxLength, byte precision, byte scale, string expected)
    {
        var column = Column("C", type) with { MaxLength = maxLength, Precision = precision, Scale = scale };
        Assert.Equal(expected, column.TypeDeclaration);
    }

    [Fact]
    public void Clr_values_travel_as_binary()
    {
        Assert.Equal("varbinary(892)", SyncSql.TransferType(Column("Node", "hierarchyid") with { IsClrType = true }));
        Assert.Equal("varbinary(max)", SyncSql.TransferType(Column("Shape", "geometry") with { IsClrType = true }));
        Assert.Equal("int", SyncSql.TransferType(Column("N", "int")));
        Assert.Equal("[Money]", (Column("M", "Money") with { IsClrType = true }).TypeDeclaration);
    }

    [Fact]
    public void Computed_rowversion_and_column_set_columns_are_not_copied()
    {
        var withSet = Orders with { Columns = [.. Orders.Columns, Column("Extras", "xml") with { IsColumnSet = true }] };
        var copied = withSet.CopiedColumns(new ArticleSelection("dbo", "Orders")).Select(c => c.Name);
        Assert.Equal(["Id", "Customer", "Amount", "Place", "Ticket"], copied);
    }

    [Fact]
    public void A_column_filter_always_keeps_the_primary_key()
    {
        var copied = Orders.CopiedColumns(new ArticleSelection("dbo", "Orders") { Columns = ["amount"] }).Select(c => c.Name);
        Assert.Equal(["Id", "Amount"], copied);
    }

    [Fact]
    public void Tables_the_engine_cannot_sync_say_why()
    {
        var noKey = Orders with { Columns = [Column("A", "int")] };
        Assert.Contains("primary key", noKey.Problem(SyncDirection.OneWay));
        Assert.Contains("memory-optimized", (Orders with { IsMemoryOptimized = true }).Problem(SyncDirection.OneWay));
        Assert.Contains("temporal", (Orders with { IsTemporal = true }).Problem(SyncDirection.OneWay));

        var userClr = Orders with { Columns = [.. Orders.Columns, Column("Cost", "Money") with { IsClrType = true }] };
        Assert.Contains("CLR type Money", userClr.Problem(SyncDirection.OneWay));
        Assert.Null(Orders.Problem(SyncDirection.OneWay));
        Assert.Null(Orders.Problem(SyncDirection.TwoWay));
    }

    [Fact]
    public void Two_way_sync_needs_identity_columns_that_can_get_ranges()
    {
        var small = Orders with { Columns = [Column("Id", "smallint", 1) with { IsIdentity = true }] };
        Assert.Null(small.Problem(SyncDirection.OneWay));
        Assert.Contains("int or bigint", small.Problem(SyncDirection.TwoWay));

        var downwards = Orders with { Columns = [Column("Id", "int", 1) with { IsIdentity = true, IdentityIncrement = -1 }] };
        Assert.Contains("count upwards", downwards.Problem(SyncDirection.TwoWay));
    }

    [Fact]
    public void Each_destination_gets_its_own_identity_block_below_the_maximum()
    {
        var id = Column("Id", "int", 1) with { IsIdentity = true };
        Assert.Equal(int.MaxValue - 100_000_000m, IdentityRanges.ReseedValue(id, 1));
        Assert.Equal(int.MaxValue - 200_000_000m, IdentityRanges.ReseedValue(id, 2));
        Assert.Equal(20, IdentityRanges.MaxMembers(id)); // 21 blocks fit; the lowest stays with the source.

        var big = Column("Id", "bigint", 1) with { IsIdentity = true };
        Assert.Equal(long.MaxValue - 1_000_000_000_000_000m, IdentityRanges.ReseedValue(big, 1));
        Assert.Equal(1000, IdentityRanges.MaxMembers(big));
        Assert.Throws<InvalidOperationException>(() => IdentityRanges.ReseedValue(Column("Id", "smallint"), 1));
    }

    [Fact]
    public void The_change_context_names_the_direction_the_group_and_the_member()
    {
        var group = Guid.NewGuid();
        var member = Guid.NewGuid();
        var down = SyncContext.FromSource(group, member);
        var up = SyncContext.FromMember(group, member);

        Assert.Equal(35, down.Length);
        Assert.Equal("SRD"u8.ToArray(), down[..3]);
        Assert.Equal("SRU"u8.ToArray(), up[..3]);
        Assert.Equal(group, new Guid(down.AsSpan(3, 16)));
        Assert.Equal(member, new Guid(down.AsSpan(19, 16)));
        Assert.NotEqual(down, SyncContext.FromSource(group, Guid.NewGuid()));
    }

    [Fact]
    public void Parents_come_before_their_children()
    {
        string[] tables = ["dbo.Lines", "dbo.Orders", "dbo.Customers", "dbo.Notes"];
        TableDependency[] keys =
        [
            new("dbo", "Lines", "dbo", "Orders"),
            new("DBO", "orders", "dbo", "Customers"),
            new("dbo", "Notes", "dbo", "Notes"), // A self-reference doesn't order anything.
            new("dbo", "Lines", "dbo", "Products"), // Nor does a table outside the group.
        ];

        var ordered = SyncTableOrder.ParentsFirst(tables, Split, keys);
        Assert.Equal(["dbo.Customers", "dbo.Notes", "dbo.Orders", "dbo.Lines"], ordered);
    }

    [Fact]
    public void Tables_that_reference_each_other_keep_their_order()
    {
        string[] tables = ["dbo.A", "dbo.B", "dbo.C"];
        TableDependency[] keys = [new("dbo", "A", "dbo", "B"), new("dbo", "B", "dbo", "A"), new("dbo", "C", "dbo", "A")];
        Assert.Equal(["dbo.A", "dbo.B", "dbo.C"], SyncTableOrder.ParentsFirst(tables, Split, keys));

        // A table that only points at them comes after them, wherever it was.
        Assert.Equal(["dbo.A", "dbo.B", "dbo.C"], SyncTableOrder.ParentsFirst(["dbo.C", "dbo.A", "dbo.B"], Split, keys));
    }

    [Fact]
    public void A_destinations_identity_range_includes_the_value_it_starts_from()
    {
        var id = Column("Id", "int", 1) with { IsIdentity = true, IdentitySeed = 1, IdentityIncrement = 1 };
        var low = IdentityRanges.ReseedValue(id, 2);
        Assert.True(IdentityRanges.IsInRange(id, 2, low));
        Assert.True(IdentityRanges.IsInRange(id, 2, IdentityRanges.HighestValue(id, 2)));
        Assert.False(IdentityRanges.IsInRange(id, 2, low - 1));
        Assert.Equal(IdentityRanges.ReseedValue(id, 1), IdentityRanges.HighestValue(id, 2));
    }

    private static (string, string) Split(string name) => (name.Split('.')[0], name.Split('.')[1]);

    [Fact]
    public void Destination_tables_are_created_like_the_source()
    {
        var sql = SyncScriptBuilder.CreateTable(Orders, new ArticleSelection("dbo", "Orders", "sales", "Order's"), dropExisting: false);

        Assert.Contains("IF SCHEMA_ID(N'sales') IS NULL EXEC (N'CREATE SCHEMA [sales]');", sql);
        Assert.DoesNotContain("DROP TABLE", sql);
        Assert.Contains("CREATE TABLE [sales].[Order's]", sql);
        Assert.Contains("[Id] int IDENTITY(1, 1) NOT NULL", sql);
        Assert.Contains("[Customer] nvarchar(100) COLLATE Latin1_General_CI_AS NULL DEFAULT (N'')", sql);
        Assert.Contains("[Doubled] AS ([Amount]*(2)) PERSISTED", sql);
        Assert.Contains("[Version] rowversion NULL", sql);
        Assert.Contains("[Place] geography NULL", sql);
        Assert.Contains("[Ticket] int NULL,", sql); // The sequence isn't at the destination.
        Assert.Contains("PRIMARY KEY CLUSTERED ([Id])", sql);
    }

    [Fact]
    public void Recreated_tables_are_dropped_first_and_filtered_columns_left_out()
    {
        var lines = new SyncTableSchema
        {
            Schema = "dbo",
            Name = "Lines",
            KeyIsClustered = false,
            Columns =
            [
                Column("Order", "int", 1), Column("Line", "int", 2) with { KeyDescending = true },
                Column("Qty", "int") with { IsSparse = true }, Column("Row", "uniqueidentifier") with { IsRowGuidColumn = true, IsNullable = false },
                Column("Twice", "int") with { IsComputed = true, ComputedDefinition = "([Qty]*(2))" },
            ],
        };

        var sql = SyncScriptBuilder.CreateTable(lines, new ArticleSelection("dbo", "Lines") { Columns = ["Qty", "Row"] }, dropExisting: true);

        Assert.Contains("IF OBJECT_ID(N'[dbo].[Lines]', N'U') IS NOT NULL DROP TABLE [dbo].[Lines];", sql);
        Assert.Contains("[Qty] int SPARSE NULL", sql);
        Assert.Contains("[Row] uniqueidentifier ROWGUIDCOL NOT NULL", sql);
        Assert.DoesNotContain("Twice", sql);
        Assert.Contains("PRIMARY KEY NONCLUSTERED ([Order], [Line] DESC)", sql);
    }

    [Fact]
    public void Preparing_the_source_turns_on_change_tracking_and_snapshot_isolation()
    {
        var tables = new[] { new ArticleSelection("dbo", "Orders"), new ArticleSelection("dbo", "Lines") };
        var oneWay = SyncScriptBuilder.PrepareSource(new SyncSourceRequest { Server = TestData.Target(), Database = "Shop", Tables = tables, RetentionDays = 3 });

        Assert.Equal(3, oneWay.Count);
        Assert.Contains("CHANGE_RETENTION = 3 DAYS", oneWay[0].Sql);
        Assert.Contains("< 4320", oneWay[0].Sql); // Only ever raises a shorter retention.
        Assert.Contains("ALLOW_SNAPSHOT_ISOLATION ON", oneWay[1].Sql);
        Assert.Contains("ALTER TABLE [dbo].[Lines] ENABLE CHANGE_TRACKING;", oneWay[2].Sql);
        Assert.All(oneWay, s => Assert.Equal("Shop", s.Database));

        var twoWay = SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = TestData.Target(), Database = "Shop", Tables = tables, Direction = SyncDirection.TwoWay,
        });
        Assert.Contains(SyncSql.ConflictTable, twoWay[^1].Sql);
    }

    [Fact]
    public void Requests_the_engine_cannot_serve_are_refused_up_front()
    {
        var server = TestData.Target();
        Assert.Throws<ArgumentException>(() => SyncScriptBuilder.PrepareSource(new SyncSourceRequest { Server = server, Database = "Shop", Tables = [] }));
        Assert.Throws<ArgumentException>(() => SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = server, Database = "Shop", Tables = [new ArticleSelection("dbo", "Orders")], RetentionDays = 0,
        }));
        Assert.Throws<ArgumentException>(() => SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = server, Database = "Shop", Direction = SyncDirection.TwoWay,
            Tables = [new ArticleSelection("dbo", "Orders") { RowFilter = "[Amount] > 0" }],
        }));
    }

    [Fact]
    public void Preparing_a_destination_creates_its_tables_and_progress_table()
    {
        var request = new SyncDestinationRequest
        {
            Server = TestData.Target(),
            Database = "ShopCopy",
            CreateDatabase = true,
            Tables = [new SyncDestinationTable(Orders, new ArticleSelection("dbo", "Orders"))],
        };

        var steps = SyncScriptBuilder.PrepareDestination(request);
        Assert.Contains("CREATE DATABASE", steps[0].Sql);
        Assert.Contains(SyncSql.StateTable, steps[1].Sql);
        Assert.Contains("DROP TABLE", steps[2].Sql);
        Assert.Equal(3, steps.Count);

        var kept = SyncScriptBuilder.PrepareDestination(request with { CreateDatabase = false, Initialization = SyncInitialization.AlreadyInSync });
        Assert.DoesNotContain(kept, s => s.Sql.Contains("DROP TABLE"));

        // A table made here would be empty and look like one that has its rows; the agent makes and fills what's missing.
        Assert.DoesNotContain(kept, s => s.Sql.Contains("CREATE TABLE [dbo].[Orders]"));
        var keptTwoWay = SyncScriptBuilder.PrepareDestination(request with { Direction = SyncDirection.TwoWay, Initialization = SyncInitialization.AlreadyInSync });
        Assert.Contains(keptTwoWay, s => s.Sql.Contains("IF OBJECT_ID(N'[dbo].[Orders]', N'U') IS NOT NULL AND NOT EXISTS"));

        var twoWay = SyncScriptBuilder.PrepareDestination(request with { Direction = SyncDirection.TwoWay });
        Assert.Contains(twoWay, s => s.Sql.Contains("ALTER TABLE [dbo].[Orders] ENABLE CHANGE_TRACKING;"));
        Assert.Contains(twoWay, s => s.Sql.Contains("ALLOW_SNAPSHOT_ISOLATION ON"));
    }

    [Fact]
    public void Removing_a_member_forgets_its_progress_on_both_sides_of_a_two_way_group()
    {
        var group = Guid.NewGuid();
        var member = new SyncMember { ServerId = Guid.NewGuid(), Database = "Branch" };
        var oneWay = SyncScriptBuilder.RemoveMember(group, member, TestData.Target("B"), TestData.Target("A"), "Shop", SyncDirection.OneWay).ToList();
        Assert.Single(oneWay);
        Assert.Contains($"member_id = '{member.Id}'", oneWay[0].Sql);
        Assert.True(oneWay[0].ContinueOnError);

        var twoWay = SyncScriptBuilder.RemoveMember(group, member, TestData.Target("B"), TestData.Target("A"), "Shop", SyncDirection.TwoWay).ToList();
        Assert.Equal(2, twoWay.Count);
        Assert.Equal("Shop", twoWay[1].Database);
        Assert.Contains(SyncSql.ConflictTable, twoWay[1].Sql);
    }

    [Fact]
    public void Changes_are_read_with_current_values_through_the_row_filter()
    {
        var plan = Plan(Orders, new ArticleSelection("dbo", "Orders") { RowFilter = " [Amount] > 10 " });
        var sql = SyncSql.ChangesQuery(plan, withCommitTime: false);

        Assert.StartsWith("SELECT ct.[Id],", sql);
        Assert.Contains("FROM CHANGETABLE(CHANGES [dbo].[Orders], @last) AS ct", sql);
        Assert.Contains("FROM [dbo].[Orders] WHERE ([Amount] > 10)) AS t ON t.[Id] = ct.[Id]", sql);
        Assert.Contains("CAST(t.[Place] AS varbinary(max)) AS [Place]", sql);
        Assert.Contains("ct.SYS_CHANGE_CONTEXT <> @exclude", sql);
        Assert.DoesNotContain("[Doubled]", sql);
        Assert.DoesNotContain("dm_tran_commit_table", sql);

        var timed = SyncSql.ChangesQuery(plan, withCommitTime: true, atMember: true);
        Assert.Contains("CHANGETABLE(CHANGES [dbo].[Orders], @last)", timed);
        Assert.Contains("sys.dm_tran_commit_table AS tc ON tc.commit_ts = ct.SYS_CHANGE_VERSION", timed);
        Assert.DoesNotContain(SyncSql.ChangeTimeTable, timed);
    }

    [Fact]
    public void Changes_from_other_members_keep_the_time_they_were_made()
    {
        var plan = Plan(Orders);
        var read = SyncSql.ChangesQuery(plan, withCommitTime: true);
        var note = SyncSql.NoteChangeTimes(plan, "#staged");
        const string hash = "HASHBYTES('SHA2_256', CONVERT(binary(4), DATALENGTH(CONVERT(varbinary(max), {0}.[Id]))) + CONVERT(varbinary(max), {0}.[Id]))";

        Assert.Contains("ISNULL(o.changed_utc, tc.commit_time) AS [__time]", read);
        Assert.Contains($"LEFT JOIN {SyncSql.ChangeTimeTable} AS o ON o.table_id = OBJECT_ID(N'[dbo].[Orders]') AND o.context = ct.SYS_CHANGE_CONTEXT", read);
        Assert.Contains($"o.key_hash = {string.Format(CultureInfo.InvariantCulture, hash, "ct")}", read);
        Assert.Contains($"SELECT @table, {string.Format(CultureInfo.InvariantCulture, hash, "s")}, @context, s.[__time]", note);
    }

    [Fact]
    public void Inserts_put_the_identity_counter_back_when_asked()
    {
        var plan = Plan(Orders, index: 2);
        var update = SyncSql.ApplyUpdates(plan, plan.StagingTable('D'), plan.DestinationName);
        Assert.Contains("UPDATE d SET d.[Customer] = s.[Customer], d.[Amount] = s.[Amount], d.[Place] = CAST(s.[Place] AS geography)", update);
        var plain = SyncSql.ApplyInserts(plan, plan.StagingTable('D'), plan.DestinationName, destinationHasIdentity: true, keepIdentityCounter: false);
        Assert.Contains("FROM #sr_d_2 AS s", plain);
        Assert.Contains("SET IDENTITY_INSERT [dbo].[Orders] ON;", plain);
        Assert.DoesNotContain("CHECKIDENT", plain);

        var kept = SyncSql.ApplyInserts(plan, plan.StagingTable('U'), plan.SourceName, destinationHasIdentity: true, keepIdentityCounter: true);
        Assert.Contains("WITH (TABLOCKX, HOLDLOCK)", kept);
        Assert.Contains("DBCC CHECKIDENT (N'[dbo].[Orders]', RESEED, @identity)", kept);

        var keysOnly = Plan(new SyncTableSchema { Schema = "dbo", Name = "Tags", Columns = [Column("Tag", "int", 1)] });
        var insertOnly = SyncSql.ApplyInserts(keysOnly, "#s", keysOnly.DestinationName, destinationHasIdentity: false, keepIdentityCounter: false);
        Assert.Null(SyncSql.ApplyUpdates(keysOnly, "#s", keysOnly.DestinationName));
        Assert.DoesNotContain("IDENTITY_INSERT", insertOnly);
    }

    [Fact]
    public void Version_checks_read_each_tables_retention_and_tracking_mark()
    {
        var sql = SyncSql.ReadVersions(2);
        Assert.Contains("(VALUES (0, @table0), (1, @table1)) AS v (i, name)", sql);
        Assert.Contains("CHANGE_TRACKING_MIN_VALID_VERSION(n.id) AS min_version", sql);
        Assert.Contains("it.internal_type = 209", sql);
        Assert.Contains("tt.begin_version AS began", sql);
    }

    [Fact]
    public void Staging_tables_carry_keys_with_their_collation()
    {
        var places = new SyncTableSchema
        {
            Schema = "dbo",
            Name = "Places",
            Columns = [Column("Code", "varchar", 1) with { MaxLength = 10, Collation = "Latin1_General_BIN2" }, Column("Node", "hierarchyid", 2) with { IsClrType = true }],
        };

        var sql = SyncSql.CreateStagingTable(Plan(places), "#sr_d_0");
        Assert.Contains("[Code] varchar(10) COLLATE Latin1_General_BIN2 NOT NULL", sql);
        Assert.Contains("[Node] varbinary(892) NOT NULL", sql);
        Assert.Contains("PRIMARY KEY ([Code], [Node])", sql);
    }
}
