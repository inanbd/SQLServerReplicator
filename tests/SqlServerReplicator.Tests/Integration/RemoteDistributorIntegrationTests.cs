using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// The second test server publishes through the main test server as its remote distributor.
/// Needs REPLICATOR_TEST_SQL_SERVER2, a server without distribution, which the main server can
/// reach by its @@SERVERNAME (and the other way round).
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class RemoteDistributorIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task Publisher_replicates_through_a_distributor_on_another_server_and_can_be_disconnected()
    {
        sql.RequireSecondServer();
        var ct = TestContext.Current.CancellationToken;
        var publisherServer = sql.Server2!;
        var publisherInfo = await sql.Inspector.InspectAsync(publisherServer, ct);
        if (publisherInfo.Distributor.IsInstalled)
        {
            Assert.Skip($"The second test server already uses the distributor on {publisherInfo.Distributor.DistributorServer}.");
        }

        var distributorName = sql.Info.ServerName;
        var publisherName = publisherInfo.ServerName;
        var details = await sql.Inspector.GetDistributorDetailsAsync(sql.Server!, ct);
        if (details.RemotePublishers.Any(p => !string.Equals(p.Name, publisherName, StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Skip("The main test server already serves other remote publishers; the test would change their administrative password.");
        }

        var source = "ReplTest_RD" + Guid.NewGuid().ToString("N")[..6];
        var copy = source + "_Copy";
        var publication = source + "_Pub";
        var agentLogin = publisherServer.Authentication == AuthenticationKind.SqlLogin
            ? new ConnectionCredential(ConnectionCredentialMode.SqlLogin, publisherServer.UserName, publisherServer.Password)
            : ConnectionCredential.Impersonate;
        await sql.CreateSourceDatabaseAsync(source, publisherServer);
        try
        {
            // Connect the second server to the main server's distributor.
            var password = RemoteDistributorScriptBuilder.GeneratePassword();
            Assert.False(await sql.Inspector.CheckDistributorPasswordAsync(sql.Server!, password, ct));
            var trust = await sql.Inspector.HasProcedureParameterAsync(publisherServer, "sys.sp_adddistributor", "@trust_distributor_certificate", ct);
            await sql.RunAsync(RemoteDistributorScriptBuilder.Build(new RemoteDistributorRequest
            {
                Publisher = sql.Target2,
                PublisherReplicationName = publisherName,
                Distributor = sql.Target,
                DistributorReplicationName = distributorName,
                DistributionDatabase = details.DistributionDatabases[0],
                SnapshotFolder = details.DefaultSnapshotFolder!,
                AdministratorPassword = password,
                SetAdministratorPassword = true,
                RegisterPublisher = details.FindPublisher(publisherName) is null,
                PublisherConnection = agentLogin,
                TrustDistributorCertificate = trust ? true : null,
            }));

            Assert.True(await sql.Inspector.CheckDistributorPasswordAsync(sql.Server!, password, ct));
            publisherInfo = await sql.Inspector.InspectAsync(publisherServer, ct);
            Assert.True(publisherInfo.UsesRemoteDistributor);
            Assert.Equal(distributorName, publisherInfo.Distributor.DistributorServer, ignoreCase: true);
            var registered = (await sql.Inspector.GetDistributorDetailsAsync(sql.Server!, ct)).FindPublisher(publisherName);
            Assert.NotNull(registered);
            Assert.True(registered.IsActive);

            // Publish on the second server; its agents run at the distributor and sign in to the publisher.
            var script = new ReplicationScript("Publish through the remote distributor and subscribe");
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = sql.Target2,
                Database = source,
                PublicationName = publication,
                Articles = await sql.EligibleArticlesAsync(source, ReplicationType.Transactional, publisherServer),
                AgentSecurity = AgentSecurity.ServiceAccount with { PublisherConnection = agentLogin },
            }));
            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = sql.Target2,
                PublisherReplicationName = publisherName,
                PublisherDatabase = source,
                Publication = publication,
                Subscriber = sql.Target,
                SubscriberReplicationName = distributorName,
                SubscriberDatabase = copy,
                CreateSubscriberDatabase = true,
            }));
            script.Add(PublicationScriptBuilder.StartSnapshot(sql.Target2, source, publication));
            await sql.RunAsync(script);
            Assert.Equal(0, await sql.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM msdb.dbo.sysjobs WHERE CHARINDEX({TSql.Literal(source)}, name) > 0", server: publisherServer));
            Assert.True(await sql.CountAgentJobsAsync(source) >= 3, "The Log Reader, Snapshot and Distribution Agents run at the distributor.");

            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 3, SyncTimeout, "initial snapshot");
            await sql.ExecAsync("INSERT dbo.Customers (Name) VALUES (N'Through the remote distributor');", source, publisherServer);
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(copy, "dbo.Customers") == 4, SyncTimeout, "live change");

            // The monitor reads the publication from the distributor, under the publisher's name.
            var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections))
                .GetOverviewAsync([sql.Server!, publisherServer], ct);
            var pub = Assert.Single(overview.Publications, p => p.Publication == publication);
            Assert.Equal(publisherName, pub.Publisher, ignoreCase: true);
            Assert.Equal(sql.Server!.Id, pub.DistributorServerId);
            Assert.False(string.IsNullOrEmpty(pub.LogReaderAgentName));
            var sub = Assert.Single(overview.Subscriptions, s => s.Publication == publication);
            Assert.NotEqual(HealthLevel.Error, sub.Health);

            // Remove the publication, then stop using the distributor.
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target2, source, publication), allowWarnings: true);
            await sql.RunAsync(RemoteDistributorScriptBuilder.Disconnect(sql.Target2, publisherName, sql.Target, distributorName));
            Assert.False((await sql.Inspector.InspectAsync(publisherServer, ct)).Distributor.IsInstalled);
            Assert.Null((await sql.Inspector.GetDistributorDetailsAsync(sql.Server!, ct)).FindPublisher(publisherName));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(copy);
            await sql.DropDatabaseAsync(source, publisherServer);
            if (Environment.GetEnvironmentVariable("REPLICATOR_TEST_KEEP") != "1" &&
                (await sql.Inspector.InspectAsync(publisherServer, ct)).Distributor.IsInstalled)
            {
                await sql.Runner.RunAsync(RemoteDistributorScriptBuilder.Disconnect(sql.Target2, publisherName, sql.Target, distributorName), sql.Servers);
            }
        }
    }
}
