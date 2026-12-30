using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class FilterRulesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[Region] = N'EU'")]
    [InlineData("Amount > 10 AND (CustomerId IN (1, 2) OR Note IS NULL)")]
    [InlineData("Name = N'O''Brien; -- not a comment (really'")]
    [InlineData("[Odd ]] (name] > 0")]
    [InlineData("\"Quoted)Name\" = 1")]
    public void Valid_filters_pass(string? filter) => Assert.Null(FilterRules.ValidateRowFilter(filter));

    [Theory]
    [InlineData("WHERE Amount > 10", "Leave out the word WHERE")]
    [InlineData("1 = 1; DELETE dbo.Orders", "single condition")]
    [InlineData("Amount > 10 -- comment", "single condition")]
    [InlineData("Amount > 10 /* comment */", "single condition")]
    [InlineData("1 = 1) DELETE dbo.Orders WHERE (1 = 1", "parentheses")]
    [InlineData("(Amount > 10", "parentheses")]
    [InlineData("Name = N'unclosed", "isn't closed")]
    [InlineData("[Unclosed > 1", "isn't closed")]
    public void Unsafe_or_broken_filters_are_explained(string filter, string expected) =>
        Assert.Contains(expected, FilterRules.ValidateRowFilter(filter));

    [Fact]
    public void Very_long_filters_are_refused() =>
        Assert.Contains("at most", FilterRules.ValidateRowFilter("Id = " + new string('1', FilterRules.MaxRowFilterLength)));

    private static readonly IReadOnlyList<ColumnInfo> Columns =
    [
        new("Id", "int", false, true, true, false, false),
        new("Amount", "decimal(10,2)", false, false, false, false, false),
        new("Note", "nvarchar(50)", true, false, false, false, false),
    ];

    [Fact]
    public void All_columns_needs_no_check() => Assert.Null(FilterRules.ValidateColumns(Columns, null));

    [Fact]
    public void Primary_key_columns_must_stay() =>
        Assert.Contains("Primary key columns must be replicated: Id", FilterRules.ValidateColumns(Columns, ["Amount"]));

    [Fact]
    public void At_least_one_column_is_needed() =>
        Assert.Contains("at least one column", FilterRules.ValidateColumns(Columns, []));

    [Fact]
    public void Unknown_columns_are_reported() =>
        Assert.Contains("Missing", FilterRules.ValidateColumns(Columns, ["Id", "Missing"]));

    [Fact]
    public void Column_names_compare_case_insensitively() =>
        Assert.Null(FilterRules.ValidateColumns(Columns, ["ID", "amount"]));
}

public class ArticleScriptBuilderTests
{
    private static ScriptStep Add(ArticleSelection article, bool live = false, ReplicationType type = ReplicationType.Transactional) =>
        ArticleScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", type, article, article.Table, ExistingTableAction.DropAndRecreate, live);

    [Fact]
    public void Unfiltered_article_is_a_single_call()
    {
        var step = Add(new ArticleSelection("dbo", "Orders"));

        Assert.Contains("sp_addarticle", step.Sql);
        Assert.Contains("@vertical_partition = N'false'", step.Sql);
        Assert.Contains("@force_invalidate_snapshot = 0", step.Sql);
        Assert.DoesNotContain("sp_articlecolumn", step.Sql);
        Assert.DoesNotContain("sp_articlefilter", step.Sql);
        Assert.DoesNotContain("sp_articleview", step.Sql);
        Assert.Equal("Add table dbo.Orders", step.Description);
    }

    [Fact]
    public void Column_filter_adds_each_chosen_column_and_a_view()
    {
        var step = Add(new ArticleSelection("dbo", "Orders") { Columns = ["Id", "Amount"] });

        Assert.Contains("@vertical_partition = N'true'", step.Sql);
        Assert.Contains("@column = N'Id'", step.Sql);
        Assert.Contains("@column = N'Amount'", step.Sql);
        Assert.Contains("sp_articleview", step.Sql);
        Assert.Contains("@filter_clause = NULL", step.Sql);
        Assert.DoesNotContain("sp_articlefilter", step.Sql);
        Assert.Equal("Add table dbo.Orders (2 columns)", step.Description);
    }

    [Fact]
    public void Row_filter_creates_the_filter_then_the_view()
    {
        var step = Add(new ArticleSelection("dbo", "Orders") { RowFilter = "  [Region] = N'EU'  " });

        var filter = step.Sql.IndexOf("sp_articlefilter", StringComparison.Ordinal);
        var view = step.Sql.IndexOf("sp_articleview", StringComparison.Ordinal);
        Assert.True(filter > 0 && view > filter);
        Assert.Contains("@filter_clause = N'[Region] = N''EU'''", step.Sql);
        Assert.Contains("(rows where [Region] = N'EU')", step.Description);
    }

