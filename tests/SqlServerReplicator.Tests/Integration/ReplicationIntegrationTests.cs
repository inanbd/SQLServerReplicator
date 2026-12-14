using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

[Collection(SqlServerFixture.Collection)]
public sealed class ReplicationIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(3);

    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    [Fact]
    public async Task Inspector_reads_the_server()
    {
        sql.RequireServer();

        var info = await sql.Inspector.InspectAsync(sql.Server!, TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(info.ServerName));
        Assert.True(info.MajorVersion >= 13);
        Assert.True(info.Distributor.IsInstalled);
        Assert.Contains(info.Databases, d => d.Name == "master" && d.IsSystem);
        Assert.True(ReplicationCapabilities.CanPublish(info, ReplicationType.Transactional).IsSupported);
    }

    [Fact]
    public async Task Inspector_lists_tables_and_flags_those_without_a_primary_key()
    {
        sql.RequireServer();
        var database = UniqueName("Tables");
        await sql.CreateSourceDatabaseAsync(database);
        try
        {
            var tables = await sql.Inspector.GetTablesAsync(sql.Server!, database, TestContext.Current.CancellationToken);

            Assert.Equal(["archive.Orders", "dbo.AuditNoPk", "dbo.Customers", "dbo.Orders"], tables.Select(t => t.QualifiedName).Order());
            Assert.False(tables.Single(t => t.Name == "AuditNoPk").HasPrimaryKey);
            Assert.True(tables.Single(t => t.Name == "Customers").HasIdentity);
            Assert.Equal(3, tables.Single(t => t.Name == "Customers").RowCount);
        }
        finally
        {
            await sql.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task Transactional_publication_replicates_changes_and_can_be_monitored_reinitialized_and_removed()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var source = UniqueName("Tran");
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            // Publish every eligible table; the table without a primary key is left out.
            var articles = await sql.EligibleArticlesAsync(source, ReplicationType.Transactional);
            Assert.DoesNotContain(articles, a => a.Table == "AuditNoPk");
            var publishing = await sql.Inspector.GetPublishingStateAsync(sql.Server!, source, ct);
            var script = new ReplicationScript("Publish and subscribe");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Articles = articles,
                CreateLogReaderAgent = !publishing.LogReaderAgentExists,
            }));
            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = sql.Target,
                PublisherReplicationName = name,
                PublisherDatabase = source,
                Publication = publication,
                Subscriber = sql.Target,
                SubscriberReplicationName = name,
                SubscriberDatabase = copy,
                CreateSubscriberDatabase = true,
            }));
            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target, source, publication));
            await sql.RunAsync(script);

            // Initial data arrives, including both tables named Orders.
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 3, SyncTimeout, "initial snapshot");
            Assert.Equal(2, await sql.CountRowsAsync(copy, "dbo.Orders"));
            Assert.Equal(1, await sql.CountRowsAsync(copy, "archive.Orders"));
            Assert.Null(await sql.ScalarAsync<object>("SELECT OBJECT_ID(N'dbo.AuditNoPk')", copy));

            // Ongoing changes follow within seconds.
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Live change'); UPDATE dbo.Orders SET Amount = 42 WHERE Id = 1;", source);
            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 4 &&
                            await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", copy) == 42m,
                SyncTimeout, "live changes");

            // The monitor sees both the publication and the subscription.
            var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections))
                .GetOverviewAsync([sql.Server!], ct);
            Assert.Empty(overview.Problems);
            var pub = Assert.Single(overview.Publications, p => p.Publication == publication);
            Assert.Equal(ReplicationType.Transactional, pub.Type);
            Assert.Equal(1, pub.SubscriptionCount);
            Assert.False(string.IsNullOrEmpty(pub.LogReaderAgentName));
            var sub = Assert.Single(overview.Subscriptions, s => s.Publication == publication);
            Assert.Equal(copy, sub.SubscriberDatabase, ignoreCase: true);
            Assert.Equal(SubscriptionKind.Push, sub.Kind);
            Assert.NotEqual(HealthLevel.Error, sub.Health);
            Assert.False(string.IsNullOrEmpty(sub.AgentName));

            // The details behind the overview: every agent has history, and a tracer token
            // travels to the subscriber and reports the delay of each leg.
            var details = new ReplicationDetailsReader(sql.Connections);
            Assert.NotEmpty((await details.GetSubscriptionDetailsAsync(sql.Server!, sub, cancellationToken: ct)).History);
            Assert.NotEmpty(await details.GetAgentHistoryAsync(sql.Server!, pub.DistributionDatabase, AgentKind.LogReader, pub.LogReaderAgentName!, cancellationToken: ct));
            Assert.NotEmpty(await details.GetAgentHistoryAsync(sql.Server!, pub.DistributionDatabase, AgentKind.Snapshot, pub.SnapshotAgentName!, cancellationToken: ct));
            var token = await details.PostTracerTokenAsync(sql.Server!, source, publication, ct);
            TracerTokenResult? traced = null;
            await SqlServerFixture.WaitUntilAsync(
                async () => (traced = await details.GetTracerTokenAsync(sql.Server!, source, publication, token, ct)).IsComplete(1),
                SyncTimeout, "tracer token");
            var arrived = Assert.Single(traced!.Subscribers);
            Assert.Equal(copy, arrived.SubscriberDatabase, ignoreCase: true);
            Assert.True(arrived.OverallLatencySeconds >= traced.DistributorLatencySeconds);
            await details.DeleteTracerTokenAsync(sql.Server!, source, publication, token, ct);

            // The UI's "Pause" and "Start syncing" control the distribution agent job.
            // Stop waits until the job has really stopped, so starting straight afterwards works,
            // and starting a job that is already running is harmless.
            await sql.RunAsync(MaintenanceScriptBuilder.StopAgentJob(sql.Target, sub.AgentName!, "distribution agent"));
            Assert.False(await sql.IsJobRunningAsync(sub.AgentName!));

            // While it is paused, changes wait at the distributor; once it runs again, they drain.
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'While paused');", source);
            await SqlServerFixture.WaitUntilAsync(
                async () => (await details.GetSubscriptionDetailsAsync(sql.Server!, sub, cancellationToken: ct)).Pending?.Count > 0,
                SyncTimeout, "commands waiting at the distributor");
            await sql.RunAsync(MaintenanceScriptBuilder.StopAgentJob(sql.Target, sub.AgentName!, "distribution agent"));
            await sql.RunAsync(MaintenanceScriptBuilder.StartAgentJob(sql.Target, sub.AgentName!, "distribution agent"));
            await sql.RunAsync(MaintenanceScriptBuilder.StartAgentJob(sql.Target, sub.AgentName!, "distribution agent"));
            await SqlServerFixture.WaitUntilAsync(() => sql.IsJobRunningAsync(sub.AgentName!), SyncTimeout, "distribution agent restart");
            await SqlServerFixture.WaitUntilAsync(
                async () => (await details.GetSubscriptionDetailsAsync(sql.Server!, sub, cancellationToken: ct)).Pending?.Count == 0 &&
                            await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Customers WHERE Name = N'While paused'", copy) == 1,
                SyncTimeout, "waiting commands to drain");

            // Reinitialize reloads the subscriber from a new snapshot: a row deleted only at the subscriber comes back.
            await sql.ExecAsync("DELETE dbo.Customers WHERE Name = N'Ada';", copy);
            await sql.RunAsync(MaintenanceScriptBuilder.Reinitialize(sql.Target, source, publication, name, copy));
            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Customers WHERE Name = N'Ada'", copy) == 1,
                SyncTimeout, "reinitialization");

            // Remove everything again, while a new snapshot is being generated: SQL Server refuses to
            // remove a subscription during a snapshot, so the script waits for the snapshot to finish.
            await sql.RunAsync(MaintenanceScriptBuilder.GenerateSnapshot(sql.Target, source, publication));
            await sql.RunAsync(MaintenanceScriptBuilder.DropSubscription(sql.Target, name, source, publication, name, copy, SubscriptionKind.Push, sql.Target));
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication));
            Assert.False(await sql.ScalarAsync<bool>($"SELECT is_published FROM sys.databases WHERE name = {TSql.Literal(source)}"));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Snapshot_publication_copies_tables_without_primary_keys()
    {
        sql.RequireServer();
        var source = UniqueName("Snap");
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            var articles = await sql.EligibleArticlesAsync(source, ReplicationType.Snapshot);
            Assert.Contains(articles, a => a.Table == "AuditNoPk");

            var script = new ReplicationScript("Snapshot replication");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Snapshot,
                Articles = articles,
            }));
            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = sql.Target,
                PublisherReplicationName = name,
                PublisherDatabase = source,
                Publication = publication,
                PublicationType = ReplicationType.Snapshot,
                Subscriber = sql.Target,
                SubscriberReplicationName = name,
                SubscriberDatabase = copy,
                CreateSubscriberDatabase = true,
                Schedule = AgentSchedule.Every(1),
            }));
            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target, source, publication));
            await sql.RunAsync(script);

            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.AuditNoPk") == 1, SyncTimeout, "snapshot delivery");
            Assert.Equal(3, await sql.CountRowsAsync(copy, "dbo.Customers"));

            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Pull_subscription_runs_its_agent_at_the_subscriber()
    {
        sql.RequireServer();
        var source = UniqueName("Pull");
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            var script = new ReplicationScript("Pull replication");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Articles = await sql.EligibleArticlesAsync(source, ReplicationType.Transactional),
            }));
            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = sql.Target,
                PublisherReplicationName = name,
                PublisherDatabase = source,
                Publication = publication,
                Subscriber = sql.Target,
                SubscriberReplicationName = name,
                SubscriberDatabase = copy,
                CreateSubscriberDatabase = true,
                Kind = SubscriptionKind.Pull,
                DistributorReplicationName = name,
            }));
            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target, source, publication));
            await sql.RunAsync(script);

            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 3, SyncTimeout, "pull subscription snapshot");
            await sql.ExecAsync("INSERT dbo.Orders VALUES (3, 3, 5.00);", source);
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Orders") == 3, SyncTimeout, "pull subscription change");

            // The pull agent's job lives at the subscriber; it is found through the subscription's metadata.
            await sql.RunAsync(MaintenanceScriptBuilder.StopPullAgent(sql.Target, copy, name, source, publication, ReplicationType.Transactional));
            await sql.ExecAsync("INSERT dbo.Orders VALUES (4, 1, 6.00);", source);
            await sql.RunAsync(MaintenanceScriptBuilder.StartPullAgent(sql.Target, copy, name, source, publication, ReplicationType.Transactional));
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Orders") == 4, SyncTimeout, "pull agent restart");

            var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections))
                .GetOverviewAsync([sql.Server!], TestContext.Current.CancellationToken);
            Assert.Equal(SubscriptionKind.Pull, Assert.Single(overview.Subscriptions, s => s.Publication == publication).Kind);

            await sql.RunAsync(MaintenanceScriptBuilder.DropSubscription(sql.Target, name, source, publication, name, copy, SubscriptionKind.Pull, sql.Target));
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Bulk_plan_replicates_several_databases_in_one_run()
    {
        sql.RequireServer();
        var first = UniqueName("BulkA");
        var second = UniqueName("BulkB");
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(first);
        await sql.CreateSourceDatabaseAsync(second);
        try
        {
            var request = new BulkReplicationRequest
            {
                Publisher = sql.Target,
                PublisherReplicationName = name,
                Databases =
                [
                    new BulkDatabaseItem { Database = first, PublicationName = first + "_Pub", Articles = await sql.EligibleArticlesAsync(first, ReplicationType.Transactional) },
                    new BulkDatabaseItem { Database = second, PublicationName = second + "_Pub", Articles = await sql.EligibleArticlesAsync(second, ReplicationType.Transactional) },
                ],
                Subscribers = [new BulkSubscriber { Server = sql.Target, ReplicationName = name, DatabaseNamePattern = "{Database}_Copy" }],
            };
            Assert.Empty(BulkReplicationPlanner.Validate(request));

            await sql.RunAsync(BulkReplicationPlanner.Build(request));

            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.CountRowsAsync(first + "_Copy", "dbo.Customers") == 3 && await sql.CountRowsAsync(second + "_Copy", "dbo.Customers") == 3,
                SyncTimeout, "both copies");

            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, first, first + "_Pub"));
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, second, second + "_Pub"));
        }
        finally
        {
            await sql.DropDatabaseAsync(first + "_Copy");
            await sql.DropDatabaseAsync(second + "_Copy");
            await sql.DropDatabaseAsync(first);
            await sql.DropDatabaseAsync(second);
        }
    }

    [Fact]
    public async Task Drop_publication_works_without_subscribers_while_its_agents_are_running()
    {
        sql.RequireServer();
        var source = UniqueName("Drop");
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            // Removing it straight away means the Log Reader Agent is connected and the
            // Snapshot Agent is still working: both must be stopped first.
            await sql.RunAsync(PublicationScriptBuilder.Build(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = "Lonely",
                Articles = await sql.EligibleArticlesAsync(source, ReplicationType.Transactional),
                StartSnapshotNow = true,
            }));

            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, "Lonely"));

            Assert.False(await sql.ScalarAsync<bool>($"SELECT is_published FROM sys.databases WHERE name = {TSql.Literal(source)}"));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Master_key_step_is_idempotent()
    {
        sql.RequireServer();
        var database = UniqueName("Dmk");
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(database)};");
        try
        {
            var target = sql.Target;
            await sql.RunAsync(new ReplicationScript("key", [DistributionScriptBuilder.CreateMasterKeyStep(target, database)]));
            await sql.RunAsync(new ReplicationScript("key again", [DistributionScriptBuilder.CreateMasterKeyStep(target, database)]));

            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.symmetric_keys WHERE name = N'##MS_DatabaseMasterKey##'", database));
        }
        finally
        {
            await sql.DropDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task Script_runner_passes_secrets_as_parameters_and_stops_at_the_first_error()
    {
        sql.RequireServer();
        var t = sql.Target;
        var script = new ReplicationScript("Runner",
        [
            StepFactory.Build(t, "master", "Check secret", ["IF @p <> N'it''s secret' RAISERROR('Secret was not passed', 16, 1);"],
                secrets: [new ScriptSecret("@p", "it's secret", "test")]),
            StepFactory.Sql(t, "master", "Optional failure", "RAISERROR('ignored', 16, 1);", continueOnError: true),
            StepFactory.Sql(t, "master", "Hard failure", "RAISERROR('Boom', 16, 1);"),
            StepFactory.Sql(t, "master", "Never runs", "SELECT 1;"),
            StepFactory.Sql(t, "master", "Clean-up still runs", "PRINT N'cleaned up';") with { AlwaysRun = true },
            StepFactory.Sql(t, "master", "Failing clean-up is only a warning", "RAISERROR('cleanup failed', 16, 1);") with { AlwaysRun = true },
        ]);

        var result = await sql.Runner.RunAsync(script, sql.Servers, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(
            [StepState.Succeeded, StepState.Warning, StepState.Failed, StepState.Skipped, StepState.Succeeded, StepState.Warning],
            result.Steps.Select(s => s.State));
        Assert.Contains("cleaned up", result.Log);
        Assert.Contains("Boom", result.ErrorMessage);
        Assert.DoesNotContain("it's secret", result.Log);
    }

    [Fact]
    public async Task Script_runner_stops_between_steps_when_cancelled()
    {
        sql.RequireServer();
        using var cts = new CancellationTokenSource();
        var t = sql.Target;
        var script = new ReplicationScript("Cancel",
        [
            StepFactory.Sql(t, "master", "First", "SELECT 1;"),
            StepFactory.Sql(t, "master", "Second", "SELECT 2;"),
        ]);
        var progress = new SynchronousProgress(p =>
        {
            if (p.Index == 0 && p.State == StepState.Succeeded)
            {
                cts.Cancel();
            }
        });

        var result = await sql.Runner.RunAsync(script, sql.Servers, progress, cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Equal([StepState.Succeeded, StepState.Skipped], result.Steps.Select(s => s.State));
    }

    [Fact]
    public async Task Unreachable_servers_are_reported_in_plain_language()
    {
        sql.RequireServer();
        var offline = new ServerRegistration { DisplayName = "Offline", Address = "127.0.0.1,1", TrustServerCertificate = true };

        var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections))
            .GetOverviewAsync([sql.Server!, offline], TestContext.Current.CancellationToken);

        var problem = Assert.Single(overview.Problems);
        Assert.Equal("Offline", problem.ServerName);
        Assert.Contains("reach", problem.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SynchronousProgress(Action<StepProgress> report) : IProgress<StepProgress>
    {
        public void Report(StepProgress value) => report(value);
    }
}
