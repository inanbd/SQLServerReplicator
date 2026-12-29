using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Tests.Unit;

public class SyncColumnChangeTests
{
    private const int TableId = 500;

    private static SyncColumn Column(string name, int id, string type = "int", int keyOrdinal = 0) =>
        new() { Name = name, ColumnId = id, TypeName = type, KeyOrdinal = keyOrdinal, IsNullable = keyOrdinal == 0 };

    private static SyncColumn Varchar(string name, int id, short length) => Column(name, id, "varchar") with { MaxLength = length, Collation = "Latin1_General_CI_AS" };

    private static SyncTableSchema Table(string name, params SyncColumn[] columns) =>
        new() { Schema = "dbo", Name = name, ObjectId = TableId, Columns = columns };

    private static SyncTablePlan Plan(SyncTableSchema source, ArticleSelection? selection = null, int index = 0) =>
        new() { Source = source, Selection = selection ?? new ArticleSelection(source.Schema, source.Name), Index = index };

    /// <summary>What the engine records once the destination matches <paramref name="source"/>.</summary>
    private static SyncKnownColumns Known(params SyncTableSchema[] sources) =>
        SyncColumnPlanner.Compare(sources.Select(s => Plan(s)).ToList(), sources, null, "Branch").Known;

    private static readonly SyncTableSchema Customers = Table("Customers",
        Column("Id", 1, keyOrdinal: 1), Varchar("Name", 2, 50), Varchar("Fax", 3, 20), Column("Score", 4) with { DefaultDefinition = "((0))" });

    private static SyncColumnComparison Compare(SyncTableSchema source, SyncTableSchema destination, SyncKnownColumns? known, ArticleSelection? selection = null) =>
        SyncColumnPlanner.Compare([Plan(source, selection)], [destination], known, "Branch");

    private static SyncColumnScript Script(SyncColumnComparison comparison, IReadOnlyList<SyncColumnDependent>? dependents = null, SyncObjectCatalog? catalog = null,
        IReadOnlyList<SyncObjectRecord>? records = null, IReadOnlyList<SyncStatistics>? statistics = null) =>
        SyncColumnPlanner.Script(comparison, new SyncColumnDependents { Items = dependents ?? [], Statistics = statistics ?? [] }, catalog ?? new SyncObjectCatalog(), records ?? [], "Branch");

    private static SyncColumnDependent On(SyncColumnDependentKind kind, string column, string name, string table = "Customers", string? owner = null, string ownerType = "") =>
        new(kind, "dbo", table, column, name, "dbo", owner ?? table, ownerType);

    [Fact]
    public void Without_a_record_only_missing_columns_are_added_and_everything_is_recorded()
    {
        var destination = Table("Customers", Column("Id", 1, keyOrdinal: 1), Varchar("Name", 2, 40), Column("Score", 4), Column("Mine", 9));

        var comparison = Compare(Customers, destination, known: null);

        var table = Assert.Single(comparison.Tables);
        var change = Assert.Single(table.Changes);
        Assert.Equal(SyncColumnChangeKind.Add, change.Kind);
        Assert.Equal("Added column Fax to dbo.Customers", change.Description);
        Assert.Equal(["Fax"], table.Fill.Select(c => c.Name));
        Assert.Null(comparison.CopyRequired);
        Assert.Equal(["Id", "Name", "Fax", "Score"], comparison.Known.Find("dbo", "Customers")!.Columns.Keys);
    }

    [Fact]
    public void A_destination_that_matches_what_was_recorded_has_nothing_to_change()
    {
        var comparison = Compare(Customers, Customers, Known(Customers));

        Assert.Empty(comparison.Tables);
        Assert.Equal(Known(Customers).Serialize(), comparison.Known.Serialize());
    }

