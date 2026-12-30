using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class DistributionScriptBuilderTests
{
    [Fact]
    public void Sets_up_the_server_as_its_own_distributor_in_order()
    {
        var script = DistributionScriptBuilder.Build(new DistributionSetupRequest
        {
            Server = TestData.Target(),
            ReplicationName = "SQL01",
            SnapshotFolder = @"C:\ReplData",
        });

        var sql = script.Steps.Select(s => s.Sql).ToList();
        Assert.Contains("sp_adddistributor", sql[0]);
        Assert.Contains("sp_adddistributiondb", sql[1]);
        Assert.Contains("CREATE MASTER KEY", sql[2]);
        Assert.Equal("distribution", script.Steps[2].Database);
        Assert.Contains("xp_create_subdir", sql[3]);
        Assert.True(script.Steps[3].ContinueOnError);
        Assert.Contains("sp_adddistpublisher", sql[^1]);
        Assert.Contains(@"@working_directory = N'C:\ReplData'", sql[^1]);
    }

    [Fact]
    public void Running_a_distribution_setup_again_does_only_what_is_missing()
    {
        var steps = DistributionScriptBuilder.Build(new DistributionSetupRequest { Server = TestData.Target(), ReplicationName = "SQL01", SnapshotFolder = @"C:\ReplData" }).Steps;

        Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM sys.servers WHERE is_distributor = 1)", steps[0].Sql);
        Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM msdb.dbo.MSdistributiondbs WHERE name = N'distribution')", steps[1].Sql);
        Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM msdb.dbo.MSdistpublishers WHERE UPPER(name) = UPPER(N'SQL01'))", steps[^1].Sql);
        Assert.All(new[] { steps[0], steps[1], steps[^1] }, s => Assert.Single(s.Sql.Split("EXEC ")[1..]));
    }

    [Fact]
    public void Master_key_can_be_skipped()
    {
        var script = DistributionScriptBuilder.Build(new DistributionSetupRequest
        {
            Server = TestData.Target(),
            ReplicationName = "SQL01",
            SnapshotFolder = @"C:\ReplData",
            CreateMasterKey = false,
        });

        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("MASTER KEY"));
    }

    [Fact]
    public void Master_key_password_is_random_strong_and_never_shown()
    {
        var a = DistributionScriptBuilder.CreateMasterKeyStep(TestData.Target(), "distribution");
        var b = DistributionScriptBuilder.CreateMasterKeyStep(TestData.Target(), "distribution");

        var secretA = Assert.Single(a.Secrets);
        Assert.NotEqual(secretA.Value, Assert.Single(b.Secrets).Value);
        Assert.True(secretA.Value.Length >= 40);
        Assert.DoesNotContain(secretA.Value, a.Sql);
        Assert.DoesNotContain(secretA.Value, a.DisplaySql);
        Assert.Contains("IF NOT EXISTS", a.Sql);
        Assert.Contains(secretA.ParameterName, a.Sql);
        Assert.DoesNotContain("@key_password", a.Sql);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\DATA\", @"C:\Program Files\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\ReplData")]
    [InlineData(@"D:\SQLData", @"D:\ReplData")]
    [InlineData("/var/opt/mssql/data/", "/var/opt/mssql/ReplData")]
    [InlineData(null, @"C:\ReplData")]
    public void Suggests_a_snapshot_folder_next_to_the_data_folder(string? dataPath, string expected)
    {
        Assert.Equal(expected, DistributionScriptBuilder.SuggestSnapshotFolder(dataPath));
    }
}

public class PublicationScriptBuilderTests
{
    private static PublicationRequest Request(ReplicationType type = ReplicationType.Transactional) => new()
    {
        Publisher = TestData.Target(),
        Database = "Sales",
        PublicationName = "Sales_Publication",
        Type = type,
        Articles = [TestData.Article("dbo", "Customers"), TestData.Article("dbo", "Orders"), TestData.Article("archive", "Orders")],
    };

