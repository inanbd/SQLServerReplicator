using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.SqlServer;

/// <summary>Reads publication and subscription health from a distribution database.</summary>
public sealed class ReplicationMonitor(ISqlConnectionFactory connections)
{
    public async Task<(IReadOnlyList<PublicationStatus> Publications, IReadOnlyList<SubscriptionStatus> Subscriptions)> ReadDistributorAsync(
        ServerRegistration distributor, string distributionDatabase, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(distributor, distributionDatabase);
        await connection.OpenAsync(cancellationToken);

        var messages = await ReadAgentMessagesAsync(connection, cancellationToken);
        AgentMessage? MessageFor(string? agent) =>
            agent is not null && messages.TryGetValue(agent, out var m) ? m : null;

        // The monitor procedures report peer-to-peer publications as transactional.
        var peerToPeer = await ReadPeerToPeerPublicationsAsync(connection, cancellationToken);
        ReplicationType TypeOf(int monitorType, string? publisher, string? database, string? publication) =>
            monitorType == 0 && peerToPeer.Contains(PeerKey(publisher, database, publication))
                ? ReplicationType.PeerToPeer
                : ReplicationTypeText.FromMonitorPublicationType(monitorType);

        var publications = new List<PublicationStatus>();
        await using (var command = new SqlCommand("sys.sp_replmonitorhelppublication", connection) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 120 })
        {
            command.Parameters.AddWithValue("@publisher", DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                var snapshotAgent = row.String("snapshot_agentname");
                var logReader = row.String("logreader_agentname");
                publications.Add(new PublicationStatus
                {
                    DistributorServerId = distributor.Id,
                    DistributionDatabase = distributionDatabase,
                    Publisher = row.String("publisher") ?? distributor.ReplicationName ?? distributor.Address,
                    PublisherDatabase = row.String("publisher_db") ?? string.Empty,
                    Publication = row.String("publication") ?? string.Empty,
                    Type = TypeOf(row.Int("publication_type") ?? 0, row.String("publisher"), row.String("publisher_db"), row.String("publication")),
                    Status = (AgentRunState)(row.Int("status") ?? 0),
                    WarningFlags = row.Int("warning") ?? 0,
                    WorstLatencySeconds = row.Int("worst_latency"),
                    AverageLatencySeconds = row.Int("average_latency"),
                    SubscriptionCount = row.Int("subscriptioncount") ?? 0,
                    LastSync = row.DateTime("last_distsync"),
                    SnapshotAgentName = snapshotAgent,
                    LogReaderAgentName = logReader,
                    SnapshotAgentMessage = MessageFor(snapshotAgent),
                    LogReaderAgentMessage = MessageFor(logReader),
                });
            }
        }