    [Fact]
    public void Columns_follow_the_source_and_the_destinations_own_columns_are_left_alone()
    {
        var before = Customers;
        var source = Table("Customers",
            Column("Id", 1, keyOrdinal: 1), Varchar("Name", 2, 100), Varchar("FaxNumber", 3, 20), Column("Score", 4, "bigint") with { DefaultDefinition = "((0))" },
            Column("Discount", 6, "decimal") with { Precision = 5, Scale = 2 });
        var destination = before with { Columns = [.. before.Columns, Column("Mine", 9), Column("Region", 5)] };
        var known = Known(before with { Columns = [.. before.Columns, Column("Region", 5)] });

        var comparison = Compare(source, destination, known);

        var changes = Assert.Single(comparison.Tables).Changes;
        Assert.Equal(
            [
                "Dropped column Region from dbo.Customers", "Changed column Name in dbo.Customers (now varchar(100))", "Renamed column Fax to FaxNumber in dbo.Customers",
                "Changed column Score in dbo.Customers (now bigint)", "Added column Discount to dbo.Customers",
            ],
            changes.Select(c => c.Description));
        Assert.DoesNotContain(changes, c => c.Name == "Mine");
        Assert.Equal(["Discount"], comparison.Tables[0].Fill.Select(c => c.Name));
        Assert.Equal(["Id", "Name", "Fax", "Score", "Discount"],
            comparison.Known.Find("dbo", "Customers")!.Columns.OrderBy(c => c.Value.Id).Select(c => c.Key == "FaxNumber" ? "Fax" : c.Key));

        var script = Script(comparison);
        Assert.Equal(
            [
                "ALTER TABLE [dbo].[Customers] DROP COLUMN [Region];",
                "EXEC sys.sp_rename N'[dbo].[Customers].[Fax]', N'FaxNumber', 'COLUMN';",
                "ALTER TABLE [dbo].[Customers] ALTER COLUMN [Name] varchar(100) COLLATE Latin1_General_CI_AS NULL;",
                "ALTER TABLE [dbo].[Customers] ALTER COLUMN [Score] bigint NULL;",
                "ALTER TABLE [dbo].[Customers] ADD [Discount] decimal(5,2) NULL;",
                "ALTER TABLE [dbo].[Customers] ADD DEFAULT ((0)) FOR [Score];",
            ],
            script.Statements);
    }

    [Fact]
    public void Column_ids_only_mean_a_rename_while_the_source_table_is_the_same()
    {
        var source = Customers with { ObjectId = TableId + 1, Columns = [Customers.Columns[0], Customers.Columns[1], Varchar("FaxNumber", 3, 20), Customers.Columns[3]] };

        var changes = Assert.Single(Compare(source, Customers, Known(Customers)).Tables).Changes;

        Assert.Equal(["Dropped column Fax from dbo.Customers", "Added column FaxNumber to dbo.Customers"], changes.Select(c => c.Description));
    }

    [Fact]
    public void Columns_outside_a_column_filter_are_not_added()
    {
        var source = Customers with { Columns = [.. Customers.Columns, Column("Secret", 7)] };
        var selection = new ArticleSelection("dbo", "Customers") { Columns = ["Id", "Name", "Fax", "Score"] };

        var comparison = Compare(source, Customers, Known(Customers), selection);

        Assert.Empty(comparison.Tables);
    }

    [Fact]
    public void A_column_taken_out_of_the_column_filter_is_dropped()
    {
        var selection = new ArticleSelection("dbo", "Customers") { Columns = ["Id", "Name", "Score"] };

        var change = Assert.Single(Assert.Single(Compare(Customers, Customers, Known(Customers), selection).Tables).Changes);

        Assert.Equal("Dropped column Fax from dbo.Customers", change.Description);
    }

    [Fact]
    public void A_new_key_or_identity_still_needs_a_copy()
    {
        var newKey = Customers with { Columns = [Customers.Columns[0] with { KeyOrdinal = 0, IsNullable = false }, Customers.Columns[1] with { KeyOrdinal = 1, IsNullable = false }, .. Customers.Columns.Skip(2)] };
        Assert.Contains("primary key of dbo.Customers changed", Compare(newKey, Customers, Known(Customers)).CopyRequired);

        var identity = Customers with { Columns = [.. Customers.Columns, Column("Seq", 8) with { IsIdentity = true, IsNullable = false }] };
        Assert.Contains("new identity column Seq", Compare(identity, Customers, Known(Customers)).CopyRequired);

        var keyType = Customers with { Columns = [Column("Id", 1, "bigint", keyOrdinal: 1), .. Customers.Columns.Skip(1)] };
        Assert.Contains("Key column Id", Compare(keyType, Customers, Known(Customers)).CopyRequired);
    }

