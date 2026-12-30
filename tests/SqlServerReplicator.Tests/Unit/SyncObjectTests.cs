using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

public class SyncObjectTests
{
    private static SyncColumn Column(string name, string type, int keyOrdinal = 0) => new() { Name = name, TypeName = type, KeyOrdinal = keyOrdinal, IsNullable = keyOrdinal == 0 };

    private static readonly SyncTableSchema Customers = new()
    {
        Schema = "dbo",
        Name = "Customers",
        Columns = [Column("Id", "int", 1), Column("Name", "nvarchar") with { MaxLength = 200 }],
    };

    private static readonly SyncTableSchema Orders = new()
    {
        Schema = "dbo",
        Name = "Orders",
        Columns = [Column("Id", "int", 1), Column("CustomerId", "int"), Column("Amount", "decimal") with { Precision = 10, Scale = 2 }, Column("Note", "nvarchar") with { MaxLength = 100 }],
    };

    private static SyncTablePlan Plan(SyncTableSchema schema, ArticleSelection? selection = null, int index = 0) =>
        new() { Source = schema, Selection = selection ?? new ArticleSelection(schema.Schema, schema.Name), Index = index };

    private static readonly IReadOnlyList<SyncTablePlan> Tables = [Plan(Customers), Plan(Orders, index: 1)];

    private static SyncModule Module(SyncObjectKind kind, string name, string definition, string typeCode = "") => new()
    {
        Kind = kind,
        Schema = "dbo",
        Name = name,
        TypeCode = typeCode.Length > 0 ? typeCode : kind switch
        {
            SyncObjectKind.Procedure => "P",
            SyncObjectKind.Function => "FN",
            SyncObjectKind.View => "V",
            _ => "TR",
        },
        Definition = definition,
    };

    private static SyncModule Trigger(string name, string definition, bool insteadOf = false) =>
        Module(SyncObjectKind.Trigger, name, definition) with { ParentSchema = "dbo", ParentName = "Orders", IsInsteadOf = insteadOf };

    private static readonly SyncModule Total = Module(SyncObjectKind.Function, "Total",
        "CREATE FUNCTION dbo.Total(@id int) RETURNS decimal(10,2) WITH SCHEMABINDING AS BEGIN RETURN (SELECT SUM(Amount) FROM dbo.Orders WHERE CustomerId = @id); END") with { IsSchemaBound = true };

    private static readonly SyncModule BigCustomers = Module(SyncObjectKind.View, "BigCustomers",
        "CREATE VIEW dbo.BigCustomers WITH SCHEMABINDING AS SELECT c.Id, dbo.Total(c.Id) AS Total FROM dbo.Customers AS c") with { IsSchemaBound = true };

    private static readonly SyncModule Report = Module(SyncObjectKind.Procedure, "Report",
        "-- Lists the best customers.\nCREATE PROCEDURE dbo.Report AS SELECT * FROM dbo.BigCustomers;");

    private static readonly SyncDependency[] Uses =
    [
        new("dbo", "Report", "dbo", "BigCustomers", "V"),
        new("dbo", "BigCustomers", "dbo", "Total", "FN"),
        new("dbo", "BigCustomers", "dbo", "Customers", "U"),
        new("dbo", "Total", "dbo", "Orders", "U"),
    ];

