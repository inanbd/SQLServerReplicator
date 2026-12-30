using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>What an agent last reported about itself in the control database.</summary>
public sealed record ControlAgentReport
{
    public required string MachineName { get; init; }
    public required string Version { get; init; }
    public int ProtocolVersion { get; init; } = AgentProtocol.Version;
    public required string Account { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }

    /// <summary>When the report was written, by the database server's clock (what the agent sends is ignored).</summary>
    public DateTimeOffset HeartbeatUtc { get; init; }

    /// <summary>The newest settings revision the agent has applied.</summary>
    public long AppliedRevision { get; init; }

    /// <summary>Why the agent couldn't apply its settings, or parts of them; null when everything applied.</summary>
    public string? ConfigError { get; init; }

    /// <summary>The agent's <see cref="AgentStatus"/> as JSON.</summary>
    public string? Status { get; init; }
}

/// <summary>An agent's row in the control database: its signed settings and its latest report.</summary>
public sealed record ControlAgentRow
{
    public required Guid AgentId { get; init; }
    public required string Name { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public long ConfigRevision { get; init; }
    public string? Config { get; init; }
    public byte[]? ConfigSignature { get; init; }
    public DateTimeOffset? ConfigUpdatedUtc { get; init; }
    public ControlAgentReport? Report { get; init; }

    /// <summary>The database server's time when the row was read, to judge how old the report is without trusting either computer's clock.</summary>
    public DateTimeOffset ReadUtc { get; init; }

    /// <summary>How long ago the agent last reported; null when it never did.</summary>
    public TimeSpan? ReportAge => Report is { } report ? ReadUtc - report.HeartbeatUtc : null;
}

public sealed record ControlCommandRow(long Id, string Command, byte[] Signature);

/// <summary>
/// A command and what became of it. <paramref name="Age"/> is how long ago it was written, by the database server's
/// clock alone; <paramref name="Error"/> why the agent didn't carry it out.
/// </summary>
public sealed record ControlCommandOutcome(ControlCommandRow Command, DateTimeOffset CreatedUtc, TimeSpan Age, bool IsDone, string? Error);

/// <summary>An agent's signed settings as stored, and the newest revision it reported applying.</summary>
public sealed record ControlConfigRow(long Revision, string? Config, byte[]? Signature, long? AppliedRevision);

/// <summary>What the app checks before it sets up a control database and an agent's sign-in.</summary>
public sealed record ControlDatabaseProbe
{
    /// <summary>The control tables are there already.</summary>
    public bool HasTables { get; init; }

    /// <summary>The agents registered in the control database (empty when it has no tables yet, or the list can't be read).</summary>
    public IReadOnlyList<(Guid Id, string Name)> Agents { get; init; } = [];

    /// <summary>The server only takes Windows sign-ins, so SQL logins can't sign in.</summary>
    public bool WindowsSignInOnly { get; init; }

    /// <summary>The login the agent would use exists already.</summary>
    public bool LoginExists { get; init; }

    /// <summary>The database user the agent would use exists already.</summary>
    public bool UserExists { get; init; }

    /// <summary>Your sign-in may create logins (null when it couldn't be told).</summary>
    public bool? CanCreateLogins { get; init; }
}

/// <summary>
/// Reads and writes the control database. Consoles use it to manage agents on other servers, and
/// those agents use it to fetch their settings and commands and to report back.
/// </summary>
public sealed class ControlDatabase(ISqlConnectionFactory connections, ServerRegistration server, string database)
{
    private const int TimeoutSeconds = 60;

    public ServerRegistration Server { get; } = server;
    public string Database { get; } = database;

    public async Task<IReadOnlyList<ControlAgentRow>> GetAgentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadAgentsAsync(connection, null, cancellationToken);
    }