    [Fact]
    public void A_renamed_key_column_is_renamed()
    {
        var source = Customers with { Columns = [Column("CustomerId", 1, keyOrdinal: 1), .. Customers.Columns.Skip(1)] };

        var comparison = Compare(source, Customers, Known(Customers));

        Assert.Null(comparison.CopyRequired);
        Assert.Equal(SyncColumnChangeKind.Rename, Assert.Single(Assert.Single(comparison.Tables).Changes).Kind);
    }

    [Fact]
    public void Not_null_columns_without_a_plain_default_are_added_allowing_nulls_until_filled_in()
    {
        var source = Customers with
        {
            Columns =
            [
                .. Customers.Columns,
                Column("Tier", 7, "tinyint") with { IsNullable = false },
                Column("Token", 8, "uniqueidentifier") with { IsNullable = false, DefaultDefinition = "(newid())" },
                Column("Number", 9) with { IsNullable = false, DefaultDefinition = "(NEXT VALUE FOR [dbo].[Numbers])" },
            ],
        };

        var comparison = Compare(source, Customers, Known(Customers));
        var script = Script(comparison);

        Assert.Contains("ALTER TABLE [dbo].[Customers] ADD [Tier] tinyint NULL;", script.Statements);
        Assert.Contains("ALTER TABLE [dbo].[Customers] ADD [Token] uniqueidentifier NOT NULL DEFAULT (newid());", script.Statements);
        Assert.Contains("ALTER TABLE [dbo].[Customers] ADD [Number] int NULL;", script.Statements);
        var table = Assert.Single(comparison.Tables);
        Assert.Equal(["Tier", "Number"], table.MakeNotNull.Select(c => c.Name));
        Assert.Equal(["Tier", "Token", "Number"], table.Fill.Select(c => c.Name));
        Assert.Equal(
            "IF NOT EXISTS (SELECT 1 FROM [dbo].[Customers] WHERE [Tier] IS NULL)\n    ALTER TABLE [dbo].[Customers] ALTER COLUMN [Tier] tinyint NOT NULL;",
            SyncColumnPlanner.MakeNotNull(table.TableName, table.MakeNotNull[0]));
    }

    [Fact]
    public void A_column_made_not_null_keeps_allowing_nulls_where_rows_have_none()
    {
        var source = Customers with { Columns = [Customers.Columns[0], Customers.Columns[1] with { IsNullable = false }, .. Customers.Columns.Skip(2)] };

        var statement = Assert.Single(Script(Compare(source, Customers, Known(Customers))).Statements);

        Assert.Equal(
            "IF EXISTS (SELECT 1 FROM [dbo].[Customers] WHERE [Name] IS NULL)\n    ALTER TABLE [dbo].[Customers] ALTER COLUMN [Name] varchar(50) COLLATE Latin1_General_CI_AS NULL;\n" +
            "ELSE\n    ALTER TABLE [dbo].[Customers] ALTER COLUMN [Name] varchar(50) COLLATE Latin1_General_CI_AS NOT NULL;",
            statement);
    }

