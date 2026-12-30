using System.Data;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.SqlServer;

/// <summary>Which history table an agent writes to at the distributor.</summary>
public enum AgentKind
{
    Distribution,
    LogReader,
    Snapshot,
    Merge,
}

/// <summary>
/// Reads the details behind the overview for one publication or subscription: undistributed commands,
/// agent history, merge sessions, and tracer tokens. Kept out of the overview refresh because each read
/// is per item.
/// </summary>
public sealed class ReplicationDetailsReader(ISqlConnectionFactory connections)
{
    /// <summary>Pending commands (transactional only), recent agent history and, for merge, recent sessions.</summary>
    public async Task<SubscriptionDetails> GetSubscriptionDetailsAsync(
        ServerRegistration distributor, SubscriptionStatus subscription, int historyCount = 30, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(distributor, subscription.DistributionDatabase);
        await connection.OpenAsync(cancellationToken);

        PendingCommands? pending = null;
        if (subscription.Type is ReplicationType.Transactional or ReplicationType.PeerToPeer)
        {
            pending = await ReadPendingCommandsAsync(connection, subscription, cancellationToken);
        }

        if (subscription.AgentName is not { } agent)
        {
            return new SubscriptionDetails(pending, [], []);
        }

        if (subscription.Type == ReplicationType.Merge)
        {
            return new SubscriptionDetails(null,
                await ReadHistoryAsync(connection, AgentKind.Merge, agent, historyCount, cancellationToken),
                await ReadMergeSessionsAsync(connection, agent, historyCount, cancellationToken));
        }

        return new SubscriptionDetails(pending, await ReadHistoryAsync(connection, AgentKind.Distribution, agent, historyCount, cancellationToken), []);
    }

    /// <summary>Recent history of a publication's Log Reader or Snapshot Agent.</summary>
    public async Task<IReadOnlyList<AgentHistoryEntry>> GetAgentHistoryAsync(
        ServerRegistration distributor, string distributionDatabase, AgentKind kind, string agentName, int count = 30, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(distributor, distributionDatabase);
        await connection.OpenAsync(cancellationToken);
        return await ReadHistoryAsync(connection, kind, agentName, count, cancellationToken);
    }