    [Fact]
    public void Live_publications_allow_the_snapshot_to_be_invalidated()
    {
        var step = Add(new ArticleSelection("dbo", "Orders") { RowFilter = "Id > 1" }, live: true);

        Assert.DoesNotContain("@force_invalidate_snapshot = 0", step.Sql);
        Assert.Contains("@force_invalidate_snapshot = 1", step.Sql);
        Assert.Contains("@force_reinit_subscription = 0", step.Sql);
    }

    [Fact]
    public void Snapshot_articles_have_no_custom_procedures()
    {
        var step = Add(new ArticleSelection("dbo", "Orders"), type: ReplicationType.Snapshot);

        Assert.DoesNotContain("ins_cmd", step.Sql);
        Assert.Contains("0x000000000803509D", step.Sql);
    }

    [Fact]
    public void Dropping_an_article_removes_its_subscriptions_first()
    {
        var step = ArticleScriptBuilder.DropArticle(TestData.Target(), "Sales", "Pub", "Orders", "Stop replicating dbo.Orders");

        var dropSubscription = step.Sql.IndexOf("sp_dropsubscription", StringComparison.Ordinal);
        Assert.True(dropSubscription > 0);
        Assert.True(step.Sql.IndexOf("sp_droparticle", StringComparison.Ordinal) > dropSubscription);
        Assert.Contains("a.name = N'Orders'", step.Sql);
    }

    [Fact]
    public void Filter_object_names_are_safe_unique_and_stable()
    {
        var a = ArticleScriptBuilder.FilterObjectName("FLTR", "My Pub", "Orders");
        var b = ArticleScriptBuilder.FilterObjectName("FLTR", "My Pub", "Orders2");

        Assert.StartsWith("FLTR_My_Pub_Orders_", a);
        Assert.NotEqual(a, b);
        Assert.Equal(a, ArticleScriptBuilder.FilterObjectName("FLTR", "My Pub", "Orders"));
        Assert.True(ArticleScriptBuilder.FilterObjectName("SYNC", new string('p', 200), new string('a', 200)).Length <= 128);
    }

    [Fact]
    public void Article_names_avoid_names_already_taken()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Orders", "archive_Orders" };

        Assert.Equal("Customers", ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("dbo", "Customers"), taken));
        Assert.Equal("dbo_Orders", ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("dbo", "Orders"), taken));
        Assert.Equal("archive_Orders_2", ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("archive", "Orders"), taken));
    }

    [Fact]
    public void Article_names_leave_out_what_sql_server_refuses()
    {
        string[] none = [];
        Assert.Equal("Order_s _x_ Lines", ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("dbo", "Order's [x] Lines"), none));
        Assert.Equal("all_", ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("dbo", "all"), none));
        Assert.Equal(128, ArticleScriptBuilder.ChooseArticleName(new ArticleSelection("dbo", new string('x', 128) + "y"), none).Length);

        // Names that become the same still differ, whatever the order.
        ArticleSelection[] tables = [new("dbo", "A[B"), new("dbo", "A]B"), new("dbo", "Orders"), new("old", "Orders"), new("dbo", "old_Orders")];
        var names = PublicationScriptBuilder.AssignArticleNames(tables).Select(a => a.Name).ToList();
        Assert.Equal(["A_B", "dbo_A_B", "dbo_Orders", "old_Orders", "dbo_old_Orders"], names);

        var step = ArticleScriptBuilder.AddArticle(new ScriptTarget(Guid.Empty, "SQL01", "SQL01"), "Shop", "Pub", ReplicationType.Transactional, tables[0], names[0],
            ExistingTableAction.DropAndRecreate, publicationIsLive: false);
        Assert.Contains("@article = N'A_B'", step.Sql);
        Assert.Contains("@source_object = N'A[B'", step.Sql);
        Assert.Contains("@destination_table = N'A[B'", step.Sql);
    }
}

public class PublicationChangeScriptBuilderTests
{
    private static ArticleInfo Current(string table, string? filter = null, IReadOnlyList<string>? columns = null) =>
        new(table, "dbo", table, "dbo", table, filter, columns, SubscriptionCount: 1);

    private static PublicationChangeRequest Request(IReadOnlyList<ArticleInfo> current, params ArticleSelection[] desired) => new()
    {
        Publisher = TestData.Target(),
        Database = "Sales",
        PublicationName = "Pub",
        Type = ReplicationType.Transactional,
        CurrentArticles = current,
        DesiredArticles = desired,
    };

