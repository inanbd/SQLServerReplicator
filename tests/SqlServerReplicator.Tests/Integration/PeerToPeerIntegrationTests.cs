using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// Two databases on the test instance act as the two nodes of a topology; peer-to-peer only needs
/// them to be different databases.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class PeerToPeerIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Peer_to_peer_topology_syncs_both_ways_resolves_conflicts_and_nodes_can_be_removed()
    {
        sql.RequireServer();
        if (sql.Info.EngineEdition != EngineEdition.Enterprise)
        {
            Assert.Skip("Peer-to-peer replication needs Enterprise or Developer edition.");
        }

        var ct = TestContext.Current.CancellationToken;
        var source = $"ReplTest_P2P_{Guid.NewGuid().ToString("N")[..6]}";
        var peer = source + "_Peer";
        var third = source + "_Third";
        var publication = source + "_Pub";
        var name = sql.Info.ServerName;
        var folder = await sql.Inspector.GetDefaultBackupFolderAsync(sql.Server!, ct) ?? sql.Info.DefaultDataPath
            ?? throw new InvalidOperationException("The server reported no backup or data folder.");
        var separator = folder.Contains('/') ? "/" : "\\";
        var backupFile = folder.TrimEnd('/', '\\') + separator + source + "_peer.bak";
        await sql.CreateSourceDatabaseAsync(source);
        try
        {
            var articles = await sql.EligibleArticlesAsync(source, ReplicationType.PeerToPeer);
            Assert.DoesNotContain(articles, a => a.Table == "AuditNoPk");
            var lastWriter = PeerToPeerScriptBuilder.SupportsLastWriterWins(sql.Info.ProductVersion);
            var request = new PeerToPeerRequest
            {
                PublicationName = publication,
                Articles = articles,
                Source = new PeerNode { Server = sql.Target, ReplicationName = name, Database = source, NodeId = 1 },
                NewNodes = [new PeerNode { Server = sql.Target, ReplicationName = name, Database = peer, NodeId = 2 }],
                BackupFile = backupFile,
                SourceFiles = await sql.Inspector.GetDatabaseFilesAsync(sql.Server!, source, ct),
                ConflictPolicy = lastWriter ? PeerConflictPolicy.LastWriterWins : PeerConflictPolicy.HighestNodeWins,
            };
            await sql.RunAsync(PeerToPeerScriptBuilder.Build(request), allowWarnings: true);

            // The restored node has the data, and both nodes know their place in the topology.
            Assert.Equal(2, await sql.CountRowsAsync(peer, "dbo.Orders"));
            Assert.Equal(1, await sql.CountRowsAsync(peer, "archive.Orders"));
            var state = await sql.Inspector.GetPublishingStateAsync(sql.Server!, source, ct);
            Assert.Equal(ReplicationType.PeerToPeer, Assert.Single(state.Publications).Type);
            Assert.True(state.LogReaderAgentExists);
            var topology = await sql.Inspector.GetPeerTopologyAsync(sql.Server!, source, publication, ct);
            Assert.NotNull(topology);
            Assert.Equal(1, topology.NodeId);
            Assert.True(topology.ContinueOnConflict);
            Assert.Equal(lastWriter, topology.LastWriterWins);
            var link = Assert.Single(topology.Peers);
            Assert.Equal(peer, link.Database, ignoreCase: true);
            Assert.Equal(2, (await sql.Inspector.GetPeerTopologyAsync(sql.Server!, peer, publication, ct))!.NodeId);

            // The monitor shows both nodes as peer-to-peer publications, each sending to the other.
            var overview = await new ReplicationOverviewService(sql.Connections, new ReplicationMonitor(sql.Connections)).GetOverviewAsync([sql.Server!], ct);
            Assert.Empty(overview.Problems);
            var publications = overview.Publications.Where(p => p.Publication == publication).ToList();
            Assert.Equal(2, publications.Count);
            Assert.All(publications, p => Assert.Equal(ReplicationType.PeerToPeer, p.Type));
            var links = overview.Subscriptions.Where(s => s.Publication == publication).ToList();
            Assert.Equal(2, links.Count);
            Assert.All(links, s => Assert.Equal(ReplicationType.PeerToPeer, s.Type));

            // Changes flow both ways.
            await sql.ExecAsync("INSERT dbo.Orders VALUES (10, 1, 1.00);", source);
            await sql.ExecAsync("INSERT dbo.Orders VALUES (20, 2, 2.00);", peer);
            foreach (var database in new[] { source, peer })
            {
                await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(database, "dbo.Orders") == 4, SyncTimeout, $"orders in {database}");
            }

            // Both nodes change the same row while their agents are stopped: they still end up equal,
            // and the conflict is logged on both.
            var agents = links.Select(l => l.AgentName!).ToList();
            foreach (var agent in agents)
            {
                await sql.RunAsync(MaintenanceScriptBuilder.StopAgentJob(sql.Target, agent, "distribution agent"));
            }

            await sql.ExecAsync("UPDATE dbo.Orders SET Amount = 111.00 WHERE Id = 1;", source);
            await sql.ExecAsync("UPDATE dbo.Orders SET Amount = 222.00 WHERE Id = 1;", peer);
            foreach (var agent in agents)
            {
                await sql.RunAsync(MaintenanceScriptBuilder.StartAgentJob(sql.Target, agent, "distribution agent"));
            }

            await SqlServerFixture.WaitUntilAsync(async () =>
                    await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", source) ==
                    await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", peer) &&
                    await sql.CountRowsAsync(source, "dbo.conflict_dbo_Orders") > 0 &&
                    await sql.CountRowsAsync(peer, "dbo.conflict_dbo_Orders") > 0,
                SyncTimeout, "the conflict to be resolved on both nodes");
            if (lastWriter)
            {
                Assert.Equal(222.00m, await sql.ScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1", source));
            }

            // Add a third node later, copied from the source and linked to both existing nodes.
            var before = await sql.Inspector.GetPeerTopologyAsync(sql.Server!, source, publication, ct);
            Assert.Equal(2, before!.HighestNodeIdUsed);
            var existingArticles = await sql.Inspector.GetArticlesAsync(sql.Server!, source, publication, ct);
            await sql.RunAsync(PeerToPeerScriptBuilder.Build(request with
            {
                Articles = existingArticles.Select(a => a.ToSelection()).ToList(),
                CreateSourcePublication = false,
                ExistingNodes = [new PeerNode { Server = sql.Target, ReplicationName = name, Database = peer, NodeId = 2 }],
                NewNodes = [new PeerNode { Server = sql.Target, ReplicationName = name, Database = third, NodeId = before.HighestNodeIdUsed + 1 }],
            }), allowWarnings: true);
            Assert.Equal(4, await sql.CountRowsAsync(third, "dbo.Orders"));
            Assert.Equal(2, (await sql.Inspector.GetPeerTopologyAsync(sql.Server!, peer, publication, ct))!.Peers.Count);
            await sql.ExecAsync("INSERT dbo.Orders VALUES (30, 1, 3.00);", third);
            await sql.ExecAsync("INSERT dbo.Orders VALUES (40, 2, 4.00);", peer);
            foreach (var database in new[] { source, peer, third })
            {
                await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(database, "dbo.Orders") == 6, SyncTimeout, $"orders in {database}");
            }

            // Take the peer out: the others stop sending to it and its agents are gone.
            var peerTopology = await sql.Inspector.GetPeerTopologyAsync(sql.Server!, peer, publication, ct);
            Assert.Equal(2, peerTopology!.Peers.Count);
            await sql.RunAsync(PeerToPeerScriptBuilder.RemoveNode(sql.Target, name, peer, publication,
                peerTopology.Peers.Select(p => (p, (ScriptTarget?)sql.Target)).ToList()), allowWarnings: true);
            Assert.Null(await sql.ScalarAsync<object>("SELECT OBJECT_ID(N'dbo.syspublications')", peer));
            Assert.Equal(0, await sql.CountAgentJobsAsync(peer));
            Assert.Equal(6, await sql.CountRowsAsync(peer, "dbo.Orders"));
            var remaining = await sql.Inspector.GetPeerTopologyAsync(sql.Server!, source, publication, ct);
            Assert.Equal(third, Assert.Single(remaining!.Peers).Database, ignoreCase: true);

            // The two remaining nodes still sync.
            await sql.ExecAsync("INSERT dbo.Orders VALUES (50, 1, 5.00);", source);
            await SqlServerFixture.WaitUntilAsync(async () => await sql.CountRowsAsync(third, "dbo.Orders") == 7, SyncTimeout, "orders in the third node");

            var thirdTopology = await sql.Inspector.GetPeerTopologyAsync(sql.Server!, third, publication, ct);
            await sql.RunAsync(PeerToPeerScriptBuilder.RemoveNode(sql.Target, name, third, publication,
                thirdTopology!.Peers.Select(p => (p, (ScriptTarget?)sql.Target)).ToList()), allowWarnings: true);
            Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.syssubscriptions WHERE srvid >= 0", source));
            Assert.Equal(0, await sql.CountAgentJobsAsync(third));

            // The last node can be removed like any publication.
            await sql.RunAsync(MaintenanceScriptBuilder.DropPublication(sql.Target, source, publication, ReplicationType.PeerToPeer));
            Assert.Null(await sql.ScalarAsync<object>("SELECT OBJECT_ID(N'dbo.syspublications')", source));
            Assert.Equal(0, await sql.CountAgentJobsAsync(source));
        }
        finally
        {
            await sql.DropDatabaseAsync(third);
            await sql.DropDatabaseAsync(peer);
            await sql.DropDatabaseAsync(source);
            if (Environment.GetEnvironmentVariable("REPLICATOR_TEST_KEEP") != "1")
            {
                try
                {
                    await sql.ExecAsync($"EXEC master.sys.xp_delete_file 0, {TSql.Literal(backupFile)};");
                }
                catch (Microsoft.Data.SqlClient.SqlException)
                {
                    // Leaving a test backup behind is harmless.
                }
            }
        }
    }
}
