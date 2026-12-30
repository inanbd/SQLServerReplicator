using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Unit;

public class MergePublicationTests
{
    private static PublicationRequest Request(MergeOptions? options = null, params ArticleSelection[] articles) => new()
    {
        Publisher = TestData.Target(),
        Database = "Sales",
        PublicationName = "Sales_Merge",
        Type = ReplicationType.Merge,
        Articles = articles.Length > 0 ? articles : [new ArticleSelection("dbo", "Customers") { HasIdentity = true }, new ArticleSelection("dbo", "Orders")],
        Merge = options ?? MergeOptions.Default,
    };

    [Fact]
    public void Merge_publication_steps()
    {
        var script = PublicationScriptBuilder.Build(Request());

        Assert.Equal(
        [
            "EXEC sys.sp_replicationdboption",
            "EXEC sys.sp_addmergepublication",
            "EXEC sys.sp_addpublication_snapshot",
            "EXEC sys.sp_addmergearticle",
            "EXEC sys.sp_addmergearticle",
            "DECLARE @job_id uniqueidentifier, @running bit = 0;", // then sp_startpublication_snapshot
        ], script.Steps.Select(s => s.Sql.Split('\n')[0]).ToList());
        Assert.Contains("@optname = N'merge publish'", script.Steps[0].Sql);
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("logreader", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Publication_uses_the_chosen_retention_and_logs_conflicts_at_the_publisher()
    {
        var sql = PublicationScriptBuilder.Build(Request(new MergeOptions { RetentionDays = 30 })).Steps[1].Sql;

        Assert.Contains("@retention = 30", sql);
        Assert.Contains("@conflict_retention = 30", sql);
        Assert.Contains("@conflict_logging = N'publisher'", sql);
        Assert.Contains("@replicate_ddl = 1", sql);
    }

    [Fact]
    public void Existing_merge_publishing_is_not_enabled_twice()
    {
        var script = PublicationScriptBuilder.Build(Request() with { EnableDatabaseForPublishing = false });
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_replicationdboption"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public void Retention_must_be_sensible(int days) =>
        Assert.Throws<ArgumentException>(() => PublicationScriptBuilder.Build(Request(new MergeOptions { RetentionDays = days })));

    [Fact]
    public void Identity_tables_get_automatic_identity_ranges()
    {
        var steps = PublicationScriptBuilder.Build(Request()).Steps;
        var customers = steps.Single(s => s.Sql.Contains("@source_object = N'Customers'"));
        var orders = steps.Single(s => s.Sql.Contains("@source_object = N'Orders'"));

        Assert.Contains("@identityrangemanagementoption = N'auto'", customers.Sql);
        Assert.Contains("@identity_range = 1000", customers.Sql);
        Assert.Contains("@identityrangemanagementoption = N'none'", orders.Sql);
        Assert.DoesNotContain("@identity_range", orders.Sql);
    }

    [Fact]
    public void Filters_become_a_subset_filter_and_a_vertical_partition()
    {
        var article = new ArticleSelection("dbo", "Orders") { RowFilter = " [Region] = N'EU' ", Columns = ["Id", "Amount"] };
        var step = MergeScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", article, "Orders", ExistingTableAction.DropAndRecreate, MergeOptions.Default);

        Assert.Contains("@subset_filterclause = N'[Region] = N''EU'''", step.Sql);
        Assert.Contains("@vertical_partition = N'true'", step.Sql);
        Assert.Equal(2, CountOf(step.Sql, "sp_mergearticlecolumn"));
        Assert.Contains("@column = N'Amount'", step.Sql);
        Assert.Contains("rows where [Region] = N'EU' · 2 columns", step.Description);
    }

    [Fact]
    public void Unfiltered_articles_publish_everything()
    {
        var step = MergeScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", new ArticleSelection("dbo", "Orders"), "Orders", ExistingTableAction.Keep, MergeOptions.Default);

        Assert.DoesNotContain("subset_filterclause", step.Sql);
        Assert.DoesNotContain("sp_mergearticlecolumn", step.Sql);
        Assert.Contains("@vertical_partition = N'false'", step.Sql);
        Assert.Contains("@pre_creation_cmd = N'none'", step.Sql);
        Assert.Contains("@stream_blob_columns = N'false'", step.Sql);
    }

    [Fact]
    public void Conflict_policy_and_tracking_level_are_set_per_article()
    {
        var publisherWins = MergeScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", new ArticleSelection("dbo", "T"), "T", ExistingTableAction.DropAndRecreate, MergeOptions.Default);
        var subscriberWins = MergeScriptBuilder.AddArticle(TestData.Target(), "Sales", "Pub", new ArticleSelection("dbo", "T"), "T", ExistingTableAction.DropAndRecreate,
            new MergeOptions { ConflictPolicy = MergeConflictPolicy.SubscriberWins, ColumnLevelTracking = true });

        Assert.DoesNotContain("article_resolver", publisherWins.Sql);
        Assert.Contains("@column_tracking = N'false'", publisherWins.Sql);
        Assert.Contains($"@article_resolver = N'{MergeScriptBuilder.SubscriberWinsResolver}'", subscriberWins.Sql);
        Assert.Contains("@column_tracking = N'true'", subscriberWins.Sql);
    }

    private static int CountOf(string text, string value) => text.Split(value).Length - 1;
}

public class MergeSubscriptionTests
{
    private static readonly ScriptTarget Publisher = TestData.Target("PUB");
    private static readonly ScriptTarget Subscriber = TestData.Target("SUB");

    private static SubscriptionRequest Request(SubscriptionKind kind = SubscriptionKind.Push) => new()
    {
        Publisher = Publisher,
        PublisherReplicationName = "PUB",
        PublisherDatabase = "Sales",
        Publication = "Sales_Merge",
        PublicationType = ReplicationType.Merge,
        Subscriber = Subscriber,
        SubscriberReplicationName = "SUB",
        SubscriberDatabase = "Branch",
        Kind = kind,
        DistributorReplicationName = "PUB",
    };

    [Fact]
    public void Push_subscription_registers_the_subscriber_and_creates_a_merge_agent()
    {
        var script = SubscriptionScriptBuilder.Build(Request());

        Assert.Equal(2, script.Steps.Count);
        Assert.All(script.Steps, s => Assert.Equal(Publisher, s.Target));
        Assert.Contains("sp_addmergesubscription", script.Steps[0].Sql);
        Assert.Contains("@subscription_type = N'push'", script.Steps[0].Sql);
        Assert.Contains("@subscriber_type = N'local'", script.Steps[0].Sql);
        Assert.Contains("@sync_type = N'automatic'", script.Steps[0].Sql);
        Assert.Contains("sp_addmergepushsubscription_agent", script.Steps[1].Sql);
        Assert.Contains("@frequency_type = 64", script.Steps[1].Sql);
        Assert.Contains("Merge Agent", script.Steps[1].Description);
    }

    [Fact]
    public void Subscriber_passwords_are_parameters()
    {
        var script = SubscriptionScriptBuilder.Build(Request() with { SubscriberConnection = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl", "S3cret!") });

        var agent = script.Steps[1];
        Assert.DoesNotContain("S3cret!", agent.Sql);
        Assert.Contains("@subscriber_login = N'repl'", agent.Sql);
        Assert.Single(agent.Secrets);
    }

    [Fact]
    public void Pull_subscription_creates_the_agent_at_the_subscriber_then_registers_it()
    {
        var script = SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with { Initialization = InitializationMode.ReplicationSupportOnly });

        Assert.Equal(3, script.Steps.Count);
        Assert.Contains("sp_addmergepullsubscription\n", script.Steps[0].Sql + "\n");
        Assert.Equal(Subscriber, script.Steps[0].Target);
        Assert.Equal("Branch", script.Steps[0].Database);
        Assert.Contains("sp_addmergepullsubscription_agent", script.Steps[1].Sql);
        Assert.Contains("@distributor = N'PUB'", script.Steps[1].Sql);
        Assert.Contains("@publisher_security_mode = 1", script.Steps[1].Sql);
        Assert.Equal(Publisher, script.Steps[2].Target);
        Assert.Contains("@subscription_type = N'pull'", script.Steps[2].Sql);
        // Merge's "subscriber already has the data" is sync type none.
        Assert.All(new[] { script.Steps[0], script.Steps[2] }, s => Assert.Contains("@sync_type = N'none'", s.Sql));
    }

    [Fact]
    public void Pull_agent_with_sql_logins_gets_a_master_key_and_both_passwords_as_parameters()
    {
        var login = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl", "S3cret!");
        var script = SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with { DistributorConnection = login });

        Assert.Contains("MASTER KEY", script.Steps[1].Sql);
        var agent = script.Steps[2];
        Assert.DoesNotContain("S3cret!", agent.Sql);
        Assert.Contains("@distributor_login = N'repl'", agent.Sql);
        Assert.Contains("@publisher_login = N'repl'", agent.Sql);
        Assert.Equal(2, agent.Secrets.Count);
    }
}

public class MergeMaintenanceTests
{
    private static readonly ScriptTarget Publisher = TestData.Target("PUB");
    private static readonly ScriptTarget Subscriber = TestData.Target("SUB");

    [Fact]
    public void Reinitializing_uploads_the_subscribers_changes_first()
    {
        var script = MaintenanceScriptBuilder.Reinitialize(Publisher, "Sales", "Pub", "SUB", "Branch", ReplicationType.Merge);

        Assert.Contains("sp_reinitmergesubscription", script.Steps[0].Sql);
        Assert.Contains("@upload_first = N'true'", script.Steps[0].Sql);
        Assert.Contains("sp_startpublication_snapshot", script.Steps[1].Sql);
    }

    [Fact]
    public void Removing_a_push_subscription_cleans_up_the_subscriber()
    {
        var script = MaintenanceScriptBuilder.DropSubscription(Publisher, "PUB", "Sales", "Pub", "SUB", "Branch", SubscriptionKind.Push, Subscriber, ReplicationType.Merge);

        Assert.Equal(3, script.Steps.Count);
        Assert.Contains("snapshot_jobid", script.Steps[0].Sql);
        Assert.Contains("sp_dropmergesubscription", script.Steps[1].Sql);
        Assert.Contains("@subscription_type = N'push'", script.Steps[1].Sql);
        Assert.Contains("sp_mergesubscription_cleanup", script.Steps[2].Sql);
        Assert.Equal(Subscriber, script.Steps[2].Target);
        Assert.True(script.Steps[2].ContinueOnError);
    }

    [Fact]
    public void Removing_a_pull_subscription_starts_at_the_subscriber()
    {
        var script = MaintenanceScriptBuilder.DropSubscription(Publisher, "PUB", "Sales", "Pub", "SUB", "Branch", SubscriptionKind.Pull, Subscriber, ReplicationType.Merge);

        Assert.Contains("sp_dropmergepullsubscription", script.Steps[1].Sql);
        Assert.Equal(Subscriber, script.Steps[1].Target);
        Assert.Contains("@subscription_type = N'pull'", script.Steps[2].Sql);
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_mergesubscription_cleanup"));
    }

    [Fact]
    public void Removing_a_publication_removes_every_subscription_first()
    {
        var script = MaintenanceScriptBuilder.DropPublication(Publisher, "Sales", "Pub", ReplicationType.Merge);

        Assert.Equal(4, script.Steps.Count);
        Assert.Contains("snapshot_jobid", script.Steps[0].Sql);
        Assert.Contains("s.subid <> s.pubid", script.Steps[1].Sql);
        Assert.Contains("sp_dropmergesubscription", script.Steps[1].Sql);
        Assert.Contains("sp_dropmergepublication", script.Steps[2].Sql);
        Assert.Contains("@optname = N'merge publish', @value = N'false'", script.Steps[3].Sql);
        Assert.Contains("[Sales].dbo.sysmergepublications", script.Steps[3].Sql);
    }

    [Fact]
    public void The_snapshot_guard_works_for_both_kinds_of_publication()
    {
        var sql = MaintenanceScriptBuilder.SnapshotAgentGuard(Publisher, "Sales", "Pub", stop: false).Sql;

        Assert.Contains("OBJECT_ID(N'dbo.syspublications', N'U')", sql);
        Assert.Contains("OBJECT_ID(N'dbo.sysmergepublications', N'U')", sql);
    }

    [Theory]
    [InlineData(ReplicationType.Merge, "MSmerge_replinfo")]
    [InlineData(ReplicationType.Transactional, "MSsubscription_properties")]
    public void Pull_agents_are_found_at_the_subscriber(ReplicationType type, string metadata)
    {
        var start = MaintenanceScriptBuilder.StartPullAgent(Subscriber, "Branch", "PUB", "Sales", "Pub", type).Steps.Single();
        var stop = MaintenanceScriptBuilder.StopPullAgent(Subscriber, "Branch", "PUB", "Sales", "Pub", type).Steps.Single();

        Assert.All(new[] { start, stop }, step =>
        {
            Assert.Equal(Subscriber, step.Target);
            Assert.Equal("Branch", step.Database);
            Assert.Contains(metadata, step.Sql);
            Assert.Contains("RAISERROR", step.Sql);
        });
        Assert.Contains("sp_start_job", start.Sql);
        Assert.Contains("sp_stop_job", stop.Sql);
    }
}

public class MergeConflictTests
{
    private static MergeConflict Conflict(int type = 1, string? conflictTable = "MSmerge_conflict_Pub_Orders", string table = "Orders") =>
        new("Orders", "dbo", table, conflictTable, Guid.Parse("7aa1433e-f36b-1410-86ed-00b570190421"), "SUB.Branch",
            Guid.Parse("e614bdec-21cc-4d2c-acc3-b39601ab4691"), type, "The same row was updated at both.", DateTime.Now);

    private static MergeConflictDetail Detail(MergeConflict? conflict = null) => new(conflict ?? Conflict(), "rowguid", true, true,
    [
        new("Id", "1", "1", CanApply: false),
        new("Amount", "91.00", "11.00", CanApply: true),
        new("Note]x", "a", "b", CanApply: true),
        new("rowguid", "g", "g", CanApply: false),
    ]);

    [Fact]
    public void Dismissing_removes_the_conflict_record_and_the_losing_row()
    {
        var sql = MergeScriptBuilder.DismissConflict(TestData.Target(), "Sales", Conflict()).Steps.Single().Sql;

        // Only this subscriber's: another one's change to the same row may have lost too.
        Assert.Contains("DELETE dbo.[MSmerge_conflict_Pub_Orders] WHERE $ROWGUID = '7aa1433e-f36b-1410-86ed-00b570190421' " +
                        "AND origin_datasource_id = 'e614bdec-21cc-4d2c-acc3-b39601ab4691';", sql);
        Assert.Contains("WHERE rowguid = '7aa1433e-f36b-1410-86ed-00b570190421' AND origin_datasource = N'SUB.Branch'", sql);
        Assert.True(sql.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal) < sql.IndexOf("DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public void Delete_conflicts_without_a_conflict_table_are_found_by_their_table()
    {
        var sql = MergeScriptBuilder.DismissConflict(TestData.Target(), "Sales", Conflict(4, conflictTable: null)).Steps.Single().Sql;

        Assert.DoesNotContain("$ROWGUID", sql);
        Assert.Contains("DELETE dbo.MSmerge_conflicts_info", sql);
        Assert.Contains("OBJECT_ID(N'[dbo].[Orders]')", sql);
    }

    [Fact]
    public void Applying_the_losing_version_updates_only_ordinary_columns_in_one_transaction()
    {
        var sql = MergeScriptBuilder.ApplyLosingVersion(TestData.Target(), "Sales", Detail()).Steps.Single().Sql;

        Assert.Contains("BEGIN TRANSACTION", sql);
        Assert.Contains("t.[Amount] = c.[Amount]", sql);
        Assert.Contains("t.[Note]]x] = c.[Note]]x]", sql);
        Assert.DoesNotContain("t.[Id] =", sql);
        Assert.DoesNotContain("t.[rowguid] = c", sql);
        Assert.Contains("JOIN dbo.[MSmerge_conflict_Pub_Orders] AS c ON c.[rowguid] = t.[rowguid]", sql);
        Assert.Contains("c.origin_datasource_id = 'e614bdec-21cc-4d2c-acc3-b39601ab4691'", sql);
        Assert.Contains("ROLLBACK TRANSACTION", sql);
        Assert.True(sql.IndexOf("DELETE dbo.MSmerge_conflicts_info", StringComparison.Ordinal) < sql.IndexOf("COMMIT TRANSACTION", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_update_conflicts_with_both_versions_can_be_reversed()
    {
        Assert.True(Detail().CanApplyLosingVersion);
        Assert.False(Detail(Conflict(4)).CanApplyLosingVersion);
        Assert.False((Detail() with { WinningRowExists = false }).CanApplyLosingVersion);
        Assert.Throws<InvalidOperationException>(() => MergeScriptBuilder.ApplyLosingVersion(TestData.Target(), "Sales", Detail(Conflict(3))));
    }

    [Theory]
    [InlineData(1, "Changed in two places")]
    [InlineData(4, "the change won")]
    [InlineData(99, "Conflict type 99")]
    public void Conflict_types_are_described(int type, string expected) => Assert.Contains(expected, MergeConflictText.Describe(type));

    [Fact]
    public void Values_are_formatted_for_display()
    {
        Assert.Null(MergeConflictReader.Format(null));
        Assert.Equal("0x0A0B", MergeConflictReader.Format(new byte[] { 10, 11 }));
        Assert.Equal("12.50", MergeConflictReader.Format(12.50m));
        Assert.Equal("2026-12-14 10:30:00", MergeConflictReader.Format(new DateTime(2026, 12, 14, 10, 30, 0)));
        Assert.EndsWith("…", MergeConflictReader.Format(new string('x', 5000)));
    }
}

public class MergeEligibilityTests
{
    private static TableInfo Table(bool pk = true, int columns = 5) =>
        new("dbo", "T", pk, 0, false, false, false, false, false, false, ColumnCount: columns);

    [Fact]
    public void Tables_without_a_primary_key_can_be_merge_published() =>
        Assert.True(ArticleEligibility.Evaluate(Table(pk: false), ReplicationType.Merge).IsSupported);

    [Fact]
    public void Merge_has_a_column_limit()
    {
        Assert.True(ArticleEligibility.Evaluate(Table(columns: 246), ReplicationType.Merge).IsSupported);
        var tooWide = ArticleEligibility.Evaluate(Table(columns: 247), ReplicationType.Merge);
        Assert.False(tooWide.IsSupported);
        Assert.Contains("246", tooWide.Reason);
        Assert.True(ArticleEligibility.Evaluate(Table(columns: 247), ReplicationType.Transactional).IsSupported);
    }

    private static readonly IReadOnlyList<ColumnInfo> Columns =
    [
        new("Id", "int", false, true, false, false, false),
        new("Name", "nvarchar(50)", false, false, false, false, false),
        new("Created", "datetime2(7)", false, false, false, false, HasDefault: true),
        new("Note", "nvarchar(max)", true, false, false, false, false),
        new("Version", "timestamp", false, false, false, false, false),
    ];

    [Fact]
    public void Merge_column_filters_keep_not_null_columns_without_a_default()
    {
        Assert.True(Columns[1].IsRequiredFor(ReplicationType.Merge));
        Assert.False(Columns[1].IsRequiredFor(ReplicationType.Transactional));
        Assert.False(Columns[2].IsRequiredFor(ReplicationType.Merge));
        Assert.False(Columns[4].IsRequiredFor(ReplicationType.Merge));
        Assert.True(Columns[4].IsRequiredFor(ReplicationType.Transactional)); // SQL Server replicates a rowversion whatever is chosen.

        Assert.Null(FilterRules.ValidateColumns(Columns, ["Id"], ReplicationType.Transactional));
        Assert.Contains("Name", FilterRules.ValidateColumns(Columns, ["Id"], ReplicationType.Merge));
        Assert.Null(FilterRules.ValidateColumns(Columns, ["Id", "Name"], ReplicationType.Merge));
    }

    [Fact]
    public void Articles_remember_identity_columns() =>
        Assert.True(ArticleSelection.From(Table() with { HasIdentity = true }).HasIdentity);

    [Fact]
    public void Merge_can_now_be_set_up() => Assert.True(ReplicationType.Merge.IsSetupSupported());
}