    [Fact]
    public void Plan_finds_added_removed_and_changed_tables()
    {
        var plan = PublicationChangeScriptBuilder.Plan(Request(
            [Current("Customers"), Current("Orders"), Current("Products", columns: ["Id", "Name"])],
            new ArticleSelection("dbo", "customers"),
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" },
            new ArticleSelection("dbo", "Products") { Columns = ["name", "ID"] },
            new ArticleSelection("dbo", "Invoices")));

        Assert.Equal("Invoices", Assert.Single(plan.Added).Table);
        Assert.Empty(plan.Removed);
        Assert.Equal("Orders", Assert.Single(plan.Changed).Current.Name);
    }

    [Fact]
    public void Nothing_to_do_builds_an_empty_script()
    {
        var script = PublicationChangeScriptBuilder.Build(Request([Current("Customers")], new ArticleSelection("dbo", "Customers")));

        Assert.Empty(script.Steps);
    }

    [Fact]
    public void Script_adds_first_and_removes_last_so_subscriptions_never_run_empty()
    {
        var script = PublicationChangeScriptBuilder.Build(Request(
            [Current("Customers"), Current("Orders")],
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" },
            new ArticleSelection("dbo", "Invoices")));

        Assert.Contains("snapshot_jobid", script.Steps[0].Sql);
        Assert.Equal("Add table dbo.Invoices", script.Steps[1].Description);
        Assert.Equal("Remove dbo.Orders to change its filters", script.Steps[2].Description);
        Assert.StartsWith("Add table dbo.Orders (rows where Amount > 1)", script.Steps[3].Description);
        Assert.Contains("@pre_creation_cmd = N'drop'", script.Steps[3].Sql);
        Assert.Equal("Stop replicating dbo.Customers", script.Steps[4].Description);
        Assert.Contains("sp_startpublication_snapshot", script.Steps[^1].Sql);
    }

