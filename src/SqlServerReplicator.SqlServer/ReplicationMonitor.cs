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

        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        var messages = await ReadAgentMessagesAsync(connection, clock, cancellationToken);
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
                    LastSync = clock.At(row.DateTime("last_distsync")),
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
                    LastSync = clock.At(row.DateTime("last_distsync")),
                    AgentName = agent,
                    LastMessage = MessageFor(agent),
                });
            }
        }

        var stopped = await ReadStoppedAgentsAsync(connection, messages, cancellationToken);
        return stopped.Count == 0 ? (publications, subscriptions) : MarkStoppedAgents(publications, subscriptions, stopped);
    }

    /// <summary>
    /// Says which publications and subscriptions wait for an agent that should be running. The monitor procedures give an
    /// agent that someone stopped the same status as one between two scheduled runs.
    /// </summary>
    internal static (IReadOnlyList<PublicationStatus> Publications, IReadOnlyList<SubscriptionStatus> Subscriptions) MarkStoppedAgents(
        IReadOnlyList<PublicationStatus> publications, IReadOnlyList<SubscriptionStatus> subscriptions, IReadOnlySet<string> stoppedAgents)
    {
        bool IsStopped(string? agent) => agent is not null && stoppedAgents.Contains(agent);

        // The database's log reader may be listed for a snapshot publication too, which doesn't use it.
        var withoutLogReader = publications
            .Where(p => p.Type is ReplicationType.Transactional or ReplicationType.PeerToPeer && IsStopped(p.LogReaderAgentName))
            .Select(p => p.Key)
            .ToHashSet(StringComparer.Ordinal);
        var marked = subscriptions
            .Select(s => s with { AgentStopped = IsStopped(s.AgentName), LogReaderStopped = withoutLogReader.Contains(s.PublicationKey) })
            .ToList();

        // Its own status doesn't tell: that is the one of its busiest agent, and the Log Reader Agent counts as one of them.
        var withoutRunningSubscriptions = marked.GroupBy(s => s.PublicationKey).Where(g => g.All(s => s.AgentStopped)).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return (publications.Select(p => p with
        {
            LogReaderStopped = withoutLogReader.Contains(p.Key),
            AgentsStopped = withoutRunningSubscriptions.Contains(p.Key),
        }).ToList(), marked);
    }

    /// <summary>
    /// The agents set to run continuously whose job isn't running, or whose last message is that they ended. Jobs of pull
    /// subscriptions are at the subscriber, so nothing is known about those here.
    /// </summary>
    private static async Task<HashSet<string>> ReadStoppedAgentsAsync(
        SqlConnection connection, IReadOnlyDictionary<string, AgentMessage> messages, CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT a.name,
                   CASE WHEN EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity AS ja
                                     WHERE ja.job_id = a.job_id AND ja.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
                                       AND ja.start_execution_date IS NOT NULL AND ja.stop_execution_date IS NULL) THEN 1 ELSE 0 END AS is_running
            FROM (SELECT name, job_id FROM dbo.MSdistribution_agents
                  UNION ALL SELECT name, job_id FROM dbo.MSlogreader_agents
                  UNION ALL SELECT name, job_id FROM dbo.MSmerge_agents) AS a
            WHERE EXISTS (SELECT 1 FROM msdb.dbo.sysjobsteps AS s
                          WHERE s.job_id = a.job_id AND s.subsystem IN (N'Distribution', N'LogReader', N'Merge')
                            AND s.command COLLATE Latin1_General_CI_AS LIKE N'%-Continuous%');
            """;

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                if (row.String("name") is { } name &&
                    (!row.Bool("is_running") || (messages.TryGetValue(name, out var message) && message.RunStatus == AgentRunState.Succeeded)))
                {
                    result.Add(name);
                }
            }
        }
        catch (SqlException)
        {
            // Reading the jobs needs rights in msdb. Without them a stopped agent shows as "Not running (last run succeeded)".
        }

        return result;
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
    private static async Task<Dictionary<string, AgentMessage>> ReadAgentMessagesAsync(SqlConnection connection, ServerClock clock, CancellationToken cancellationToken)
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

                result[name] = new AgentMessage(name, (AgentRunState)(row.Int("runstatus") ?? 0), clock.At(row.DateTime("time")),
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