    private static SyncObjectPlan PlanObjects(
        SyncObjectCatalog source, SyncObjectCatalog? destination = null, IReadOnlyList<SyncObjectRecord>? records = null,
        SyncObjectOptions? options = null, bool twoWay = false, IReadOnlyList<SyncTablePlan>? tables = null,
        bool alreadyInSync = false, IReadOnlyList<SyncObjectRecord>? others = null) =>
        SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = options ?? SyncObjectOptions.Everything,
            TwoWay = twoWay,
            Tables = tables ?? Tables,
            Source = source,
            Destination = destination ?? new SyncObjectCatalog(),
            Records = records ?? [],
            OtherRecords = others ?? [],
            AlreadyInSync = alreadyInSync,
        });

    private static SyncObjectRecord Record(SyncModule module) => new(module.Kind, module.Schema, module.Name);

    // ---------------------------------------------------------------- T-SQL of modules

    [Fact]
    public void Module_text_is_kept_and_only_the_header_changes()
    {
        Assert.Equal("-- Lists the best customers.\nALTER PROCEDURE dbo.Report AS SELECT * FROM dbo.BigCustomers;", SyncModuleScript.Build(Report, alter: true));
        Assert.Equal(Report.Definition, SyncModuleScript.Build(Report, alter: false));

        var createOrAlter = Report with { Definition = "/* v2 */ CREATE OR ALTER PROCEDURE dbo.Report AS SELECT 1;" };
        Assert.Equal("/* v2 */ CREATE PROCEDURE dbo.Report AS SELECT 1;", SyncModuleScript.Build(createOrAlter, alter: false));
        Assert.Equal("/* v2 */ ALTER PROCEDURE dbo.Report AS SELECT 1;", SyncModuleScript.Build(createOrAlter, alter: true));

        // A copy made from CREATE OR ALTER compares equal to its source.
        Assert.Equal(SyncModuleScript.Build(createOrAlter, alter: false), SyncModuleScript.Normalize(createOrAlter.Definition, quotedIdentifier: true));
    }

    [Fact]
    public void Text_the_parser_cant_read_still_gets_its_header_changed()
    {
        // Not valid T-SQL (the parser fails), but it starts with CREATE after nested comments.
        var odd = Report with { Definition = "/* outer /* inner */ still a comment */\n-- note\nCREATE PROCEDURE dbo.Report AS SELECT FROM WHERE;" };
        Assert.Equal("/* outer /* inner */ still a comment */\n-- note\nALTER PROCEDURE dbo.Report AS SELECT FROM WHERE;", SyncModuleScript.Build(odd, alter: true));

        Assert.Throws<SyncObjectException>(() => SyncModuleScript.Build(Report with { Definition = "SELECT 1;" }, alter: false));
        Assert.Throws<SyncObjectException>(() => SyncModuleScript.Build(Report with { Definition = null }, alter: false));
    }

    [Fact]
    public void Triggers_move_to_the_destination_table_and_can_skip_the_sync_engines_changes()
    {
        var trigger = Trigger("Orders_Audit", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS\nBEGIN\n    SET NOCOUNT ON;\nEND");

        // Same table: the text is kept.
        Assert.Equal(trigger.Definition, SyncModuleScript.Build(trigger, alter: false, "dbo", "Orders"));

        var moved = SyncModuleScript.Build(trigger, alter: true, "sales", "Orders2", guard: true);
        Assert.StartsWith("ALTER TRIGGER [sales].[Orders_Audit] ON [sales].[Orders2] AFTER INSERT AS\n", moved);
        var guard = moved.IndexOf(SyncObjectSql.TriggerGuard, StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < moved.IndexOf("BEGIN", StringComparison.Ordinal), moved);
        Assert.Contains("SESSION_CONTEXT(N'SqlServerReplicator.Sync')", SyncObjectSql.TriggerGuard);
        Assert.Contains("SqlServerReplicator.Sync", SyncObjectSql.SetSessionContext);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.GetOrders AS SELECT 1;", "CREATE PROCEDURE [dbo].[FetchOrders] AS SELECT 1;")] // sp_rename leaves the old name in the text.
    [InlineData("CREATE PROC GetOrders AS SELECT 1;", "CREATE PROC [dbo].[FetchOrders] AS SELECT 1;")]
    [InlineData("CREATE OR ALTER /* a */ PROCEDURE [dbo] -- b\n . \"Get\"\"Orders\" AS SELECT 1;", "CREATE /* a */ PROCEDURE [dbo].[FetchOrders] AS SELECT 1;")]
    [InlineData("CREATE PROCEDURE dbo.GetOrders AS SELECT FROM WHERE;", "CREATE PROCEDURE [dbo].[FetchOrders] AS SELECT FROM WHERE;")] // The parser can't read it.
    [InlineData("CREATE PROCEDURE old.FetchOrders AS SELECT 1;", "CREATE PROCEDURE [dbo].[FetchOrders] AS SELECT 1;")] // ALTER SCHEMA TRANSFER does too.
    [InlineData("CREATE PROCEDURE dbo.FetchOrders AS SELECT 1;", null)]
    [InlineData("CREATE PROCEDURE FetchOrders AS SELECT 1;", null)]
    [InlineData("CREATE PROCEDURE DBO.[fetchorders] AS SELECT 1;", null)] // ALTER PROCEDURE with other capitals.
    public void Renamed_and_moved_modules_get_their_current_name(string definition, string? expected)
    {
        var module = Module(SyncObjectKind.Procedure, "FetchOrders", definition);
        Assert.Equal(expected ?? definition, SyncModuleScript.Build(module, alter: false));
        Assert.Equal((expected ?? definition).Replace("CREATE", "ALTER", StringComparison.Ordinal), SyncModuleScript.Build(module, alter: true));
    }

    [Fact]
    public void Every_kind_of_module_gets_its_current_name()
    {
        var function = Module(SyncObjectKind.Function, "New]Name", "CREATE FUNCTION dbo.Old(@a int) RETURNS int AS BEGIN RETURN dbo.Old(@a); END");
        Assert.Equal("CREATE FUNCTION [dbo].[New]]Name](@a int) RETURNS int AS BEGIN RETURN dbo.Old(@a); END", SyncModuleScript.Build(function, alter: false));

        // Made without a schema by someone whose default schema is sales: at the destination it would end up in dbo.
        var view = Module(SyncObjectKind.View, "Totals", "CREATE VIEW Totals AS SELECT 1 AS A") with { Schema = "sales" };
        Assert.Equal("CREATE VIEW [sales].[Totals] AS SELECT 1 AS A", SyncModuleScript.Build(view, alter: false));

        // A renamed trigger, and one whose table's schema isn't written.
        var trigger = Trigger("Orders_Log", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;");
        Assert.Equal("ALTER TRIGGER [dbo].[Orders_Log] ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;", SyncModuleScript.Build(trigger, alter: true, "dbo", "Orders"));
        var bare = Trigger("Orders_Audit", "CREATE TRIGGER Orders_Audit ON Orders AFTER INSERT AS SET NOCOUNT ON;") with { Schema = "sales", ParentSchema = "sales" };
        Assert.Equal("CREATE TRIGGER [sales].[Orders_Audit] ON [sales].[Orders] AFTER INSERT AS SET NOCOUNT ON;", SyncModuleScript.Build(bare, alter: false, "sales", "Orders"));
        Assert.Equal("CREATE TRIGGER Orders_Audit ON Orders AFTER INSERT AS SET NOCOUNT ON;",
            SyncModuleScript.Build(bare with { Schema = "dbo", ParentSchema = "dbo" }, alter: false, "dbo", "Orders"));
    }

    // ---------------------------------------------------------------- Planning

    [Fact]
    public void New_objects_are_made_in_the_order_they_need()
    {
        var source = new SyncObjectCatalog
        {
            Modules = [Report, BigCustomers, Total],
            Sequences = [new SyncSequence { Schema = "sales", Name = "Numbers", TypeName = "int", Minimum = 1, Maximum = int.MaxValue, StartValue = 1, CurrentValue = 41 }],
            Dependencies = Uses,
        };

        var plan = PlanObjects(source);
        Assert.Equal(["sequence sales.Numbers", "function dbo.Total", "view dbo.BigCustomers", "procedure dbo.Report"], plan.Creates.Select(c => c.Description));
        Assert.Equal(["dbo", "sales"], plan.Schemas);
        Assert.Contains("START WITH 42", plan.Creates[0].Statements[0]);
        Assert.Empty(plan.Drops);
        Assert.Equal(4, plan.Wanted);
        Assert.All(plan.Creates, c => Assert.Equal(SyncObjectNote.Keep, c.Note));

        // Made from the same text, the copies need nothing more.
        var destination = source with
        {
            Modules = source.Modules.Select(m => m with { Definition = SyncModuleScript.Build(m, alter: false) }).ToList(),
            Sequences = [source.Sequences[0] with { StartValue = 42, CurrentValue = 42 }],
        };
        var again = PlanObjects(source, destination, records: plan.Creates.Select(c => c.Object).ToList());
        Assert.False(again.HasWork, string.Join(", ", again.Creates.Select(c => c.Description)));
    }

    [Fact]
    public void Only_chosen_objects_are_copied_and_ones_that_cant_be_are_listed()
    {
        var secret = Module(SyncObjectKind.Procedure, "Secret", "") with { Definition = null, IsEncrypted = true };
        var source = new SyncObjectCatalog { Modules = [Report, Total, secret] };

        var chosen = PlanObjects(source, options: new SyncObjectOptions { Included = [new(SyncObjectKind.Procedure, "DBO", "report"), new(SyncObjectKind.Procedure, "dbo", "Secret")] });
        Assert.Equal(["procedure dbo.Report"], chosen.Creates.Select(c => c.Description));
        Assert.Equal("procedure dbo.Secret", Assert.Single(chosen.Skipped).Object);

        var allBut = PlanObjects(source, options: new SyncObjectOptions { IncludeNew = true, Excluded = [new(SyncObjectKind.Procedure, "dbo", "Report")] });
        Assert.Equal(["function dbo.Total"], allBut.Creates.Select(c => c.Description));
    }

    [Fact]
    public void Changed_modules_are_altered_and_a_different_kind_is_replaced_only_when_its_ours()
    {
        var source = new SyncObjectCatalog { Modules = [Report with { Definition = "CREATE PROCEDURE dbo.Report AS SELECT 2;" }] };
        var destination = new SyncObjectCatalog { Modules = [Report] };

        var altered = PlanObjects(source, destination, records: [Record(Report)]);
        var step = Assert.Single(altered.Creates);
        Assert.Equal(["ALTER PROCEDURE dbo.Report AS SELECT 2;"], step.Statements);
        Assert.Empty(altered.Drops);

        // A view at the source, a procedure the destination made itself: left alone.
        var view = Module(SyncObjectKind.View, "Report", "CREATE VIEW dbo.Report AS SELECT 1 AS A");
        var theirs = PlanObjects(new SyncObjectCatalog { Modules = [view] }, destination);
        Assert.False(theirs.HasWork);
        Assert.Contains("has its own procedure", Assert.Single(theirs.Skipped).Reason);

        var ours = PlanObjects(new SyncObjectCatalog { Modules = [view] }, destination, records: [Record(Report)]);
        var drop = Assert.Single(ours.Drops);
        Assert.Equal(SyncObjectNote.Forget, drop.Note);
        Assert.Contains("DROP PROCEDURE", drop.Statements[0]);
        Assert.Equal("view dbo.Report", Assert.Single(ours.Creates).Description);

        // The agent made the view, somebody dropped it there and made a procedure with its name: that's theirs.
        var replaced = PlanObjects(new SyncObjectCatalog { Modules = [view] }, destination, records: [Record(view)]);
        Assert.Empty(replaced.Drops);
        Assert.Empty(replaced.Creates);
        Assert.Contains("has its own procedure", Assert.Single(replaced.Skipped).Reason);
    }

    [Fact]
    public void Renamed_modules_are_made_and_altered_under_their_current_name()
    {
        // GetOrders was renamed to GetOrders_old, and GetOrders_new to GetOrders: the usual way to swap a new version in.
        var before = Module(SyncObjectKind.Procedure, "GetOrders", "CREATE PROCEDURE dbo.GetOrders AS SELECT 'old' AS V;");
        var source = new SyncObjectCatalog
        {
            Modules =
            [
                before with { Name = "GetOrders_old" },
                Module(SyncObjectKind.Procedure, "GetOrders", "CREATE PROCEDURE dbo.GetOrders_new AS SELECT 'new' AS V;"),
            ],
        };

        var plan = PlanObjects(source, new SyncObjectCatalog { Modules = [before] }, records: [Record(before)]);
        Assert.Empty(plan.Drops);
        Assert.Equal(
            ["CREATE PROCEDURE [dbo].[GetOrders_old] AS SELECT 'old' AS V;", "ALTER PROCEDURE [dbo].[GetOrders] AS SELECT 'new' AS V;"],
            plan.Creates.Select(c => Assert.Single(c.Statements)));

        // Made that way, the copies need nothing more.
        var copies = plan.Creates.Select(c => Module(SyncObjectKind.Procedure, c.Object.Name, c.Statements[0].Replace("ALTER", "CREATE", StringComparison.Ordinal))).ToList();
        Assert.False(PlanObjects(source, new SyncObjectCatalog { Modules = copies }, records: copies.Select(Record).ToList()).HasWork);
    }

    [Fact]
    public void Copies_whose_source_cant_be_read_any_more_stay()
    {
        var secret = Module(SyncObjectKind.Procedure, "Secret", "CREATE PROCEDURE dbo.Secret AS SELECT 1;");
        var view = Module(SyncObjectKind.View, "Lines", "CREATE VIEW dbo.Lines WITH SCHEMABINDING AS SELECT Id FROM dbo.Orders") with { IsSchemaBound = true };
        var audit = Trigger("Orders_Audit", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;") with { IsDisabled = true };
        var onView = new SyncIndex { TableSchema = "dbo", TableName = "Lines", Name = "IX_Lines", Type = SyncIndexType.Clustered, IsUnique = true, Keys = [new("Id")] };
        var index = new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Amount", Keys = [new("Amount")] };
        var check = new SyncCheckConstraint { TableSchema = "dbo", TableName = "Orders", Name = "CK_Amount", Definition = "([Amount]>(0))" };
        var type = new SyncUserType { Schema = "dbo", Name = "Shape", BaseType = "varchar(20)" };
        var destination = new SyncObjectCatalog { Modules = [secret, view, audit, Report], Indexes = [index, onView], CheckConstraints = [check], Types = [type] };
        List<SyncObjectRecord> records =
        [
            Record(secret), Record(view), Record(Report),
            new(SyncObjectKind.Trigger, "dbo", "Orders_Audit", "dbo.Orders"),
            new(SyncObjectKind.Index, "dbo", "IX_Amount", "dbo.Orders"),
            new(SyncObjectKind.Index, "dbo", "IX_Lines", "dbo.Lines"),
            new(SyncObjectKind.CheckConstraint, "dbo", "CK_Amount", "dbo.Orders"),
            new(SyncObjectKind.Type, "dbo", "Shape"),
        ];
        var source = new SyncObjectCatalog
        {
            Modules = [secret with { Definition = null, IsEncrypted = true }, view with { Definition = null, IsEncrypted = true }, audit with { Definition = null, IsEncrypted = true }],
            Indexes = [index with { IsDisabled = true }, onView],
            CheckConstraints = [check with { Definition = "" }],
            Types = [type with { IsClr = true }],
        };

        // Only the procedure the source dropped goes.
        var plan = PlanObjects(source, destination, records);
        Assert.Equal("procedure dbo.Report", Assert.Single(plan.Drops).Description);
        Assert.Empty(plan.Creates);
        Assert.Empty(plan.Stale);
        Assert.Equal(0, plan.Wanted);
        Assert.Equal(6, plan.Skipped.Count);
        Assert.All(plan.Skipped, s => Assert.EndsWith("The copy at the destination stays as it is.", s.Reason));

        // Without a copy there's nothing to say about it, and notes about copies that are gone go too.
        var gone = PlanObjects(source, new SyncObjectCatalog(), records);
        Assert.Empty(gone.Drops);
        Assert.Equal(records.Count, gone.Stale.Count);
        Assert.All(gone.Skipped, s => Assert.DoesNotContain("The copy", s.Reason));

        // A function under the encrypted view can't be changed: the view couldn't be made again.
        var tax = Module(SyncObjectKind.Function, "Tax", "CREATE FUNCTION dbo.Tax() RETURNS int WITH SCHEMABINDING AS BEGIN RETURN 1; END") with { IsSchemaBound = true };
        SyncDependency[] uses = [new("dbo", "Lines", "dbo", "Tax", "FN")];
        var stuck = PlanObjects(
            new SyncObjectCatalog { Modules = [source.Modules[1], tax with { Definition = tax.Definition!.Replace("RETURN 1", "RETURN 2", StringComparison.Ordinal) }], Dependencies = uses },
            new SyncObjectCatalog { Modules = [view, tax], Dependencies = uses }, records: [Record(view), Record(tax)]);
        Assert.False(stuck.HasWork);
        Assert.Contains("view dbo.Lines depends on it and can't be made again", stuck.Skipped.Single(s => s.Object == "function dbo.Tax").Reason);
    }

    /// <summary>One object of every kind, as a destination could have them itself.</summary>
    private static SyncObjectCatalog OneOfEach(string text, string column, string type, string synonym) => new()
    {
        Modules =
        [
            Module(SyncObjectKind.Procedure, "Report", $"CREATE PROCEDURE dbo.Report AS SELECT '{text}' AS V;"),
            Trigger("Orders_Audit", $"CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS PRINT '{text}';"),
        ],
        Types = [new SyncUserType { Schema = "dbo", Name = "Phone", BaseType = type }],
        Sequences = [new SyncSequence { Schema = "dbo", Name = "Numbers", TypeName = text.Length > 3 ? "int" : "bigint", Minimum = 1, Maximum = 1000, CurrentValue = 5 }],
        Synonyms = [new SyncSynonym { Schema = "dbo", Name = "Billing", BaseObject = synonym }],
        Indexes = [new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Orders", Keys = [new(column)] }],
        CheckConstraints = [new SyncCheckConstraint { TableSchema = "dbo", TableName = "Orders", Name = "CK_Orders", Definition = $"([{column}]>(0))" }],
        SequenceDefaults =
        [
            new SyncSequenceDefault
            {
                TableSchema = "dbo", TableName = "Orders", Column = "Id", Name = $"DF_{text}", Definition = "(NEXT VALUE FOR [dbo].[Numbers])", SequenceSchema = "dbo", SequenceName = "Numbers",
            },
        ],
        ForeignKeys =
        [
            new SyncForeignKey
            {
                TableSchema = "dbo", TableName = "Orders", Name = "FK_Orders", Columns = [column], ReferencedSchema = "dbo", ReferencedTable = "Customers", ReferencedColumns = ["Id"],
            },
        ],
    };

    [Fact]
    public void The_destinations_own_objects_are_left_alone_and_reported()
    {
        var source = OneOfEach("source", "CustomerId", "varchar(20)", "[Source].[dbo].[X]");
        var own = OneOfEach("own", "Amount", "varchar(30)", "[Local].[dbo].[X]");

        // Different ones, whether or not the person said that the destination has the same data.
        foreach (var alreadyInSync in new[] { false, true })
        {
            var plan = PlanObjects(source, own, alreadyInSync: alreadyInSync);
            Assert.False(plan.HasWork, string.Join(", ", plan.Creates.Concat(plan.Drops).Select(c => c.Description)));
            Assert.Equal(0, plan.Wanted);
            Assert.Equal(9, plan.Skipped.Count);
            Assert.All(plan.Skipped, s => Assert.Contains("Drop it there to copy this one.", s.Reason));
        }

        // Identical ones aren't taken over either: nobody said they're copies.
        var same = PlanObjects(source, source);
        Assert.False(same.HasWork);
        Assert.Equal(0, same.Wanted);
        Assert.Equal(9, same.Skipped.Count);
        Assert.All(same.Skipped, s => Assert.Contains("changes at the source won't reach it", s.Reason));

        // A sequence of the destination's own never catches up with the source's position.
        var numbers = PlanObjects(source, source with { Sequences = [source.Sequences[0] with { CurrentValue = 1 }] });
        Assert.False(numbers.HasWork);
    }

    [Fact]
    public void A_restored_backups_identical_objects_become_copies()
    {
        var source = OneOfEach("source", "CustomerId", "varchar(20)", "[Source].[dbo].[X]");
        var plan = PlanObjects(source, source, alreadyInSync: true);
        Assert.Equal(9, plan.Adopted.Count);
        Assert.Equal(9, plan.Wanted);
        Assert.Empty(plan.Skipped);
        Assert.Empty(plan.Drops);

        // As a one-way copy, the trigger is switched off.
        Assert.Equal(["DISABLE TRIGGER [dbo].[Orders_Audit] ON [dbo].[Orders];"], Assert.Single(plan.Creates).Statements);

        // Noted, they follow the source like any other copy, and are dropped with it.
        var changed = PlanObjects(OneOfEach("changed", "Amount", "varchar(40)", "[Moved].[dbo].[X]"), source, records: plan.Adopted, alreadyInSync: true);
        Assert.Empty(changed.Skipped);
        Assert.Empty(changed.Adopted);
        Assert.Equal(8, changed.Creates.Count); // The sequence is still the same.
        Assert.Equal(9, PlanObjects(new SyncObjectCatalog(), source, records: plan.Adopted, alreadyInSync: true).Drops.Count);

        // One restored from before a rename at the source has the same text as its source, old name included.
        var renamed = Module(SyncObjectKind.Procedure, "FetchOrders", "CREATE PROCEDURE dbo.GetOrders AS SELECT 1;");
        var fetch = PlanObjects(new SyncObjectCatalog { Modules = [renamed] }, new SyncObjectCatalog { Modules = [renamed] }, alreadyInSync: true);
        Assert.Equal(Record(renamed), Assert.Single(fetch.Adopted));
        Assert.Equal(["ALTER PROCEDURE [dbo].[FetchOrders] AS SELECT 1;"], Assert.Single(fetch.Creates).Statements);
    }

    [Fact]
    public void Two_groups_can_share_a_copy_but_not_overwrite_each_others()
    {
        var destination = new SyncObjectCatalog { Modules = [Report] };
        var shared = PlanObjects(destination, destination, others: [Record(Report)]);
        Assert.Equal(Record(Report), Assert.Single(shared.Adopted));
        Assert.Equal(1, shared.Wanted);
        Assert.Empty(shared.Skipped);

        var different = PlanObjects(new SyncObjectCatalog { Modules = [Report with { Definition = "CREATE PROCEDURE dbo.Report AS SELECT 2;" }] }, destination, others: [Record(Report)]);
        Assert.False(different.HasWork);
        Assert.Contains("another sync group", Assert.Single(different.Skipped).Reason);
    }

    [Fact]
    public void A_default_that_got_another_name_is_made_again()
    {
        var source = OneOfEach("source", "CustomerId", "varchar(20)", "[Source].[dbo].[X]") with { Modules = [], Types = [], Synonyms = [], Indexes = [], CheckConstraints = [], ForeignKeys = [] };
        var destination = source with { SequenceDefaults = [source.SequenceDefaults[0] with { Name = "DF__Orders__Id__1" }] };
        var plan = PlanObjects(source, destination, records:
        [
            new(SyncObjectKind.Sequence, "dbo", "Numbers"), new(SyncObjectKind.Default, "dbo", "DF__Orders__Id__1", "dbo.Orders"),
        ]);
        Assert.Contains("[DF__Orders__Id__1]", Assert.Single(Assert.Single(plan.Drops).Statements));
        Assert.Contains("[DF_source]", Assert.Single(Assert.Single(plan.Creates).Statements));
    }

    [Fact]
    public void Removed_objects_are_dropped_only_when_the_agent_made_them()
    {
        var old = Module(SyncObjectKind.Procedure, "Old", "CREATE PROCEDURE dbo.Old AS SELECT 1;");
        var theirs = Module(SyncObjectKind.Procedure, "Theirs", "CREATE PROCEDURE dbo.Theirs AS SELECT 1;");
        var destination = new SyncObjectCatalog { Modules = [old, theirs] };
        var gone = new SyncObjectRecord(SyncObjectKind.Function, "dbo", "Gone");

        var plan = PlanObjects(new SyncObjectCatalog(), destination, records: [Record(old), gone]);
        var drop = Assert.Single(plan.Drops);
        Assert.Equal("procedure dbo.Old", drop.Description);
        Assert.Equal(SyncObjectNote.Forget, drop.Note);
        Assert.Equal(gone, Assert.Single(plan.Stale));
    }

    [Fact]
    public void Schema_bound_objects_in_the_way_are_dropped_and_made_again()
    {
        var source = new SyncObjectCatalog
        {
            Modules = [BigCustomers, Total with { Definition = Total.Definition!.Replace("SUM(Amount)", "SUM(Amount) * 2", StringComparison.Ordinal) }],
            Dependencies = Uses,
        };
        var destination = new SyncObjectCatalog { Modules = [BigCustomers, Total], Dependencies = Uses };

        var plan = PlanObjects(source, destination, records: [Record(BigCustomers), Record(Total)]);
        var drop = Assert.Single(plan.Drops);
        Assert.Equal("view dbo.BigCustomers", drop.Description);
        Assert.Equal(SyncObjectNote.Leave, drop.Note);
        Assert.Equal(["function dbo.Total", "view dbo.BigCustomers"], plan.Creates.Select(c => c.Description));
        Assert.StartsWith("ALTER FUNCTION", plan.Creates[0].Statements[0]);
        Assert.StartsWith("CREATE VIEW", plan.Creates[1].Statements[0]);

        // The destination's own schema-bound view: the function isn't changed.
        var blocked = PlanObjects(source with { Modules = [source.Modules[1]] }, destination, records: [Record(Total)]);
        Assert.False(blocked.HasWork);
        Assert.Contains("depends on it", Assert.Single(blocked.Skipped).Reason);

        // Its name doesn't matter: a view the source has too, but that the destination made itself, isn't dropped.
        var own = destination with { Modules = [BigCustomers with { Definition = BigCustomers.Definition!.Replace("AS Total", "AS Sum", StringComparison.Ordinal) }, Total] };
        var sameName = PlanObjects(source, own, records: [Record(Total)]);
        Assert.False(sameName.HasWork);
        Assert.Contains("the destination's own view dbo.BigCustomers depends on it", sameName.Skipped.Single(s => s.Object == "function dbo.Total").Reason);
        Assert.Contains("left alone", sameName.Skipped.Single(s => s.Object == "view dbo.BigCustomers").Reason);

        // No longer copied, but a view that is copied needs it.
        var unticked = PlanObjects(destination, destination, records: [Record(BigCustomers), Record(Total)],
            options: new SyncObjectOptions { IncludeNew = true, Excluded = [Total.ObjectName] });
        Assert.False(unticked.HasWork);
        Assert.Contains("still uses it, so it stays", Assert.Single(unticked.Skipped).Reason);
    }

    [Fact]
    public void What_a_view_loses_when_its_changed_is_put_back()
    {
        SyncIndex On(string view, string name, SyncIndexType type = SyncIndexType.Nonclustered) =>
            new() { TableSchema = "dbo", TableName = view, Name = name, Type = type, IsUnique = type == SyncIndexType.Clustered, Keys = [new("Id")] };
        SyncModule Instead(string name) => Trigger(name, $"CREATE TRIGGER dbo.{name} ON dbo.BigCustomers INSTEAD OF INSERT AS SET NOCOUNT ON;", insteadOf: true) with
        {
            ParentName = "BigCustomers", ParentIsView = true, IsDisabled = true,
        };
        var source = new SyncObjectCatalog
        {
            Modules = [BigCustomers, Total, Instead("Copied")],
            Indexes = [On("BigCustomers", "IX_Copied", SyncIndexType.Clustered)],
            Dependencies = Uses,
        };
        var destination = source with { Modules = [.. source.Modules, Instead("Own")], Indexes = [.. source.Indexes, On("BigCustomers", "IX_Own")] };
        List<SyncObjectRecord> records =
        [
            Record(BigCustomers), Record(Total), new(SyncObjectKind.Trigger, "dbo", "Copied", "dbo.BigCustomers"), new(SyncObjectKind.Index, "dbo", "IX_Copied", "dbo.BigCustomers"),
        ];
        Assert.False(PlanObjects(source, destination, records).HasWork);

        // ALTER VIEW drops the view's indexes but not its triggers.
        var changedView = BigCustomers with { Definition = BigCustomers.Definition + " WHERE c.Id > 0" };
        var altered = PlanObjects(source with { Modules = [changedView, Total, Instead("Copied")] }, destination, records);
        Assert.Empty(altered.Drops);
        Assert.Equal(["view dbo.BigCustomers", "index IX_Copied on dbo.BigCustomers", "index IX_Own on dbo.BigCustomers"], altered.Creates.Select(c => c.Description));
        Assert.Equal([SyncObjectNote.Keep, SyncObjectNote.Keep, SyncObjectNote.Leave], altered.Creates.Select(c => c.Note));

        // Dropping it to change the function under it drops both.
        var changedFunction = Total with { Definition = Total.Definition!.Replace("SUM(Amount)", "SUM(Amount) * 2", StringComparison.Ordinal) };
        var remade = PlanObjects(source with { Modules = [BigCustomers, changedFunction, Instead("Copied")] }, destination, records);
        Assert.Equal("view dbo.BigCustomers", Assert.Single(remade.Drops).Description);
        Assert.Equal(
            [
                "function dbo.Total", "view dbo.BigCustomers", "index IX_Copied on dbo.BigCustomers", "index IX_Own on dbo.BigCustomers",
                "trigger dbo.Copied on dbo.BigCustomers", "trigger dbo.Own on dbo.BigCustomers",
            ],
            remade.Creates.Select(c => c.Description));
        Assert.Equal(SyncObjectNote.Leave, remade.Creates[^1].Note);
        Assert.StartsWith("DISABLE TRIGGER", remade.Creates[^1].Statements[^1]);
    }

    [Fact]
    public void Constraints_and_defaults_in_the_way_of_a_change_are_moved_aside_when_theyre_the_agents()
    {
        var isOk = Module(SyncObjectKind.Function, "IsOk", "CREATE FUNCTION dbo.IsOk(@v int) RETURNS bit AS BEGIN RETURN 1; END");
        var numbers = new SyncSequence { Schema = "dbo", Name = "Numbers", TypeName = "int", Minimum = 1, Maximum = 1000, CurrentValue = 5 };
        var check = new SyncCheckConstraint { TableSchema = "dbo", TableName = "Orders", Name = "CK_Ok", Definition = "([dbo].[IsOk]([Amount])=(1))" };
        var number = new SyncSequenceDefault
        {
            TableSchema = "dbo", TableName = "Orders", Column = "Id", Name = "DF_Id", Definition = "(NEXT VALUE FOR [dbo].[Numbers])", SequenceSchema = "dbo", SequenceName = "Numbers",
        };
        SyncDependency[] uses =
        [
            new("dbo", "Orders", "dbo", "IsOk", "FN", SyncTablePart.CheckConstraint, "CK_Ok"),
            new("dbo", "Orders", "dbo", "Numbers", "SO", SyncTablePart.Default, "DF_Id"),
        ];
        var destination = new SyncObjectCatalog { Modules = [isOk], Sequences = [numbers], CheckConstraints = [check], SequenceDefaults = [number], Dependencies = uses };
        var source = destination with
        {
            Modules = [isOk with { Definition = isOk.Definition!.Replace("RETURN 1", "RETURN IIF(@v > 0, 1, 0)", StringComparison.Ordinal) }],
            Sequences = [numbers with { TypeName = "bigint" }],
        };
        SyncObjectRecord checkRecord = new(SyncObjectKind.CheckConstraint, "dbo", "CK_Ok", "dbo.Orders");
        SyncObjectRecord defaultRecord = new(SyncObjectKind.Default, "dbo", "DF_Id", "dbo.Orders");
        SyncObjectRecord sequenceRecord = new(SyncObjectKind.Sequence, "dbo", "Numbers");

        var plan = PlanObjects(source, destination, records: [Record(isOk), sequenceRecord, checkRecord, defaultRecord]);
        Assert.Empty(plan.Skipped);
        Assert.Equal(["default of dbo.Orders.Id", "check constraint CK_Ok on dbo.Orders", "sequence dbo.Numbers"], plan.Drops.Select(d => d.Description));
        Assert.Equal(["sequence dbo.Numbers", "function dbo.IsOk", "check constraint CK_Ok on dbo.Orders", "default of dbo.Orders.Id"], plan.Creates.Select(c => c.Description));
        Assert.StartsWith("ALTER FUNCTION", plan.Creates[1].Statements[0]);
        Assert.Equal(4, plan.Wanted);

        // The destination made the constraint and the default itself: the function and the sequence stay as they were.
        var blocked = PlanObjects(source, destination, records: [Record(isOk), sequenceRecord]);
        Assert.False(blocked.HasWork);
        Assert.Contains("the destination's own check constraint CK_Ok on dbo.Orders depends on it. Drop that there", blocked.Skipped.Single(s => s.Object == "function dbo.IsOk").Reason);
        Assert.Contains("the destination's own default DF_Id on dbo.Orders depends on it. Drop that there", blocked.Skipped.Single(s => s.Object == "sequence dbo.Numbers").Reason);
        Assert.Equal(0, blocked.Wanted);

        // Gone at the source with the function: the constraint goes first, and nothing is made again.
        var gone = PlanObjects(new SyncObjectCatalog(), destination, records: [Record(isOk), checkRecord]);
        Assert.Equal(["check constraint CK_Ok on dbo.Orders", "function dbo.IsOk"], gone.Drops.Select(d => d.Description));
        Assert.Empty(gone.Creates);

        // The function was unticked, but the constraint that uses it is still copied.
        var unticked = PlanObjects(destination, destination, records: [Record(isOk), sequenceRecord, checkRecord, defaultRecord],
            options: SyncObjectOptions.Everything with { Excluded = [isOk.ObjectName] });
        Assert.False(unticked.HasWork);
        Assert.Contains("check constraint CK_Ok on dbo.Orders still uses it", Assert.Single(unticked.Skipped).Reason);

        // Before tables are made again, the constraint only moves out of the way: the pass after the copy brings it back.
        var before = SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = SyncObjectOptions.Everything, Tables = Tables, Source = source, Destination = destination,
            Records = [Record(isOk), checkRecord], Stage = SyncObjectStage.BeforeTables,
        });
        Assert.Equal(checkRecord, Assert.Single(before.Drops).Object);
        Assert.Equal(SyncObjectNote.Leave, before.Drops[0].Note);
        Assert.Equal("function dbo.IsOk", Assert.Single(before.Creates).Description);
    }

    [Fact]
    public void What_comes_with_a_table_and_uses_a_changed_function_is_named()
    {
        var twice = Module(SyncObjectKind.Function, "Twice", "CREATE FUNCTION dbo.Twice(@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v * 2; END") with { IsSchemaBound = true };
        var phone = new SyncUserType { Schema = "dbo", Name = "Phone", BaseType = "varchar(20)" };
        var source = new SyncObjectCatalog
        {
            Modules = [twice with { Definition = twice.Definition!.Replace("@v * 2", "@v + @v", StringComparison.Ordinal) }],
            Types = [phone with { BaseType = "varchar(30)" }],
        };
        SyncObjectPlan With(params SyncDependency[] uses) =>
            PlanObjects(source, new SyncObjectCatalog { Modules = [twice], Types = [phone], Dependencies = uses }, records: [Record(twice), new(SyncObjectKind.Type, "dbo", "Phone")]);

        var computed = With(new SyncDependency("dbo", "Orders", "dbo", "Twice", "FN", SyncTablePart.ComputedColumn, "Double"));
        Assert.Equal("type dbo.Phone", Assert.Single(computed.Creates).Description);
        Assert.Equal(
            "It can't be changed at the destination: computed column Double on dbo.Orders depends on it. Make the change there by hand: drop the column, change the function, then add the column again.",
            Assert.Single(computed.Skipped).Reason);

        var plain = With(new SyncDependency("dbo", "Orders", "dbo", "Twice", "FN", SyncTablePart.Default, "DF_Amount"));
        Assert.Contains("default DF_Amount on dbo.Orders depends on it. Make the change there by hand: drop the default", Assert.Single(plain.Skipped).Reason);

        // A column of the type; a function with the type's name isn't in its way.
        var column = With(new SyncDependency("dbo", "Contacts", "dbo", "Phone", "TY", SyncTablePart.Column, "Mobile"), new SyncDependency("dbo", "Orders", "dbo", "Phone", "FN", SyncTablePart.ComputedColumn, "X"));
        Assert.Equal("function dbo.Twice", Assert.Single(column.Creates).Description);
        Assert.Contains("column Mobile on dbo.Contacts depends on it", Assert.Single(column.Skipped).Reason);
    }

    [Fact]
    public void Two_way_sequences_start_in_each_destinations_range_and_one_way_ones_catch_up()
    {
        var sequence = new SyncSequence { Schema = "dbo", Name = "Numbers", TypeName = "bigint", Minimum = 1, Maximum = long.MaxValue, StartValue = 1, CurrentValue = 10 };
        var source = new SyncObjectCatalog { Sequences = [sequence] };
        var range = IdentityRanges.ReseedValue(new SyncColumn { Name = "Numbers", TypeName = "bigint" }, 1) + 1;

        var twoWay = SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = SyncObjectOptions.Everything, TwoWay = true, MemberIndex = 1, Tables = Tables, Source = source, Destination = new SyncObjectCatalog(),
        });
        Assert.Contains(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"START WITH {range} "), Assert.Single(twoWay.Creates).Statements[0]);

        // A one-way copy behind the source is moved on; a two-way one keeps its own position.
        var behind = new SyncObjectCatalog { Sequences = [sequence with { CurrentValue = 5 }] };
        SyncObjectRecord[] ours = [new(SyncObjectKind.Sequence, "dbo", "Numbers")];
        Assert.Contains("RESTART WITH 11", Assert.Single(PlanObjects(source, behind, ours).Creates).Statements[0]);
        Assert.False(PlanObjects(source, behind, ours, twoWay: true).HasWork);
    }

    [Fact]
    public void Triggers_are_switched_off_one_way_and_guarded_two_way()
    {
        var audit = Trigger("Orders_Audit", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;");
        var instead = Trigger("Orders_Instead", "CREATE TRIGGER dbo.Orders_Instead ON dbo.Orders INSTEAD OF DELETE AS SET NOCOUNT ON;", insteadOf: true);
        var source = new SyncObjectCatalog { Modules = [audit, instead] };

        var oneWay = PlanObjects(source);
        Assert.Equal(2, oneWay.Creates.Count);
        Assert.All(oneWay.Creates, c => Assert.StartsWith("DISABLE TRIGGER", c.Statements[^1]));
        Assert.DoesNotContain(SyncObjectSql.TriggerGuard, oneWay.Creates[0].Statements[0]);

        var twoWay = PlanObjects(source, twoWay: true);
        var step = Assert.Single(twoWay.Creates);
        Assert.Single(step.Statements);
        Assert.Contains(SyncObjectSql.TriggerGuard, step.Statements[0]);
        Assert.Contains("INSTEAD OF", Assert.Single(twoWay.Skipped).Reason);

        // Copied switched off earlier, now two-way with the same text: only switched on.
        var guarded = audit with { Definition = SyncModuleScript.Build(audit, alter: false, "dbo", "Orders", guard: true), IsDisabled = true };
        var on = PlanObjects(source with { Modules = [audit] }, new SyncObjectCatalog { Modules = [guarded] },
            records: [new(SyncObjectKind.Trigger, "dbo", "Orders_Audit", "dbo.Orders")], twoWay: true);
        Assert.Equal(["ENABLE TRIGGER [dbo].[Orders_Audit] ON [dbo].[Orders];"], Assert.Single(on.Creates).Statements);
    }

    [Fact]
    public void Table_parts_using_columns_that_arent_synced_are_skipped()
    {
        var source = new SyncObjectCatalog
        {
            Indexes =
            [
                new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Note", Keys = [new("Note")] },
                new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Customer", Keys = [new("CustomerId")], Filter = "([Note] IS NOT NULL)" },
                new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Amount", Keys = [new("Amount")] },
            ],
            CheckConstraints = [new SyncCheckConstraint { TableSchema = "dbo", TableName = "Orders", Name = "CK_Amount", Definition = "([Amount]>(0))" }],
            ForeignKeys =
            [
                new SyncForeignKey { TableSchema = "dbo", TableName = "Orders", Name = "FK_Customer", Columns = ["CustomerId"], ReferencedSchema = "dbo", ReferencedTable = "Customers", ReferencedColumns = ["Id"] },
                new SyncForeignKey { TableSchema = "dbo", TableName = "Orders", Name = "FK_Elsewhere", Columns = ["CustomerId"], ReferencedSchema = "dbo", ReferencedTable = "Other", ReferencedColumns = ["Id"] },
            ],
        };
        var noNote = new ArticleSelection("dbo", "Orders") { Columns = ["Id", "CustomerId", "Amount"] };

        var plan = PlanObjects(source, tables: [Plan(Customers), Plan(Orders, noNote, 1)]);
        Assert.Equal(["index IX_Amount on dbo.Orders", "check constraint CK_Amount on dbo.Orders", "foreign key FK_Customer on dbo.Orders"], plan.Creates.Select(c => c.Description));
        Assert.Equal(["index IX_Note on dbo.Orders", "index IX_Customer on dbo.Orders"], plan.Skipped.Select(s => s.Object));
        Assert.All(plan.Skipped, s => Assert.Contains("Note", s.Reason));

        // A key to a table whose rows are filtered may point at rows that aren't there.
        var filtered = new ArticleSelection("dbo", "Customers") { RowFilter = "Id > 10" };
        var keys = PlanObjects(source with { Indexes = [], CheckConstraints = [] }, tables: [Plan(Customers, filtered), Plan(Orders, index: 1)]);
        Assert.Empty(keys.Creates);
        Assert.Contains("filtered", Assert.Single(keys.Skipped).Reason);

        // Parts not chosen aren't made.
        var none = PlanObjects(source, options: new SyncObjectOptions { IncludeNew = true });
        Assert.Empty(none.Creates);
    }

    [Fact]
    public void Tables_moved_at_the_destination_get_their_parts_there()
    {
        var source = new SyncObjectCatalog
        {
            Modules = [Trigger("Orders_Audit", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;")],
            Indexes = [new SyncIndex { TableSchema = "dbo", TableName = "Orders", Name = "IX_Amount", Keys = [new("Amount")] }],
        };
        var moved = new ArticleSelection("dbo", "Orders", "archive", "OldOrders");

        var plan = PlanObjects(source, tables: [Plan(Orders, moved)]);
        Assert.Equal(["index IX_Amount on archive.OldOrders", "trigger archive.Orders_Audit on archive.OldOrders"], plan.Creates.Select(c => c.Description));
        Assert.Contains("ON [archive].[OldOrders]", plan.Creates[0].Statements[0]);
        Assert.StartsWith("CREATE TRIGGER [archive].[Orders_Audit] ON [archive].[OldOrders]", plan.Creates[1].Statements[0]);
    }

    [Fact]
    public void Before_a_new_copy_only_the_agents_keys_and_schema_bound_objects_are_dropped()
    {
        var ours = new SyncForeignKey { TableSchema = "dbo", TableName = "Orders", Name = "FK_Customer", Columns = ["CustomerId"], ReferencedSchema = "dbo", ReferencedTable = "Customers", ReferencedColumns = ["Id"] };
        var theirs = ours with { Name = "FK_Theirs" };
        var destination = new SyncObjectCatalog { ForeignKeys = [ours, theirs], Modules = [BigCustomers, Total, Report], Dependencies = Uses };
        var records = new List<SyncObjectRecord>
        {
            new(SyncObjectKind.ForeignKey, "dbo", "FK_Customer", "dbo.Orders"), Record(BigCustomers), Record(Total), Record(Report),
        };

        var steps = SyncObjectPlanner.BeforeCopy(Tables, destination, records);
        Assert.Equal(["foreign key FK_Customer on dbo.Orders", "view dbo.BigCustomers", "function dbo.Total"], steps.Select(s => s.Description));
        Assert.All(steps, s => Assert.Equal(SyncObjectNote.Leave, s.Note));
    }

    [Fact]
    public void Before_tables_are_made_only_functions_that_dont_use_them_are_made()
    {
        var tax = Module(SyncObjectKind.Function, "Tax", "CREATE FUNCTION dbo.Tax(@amount decimal(10,2)) RETURNS decimal(10,2) WITH SCHEMABINDING AS BEGIN RETURN @amount * 0.2; END");
        var source = new SyncObjectCatalog { Modules = [Report, BigCustomers, Total, tax], Dependencies = Uses };

        var plan = SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = SyncObjectOptions.Everything, Tables = Tables, Source = source, Destination = new SyncObjectCatalog(), Stage = SyncObjectStage.BeforeTables,
        });
        Assert.Equal(["function dbo.Tax"], plan.Creates.Select(c => c.Description));
    }

    // ---------------------------------------------------------------- Related objects and options

    [Fact]
    public void Related_objects_are_what_uses_the_tables_and_what_they_need()
    {
        var unrelated = Module(SyncObjectKind.Procedure, "Unrelated", "CREATE PROCEDURE dbo.Unrelated AS SELECT 1;");
        var helper = Module(SyncObjectKind.Function, "Helper", "CREATE FUNCTION dbo.Helper() RETURNS int AS BEGIN RETURN 1; END");
        var catalog = new SyncObjectCatalog
        {
            Modules = [Report, BigCustomers, Total, unrelated, helper, Trigger("Orders_Audit", "CREATE TRIGGER dbo.Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON;")],
            Types = [new SyncUserType { Schema = "dbo", Name = "Phone", BaseType = "varchar(20)" }],
            Sequences = [new SyncSequence { Schema = "dbo", Name = "AuditNumbers", TypeName = "int" }],
            Synonyms = [new SyncSynonym { Schema = "dbo", Name = "Clients", BaseObject = "[Sales].[dbo].[Customers]" }, new SyncSynonym { Schema = "dbo", Name = "Far", BaseObject = "[x].[dbo].[Far]" }],
            Dependencies =
            [
                .. Uses,
                new("dbo", "Customers", "dbo", "Phone", "TY"),
                new("dbo", "Orders_Audit", "dbo", "AuditNumbers", "SO"),
                new("dbo", "Total", "dbo", "Helper", "FN"),
            ],
        };

        var related = SyncObjectRelations.Find(catalog, [("dbo", "Orders"), ("DBO", "customers")]);
        Assert.Equal("Uses dbo.Orders", related[new(SyncObjectKind.Function, "dbo", "Total")]);
        Assert.Equal("Uses dbo.BigCustomers", related[new(SyncObjectKind.Procedure, "dbo", "Report")]);
        Assert.Equal("Used by dbo.Total", related[new(SyncObjectKind.Function, "dbo", "Helper")]);
        Assert.Equal("Used by dbo.Customers", related[new(SyncObjectKind.Type, "dbo", "Phone")]);
        Assert.Equal("Used by a trigger on dbo.Orders", related[new(SyncObjectKind.Sequence, "dbo", "AuditNumbers")]);
        Assert.Equal("Stands for dbo.Customers", related[new(SyncObjectKind.Synonym, "dbo", "Clients")]);
        Assert.Contains(new SyncObjectName(SyncObjectKind.View, "dbo", "BigCustomers"), related.Keys);
        Assert.DoesNotContain(new SyncObjectName(SyncObjectKind.Procedure, "dbo", "Unrelated"), related.Keys);
        Assert.DoesNotContain(new SyncObjectName(SyncObjectKind.Synonym, "dbo", "Far"), related.Keys);
    }

    [Fact]
    public void Options_say_what_they_take()
    {
        var report = new SyncObjectName(SyncObjectKind.Procedure, "dbo", "Report");
        var chosen = new SyncObjectOptions { Included = [report] };
        Assert.True(chosen.Takes(report with { Name = "REPORT" }));
        Assert.False(chosen.Takes(report with { Kind = SyncObjectKind.View }));
        Assert.False(chosen.IsEmpty);
        Assert.True(new SyncObjectOptions().IsEmpty);
        Assert.Equal("procedure dbo.Report", chosen.Describe());

        var allBut = new SyncObjectOptions { IncludeNew = true, Excluded = [report], Triggers = true };
        Assert.False(allBut.Takes(report));
        Assert.True(allBut.Takes(report with { Name = "Other" }));
        Assert.Equal("every procedure, function and view but 1 and triggers", allBut.Describe());

        // The key changes with the choice, not with the order names were picked in.
        var two = new SyncObjectOptions { Included = [report, report with { Name = "B" }] };
        Assert.Equal(two.Key(), (two with { Included = [report with { Name = "b" }, report] }).Key());
        Assert.NotEqual(two.Key(), chosen.Key());

        var status = new SyncObjectStatus { Wanted = 3, Failed = [new("procedure dbo.Report", "Invalid object name 'dbo.Missing'.")] };
        Assert.Equal("2 of 3 objects up to date; 1 couldn't be copied", status.Headline);
        Assert.Equal("1 object up to date; 2 aren't copied", new SyncObjectStatus { Wanted = 1, Skipped = [new("a", "b"), new("c", "d")] }.Headline);
    }

    [Fact]
    public void Groups_with_bad_object_names_are_refused()
    {
        var group = new SyncGroup
        {
            Name = "Shop",
            SourceServerId = Guid.NewGuid(),
            SourceDatabase = "Shop",
            Tables = [new ArticleSelection("dbo", "Orders")],
            Members = [new SyncMember { ServerId = Guid.NewGuid(), Database = "Copy" }],
        };
        SyncGroupRules.Validate(group with { Objects = SyncObjectOptions.Everything });
        SyncGroupRules.Validate(group with { Objects = new SyncObjectOptions { Included = [new(SyncObjectKind.Procedure, "dbo", "Report")] } });

        Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(group with { Objects = new SyncObjectOptions { Included = [new(SyncObjectKind.Index, "dbo", "IX")] } }));
        Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(group with { Objects = new SyncObjectOptions { Excluded = [new(SyncObjectKind.View, "dbo", new string('x', 129))] } }));
        Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(group with
        {
            Objects = new SyncObjectOptions { Included = Enumerable.Range(0, SyncGroupRules.MaxObjectNames + 1).Select(i => new SyncObjectName(SyncObjectKind.View, "dbo", $"V{i}")).ToList() },
        }));
    }

    // ---------------------------------------------------------------- Row changes that wait for others

    [Fact]
    public void New_rows_can_go_in_without_their_references_first()
    {
        var plan = Plan(Orders);
        var insert = SyncSql.ApplyInserts(plan, "#s", plan.DestinationName, destinationHasIdentity: false, keepIdentityCounter: false);
        var data = plan.DataColumns[0].Name;
        Assert.Contains($"s.[{data}]", insert);

        // Written as NULL, not left out: the column's default could point at a row that isn't there.
        var empty = SyncSql.ApplyInserts(plan, "#s", plan.DestinationName, destinationHasIdentity: false, keepIdentityCounter: false, leaveEmpty: [data.ToLowerInvariant()]);
        Assert.DoesNotContain($"s.[{data}]", empty);
        Assert.Contains($"[{data}])", empty);
        Assert.Contains(", NULL", empty);
        Assert.Contains("s.[Id]", SyncSql.ApplyInserts(plan, "#s", plan.DestinationName, false, false, leaveEmpty: ["Id"]));
    }
}