    public async Task<ControlAgentRow?> GetAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await ReadAgentsAsync(connection, agentId, cancellationToken)).FirstOrDefault();
    }

    /// <summary>An agent's settings and the newest revision it reported applying; null when the agent isn't registered.</summary>
    public async Task<ControlConfigRow?> GetConfigAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            SELECT a.config_revision, a.config, a.config_signature, s.applied_revision
            FROM {ControlScriptBuilder.AgentsTable} AS a
            LEFT JOIN {ControlScriptBuilder.StatusTable} AS s ON s.agent_id = a.agent_id
            WHERE a.agent_id = @agent;
            """);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ControlConfigRow(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : (byte[])reader[2],
            reader.IsDBNull(3) ? null : reader.GetInt64(3));
    }

    /// <summary>
    /// Writes new settings if nobody else wrote since <paramref name="expectedRevision"/> was read.
    /// Returns false when someone did; read again and repeat the change.
    /// </summary>
    public async Task<bool> WriteConfigAsync(Guid agentId, long expectedRevision, long newRevision, string json, byte[] signature, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            UPDATE {ControlScriptBuilder.AgentsTable}
            SET config_revision = @new, config = @config, config_signature = @signature, config_updated_utc = SYSUTCDATETIME()
            WHERE agent_id = @agent AND config_revision = @expected;
            """);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        command.Parameters.Add("@expected", SqlDbType.BigInt).Value = expectedRevision;
        command.Parameters.Add("@new", SqlDbType.BigInt).Value = newRevision;
        command.Parameters.Add("@config", SqlDbType.NVarChar, -1).Value = json;
        command.Parameters.Add("@signature", SqlDbType.VarBinary, 32).Value = signature;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task AddCommandAsync(Guid agentId, string json, byte[] signature, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"INSERT INTO {ControlScriptBuilder.CommandsTable} (agent_id, command, signature) VALUES (@agent, @command, @signature);");
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        command.Parameters.Add("@command", SqlDbType.NVarChar, -1).Value = json;
        command.Parameters.Add("@signature", SqlDbType.VarBinary, 32).Value = signature;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ControlCommandRow>> GetPendingCommandsAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"SELECT TOP (100) id, command, signature FROM {ControlScriptBuilder.CommandsTable} WHERE agent_id = @agent AND done_utc IS NULL ORDER BY id;");
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ControlCommandRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ControlCommandRow(reader.GetInt64(0), reader.GetString(1), (byte[])reader[2]));
        }

        return list;
    }

    /// <summary>What became of the latest commands, newest first: the ones the agent answered in the last hour and the ones of the last day it hasn't.</summary>
    public async Task<IReadOnlyList<ControlCommandOutcome>> GetRecentCommandsAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            SELECT TOP (100) id, command, signature, created_utc, DATEDIFF(second, created_utc, SYSUTCDATETIME()), done_utc, error
            FROM {ControlScriptBuilder.CommandsTable}
            WHERE agent_id = @agent
              AND (done_utc > DATEADD(hour, -1, SYSUTCDATETIME()) OR (done_utc IS NULL AND created_utc > DATEADD(day, -1, SYSUTCDATETIME())))
            ORDER BY id DESC;
            """);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ControlCommandOutcome>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ControlCommandOutcome(
                new ControlCommandRow(reader.GetInt64(0), reader.GetString(1), (byte[])reader[2]),
                Utc(reader.GetDateTime(3)),
                TimeSpan.FromSeconds(reader.GetInt32(4)),
                !reader.IsDBNull(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return list;
    }

    public async Task CompleteCommandAsync(long id, string? error, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"UPDATE {ControlScriptBuilder.CommandsTable} SET done_utc = SYSUTCDATETIME(), error = @error WHERE id = @id;");
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        command.Parameters.Add("@error", SqlDbType.NVarChar, -1).Value = (object?)error ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task WriteReportAsync(Guid agentId, ControlAgentReport report, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            UPDATE {ControlScriptBuilder.StatusTable}
            SET machine_name = @machine, version = @version, protocol_version = @protocol, account = @account, started_utc = @started,
                heartbeat_utc = SYSUTCDATETIME(), applied_revision = @applied, config_error = @error, status = @status
            WHERE agent_id = @agent;
            IF @@ROWCOUNT = 0
                INSERT INTO {ControlScriptBuilder.StatusTable}
                    (agent_id, machine_name, version, protocol_version, account, started_utc, heartbeat_utc, applied_revision, config_error, status)
                VALUES (@agent, @machine, @version, @protocol, @account, @started, SYSUTCDATETIME(), @applied, @error, @status);
            """);
        var p = command.Parameters;
        p.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        p.Add("@machine", SqlDbType.NVarChar, 128).Value = Truncate(report.MachineName, 128);
        p.Add("@version", SqlDbType.NVarChar, 64).Value = Truncate(report.Version, 64);
        p.Add("@protocol", SqlDbType.Int).Value = report.ProtocolVersion;
        p.Add("@account", SqlDbType.NVarChar, 256).Value = Truncate(report.Account, 256);
        p.Add("@started", SqlDbType.DateTime2).Value = report.StartedUtc.UtcDateTime;
        p.Add("@applied", SqlDbType.BigInt).Value = report.AppliedRevision;
        p.Add("@error", SqlDbType.NVarChar, -1).Value = (object?)report.ConfigError ?? DBNull.Value;
        p.Add("@status", SqlDbType.NVarChar, -1).Value = (object?)report.Status ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddRunsAsync(Guid agentId, IReadOnlyList<SyncRunResult> runs, CancellationToken cancellationToken = default)
    {
        if (runs.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var run in runs)
        {
            await using var command = Command(connection,
                $"INSERT INTO {ControlScriptBuilder.RunsTable} (agent_id, group_id, member_id, finished_utc, run) VALUES (@agent, @group, @member, @finished, @run);");
            command.Transaction = transaction;
            command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
            command.Parameters.Add("@group", SqlDbType.UniqueIdentifier).Value = run.GroupId;
            command.Parameters.Add("@member", SqlDbType.UniqueIdentifier).Value = run.MemberId;
            command.Parameters.Add("@finished", SqlDbType.DateTime2).Value = run.FinishedUtc.UtcDateTime;
            command.Parameters.Add("@run", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(run, AgentProtocol.Json);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The latest runs of a group's destinations (or one of them), newest first.</summary>
    public async Task<IReadOnlyList<SyncRunResult>> GetRunsAsync(Guid agentId, Guid groupId, Guid? memberId, int count, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            SELECT TOP (@count) run FROM {ControlScriptBuilder.RunsTable}
            WHERE agent_id = @agent AND group_id = @group AND (@member IS NULL OR member_id = @member)
            ORDER BY id DESC;
            """);
        command.Parameters.Add("@count", SqlDbType.Int).Value = Math.Clamp(count, 1, 1000);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        command.Parameters.Add("@group", SqlDbType.UniqueIdentifier).Value = groupId;
        command.Parameters.Add("@member", SqlDbType.UniqueIdentifier).Value = (object?)memberId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<SyncRunResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (JsonSerializer.Deserialize<SyncRunResult>(reader.GetString(0), AgentProtocol.Json) is { } run)
            {
                list.Add(run);
            }
        }

        return list;
    }

    /// <summary>Removes runs older than <paramref name="before"/>. (Commands are the consoles' to remove; see <see cref="PruneCommandsAsync"/>.)</summary>
    public async Task PruneAsync(Guid agentId, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"""
            DELETE FROM {ControlScriptBuilder.RunsTable} WHERE agent_id = @agent AND finished_utc < @before;
            """);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        command.Parameters.Add("@before", SqlDbType.DateTime2).Value = before.UtcDateTime;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Removes the commands from before <paramref name="before"/>, whether the agent answered them or not (consoles may delete; agents may not).</summary>
    public async Task PruneCommandsAsync(Guid agentId, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            $"DELETE FROM {ControlScriptBuilder.CommandsTable} WHERE agent_id = @agent AND created_utc < @before;");
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = agentId;
        command.Parameters.Add("@before", SqlDbType.DateTime2).Value = before.UtcDateTime;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Looks at the server and, when it exists, the control database: whether the tables are there,
    /// which agents are registered and whether the agent's login or user exists.
    /// </summary>
    public static async Task<ControlDatabaseProbe> ProbeAsync(
        ISqlConnectionFactory connections, ServerRegistration server, string database, bool databaseExists, bool azureSqlDatabase,
        string? principal, CancellationToken cancellationToken = default)
    {
        var probe = new ControlDatabaseProbe();
        if (!azureSqlDatabase)
        {
            await using var connection = connections.Create(server);
            await connection.OpenAsync(cancellationToken);
            await using var command = Command(connection,
                """
                SELECT CAST(SERVERPROPERTY('IsIntegratedSecurityOnly') AS int),
                       CASE WHEN @login IS NOT NULL AND SUSER_ID(@login) IS NOT NULL THEN 1 ELSE 0 END,
                       HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN');
                """);
            command.Parameters.Add("@login", SqlDbType.NVarChar, 128).Value = (object?)principal ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                probe = probe with
                {
                    WindowsSignInOnly = !reader.IsDBNull(0) && reader.GetInt32(0) == 1,
                    LoginExists = reader.GetInt32(1) == 1,
                    CanCreateLogins = reader.IsDBNull(2) ? null : reader.GetInt32(2) == 1,
                };
            }
        }

        if (!databaseExists)
        {
            return probe;
        }

        await using (var connection = connections.Create(server, database))
        {
            await connection.OpenAsync(cancellationToken);
            await using (var command = Command(connection,
                $"""
                SELECT CASE WHEN OBJECT_ID(N'{ControlScriptBuilder.AgentsTable}', N'U') IS NULL THEN 0 ELSE 1 END,
                       CASE WHEN @user IS NOT NULL AND DATABASE_PRINCIPAL_ID(@user) IS NOT NULL THEN 1 ELSE 0 END;
                """))
            {
                command.Parameters.Add("@user", SqlDbType.NVarChar, 128).Value = (object?)principal ?? DBNull.Value;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    probe = probe with { HasTables = reader.GetInt32(0) == 1, UserExists = reader.GetInt32(1) == 1 };
                }
            }

            if (probe.HasTables)
            {
                try
                {
                    await using var command = Command(connection, $"SELECT agent_id, name FROM {ControlScriptBuilder.AgentsTable};");
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    var agents = new List<(Guid, string)>();
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        agents.Add((reader.GetGuid(0), reader.GetString(1)));
                    }

                    probe = probe with { Agents = agents };
                }
                catch (SqlException ex) when (ex.Number == 229)
                {
                    // No permission to read the list: the script that follows will say so too.
                }
            }
        }

        return probe;
    }

    private async Task<IReadOnlyList<ControlAgentRow>> ReadAgentsAsync(SqlConnection connection, Guid? agentId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection,
            $"""
            SELECT a.agent_id, a.name, a.created_utc, a.config_revision, a.config, a.config_signature, a.config_updated_utc,
                   s.machine_name, s.version, s.protocol_version, s.account, s.started_utc, s.heartbeat_utc, s.applied_revision, s.config_error, s.status,
                   SYSUTCDATETIME()
            FROM {ControlScriptBuilder.AgentsTable} AS a
            LEFT JOIN {ControlScriptBuilder.StatusTable} AS s ON s.agent_id = a.agent_id
            WHERE @agent IS NULL OR a.agent_id = @agent
            ORDER BY a.name;
            """);
        command.Parameters.Add("@agent", SqlDbType.UniqueIdentifier).Value = (object?)agentId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ControlAgentRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ControlAgentRow
            {
                AgentId = reader.GetGuid(0),
                Name = reader.GetString(1),
                CreatedUtc = Utc(reader.GetDateTime(2)),
                ConfigRevision = reader.GetInt64(3),
                Config = reader.IsDBNull(4) ? null : reader.GetString(4),
                ConfigSignature = reader.IsDBNull(5) ? null : (byte[])reader[5],
                ConfigUpdatedUtc = reader.IsDBNull(6) ? null : Utc(reader.GetDateTime(6)),
                ReadUtc = Utc(reader.GetDateTime(16)),
                Report = reader.IsDBNull(7) ? null : new ControlAgentReport
                {
                    MachineName = reader.GetString(7),
                    Version = reader.GetString(8),
                    ProtocolVersion = reader.GetInt32(9),
                    Account = reader.GetString(10),
                    StartedUtc = Utc(reader.GetDateTime(11)),
                    HeartbeatUtc = Utc(reader.GetDateTime(12)),
                    AppliedRevision = reader.GetInt64(13),
                    ConfigError = reader.IsDBNull(14) ? null : reader.GetString(14),
                    Status = reader.IsDBNull(15) ? null : reader.GetString(15),
                },
            });
        }

        return list;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = connections.Create(Server, Database);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static SqlCommand Command(SqlConnection connection, string sql) => new(sql, connection) { CommandTimeout = TimeoutSeconds };

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
