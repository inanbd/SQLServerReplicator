using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

[Collection(SqlServerFixture.Collection)]
public sealed class MergeIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(3);

    private static string UniqueName(string prefix) => $"ReplTest_{prefix}_{Guid.NewGuid().ToString("N")[..6]}";

    [Fact]
    public async Task Merge_publication_syncs_both_ways_resolves_conflicts_and_can_be_removed()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var source = UniqueName("Merge");
        var push = source + "_Push";
        var pull = source + "_Pull";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            // SQL Server's own procedure can't remove a conflict from a table with a persisted computed column.
            await sql.ExecAsync("ALTER TABLE dbo.Orders ADD Doubled AS (Amount * 2) PERSISTED;", source);

            // Every table qualifies for merge, including the one without a primary key.
            var articles = (await sql.EligibleArticlesAsync(source, ReplicationType.Merge)).ToList();
            Assert.Contains(articles, a => a.Table == "AuditNoPk");
            Assert.True(articles.Single(a => a.Table == "Customers").HasIdentity);
            articles = articles.Select(a => a.Table switch
            {
                "Customers" => a with { RowFilter = "[Name] <> N'Grace'" },
                "AuditNoPk" => a with { Columns = ["Id"] },
                _ => a,
            }).ToList();

            var script = new ReplicationScript("Merge publish and subscribe");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Merge,
                Articles = articles,
                Merge = new MergeOptions { ConflictPolicy = MergeConflictPolicy.SubscriberWins, RetentionDays = 7 },
            }));
            foreach (var (database, kind) in new[] { (push, SubscriptionKind.Push), (pull, SubscriptionKind.Pull) })
            {
                script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
                {
                    Publisher = sql.Target,
                    PublisherReplicationName = name,
                    PublisherDatabase = source,
                    Publication = publication,
                    PublicationType = ReplicationType.Merge,
                    Subscriber = sql.Target,
                    SubscriberReplicationName = name,
                    SubscriberDatabase = database,
                    CreateSubscriberDatabase = true,
                    Kind = kind,
                    DistributorReplicationName = name,
                    // Run on demand, so the test decides when each side synchronizes.
                    Schedule = AgentSchedule.OnDemand,
                }));
            }

            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target, source, publication));
            await sql.RunAsync(script, allowWarnings: true);

            // The publisher sees its merge publication.
            var state = await sql.Inspector.GetPublishingStateAsync(sql.Server!, source, ct);
            var info = Assert.Single(state.Publications);
            Assert.Equal(ReplicationType.Merge, info.Type);
            Assert.Equal(4, info.ArticleCount);
            Assert.False(state.LogReaderAgentExists);

            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.sysmergepublications WHERE name = {TSql.Literal(publication)} AND snapshot_ready = 1", source) == 1,
                SyncTimeout, "merge snapshot");

            // The monitor lists the merge publication and both subscriptions; the push agent's job is on this server.
            var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections)).GetOverviewAsync([sql.Server!], ct);
            Assert.Empty(overview.Problems);
            Assert.Equal(ReplicationType.Merge, Assert.Single(overview.Publications, p => p.Publication == publication).Type);
            var subscriptions = overview.Subscriptions.Where(s => s.Publication == publication).ToList();
            Assert.Equal(2, subscriptions.Count);
            Assert.All(subscriptions, s => Assert.Equal(ReplicationType.Merge, s.Type));
            var pushAgent = subscriptions.Single(s => s.Kind == SubscriptionKind.Push).AgentName!;
            Assert.Equal(SubscriptionKind.Pull, subscriptions.Single(s => s.SubscriberDatabase.Equals(pull, StringComparison.OrdinalIgnoreCase)).Kind);

            var pullAgent = await sql.ScalarAsync<string>(
                """
                SELECT TOP (1) j.name FROM dbo.MSmerge_replinfo AS r
                JOIN msdb.dbo.sysjobs AS j ON j.job_id = CAST(r.merge_jobid AS uniqueidentifier)
                """, pull) ?? throw new InvalidOperationException("The pull subscription has no Merge Agent job.");

            async Task SyncPushAsync()
            {
                var lastRun = await LastRunEndAsync(pushAgent);
                await sql.RunAsync(MaintenanceScriptBuilder.StartAgentJob(sql.Target, pushAgent, "merge agent"));
                await WaitForNextRunAsync(pushAgent, lastRun);
            }

            async Task SyncPullAsync()
            {
                var lastRun = await LastRunEndAsync(pullAgent);
                await sql.RunAsync(MaintenanceScriptBuilder.StartPullAgent(sql.Target, pull, name, source, publication, ReplicationType.Merge));
                await WaitForNextRunAsync(pullAgent, lastRun);
            }

            // Initial data: the row filter leaves Grace out and the column filter leaves Note out.
            await SyncPushAsync();
            await SyncPullAsync();
            foreach (var database in new[] { push, pull })
            {
                Assert.Equal(2, await sql.CountRowsAsync(database, "dbo.Customers"));
                Assert.Equal(2, await sql.CountRowsAsync(database, "dbo.Orders"));
                Assert.Equal(1, await sql.CountRowsAsync(database, "archive.Orders"));
                Assert.Null(await sql.ScalarAsync<object>("SELECT COL_LENGTH(N'dbo.AuditNoPk', N'Note')", database));
            }

            // Changes flow both ways. The subscriber inserts into an identity table from its own range.
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'From the subscriber');", push);
            await sql.ExecAsync("INSERT dbo.Orders (Id, CustomerId, Amount) VALUES (3, 3, 5.00);", source);
            await SyncPushAsync();
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Customers WHERE Name = N'From the subscriber'", source));
            Assert.Equal(3, await sql.CountRowsAsync(push, "dbo.Orders"));
            await SyncPullAsync();
            Assert.Equal(3, await sql.CountRowsAsync(pull, "dbo.Customers"));

            // The same rows change at both ends: the subscriber wins and both conflicts are recorded.
            await sql.ExecAsync("UPDATE dbo.Orders SET Amount = 11 WHERE Id = 1; UPDATE dbo.Orders SET Amount = 22 WHERE Id = 2;", source);
            await sql.ExecAsync("UPDATE dbo.Orders SET Amount = 91 WHERE Id = 1; UPDATE dbo.Orders SET Amount = 92 WHERE Id = 2;", push);
            await SyncPushAsync();
            Assert.Equal(91m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", source));
            Assert.Equal(92m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 2", source));

            // The push subscription's recent sessions show what moved each way, and the conflicts.
            var sessions = await new ReplicationDetailsReader(sql.Connections)
                .GetSubscriptionDetailsAsync(sql.Server!, subscriptions.Single(s => s.Kind == SubscriptionKind.Push), cancellationToken: ct);
            Assert.Null(sessions.Pending);
            Assert.NotEmpty(sessions.History);
            Assert.Contains(sessions.Sessions, s => s.Uploaded > 0);
            Assert.Contains(sessions.Sessions, s => s.Conflicts > 0);

            var reader = new MergeConflictReader(sql.Connections);
            var conflicts = await reader.GetConflictsAsync(sql.Server!, source, publication, ct);
            Assert.Equal(2, conflicts.Count);
            Assert.All(conflicts, c =>
            {
                Assert.Equal("dbo.Orders", c.QualifiedTable);
                Assert.Equal(1, c.ConflictType);
                Assert.True(c.CanApplyLosingVersion);
            });

            // Use the publisher's (losing) version for order 1; keep the winner for order 2.
            var details = new List<MergeConflictDetail>();
            foreach (var conflict in conflicts)
            {
                details.Add(await reader.GetDetailAsync(sql.Server!, source, conflict, ct));
            }

            var first = details.Single(d => d.Columns.Single(c => c.Column == "Id").WinningValue == "1");
            var amount = first.Columns.Single(c => c.Column == "Amount");
            Assert.Equal("91.00", amount.WinningValue);
            Assert.Equal("11.00", amount.LosingValue);
            Assert.True(amount.CanApply && amount.Differs);
            Assert.False(first.Columns.Single(c => c.Column == first.RowGuidColumn).CanApply);
            Assert.True(first.CanApplyLosingVersion);
            await sql.RunAsync(MergeScriptBuilder.ApplyLosingVersion(sql.Target, source, first));

            // Another subscriber's change to order 2 lost as well: its record and version stay until they are dealt with.
            var second = details.Single(d => d != first).Conflict;
            var conflictTable = TSql.QuoteName(second.ConflictTable!);
            await sql.ExecAsync(
                $"""
                INSERT dbo.{conflictTable} (Id, CustomerId, Amount, rowguid, origin_datasource_id)
                SELECT Id, CustomerId, 33, rowguid, '22222222-2222-2222-2222-222222222222' FROM dbo.{conflictTable} WHERE rowguid = '{second.RowGuid}';
                INSERT dbo.MSmerge_conflicts_info (tablenick, rowguid, origin_datasource, conflict_type, reason_code, reason_text, pubid, MSrepl_create_time, origin_datasource_id)
                SELECT tablenick, rowguid, 'OTHER.Copy', conflict_type, reason_code, reason_text, pubid, MSrepl_create_time, '22222222-2222-2222-2222-222222222222'
                FROM dbo.MSmerge_conflicts_info WHERE rowguid = '{second.RowGuid}';
                """, source);
            await sql.RunAsync(MergeScriptBuilder.DismissConflict(sql.Target, source, second));
            var other = Assert.Single(await reader.GetConflictsAsync(sql.Server!, source, publication, ct));
            Assert.Equal("OTHER.Copy", other.OriginDatasource);
            Assert.Equal("33.00", (await reader.GetDetailAsync(sql.Server!, source, other, ct)).Columns.Single(c => c.Column == "Amount").LosingValue);
            await sql.RunAsync(MergeScriptBuilder.DismissConflict(sql.Target, source, other));
            Assert.Empty(await reader.GetConflictsAsync(sql.Server!, source, publication, ct));
            Assert.Equal(11m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", source));
            await SyncPushAsync();
            Assert.Equal(11m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", push));

            // Applying a conflict that is already gone changes nothing.
            await Assert.ThrowsAnyAsync<Exception>(() => sql.RunAsync(MergeScriptBuilder.ApplyLosingVersion(sql.Target, source, first)));
            Assert.Equal(11m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", source));

            // Stopping an agent that isn't running is harmless; reinitializing uploads the subscriber's changes first.
            await sql.RunAsync(MaintenanceScriptBuilder.StopPullAgent(sql.Target, pull, name, source, publication, ReplicationType.Merge));
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Before reinitialization');", push);
            await sql.RunAsync(MaintenanceScriptBuilder.Reinitialize(sql.Target, source, publication, name, push, ReplicationType.Merge));
            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.sysmergepublications WHERE name = {TSql.Literal(publication)} AND snapshot_ready = 1", source) == 1,
                SyncTimeout, "new snapshot");
            await SyncPushAsync();
            Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Customers WHERE Name = N'Before reinitialization'", source));

            // Remove both subscriptions and the publication; the subscribers are cleaned up too.
            await sql.RunAsync(MaintenanceScriptBuilder.DropSubscription(sql.Target, name, source, publication, name, pull, SubscriptionKind.Pull, sql.Target, ReplicationType.Merge));
            await sql.RunAsync(MaintenanceScriptBuilder.DropSubscription(sql.Target, name, source, publication, name, push, SubscriptionKind.Push, sql.Target, ReplicationType.Merge));
            foreach (var database in new[] { push, pull })
            {
                Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 1", database));
                Assert.Equal(3, await sql.CountRowsAsync(database, "dbo.Orders"));
            }

            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication, ReplicationType.Merge));
            Assert.False(await sql.ScalarAsync<bool>($"SELECT is_merge_published FROM sys.databases WHERE name = {TSql.Literal(source)}"));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(pull);
            await sql.DropDatabaseAsync(push);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Merge_publication_can_be_removed_while_subscribed()
    {
        sql.RequireServer();
        var source = UniqueName("MergeDrop");
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            var script = new ReplicationScript("Merge");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Merge,
                Articles = [new ArticleSelection("dbo", "Orders")],
            }));
            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = sql.Target,
                PublisherReplicationName = name,
                PublisherDatabase = source,
                Publication = publication,
                PublicationType = ReplicationType.Merge,
                Subscriber = sql.Target,
                SubscriberReplicationName = name,
                SubscriberDatabase = copy,
                CreateSubscriberDatabase = true,
            }));
            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target, source, publication));
            await sql.RunAsync(script, allowWarnings: true);
            await SqlServerFixture.WaitUntilAsync(
                async () => await sql.ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.Orders') IS NULL THEN 0 ELSE (SELECT COUNT(*) FROM dbo.Orders) END", copy) == 2,
                SyncTimeout, "merge snapshot delivery");

            // Removing the publication removes its subscription and the continuously running agent.
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication, ReplicationType.Merge));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
            Assert.False(await sql.ScalarAsync<bool>($"SELECT is_merge_published FROM sys.databases WHERE name = {TSql.Literal(source)}"));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
        }
    }

    private Task<DateTime?> LastRunEndAsync(string jobName) =>
        sql.ScalarAsync<DateTime?>(
            $"""
            SELECT MAX(ja.stop_execution_date) FROM msdb.dbo.sysjobactivity AS ja JOIN msdb.dbo.sysjobs AS j ON j.job_id = ja.job_id
            WHERE j.name = {TSql.Literal(jobName)}
            """);

    /// <summary>Waits until the job has run once more after <paramref name="previousEnd"/> (an on-demand merge agent runs one session and exits).</summary>
    private Task WaitForNextRunAsync(string jobName, DateTime? previousEnd) =>
        SqlServerFixture.WaitUntilAsync(
            async () => await LastRunEndAsync(jobName) is { } end && (previousEnd is null || end > previousEnd) && !await sql.IsJobRunningAsync(jobName),
            SyncTimeout, $"job {jobName} to finish");
}
