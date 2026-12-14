using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>Changing the tables of a live publication: add, filter, change filters and remove.</summary>
[Collection(SqlServerFixture.Collection)]
public sealed class PublicationEditIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Tables_of_a_live_publication_can_be_added_filtered_changed_and_removed()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var source = $"ReplTest_Edit_{Guid.NewGuid().ToString("N")[..6]}";
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            // Start with a publication of one table and one subscriber.
            var script = new ReplicationScript("Publish Customers");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Articles = [new ArticleSelection("dbo", "Customers")],
                CreateLogReaderAgent = !(await sql.Inspector.GetPublishingStateAsync(sql.Server!, source, ct)).LogReaderAgentExists,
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
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 3, SyncTimeout, "initial snapshot");

            // A row that exists only at the subscriber shows whether Customers gets reloaded later.
            await sql.ExecAsync("SET IDENTITY_INSERT dbo.Customers ON; INSERT dbo.Customers (Id, Name) VALUES (1000, N'Subscriber only'); SET IDENTITY_INSERT dbo.Customers OFF;", copy);

            var articles = await sql.Inspector.GetArticlesAsync(sql.Server!, source, publication, ct);
            var customers = Assert.Single(articles);
            Assert.Equal("Customers", customers.Name);
            Assert.Null(customers.RowFilter);
            Assert.Null(customers.Columns);
            Assert.Equal(1, customers.SubscriptionCount);

            // Add Orders with a row filter and a column filter.
            var orders = new ArticleSelection("dbo", "Orders") { RowFilter = "[Amount] > 50", Columns = ["Id", "Amount"] };
            Assert.Null(await sql.Inspector.ValidateRowFilterAsync(sql.Server!, source, "dbo", "Orders", orders.RowFilter!, ct));
            await sql.RunAsync(PublicationChangeScriptBuilder.Build(new PublicationChangeRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Transactional,
                CurrentArticles = articles,
                DesiredArticles = [customers.ToSelection(), orders],
            }));
            await SqlServerFixture.WaitUntilAsync(async () => await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = N'Orders' AND SCHEMA_NAME(schema_id) = N'dbo'", copy) == 1 &&
                                                              await sql.CountRowsAsync(copy, "dbo.Orders") == 1, SyncTimeout, "filtered Orders");
            Assert.Equal(2, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders')", copy));
            Assert.Equal(99m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders", copy));
            Assert.Equal(4, await sql.CountRowsAsync(copy, "dbo.Customers"));

            // Live changes respect the filter.
            await sql.ExecAsync("INSERT dbo.Orders VALUES (3, 1, 1.00), (4, 1, 500.00);", source);
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Orders") == 2, SyncTimeout, "filtered live change");
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE Id = 3", copy));

            articles = await sql.Inspector.GetArticlesAsync(sql.Server!, source, publication, ct);
            var filtered = Assert.Single(articles, a => a.SourceTable == "Orders");
            Assert.Equal("[Amount] > 50", filtered.RowFilter);
            Assert.Equal(["Id", "Amount"], filtered.Columns);

            // Change the Orders filter (all columns, more rows) and stop replicating Customers.
            var wider = new ArticleSelection("dbo", "Orders") { RowFilter = "[Amount] > 5" };
            var change = new PublicationChangeRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Transactional,
                CurrentArticles = articles,
                DesiredArticles = [wider],
            };
            var plan = PublicationChangeScriptBuilder.Plan(change);
            Assert.Single(plan.Removed);
            Assert.Single(plan.Changed);
            Assert.Empty(plan.Added);
            await sql.RunAsync(PublicationChangeScriptBuilder.Build(change));
            await SqlServerFixture.WaitUntilAsync(async () =>
                    await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders')", copy) == 3 &&
                    await sql.CountRowsAsync(copy, "dbo.Orders") == 3,
                SyncTimeout, "re-filtered Orders");

            // Customers keeps its copy but no longer follows the source; Orders still does.
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Not replicated'); INSERT dbo.Orders VALUES (5, 1, 77.00);", source);
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Orders") == 4, SyncTimeout, "Orders after the change");
            Assert.Equal(4, await sql.CountRowsAsync(copy, "dbo.Customers"));

            var remaining = Assert.Single(await sql.Inspector.GetArticlesAsync(sql.Server!, source, publication, ct));
            Assert.Equal("Orders", remaining.SourceTable);
            Assert.Equal("[Amount] > 5", remaining.RowFilter);
            Assert.Null(remaining.Columns);

            // Orders is now the only table: its filters change in place and the subscriber is reinitialized.
            var single = new PublicationChangeRequest
            {
                Publisher = sql.Target,
                Database = source,
                PublicationName = publication,
                Type = ReplicationType.Transactional,
                CurrentArticles = [remaining],
                DesiredArticles = [new ArticleSelection("dbo", "Orders") { Columns = ["Id", "Amount"] }],
            };
            Assert.True(PublicationChangeScriptBuilder.Plan(single).ReinitializesEverything);
            await sql.RunAsync(PublicationChangeScriptBuilder.Build(single));
            await SqlServerFixture.WaitUntilAsync(async () =>
                    await sql.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Orders')", copy) == 2 &&
                    await sql.CountRowsAsync(copy, "dbo.Orders") == 5,
                SyncTimeout, "Orders changed in place");
            var unfiltered = Assert.Single(await sql.Inspector.GetArticlesAsync(sql.Server!, source, publication, ct));
            Assert.Null(unfiltered.RowFilter);
            Assert.Equal(["Id", "Amount"], unfiltered.Columns);
            Assert.Equal(1, unfiltered.SubscriptionCount);

            await sql.RunAsync(MaintenanceScriptBuilder.DropSubscription(sql.Target, name, source, publication, name, copy, SubscriptionKind.Push, sql.Target));
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source);
        }
    }

    [Fact]
    public async Task Row_filters_are_checked_without_running_them()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var database = $"ReplTest_Filter_{Guid.NewGuid().ToString("N")[..6]}";
        await sql.CreateSourceDatabaseAsync(database);
        try
        {
            Assert.Null(await sql.Inspector.ValidateRowFilterAsync(sql.Server!, database, "dbo", "Orders", "[Amount] > 10 AND CustomerId IN (1, 2)", ct));

            var unknownColumn = await sql.Inspector.ValidateRowFilterAsync(sql.Server!, database, "dbo", "Orders", "[Nope] = 1", ct);
            Assert.Contains("Nope", unknownColumn);

            var twoStatements = await sql.Inspector.ValidateRowFilterAsync(sql.Server!, database, "dbo", "Orders", "1 = 1; DELETE dbo.Orders", ct);
            Assert.NotNull(twoStatements);
            Assert.Equal(2, await sql.CountRowsAsync(database, "dbo.Orders"));

            // Even an expression with side effects is only compiled, never run.
            Assert.NotNull(await sql.Inspector.ValidateRowFilterAsync(sql.Server!, database, "dbo", "Orders", "1 = 1) DELETE dbo.Orders WHERE (1 = 1", ct));
            Assert.Equal(2, await sql.CountRowsAsync(database, "dbo.Orders"));
        }
        finally
        {
            await sql.DropDatabaseAsync(database);
        }
    }
}