    [Fact]
    public void Transactional_publication_steps()
    {
        var script = PublicationScriptBuilder.Build(Request());

        var descriptions = script.Steps.Select(s => s.Sql.Split('\n')[0]).ToList();
        Assert.Equal(
        [
            "EXEC sys.sp_replicationdboption",
            "EXEC sys.sp_addlogreader_agent",
            "EXEC sys.sp_addpublication",
            "EXEC sys.sp_addpublication_snapshot",
            "EXEC sys.sp_addarticle",
            "EXEC sys.sp_addarticle",
            "EXEC sys.sp_addarticle",
            "DECLARE @job_id uniqueidentifier, @running bit = 0;", // then sp_startpublication_snapshot
        ], descriptions);
        Assert.Equal("master", script.Steps[0].Database);
        Assert.All(script.Steps.Skip(1), s => Assert.Equal("Sales", s.Database));

        var publication = script.Steps[2].Sql;
        Assert.Contains("@sync_method = N'concurrent'", publication);
        Assert.Contains("@repl_freq = N'continuous'", publication);
        Assert.Contains("@replicate_ddl = 1", publication);
    }

    [Fact]
    public void Snapshot_publication_has_no_log_reader_and_uses_native_bcp()
    {
        var script = PublicationScriptBuilder.Build(Request(ReplicationType.Snapshot));

        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_addlogreader_agent"));
        Assert.Contains(script.Steps, s => s.Sql.Contains("@sync_method = N'native'") && s.Sql.Contains("@repl_freq = N'snapshot'"));
        Assert.All(script.Steps.Where(s => s.Sql.Contains("sp_addarticle")), s =>
        {
            Assert.Contains("0x000000000803509D", s.Sql);
            Assert.DoesNotContain("@ins_cmd", s.Sql);
        });
    }

    [Fact]
    public void Transactional_articles_use_generated_procedures()
    {
        var article = PublicationScriptBuilder.Build(Request()).Steps.First(s => s.Sql.Contains("sp_addarticle")).Sql;

        Assert.Contains("0x000000000803509F", article);
        Assert.Contains("@ins_cmd = N'CALL [sp_MSins_dboCustomers]'", article);
        Assert.Contains("@upd_cmd = N'SCALL [sp_MSupd_dboCustomers]'", article);
        Assert.Contains("@identityrangemanagementoption = N'manual'", article);
    }

    [Fact]
    public void Tables_with_the_same_name_in_different_schemas_get_unique_article_names()
    {
        var names = PublicationScriptBuilder.AssignArticleNames(Request().Articles).Select(x => x.Name).ToList();

        Assert.Equal(["Customers", "dbo_Orders", "archive_Orders"], names);
    }

    [Fact]
    public void Existing_steps_can_be_skipped_when_the_database_is_already_published()
    {
        var script = PublicationScriptBuilder.Build(Request() with
        {
            EnableDatabaseForPublishing = false,
            CreateLogReaderAgent = false,
            StartSnapshotNow = false,
        });

        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_replicationdboption"));
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_addlogreader_agent"));
        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("sp_startpublication_snapshot"));
    }

    [Fact]
    public void On_demand_snapshot_agent_uses_frequency_type_1()
    {
        var snapshotAgent = PublicationScriptBuilder.Build(Request()).Steps.Single(s => s.Sql.Contains("sp_addpublication_snapshot")).Sql;

        Assert.Contains("@frequency_type = 1,", snapshotAgent);
    }

    [Fact]
    public void Existing_table_action_maps_to_pre_creation_cmd()
    {
        var keep = PublicationScriptBuilder.Build(Request() with { ExistingTableAction = ExistingTableAction.Keep });
        var truncate = PublicationScriptBuilder.Build(Request() with { ExistingTableAction = ExistingTableAction.Truncate });

        Assert.Contains("@pre_creation_cmd = N'none'", keep.Steps.First(s => s.Sql.Contains("sp_addarticle")).Sql);
        Assert.Contains("@pre_creation_cmd = N'truncate'", truncate.Steps.First(s => s.Sql.Contains("sp_addarticle")).Sql);
    }

    [Fact]
    public void Windows_agent_account_password_is_a_parameter()
    {
        var script = PublicationScriptBuilder.Build(Request() with
        {
            AgentSecurity = new AgentSecurity(AgentAccountMode.WindowsAccount, @"CORP\svc-repl", "P@ssw0rd!"),
        });

        var logReader = script.Steps.Single(s => s.Sql.Contains("sp_addlogreader_agent"));
        Assert.Contains(@"@job_login = N'CORP\svc-repl'", logReader.Sql);
        Assert.DoesNotContain("P@ssw0rd!", logReader.Sql);
        Assert.DoesNotContain("P@ssw0rd!", script.ToDisplayText());
        Assert.Equal("P@ssw0rd!", Assert.Single(logReader.Secrets).Value);
        Assert.Contains(ScriptStep.MaskedSecret, logReader.DisplaySql);
    }

    [Fact]
    public void Peer_to_peer_publications_are_rejected_for_now()
    {
        Assert.ThrowsAny<Exception>(() => PublicationScriptBuilder.Build(Request(ReplicationType.PeerToPeer)));
    }

    [Fact]
    public void A_publication_needs_at_least_one_table()
    {
        Assert.ThrowsAny<Exception>(() => PublicationScriptBuilder.Build(Request() with { Articles = [] }));
    }
}