    /// <summary>
    /// Writes a tracer token into a transactional publication (at the publisher). Returns its ID, to read
    /// its progress with <see cref="GetTracerTokenAsync"/>.
    /// </summary>
    public async Task<int> PostTracerTokenAsync(ServerRegistration publisher, string database, string publication, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(publisher, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("sys.sp_posttracertoken", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@publication", SqlDbType.NVarChar, 128) { Value = publication });
        var id = new SqlParameter("@tracer_token_id", SqlDbType.Int) { Direction = ParameterDirection.Output };
        command.Parameters.Add(id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (int)id.Value;
    }

    /// <summary>How far a tracer token has travelled: to the distributor, and to each subscriber.</summary>
    public async Task<TracerTokenResult> GetTracerTokenAsync(
        ServerRegistration publisher, string database, string publication, int tokenId, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(publisher, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("sys.sp_helptracertokenhistory", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@publication", SqlDbType.NVarChar, 128) { Value = publication });
        command.Parameters.Add(new SqlParameter("@tracer_id", SqlDbType.Int) { Value = tokenId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        int? distributorLatency = null;
        var subscribers = new List<TracerTokenSubscriber>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            distributorLatency ??= row.Int("distributor_latency");
            if (row.String("subscriber") is { } subscriber)
            {
                subscribers.Add(new TracerTokenSubscriber(subscriber, row.String("subscriber_db") ?? string.Empty,
                    row.Int("subscriber_latency"), row.Int("overall_latency")));
            }
        }

        return new TracerTokenResult(tokenId, distributorLatency, subscribers);
    }

    /// <summary>Removes a tracer token's history once it has been read; SQL Server would otherwise keep it until cleanup.</summary>
    public async Task DeleteTracerTokenAsync(ServerRegistration publisher, string database, string publication, int tokenId, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(publisher, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("sys.sp_deletetracertokenhistory", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@publication", SqlDbType.NVarChar, 128) { Value = publication });
        command.Parameters.Add(new SqlParameter("@tracer_id", SqlDbType.Int) { Value = tokenId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<PendingCommands?> ReadPendingCommandsAsync(SqlConnection connection, SubscriptionStatus s, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand("sys.sp_replmonitorsubscriptionpendingcmds", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
            command.Parameters.Add(new SqlParameter("@publisher", SqlDbType.NVarChar, 128) { Value = s.Publisher });
            command.Parameters.Add(new SqlParameter("@publisher_db", SqlDbType.NVarChar, 128) { Value = s.PublisherDatabase });
            command.Parameters.Add(new SqlParameter("@publication", SqlDbType.NVarChar, 128) { Value = s.Publication });
            command.Parameters.Add(new SqlParameter("@subscriber", SqlDbType.NVarChar, 128) { Value = s.Subscriber });
            command.Parameters.Add(new SqlParameter("@subscriber_db", SqlDbType.NVarChar, 128) { Value = s.SubscriberDatabase });
            command.Parameters.Add(new SqlParameter("@subscription_type", SqlDbType.Int) { Value = s.Kind == SubscriptionKind.Pull ? 1 : 0 });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var row = new ColumnMap(reader);
            return new PendingCommands(Convert.ToInt64(row.Value("pendingcmdcount") ?? 0L, System.Globalization.CultureInfo.InvariantCulture),
                row.Int("estimatedprocesstime") ?? 0);
        }
        catch (SqlException)
        {
            // For example a subscription that was just removed; the rest of the details still help.
            return null;
        }
    }

    private static async Task<IReadOnlyList<AgentHistoryEntry>> ReadHistoryAsync(
        SqlConnection connection, AgentKind kind, string agentName, int count, CancellationToken cancellationToken)
    {
        var sql = kind switch
        {
            AgentKind.Distribution =>
                """
                SELECT TOP (@count) h.[time], h.runstatus, h.comments, h.duration, h.delivered_commands, h.current_delivery_latency AS latency, e.error_text
                FROM dbo.MSdistribution_agents AS a
                JOIN dbo.MSdistribution_history AS h WITH (NOLOCK) ON h.agent_id = a.id
                OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
                WHERE a.name = @agent
                ORDER BY h.[timestamp] DESC;
                """,
            AgentKind.LogReader =>
                """
                SELECT TOP (@count) h.[time], h.runstatus, h.comments, h.duration, h.delivered_commands, h.delivery_latency AS latency, e.error_text
                FROM dbo.MSlogreader_agents AS a
                JOIN dbo.MSlogreader_history AS h WITH (NOLOCK) ON h.agent_id = a.id
                OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
                WHERE a.name = @agent
                ORDER BY h.[timestamp] DESC;
                """,
            AgentKind.Snapshot =>
                """
                SELECT TOP (@count) h.[time], h.runstatus, h.comments, h.duration, h.delivered_commands, CAST(NULL AS int) AS latency, e.error_text
                FROM dbo.MSsnapshot_agents AS a
                JOIN dbo.MSsnapshot_history AS h WITH (NOLOCK) ON h.agent_id = a.id
                OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
                WHERE a.name = @agent
                ORDER BY h.[timestamp] DESC;
                """,
            _ =>
                """
                SELECT TOP (@count) h.[time], s.runstatus, h.comments, s.duration, CAST(NULL AS int) AS delivered_commands, CAST(NULL AS int) AS latency, e.error_text
                FROM dbo.MSmerge_agents AS a
                JOIN dbo.MSmerge_history AS h WITH (NOLOCK) ON h.agent_id = a.id
                LEFT JOIN dbo.MSmerge_sessions AS s WITH (NOLOCK) ON s.session_id = h.session_id
                OUTER APPLY (SELECT TOP (1) error_text FROM dbo.MSrepl_errors WITH (NOLOCK) WHERE id = h.error_id AND h.error_id <> 0 ORDER BY [time] DESC) AS e
                WHERE a.name = @agent
                ORDER BY h.[timestamp] DESC;
                """,
        };

        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        var entries = new List<AgentHistoryEntry>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
        command.Parameters.Add(new SqlParameter("@agent", SqlDbType.NVarChar, 100) { Value = agentName });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            entries.Add(new AgentHistoryEntry(
                clock.At(row.DateTime("time")) ?? DateTimeOffset.MinValue,
                (AgentRunState)(row.Int("runstatus") ?? 0),
                row.String("comments")?.Trim(),
                row.Int("duration"),
                row.Int("delivered_commands"),
                row.Int("latency"),
                AgentErrorHints.Explain(row.String("error_text")?.Trim())));
        }

        return entries;
    }

    private static async Task<IReadOnlyList<MergeSession>> ReadMergeSessionsAsync(
        SqlConnection connection, string agentName, int count, CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT TOP (@count) s.start_time, s.duration, s.runstatus,
                s.upload_inserts + s.upload_updates + s.upload_deletes AS uploaded,
                s.download_inserts + s.download_updates + s.download_deletes AS downloaded,
                s.upload_conflicts + s.download_conflicts AS conflicts
            FROM dbo.MSmerge_agents AS a
            JOIN dbo.MSmerge_sessions AS s WITH (NOLOCK) ON s.agent_id = a.id
            WHERE a.name = @agent
            ORDER BY s.start_time DESC;
            """;
        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        var sessions = new List<MergeSession>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
        command.Parameters.Add(new SqlParameter("@agent", SqlDbType.NVarChar, 100) { Value = agentName });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            sessions.Add(new MergeSession(
                clock.At(row.DateTime("start_time")) ?? DateTimeOffset.MinValue,
                row.Int("duration") ?? 0,
                (AgentRunState)(row.Int("runstatus") ?? 0),
                row.Int("uploaded") ?? 0,
                row.Int("downloaded") ?? 0,
                row.Int("conflicts") ?? 0));
        }

        return sessions;
    }
}