    [Fact]
    public void Re_adding_a_table_refuses_when_a_subscriber_would_lose_its_subscription()
    {
        var script = PublicationChangeScriptBuilder.Build(Request(
            [Current("Customers"), Current("Orders")],
            new ArticleSelection("dbo", "Customers"),
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" }));

        var drop = script.Steps.Single(s => s.Description == "Remove dbo.Orders to change its filters");
        var guard = drop.Sql.IndexOf("RAISERROR", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < drop.Sql.IndexOf("sp_droparticle", StringComparison.Ordinal));
        Assert.Contains("oa.artid <> a.artid", drop.Sql);

        var plainRemove = ArticleScriptBuilder.DropArticle(TestData.Target(), "Sales", "Pub", "Orders", "Stop replicating dbo.Orders");
        Assert.DoesNotContain("RAISERROR", plainRemove.Sql);
    }

    [Fact]
    public void Existing_subscribers_get_every_table_that_is_added_or_added_again()
    {
        var script = PublicationChangeScriptBuilder.Build(Request(
            [Current("Customers"), Current("Orders")],
            new ArticleSelection("dbo", "Customers"),
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" },
            new ArticleSelection("dbo", "Invoices")));

        // Only needed with immediate_sync off, and in the same batch as the article, so it can't be left out.
        var adds = script.Steps.Where(s => s.Sql.Contains("sp_addarticle")).ToList();
        Assert.Equal(2, adds.Count);
        Assert.All(adds, add =>
        {
            Assert.Contains("name = N'Pub' AND immediate_sync = 0)\n    EXEC sys.sp_refreshsubscriptions @publication = N'Pub';", add.Sql);
            Assert.True(add.Sql.IndexOf("sp_refreshsubscriptions @publication = N'Pub'", StringComparison.Ordinal) > add.Sql.IndexOf("sp_articleview", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Changing_tables_refuses_when_a_subscriber_receives_only_some_of_them()
    {
        var script = PublicationChangeScriptBuilder.Build(Request(
            [Current("Customers"), Current("Orders")],
            new ArticleSelection("dbo", "Customers"),
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" }));

        // The check runs before the table is removed, and again before it is added.
        foreach (var (step, change) in new[] { (script.Steps[1], "sp_dropsubscription"), (script.Steps[2], "sp_addarticle") })
        {
            var check = step.Sql.IndexOf("@partial_subscriber IS NOT NULL", StringComparison.Ordinal);
            Assert.True(check > 0 && check < step.Sql.IndexOf(change, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void New_publications_have_no_subscribers_to_refresh()
    {
        var add = ArticleScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", ReplicationType.Transactional,
            new ArticleSelection("dbo", "Orders"), "Orders", ExistingTableAction.DropAndRecreate, publicationIsLive: false);

        Assert.DoesNotContain("sp_refreshsubscriptions", add.Sql);
        Assert.StartsWith("EXEC sys.sp_addarticle", add.Sql);
    }

    [Fact]
    public void The_only_table_is_changed_in_place_and_reinitializes_subscribers()
    {
        var request = Request([Current("Orders", filter: "Amount > 1", columns: ["Id", "Amount", "Note"])],
            new ArticleSelection("dbo", "Orders") { Columns = ["Id", "Amount"] });

        var plan = PublicationChangeScriptBuilder.Plan(request);
        Assert.True(plan.ReinitializesEverything);

        var script = PublicationChangeScriptBuilder.Build(request);
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_droparticle"));

        // The Log Reader Agent is paused around the change and always started again.
        var pause = script.Steps.FindIndex(s => s.Description == "Pause the Log Reader Agent");
        var resume = script.Steps.FindIndex(s => s.Description == "Start the Log Reader Agent again");
        var changeIndex = script.Steps.FindIndex(s => s.Sql.Contains("sp_articlecolumn"));
        Assert.True(pause >= 0 && pause < changeIndex && changeIndex < resume);
        Assert.True(script.Steps[resume].AlwaysRun);
        Assert.Contains("sp_start_job", script.Steps[resume].Sql);
        var change = Assert.Single(script.Steps, s => s.Sql.Contains("sp_articlecolumn"));
        Assert.Contains("@column = N'Id'", change.Sql);
        Assert.Contains("c.name NOT IN (N'Id', N'Amount')", change.Sql);
        Assert.Contains("@operation = N'drop'", change.Sql);
        Assert.Contains("@filter_name = NULL", change.Sql);
        Assert.Contains("@force_reinit_subscription = 1", change.Sql);
        Assert.True(change.Sql.IndexOf("sp_articlefilter", StringComparison.Ordinal) < change.Sql.IndexOf("sp_articleview", StringComparison.Ordinal));
        Assert.Contains("reinitialize", change.Description);
    }

    [Fact]
    public void In_place_change_back_to_all_columns_adds_them_all()
    {
        var script = PublicationChangeScriptBuilder.Build(Request([Current("Orders", columns: ["Id"])],
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" }));

        var change = Assert.Single(script.Steps, s => s.Sql.Contains("sp_articlecolumn"));
        Assert.Contains("@column = NULL", change.Sql);
        Assert.DoesNotContain("columns_to_drop", change.Sql);
        Assert.Contains("@filter_clause = N'Amount > 1'", change.Sql);
    }

    [Fact]
    public void Adding_a_table_lets_the_only_table_be_re_added_instead()
    {
        var plan = PublicationChangeScriptBuilder.Plan(Request([Current("Orders")],
            new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 1" },
            new ArticleSelection("dbo", "Invoices")));

        Assert.False(plan.ReinitializesEverything);
    }

    [Fact]
    public void Only_removing_tables_needs_no_snapshot()
    {
        var script = PublicationChangeScriptBuilder.Build(Request([Current("Customers"), Current("Orders")], new ArticleSelection("dbo", "Orders")));

        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_startpublication_snapshot"));
    }

    [Fact]
    public void Changed_tables_keep_their_article_and_destination_names()
    {
        var current = new ArticleInfo("dbo_Orders", "dbo", "Orders", "rpt", "OrdersCopy", null, null, 1);
        var script = PublicationChangeScriptBuilder.Build(Request([current, Current("Customers")],
            new ArticleSelection("dbo", "Orders") { RowFilter = "Id > 1" }, new ArticleSelection("dbo", "Customers")));

        var add = script.Steps.Single(s => s.Sql.Contains("sp_addarticle"));
        Assert.Contains("@article = N'dbo_Orders'", add.Sql);
        Assert.Contains("@destination_owner = N'rpt'", add.Sql);
        Assert.Contains("@destination_table = N'OrdersCopy'", add.Sql);
    }

    [Fact]
    public void A_publication_needs_at_least_one_table() =>
        Assert.Throws<ArgumentException>(() => PublicationChangeScriptBuilder.Build(Request([Current("Customers")])));

    [Fact]
    public void Merge_publications_are_not_changed_here() =>
        Assert.Throws<NotSupportedException>(() => PublicationChangeScriptBuilder.Build(Request([Current("Customers")], new ArticleSelection("dbo", "Customers")) with { Type = ReplicationType.Merge }));

    [Fact]
    public void Invalid_filters_are_rejected_before_any_sql_is_built() =>
        Assert.Throws<ArgumentException>(() => PublicationChangeScriptBuilder.Build(Request([Current("Customers")], new ArticleSelection("dbo", "Customers") { RowFilter = "1 = 1; DROP TABLE x" })));
}