    [Fact]
    public void What_uses_an_altered_column_is_dropped_first_and_made_again_afterwards()
    {
        var source = Customers with { Columns = [Customers.Columns[0], Varchar("Name", 2, 100), .. Customers.Columns.Skip(2)] };
        var dependents = new[]
        {
            On(SyncColumnDependentKind.Index, "Name", "IX_Name"),
            On(SyncColumnDependentKind.Index, "Fax", "IX_Name"),
            On(SyncColumnDependentKind.Statistics, "Name", "ST_Name"),
            On(SyncColumnDependentKind.CheckConstraint, "Name", "CK_Name"),
            On(SyncColumnDependentKind.Default, "Name", "DF_Name"),
            On(SyncColumnDependentKind.ForeignKey, "Name", "FK_Orders_Name", owner: "Orders"),
            On(SyncColumnDependentKind.ComputedColumn, "Name", "Initial"),
            On(SyncColumnDependentKind.Index, "Initial", "IX_Initial"),
            On(SyncColumnDependentKind.Index, "Fax", "IX_Fax"),
        };
        var catalog = new SyncObjectCatalog
        {
            Indexes =
            [
                new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Name", Keys = [new("Name")], Included = ["Fax"] },
                new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Initial", Keys = [new("Initial")] },
            ],
            CheckConstraints = [new SyncCheckConstraint { TableSchema = "dbo", TableName = "Customers", Name = "CK_Name", Definition = "([Name]<>'')" }],
            ForeignKeys =
            [
                new SyncForeignKey
                {
                    TableSchema = "dbo", TableName = "Orders", Name = "FK_Orders_Name", Columns = ["CustomerName"],
                    ReferencedSchema = "dbo", ReferencedTable = "Customers", ReferencedColumns = ["Name"],
                },
            ],
        };
        var statistics = new[] { new SyncStatistics("dbo", "Customers", "ST_Name", ["Name"], null, NoRecompute: true) };
        var destination = Customers with { Columns = [.. Customers.Columns, Column("Initial", 9) with { IsComputed = true, ComputedDefinition = "(left([Name],(1)))" }] };

        var script = Script(Compare(source, destination, Known(Customers)), dependents, catalog, statistics: statistics);

        Assert.Equal(
            [
                "ALTER TABLE [dbo].[Orders] DROP CONSTRAINT [FK_Orders_Name];",
                "DROP STATISTICS [dbo].[Customers].[ST_Name];",
                "DROP INDEX [IX_Name] ON [dbo].[Customers];",
                "DROP INDEX [IX_Initial] ON [dbo].[Customers];",
                "ALTER TABLE [dbo].[Customers] DROP CONSTRAINT [CK_Name];",
                "ALTER TABLE [dbo].[Customers] DROP COLUMN [Initial];",
                "ALTER TABLE [dbo].[Customers] DROP CONSTRAINT [DF_Name];",
                "ALTER TABLE [dbo].[Customers] ALTER COLUMN [Name] varchar(100) COLLATE Latin1_General_CI_AS NULL;",
                "ALTER TABLE [dbo].[Customers] ADD [Initial] AS (left([Name],(1)));",
                "ALTER TABLE [dbo].[Customers] WITH CHECK ADD CONSTRAINT [CK_Name] CHECK ([Name]<>'');",
                "CREATE NONCLUSTERED INDEX [IX_Name] ON [dbo].[Customers] ([Name] ASC) INCLUDE ([Fax]);",
                "CREATE NONCLUSTERED INDEX [IX_Initial] ON [dbo].[Customers] ([Initial] ASC);",
                "CREATE STATISTICS [ST_Name] ON [dbo].[Customers] ([Name]) WITH NORECOMPUTE;",
                "ALTER TABLE [dbo].[Orders] WITH CHECK ADD CONSTRAINT [FK_Orders_Name] FOREIGN KEY ([CustomerName]) REFERENCES [dbo].[Customers] ([Name]) ON DELETE NO ACTION ON UPDATE NO ACTION;",
            ],
            script.Statements);
        Assert.False(script.ObjectsDropped);
    }

    [Fact]
    public void A_rename_only_remakes_what_names_the_column_in_its_definition()
    {
        var source = Customers with { Columns = [Customers.Columns[0], Varchar("FullName", 2, 50), .. Customers.Columns.Skip(2)] };
        var dependents = new[]
        {
            On(SyncColumnDependentKind.Index, "Name", "IX_Name"),
            On(SyncColumnDependentKind.Default, "Name", "DF_Name"),
            On(SyncColumnDependentKind.CheckConstraint, "Name", "CK_Name"),
            On(SyncColumnDependentKind.Index, "Fax", "IX_Fax_Named"),
            On(SyncColumnDependentKind.IndexFilter, "Name", "IX_Fax_Named"),
        };
        var catalog = new SyncObjectCatalog
        {
            Indexes =
            [
                new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Name", Keys = [new("Name")] },
                new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Fax_Named", Keys = [new("Fax")], Filter = "([Name] IS NOT NULL)" },
            ],
            CheckConstraints = [new SyncCheckConstraint { TableSchema = "dbo", TableName = "Customers", Name = "CK_Name", Definition = "([Name]<>'')" }],
        };

        var script = Script(Compare(source, Customers, Known(Customers)), dependents, catalog);

        Assert.Equal(
            [
                "DROP INDEX [IX_Fax_Named] ON [dbo].[Customers];",
                "ALTER TABLE [dbo].[Customers] DROP CONSTRAINT [CK_Name];",
                "EXEC sys.sp_rename N'[dbo].[Customers].[Name]', N'FullName', 'COLUMN';",
                "ALTER TABLE [dbo].[Customers] WITH CHECK ADD CONSTRAINT [CK_Name] CHECK ([FullName]<>'');",
                "CREATE NONCLUSTERED INDEX [IX_Fax_Named] ON [dbo].[Customers] ([Fax] ASC) WHERE ([FullName] IS NOT NULL);",
            ],
            script.Statements);
    }