public class SubscriptionScriptBuilderTests
{
    private static readonly ScriptTarget Publisher = TestData.Target("PUB");
    private static readonly ScriptTarget Subscriber = TestData.Target("SUB");

    private static SubscriptionRequest Request(SubscriptionKind kind = SubscriptionKind.Push) => new()
    {
        Publisher = Publisher,
        PublisherReplicationName = "PUB",
        PublisherDatabase = "Sales",
        Publication = "Sales_Publication",
        Subscriber = Subscriber,
        SubscriberReplicationName = "SUB",
        SubscriberDatabase = "Sales",
        Kind = kind,
        DistributorReplicationName = "PUB",
    };

    [Fact]
    public void Push_subscription_runs_at_the_publisher()
    {
        var script = SubscriptionScriptBuilder.Build(Request());

        Assert.Equal(2, script.Steps.Count);
        Assert.All(script.Steps, s => Assert.Equal(Publisher, s.Target));
        Assert.Contains("@subscription_type = N'Push'", script.Steps[0].Sql);
        Assert.Contains("@sync_type = N'automatic'", script.Steps[0].Sql);
        Assert.Contains("sp_addpushsubscription_agent", script.Steps[1].Sql);
        Assert.Contains("@frequency_type = 64", script.Steps[1].Sql);
        Assert.Contains("@subscriber_security_mode = 1", script.Steps[1].Sql);
    }

    [Fact]
    public void Creates_the_subscriber_database_first_when_asked()
    {
        var script = SubscriptionScriptBuilder.Build(Request() with { CreateSubscriberDatabase = true });

        Assert.Equal(Subscriber, script.Steps[0].Target);
        Assert.Contains("IF DB_ID(N'Sales') IS NULL", script.Steps[0].Sql);
        Assert.Contains("CREATE DATABASE [Sales]", script.Steps[0].Sql);
    }

    [Fact]
    public void Sql_login_for_subscriber_is_passed_as_a_secret()
    {
        var script = SubscriptionScriptBuilder.Build(Request() with
        {
            SubscriberConnection = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl_agent", "s3cret!"),
        });

        var agent = script.Steps[1];
        Assert.Contains("@subscriber_security_mode = 0", agent.Sql);
        Assert.Contains("@subscriber_login = N'repl_agent'", agent.Sql);
        Assert.DoesNotContain("s3cret!", agent.Sql);
        Assert.Contains(agent.Secrets, s => s.Value == "s3cret!");
    }

    [Fact]
    public void Initialization_without_snapshot_uses_replication_support_only()
    {
        var script = SubscriptionScriptBuilder.Build(Request() with { Initialization = InitializationMode.ReplicationSupportOnly });

        Assert.Contains("@sync_type = N'replication support only'", script.Steps[0].Sql);
    }

    [Fact]
    public void Pull_subscription_runs_at_the_subscriber_then_registers_at_the_publisher()
    {
        var script = SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull));

        Assert.Equal(3, script.Steps.Count);
        Assert.Equal(Subscriber, script.Steps[0].Target);
        Assert.Contains("sp_addpullsubscription", script.Steps[0].Sql);
        Assert.Equal(Subscriber, script.Steps[1].Target);
        Assert.Contains("sp_addpullsubscription_agent", script.Steps[1].Sql);
        Assert.Contains("@distributor = N'PUB'", script.Steps[1].Sql);
        Assert.Equal(Publisher, script.Steps[2].Target);
        Assert.Contains("@subscription_type = N'pull'", script.Steps[2].Sql);
    }

    [Fact]
    public void Pull_with_sql_login_to_distributor_adds_a_master_key_at_the_subscriber()
    {
        var script = SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with
        {
            DistributorConnection = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl", "pw"),
        });

        Assert.Contains(script.Steps, s => s.Target == Subscriber && s.Database == "Sales" && s.Sql.Contains("CREATE MASTER KEY"));
        Assert.Contains("@distributor_security_mode = 0", script.Steps.Single(s => s.Sql.Contains("sp_addpullsubscription_agent")).Sql);
    }

    [Fact]
    public void Snapshot_pull_agent_declares_the_publication_type()
    {
        var script = SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with { PublicationType = ReplicationType.Snapshot });

        Assert.Contains("@publication_type = 1", script.Steps.Single(s => s.Sql.Contains("sp_addpullsubscription_agent")).Sql);
    }

    [Fact]
    public void On_demand_distribution_agent_uses_frequency_type_2()
    {
        var script = SubscriptionScriptBuilder.Build(Request() with { Schedule = AgentSchedule.OnDemand });

        Assert.Contains("@frequency_type = 2,", script.Steps[1].Sql);
    }

    [Fact]
    public void Pull_needs_a_registered_subscriber_and_distributor()
    {
        Assert.Throws<ArgumentException>(() => SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with { Subscriber = null }));
        Assert.Throws<ArgumentException>(() => SubscriptionScriptBuilder.Build(Request(SubscriptionKind.Pull) with { DistributorReplicationName = null }));
    }

    [Fact]
    public void Peer_to_peer_subscriptions_are_not_supported_yet()
    {
        Assert.Throws<NotSupportedException>(() => SubscriptionScriptBuilder.Build(Request() with { PublicationType = ReplicationType.PeerToPeer }));
    }
}

