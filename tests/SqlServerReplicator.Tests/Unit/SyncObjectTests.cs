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
        SyncObjectOptions? options = null, bool twoWay = false, IReadOnlyList<SyncTablePlan>? tables = null) =>
        SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = options ?? SyncObjectOptions.Everything,
            TwoWay = twoWay,
            Tables = tables ?? Tables,
            Source = source,
            Destination = destination ?? new SyncObjectCatalog(),
            Records = records ?? [],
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

        var altered = PlanObjects(source, destination);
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
        Assert.Contains("RESTART WITH 11", Assert.Single(PlanObjects(source, behind).Creates).Statements[0]);
        Assert.False(PlanObjects(source, behind, twoWay: true).HasWork);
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
        var on = PlanObjects(source with { Modules = [audit] }, new SyncObjectCatalog { Modules = [guarded] }, twoWay: true);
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
    public void Deletes_and_updates_stopped_by_a_foreign_key_are_tried_again_later()
    {
        var plan = Plan(Orders);
        var plain = SyncSql.ApplyDeletes(plan, "#s", plan.DestinationName);
        Assert.DoesNotContain("547", plain);

        var tolerant = SyncSql.ApplyDeletes(plan, "#s", plan.DestinationName, laterIfReferenced: true);
        Assert.Contains("IF ERROR_NUMBER() <> 547 THROW;", tolerant);
        Assert.Contains("SET @later = 1;", tolerant);
        Assert.EndsWith("SELECT @later;", tolerant);

        var upserts = SyncSql.ApplyUpserts(plan, "#s", plan.DestinationName, destinationHasIdentity: false, keepIdentityCounter: false);
        Assert.Contains("SET @again = 1;", upserts);
        Assert.Contains("END CATCH;\nWITH CHANGE_TRACKING_CONTEXT (@context)\nINSERT", upserts.ReplaceLineEndings("\n"));
        var insert = upserts.IndexOf("INSERT", StringComparison.Ordinal);
        Assert.True(upserts.LastIndexOf("UPDATE d SET", StringComparison.Ordinal) > insert, "The update is repeated after the insert.");
        Assert.True(upserts.IndexOf("IF @again = 1", StringComparison.Ordinal) > insert);
    }
}