    [Fact]
    public void What_used_a_dropped_column_is_dropped_with_it_and_reported()
    {
        var source = Customers with { Columns = [.. Customers.Columns.Take(2), Customers.Columns[3]] };
        var dependents = new[]
        {
            On(SyncColumnDependentKind.Index, "Fax", "IX_Mine"),
            On(SyncColumnDependentKind.Index, "Name", "IX_Mine"),
        };
        var catalog = new SyncObjectCatalog { Indexes = [new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Mine", Keys = [new("Name"), new("Fax")] }] };

        var script = Script(Compare(source, Customers, Known(Customers)), dependents, catalog);

        Assert.Equal(["DROP INDEX [IX_Mine] ON [dbo].[Customers];", "ALTER TABLE [dbo].[Customers] DROP COLUMN [Fax];"], script.Statements);
        Assert.Equal(["Dropped column Fax from dbo.Customers", "Dropped index IX_Mine on dbo.Customers, which used column Fax"], script.Changes);
    }

    [Fact]
    public void Schema_bound_views_the_agent_copied_are_dropped_for_the_objects_pass_and_anyone_elses_stop_the_change()
    {
        var source = Customers with { Columns = [Customers.Columns[0], Varchar("Name", 2, 100), .. Customers.Columns.Skip(2)] };
        var view = On(SyncColumnDependentKind.Module, "Name", "Names", owner: "Names", ownerType: "V");
        var comparison = Compare(source, Customers, Known(Customers));

        var ours = Script(comparison, [view], records: [new SyncObjectRecord(SyncObjectKind.View, "dbo", "Names")]);
        Assert.Equal("DROP VIEW [dbo].[Names];", ours.Statements[0]);
        Assert.True(ours.ObjectsDropped);

        var theirs = Script(comparison, [view]);
        Assert.Empty(theirs.Statements);
        Assert.Contains("dbo.Names in Branch is a schema-bound view that uses column Name of dbo.Customers", theirs.Problem);
    }

    [Fact]
    public void Indexes_the_engine_cant_make_again_stop_the_change()
    {
        var source = Customers with { Columns = [Customers.Columns[0], Varchar("Name", 2, 100), .. Customers.Columns.Skip(2)] };
        var catalog = new SyncObjectCatalog { Indexes = [new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "XML_Name", Type = SyncIndexType.Other }] };

        var script = Script(Compare(source, Customers, Known(Customers)), [On(SyncColumnDependentKind.Index, "Name", "XML_Name")], catalog);

        Assert.Contains("Index XML_Name on dbo.Customers in Branch uses column Name", script.Problem);
    }

    [Fact]
    public void Computed_columns_are_made_again_when_their_definition_changes()
    {
        var total = Column("Total", 5) with { IsComputed = true, ComputedDefinition = "([Score]*(2))" };
        var before = Customers with { Columns = [.. Customers.Columns, total] };
        var source = Customers with { Columns = [.. Customers.Columns, total with { ComputedDefinition = "([Score]*(3))", IsPersisted = true }] };

        var comparison = Compare(source, before, Known(before));
        var script = Script(comparison, [On(SyncColumnDependentKind.Index, "Total", "IX_Total")],
            new SyncObjectCatalog { Indexes = [new SyncIndex { TableSchema = "dbo", TableName = "Customers", Name = "IX_Total", Keys = [new("Total")] }] });

        Assert.Equal(
            [
                "DROP INDEX [IX_Total] ON [dbo].[Customers];",
                "ALTER TABLE [dbo].[Customers] DROP COLUMN [Total];",
                "ALTER TABLE [dbo].[Customers] ADD [Total] AS ([Score]*(3)) PERSISTED;",
                "CREATE NONCLUSTERED INDEX [IX_Total] ON [dbo].[Customers] ([Total] ASC);",
            ],
            script.Statements);
        Assert.Empty(Assert.Single(comparison.Tables).Fill);
    }

    [Fact]
    public void A_changed_default_is_replaced()
    {
        var source = Customers with { Columns = [.. Customers.Columns.Take(3), Customers.Columns[3] with { DefaultDefinition = "((10))" }] };

        var script = Script(Compare(source, Customers, Known(Customers)), [On(SyncColumnDependentKind.Default, "Score", "DF__Customers__Score")]);

        Assert.Equal(["ALTER TABLE [dbo].[Customers] DROP CONSTRAINT [DF__Customers__Score];", "ALTER TABLE [dbo].[Customers] ADD DEFAULT ((10)) FOR [Score];"], script.Statements);
        Assert.Equal(["Changed the default of column Score in dbo.Customers to ((10))"], script.Changes);
    }

    [Fact]
    public void A_column_the_destination_has_but_the_engine_didnt_know_about_is_filled_in()
    {
        var source = Customers with { Columns = [.. Customers.Columns, Column("Tier", 7)] };
        var destination = Customers with { Columns = [.. Customers.Columns, Column("Tier", 12)] };

        var table = Assert.Single(Compare(source, destination, Known(Customers)).Tables);

        Assert.False(table.ChangesTable);
        Assert.Equal("Filled in column Tier of dbo.Customers from the source", Assert.Single(table.Changes).Description);
        Assert.Equal(["Tier"], table.Fill.Select(c => c.Name));
    }

    [Fact]
    public void The_record_reads_back_and_an_unreadable_one_counts_as_none()
    {
        var known = Known(Customers);

        var read = SyncKnownColumns.Parse(known.Serialize());

        Assert.NotNull(read);
        Assert.Equal(known.Serialize(), read.Serialize());
        Assert.Equal(TableId, read.Find("DBO", "customers")!.ObjectId);
        Assert.Equal(3, read.Find("dbo", "Customers")!.Columns["fax"].Id);
        Assert.Null(SyncKnownColumns.Parse("not json"));
        Assert.Null(SyncKnownColumns.Parse(null));
        Assert.NotEqual(SyncKnownColumns.Shape(Customers.Columns[1]), SyncKnownColumns.Shape(Varchar("Name", 2, 100)));
        Assert.Equal(SyncKnownColumns.Shape(Customers.Columns[1]), SyncKnownColumns.Shape(Customers.Columns[1] with { Name = "Other", ColumnId = 7 }));
    }

    [Fact]
    public void Filling_in_reads_the_keys_and_columns_and_writes_them_without_echoing()
    {
        var plan = Plan(Customers, new ArticleSelection("dbo", "Customers") { RowFilter = "Score > 0" }, index: 2);
        var columns = new[] { Customers.Columns[2] };

        Assert.Equal("SELECT [Id], [Fax]\nFROM [dbo].[Customers]\nWHERE (Score > 0);", SyncSql.FillQuery(plan, columns));
        Assert.Equal("#sr_f_2", plan.FillTable);
        Assert.Contains("[Fax] varchar(20) COLLATE Latin1_General_CI_AS NULL", SyncSql.CreateFillTable(plan, columns, plan.FillTable));
        Assert.Equal(
            "WITH CHANGE_TRACKING_CONTEXT (@context)\nUPDATE t SET t.[Fax] = s.[Fax]\nFROM [dbo].[Customers] AS t\nJOIN #sr_f_2 AS s ON t.[Id] = s.[Id];\nDROP TABLE #sr_f_2;",
            SyncSql.ApplyFill(plan, columns, plan.FillTable).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void The_state_table_gets_the_column_record()
    {
        Assert.Contains("source_columns nvarchar(max) NULL", SyncSql.CreateStateTable);
        Assert.Contains("COL_LENGTH(N'[replicator].[sync_state]', N'source_columns') IS NULL", SyncSql.AddColumnRecord);
        Assert.Contains("SET source_columns = @columns", SyncSql.WriteColumnRecord);
    }
}