public class MaintenanceScriptBuilderTests
{
    private static int IndexOf(ReplicationScript script, string text) =>
        script.Steps.FindIndex(s => s.Sql.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void Drop_publication_runs_its_steps_in_a_safe_order()
    {
        var script = MaintenanceScriptBuilder.DropPublication(TestData.Target(), "Sales", "Sales_Publication");

        Assert.Equal(5, script.Steps.Count);
        Assert.Equal(0, IndexOf(script, "snapshot_jobid"));
        Assert.Equal(1, IndexOf(script, "IF EXISTS (SELECT 1 FROM dbo.syssubscriptions"));
        Assert.Equal(2, IndexOf(script, "sp_helplogreader_agent"));
        Assert.Equal(3, IndexOf(script, "sp_droppublication"));
        Assert.Equal(4, IndexOf(script, "IF NOT EXISTS (SELECT 1 FROM dbo.syspublications)"));
        Assert.Contains("@subscriber = N'all'", script.Steps[1].Sql);
        Assert.Contains("@value = N'false'", script.Steps[4].Sql);
    }

    [Fact]
    public void Drop_publication_stops_a_running_snapshot_agent_first()
    {
        var stop = MaintenanceScriptBuilder.DropPublication(TestData.Target(), "Sales", "Sales_Publication").Steps[0];

        Assert.True(stop.ContinueOnError);
        Assert.Contains("WHERE p.name = N'Sales_Publication'", stop.Sql);
        Assert.Contains("sp_stop_job", stop.Sql);
    }

    [Fact]
    public void Drop_publication_stops_the_log_reader_only_for_the_last_transactional_publication()
    {
        var script = MaintenanceScriptBuilder.DropPublication(TestData.Target(), "Sales", "Sales_Publication");
        var stop = script.Steps[IndexOf(script, "sp_helplogreader_agent")];

        Assert.True(stop.ContinueOnError);
        Assert.Contains("name = N'Sales_Publication' AND repl_freq = 0", stop.Sql);
        Assert.Contains("name <> N'Sales_Publication' AND repl_freq = 0", stop.Sql);
        Assert.Contains("sp_stop_job", stop.Sql);
        Assert.Contains("WAITFOR DELAY", stop.Sql);
    }

    [Fact]
    public void Drop_subscription_waits_for_a_running_snapshot_instead_of_stopping_it()
    {
        var script = MaintenanceScriptBuilder.DropSubscription(TestData.Target("PUB"), "PUB", "Sales", "Pub", "SUB", "Sales", SubscriptionKind.Push, null);
        var wait = script.Steps[0];

        Assert.Equal("Sales", wait.Database);
        Assert.True(wait.ContinueOnError);
        Assert.Contains("snapshot_jobid", wait.Sql);
        Assert.Contains("WAITFOR DELAY", wait.Sql);
        Assert.DoesNotContain("sp_stop_job", wait.Sql);
    }

    [Fact]
    public void Drop_push_subscription_cleans_up_the_subscriber_without_failing()
    {
        var subscriber = TestData.Target("SUB");
        var script = MaintenanceScriptBuilder.DropSubscription(TestData.Target("PUB"), "PUB", "Sales", "Pub", "SUB", "Sales", SubscriptionKind.Push, subscriber);

        var drop = IndexOf(script, "sp_dropsubscription");
        var cleanup = IndexOf(script, "sp_subscription_cleanup");
        Assert.True(drop < cleanup);
        Assert.Equal(subscriber, script.Steps[cleanup].Target);
        Assert.True(script.Steps[cleanup].ContinueOnError);
    }

    [Fact]
    public void Drop_pull_subscription_removes_it_at_the_subscriber_before_the_publisher()
    {
        var subscriber = TestData.Target("SUB");
        var script = MaintenanceScriptBuilder.DropSubscription(TestData.Target("PUB"), "PUB", "Sales", "Pub", "SUB", "Sales", SubscriptionKind.Pull, subscriber);

        var pull = IndexOf(script, "sp_droppullsubscription");
        Assert.Equal(subscriber, script.Steps[pull].Target);
        Assert.True(pull < IndexOf(script, "sp_dropsubscription"));
    }

    [Fact]
    public void Reinitialize_marks_the_subscription_and_starts_a_snapshot()
    {
        var script = MaintenanceScriptBuilder.Reinitialize(TestData.Target(), "Sales", "Pub", "SUB", "Sales");

        Assert.Contains("sp_reinitsubscription", script.Steps[0].Sql);
        Assert.Contains("sp_startpublication_snapshot", script.Steps[^1].Sql);
    }

    [Fact]
    public void Agent_jobs_are_controlled_through_msdb()
    {
        var start = MaintenanceScriptBuilder.StartAgentJob(TestData.Target(), "SQL01-Sales-1", "the log reader");

        Assert.Equal("msdb", start.Steps[0].Database);
        Assert.Contains("sp_start_job", start.Steps[0].Sql);
        Assert.Contains("name = N'SQL01-Sales-1'", start.Steps[0].Sql);
    }

    [Fact]
    public void Starting_a_running_job_is_harmless()
    {
        var sql = MaintenanceScriptBuilder.StartAgentJob(TestData.Target(), "SQL01-Sales-1", "the log reader").Steps[0].Sql;

        Assert.Contains("RAISERROR(N'The SQL Server Agent job ''%s'' was not found.", sql);
        Assert.Contains("PRINT N'The job is already running.'", sql);
        Assert.True(sql.IndexOf("already running", StringComparison.Ordinal) < sql.IndexOf("sp_start_job", StringComparison.Ordinal));
    }

    [Fact]
    public void Stopping_a_job_waits_until_it_has_stopped()
    {
        var sql = MaintenanceScriptBuilder.StopAgentJob(TestData.Target(), "SQL01-Sales-1", "the log reader").Steps[0].Sql;

        Assert.Contains("PRINT N'The job is not running.'", sql);
        Assert.Contains("sp_stop_job", sql);
        Assert.True(sql.IndexOf("sp_stop_job", StringComparison.Ordinal) < sql.IndexOf("WAITFOR DELAY", StringComparison.Ordinal));
        Assert.Contains("stop_execution_date IS NULL", sql);
    }

    [Fact]
    public void Job_names_are_quoted_safely()
    {
        var sql = MaintenanceScriptBuilder.StartAgentJob(TestData.Target(), "O'Brien job", "agent").Steps[0].Sql;

        Assert.Contains("N'O''Brien job'", sql);
    }
}

public class BulkReplicationPlannerTests
{
    private static readonly ScriptTarget Publisher = TestData.Target("PUB");