        var subscriptions = new List<SubscriptionStatus>();
        foreach (var publicationType in new[] { 0, 1, 2 })
        {
            await using var command = new SqlCommand("sys.sp_replmonitorhelpsubscription", connection) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 120 };
            command.Parameters.AddWithValue("@publisher", DBNull.Value);
            command.Parameters.AddWithValue("@publication_type", publicationType);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                var agent = row.String("distribution_agentname") ?? row.String("mergeagentname");
                subscriptions.Add(new SubscriptionStatus
                {
                    DistributorServerId = distributor.Id,
                    DistributionDatabase = distributionDatabase,
                    Publisher = row.String("publisher") ?? distributor.ReplicationName ?? distributor.Address,
                    PublisherDatabase = row.String("publisher_db") ?? string.Empty,
                    Publication = row.String("publication") ?? string.Empty,
                    Type = TypeOf(row.Int("publication_type") ?? publicationType, row.String("publisher"), row.String("publisher_db"), row.String("publication")),
                    Subscriber = row.String("subscriber") ?? string.Empty,
                    SubscriberDatabase = row.String("subscriber_db") ?? string.Empty,
                    Kind = row.Int("subtype") == 1 ? SubscriptionKind.Pull : SubscriptionKind.Push,
                    Status = (AgentRunState)(row.Int("status") ?? 0),
                    WarningFlags = row.Int("warning") ?? 0,
                    LatencySeconds = row.Int("latency"),
                    LastSync = row.DateTime("last_distsync"),
                    AgentName = agent,
                    LastMessage = MessageFor(agent),
                });
            }
        }

        return (publications, subscriptions);
    }

    private static string PeerKey(string? publisher, string? database, string? publication) =>
        $"{publisher?.ToUpperInvariant()}|{database?.ToUpperInvariant()}|{publication?.ToUpperInvariant()}";

    /// <summary>Publications whose options mark them as peer-to-peer (bit 0x1), keyed by publisher, database and name.</summary>
    private static async Task<HashSet<string>> ReadPeerToPeerPublicationsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var command = new SqlCommand(
                """
                -- Newer distributors map publisher_id through MSreplservers; older ones use sys.servers.
                IF OBJECT_ID(N'dbo.MSreplservers', N'U') IS NOT NULL
                    SELECT r.srvname AS publisher, p.publisher_db, p.publication
                    FROM dbo.MSpublications AS p
                    JOIN dbo.MSreplservers AS r ON r.srvid = p.publisher_id
                    WHERE p.options & 1 = 1;
                ELSE
                    SELECT s.name AS publisher, p.publisher_db, p.publication
                    FROM dbo.MSpublications AS p
                    JOIN master.sys.servers AS s ON s.server_id = p.publisher_id
                    WHERE p.options & 1 = 1;
                """, connection) { CommandTimeout = 60 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(PeerKey(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }
        catch (SqlException)
        {
            // Without it peer-to-peer publications show as transactional, which is still correct data.
        }

        return result;
    }

    /// <summary>The newest history entry of every agent, keyed by agent (job) name.</summary>
    private static async Task<Dictionary<string, AgentMessage>> ReadAgentMessagesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT a.name, h.runstatus, h.[time], h.comments, e.error_text
            FROM dbo.MSdistribution_agents AS a
            OUTER APPLY (SELECT TOP (1) runstatus, [time], comments, error_id FROM dbo.MSdistribution_history WITH (NOLOCK) WHERE agent_id = a.id ORDER BY [timestamp] DESC) AS h
            OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
            UNION ALL
            SELECT a.name, h.runstatus, h.[time], h.comments, e.error_text
            FROM dbo.MSlogreader_agents AS a
            OUTER APPLY (SELECT TOP (1) runstatus, [time], comments, error_id FROM dbo.MSlogreader_history WITH (NOLOCK) WHERE agent_id = a.id ORDER BY [timestamp] DESC) AS h
            OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
            UNION ALL
            SELECT a.name, h.runstatus, h.[time], h.comments, e.error_text
            FROM dbo.MSsnapshot_agents AS a
            OUTER APPLY (SELECT TOP (1) runstatus, [time], comments, error_id FROM dbo.MSsnapshot_history WITH (NOLOCK) WHERE agent_id = a.id ORDER BY [timestamp] DESC) AS h
            OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
            UNION ALL
            -- Merge history keeps the run status per session.
            SELECT a.name, s.runstatus, h.[time], h.comments, e.error_text
            FROM dbo.MSmerge_agents AS a
            OUTER APPLY (SELECT TOP (1) session_id, [time], comments, error_id FROM dbo.MSmerge_history WITH (NOLOCK) WHERE agent_id = a.id ORDER BY [timestamp] DESC) AS h
            OUTER APPLY (SELECT TOP (1) runstatus FROM dbo.MSmerge_sessions WITH (NOLOCK) WHERE session_id = h.session_id) AS s
            OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e;
            """;

        var result = new Dictionary<string, AgentMessage>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                var name = row.String("name");
                if (name is null || row.Value("runstatus") is null)
                {
                    continue;
                }

                result[name] = new AgentMessage(name, (AgentRunState)(row.Int("runstatus") ?? 0), row.DateTime("time"),
                    AgentErrorHints.Explain(row.String("comments")), AgentErrorHints.Explain(row.String("error_text")));
            }
        }
        catch (SqlException)
        {
            // History is a nice-to-have; status still comes from the monitor procedures.
        }

        return result;
    }
}

/// <summary>Collects replication health from every registered server that hosts a distribution database.</summary>
public sealed class ReplicationOverviewService(ISqlConnectionFactory connections, ReplicationMonitor monitor)
{
    public async Task<ReplicationOverview> GetOverviewAsync(IEnumerable<ServerRegistration> servers, CancellationToken cancellationToken = default)
    {
        var publications = new List<PublicationStatus>();
        var subscriptions = new List<SubscriptionStatus>();
        var problems = new List<MonitorProblem>();
        var gate = new object();

        await Parallel.ForEachAsync(servers, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken }, async (server, ct) =>
        {
            try
            {
                var distributionDatabases = await GetDistributionDatabasesAsync(server, ct);
                foreach (var database in distributionDatabases)
                {
                    var (pubs, subs) = await monitor.ReadDistributorAsync(server, database, ct);
                    lock (gate)
                    {
                        publications.AddRange(pubs);
                        subscriptions.AddRange(subs);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (gate)
                {
                    problems.Add(new MonitorProblem(server.Id, server.EffectiveName, SqlErrorTranslator.ToFriendlyMessage(ex)));
                }
            }
        });

        return new ReplicationOverview(
            publications.DistinctBy(p => p.Key).OrderBy(p => p.Publisher).ThenBy(p => p.PublisherDatabase).ThenBy(p => p.Publication).ToList(),
            subscriptions.DistinctBy(s => s.Key).OrderBy(s => s.Publication).ThenBy(s => s.Subscriber).ThenBy(s => s.SubscriberDatabase).ToList(),
            problems.OrderBy(p => p.ServerName).ToList(),
            DateTimeOffset.Now);
    }

    private async Task<IReadOnlyList<string>> GetDistributionDatabasesAsync(ServerRegistration server, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create(server);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "IF COL_LENGTH(N'sys.databases', N'is_distributor') IS NOT NULL EXEC(N'SELECT name FROM sys.databases WHERE is_distributor = 1 AND state = 0');",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }
}