    private static BulkReplicationRequest Request(params BulkSubscriber[] subscribers) => new()
    {
        Publisher = Publisher,
        PublisherReplicationName = "PUB",
        Databases =
        [
            new BulkDatabaseItem { Database = "Sales", PublicationName = "Sales_Publication", Articles = [TestData.Article("dbo", "Orders")] },
            new BulkDatabaseItem { Database = "HR", PublicationName = "HR_Publication", Articles = [TestData.Article("dbo", "Employees")] },
        ],
        Subscribers = subscribers,
    };

    private static BulkSubscriber Subscriber(string name, string pattern = "{Database}") =>
        new() { Server = TestData.Target(name), ReplicationName = name, DatabaseNamePattern = pattern };

    [Fact]
    public void Plans_publications_and_subscriptions_then_starts_all_snapshots_last()
    {
        var script = BulkReplicationPlanner.Build(Request(Subscriber("SUB1"), Subscriber("SUB2", "{Database}_Copy")));

        var snapshotStarts = script.Steps.FindAll(s => s.Sql.Contains("sp_startpublication_snapshot"));
        Assert.Equal(2, snapshotStarts.Count);
        Assert.Equal(script.Steps.Count - 2, script.Steps.IndexOf(snapshotStarts[0]));

        // One push subscription per database and subscriber.
        Assert.Equal(4, script.Steps.Count(s => s.Sql.Contains("sp_addpushsubscription_agent")));
        Assert.Contains(script.Steps, s => s.Sql.Contains("CREATE DATABASE [HR_Copy]"));
        Assert.Contains(script.Steps, s => s.Sql.Contains("@destination_db = N'Sales_Copy'"));

        // Each subscription comes after its publication.
        var hrPublication = script.Steps.FindIndex(s => s.Sql.Contains("sp_addpublication\n") && s.Sql.Contains("HR_Publication"));
        var hrSubscription = script.Steps.FindIndex(s => s.Sql.Contains("sp_addsubscription") && s.Sql.Contains("HR_Publication"));
        Assert.True(hrPublication >= 0 && hrPublication < hrSubscription);
    }

    [Fact]
    public void Distribution_setup_comes_first()
    {
        var distribution = DistributionScriptBuilder.Build(new DistributionSetupRequest { Server = Publisher, ReplicationName = "PUB", SnapshotFolder = @"C:\R" });
        var script = BulkReplicationPlanner.Build(Request(Subscriber("SUB1")) with { DistributionSetup = distribution });

        Assert.Contains("sp_adddistributor", script.Steps[0].Sql);
    }

    [Fact]
    public void Validation_explains_every_problem()
    {
        var errors = BulkReplicationPlanner.Validate(Request(Subscriber("SUB1", "Fixed"), Subscriber("PUB")));

        Assert.Contains(errors, e => e.Contains("must include {Database}"));
        Assert.Contains(errors, e => e.Contains("'Sales' can't be replicated into itself"));
        Assert.Throws<ArgumentException>(() => BulkReplicationPlanner.Build(Request(Subscriber("PUB"))));
    }

    [Fact]
    public void Empty_plans_are_rejected()
    {
        var errors = BulkReplicationPlanner.Validate(new BulkReplicationRequest
        {
            Publisher = Publisher,
            PublisherReplicationName = "PUB",
            Databases = [new BulkDatabaseItem { Database = "Empty", PublicationName = "all", Articles = [] }],
            Subscribers = [],
        });

        Assert.Contains(errors, e => e.Contains("at least one destination"));
        Assert.Contains(errors, e => e.Contains("no tables"));
        Assert.Contains(errors, e => e.Contains("reserved"));
    }

    [Fact]
    public void Starting_a_snapshot_leaves_a_run_in_progress_alone()
    {
        var sql = PublicationScriptBuilder.StartSnapshot(TestData.Target(), "SalesDb", "Sales").Sql;

        Assert.Contains("FROM dbo.syspublications WHERE name = N'Sales';", sql);
        Assert.Contains("WHERE name = N'Sales' AND UPPER(publisher) = UPPER(@@SERVERNAME)", sql);
        Assert.Contains("ELSE\nEXEC sys.sp_startpublication_snapshot\n    @publication = N'Sales';", sql);
        Assert.True(sql.IndexOf("msdb.dbo.sysjobactivity", StringComparison.Ordinal) < sql.IndexOf("sp_startpublication_snapshot", StringComparison.Ordinal));
    }

    [Fact]
    public void Starting_a_snapshot_doesnt_need_the_right_to_read_agent_jobs()
    {
        var sql = PublicationScriptBuilder.StartSnapshot(TestData.Target(), "SalesDb", "Sales").Sql;

        // Everything about msdb is inside the TRY, and the start itself isn't: its errors have to stay visible.
        var (tryStart, tryEnd) = (sql.IndexOf("BEGIN TRY", StringComparison.Ordinal), sql.IndexOf("END TRY", StringComparison.Ordinal));
        Assert.InRange(sql.IndexOf("msdb", StringComparison.Ordinal), tryStart, tryEnd);
        Assert.InRange(sql.LastIndexOf("msdb", StringComparison.Ordinal), tryStart, tryEnd);
        Assert.True(sql.IndexOf("END CATCH;\nIF @running = 1", StringComparison.Ordinal) > tryEnd);
        Assert.True(sql.IndexOf("sp_startpublication_snapshot", StringComparison.Ordinal) > sql.IndexOf("END CATCH", StringComparison.Ordinal));
    }
}
