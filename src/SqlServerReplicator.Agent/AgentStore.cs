using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Agent;

/// <summary>Where one destination stands, as the agent keeps it between runs and restarts.</summary>
public sealed record MemberRecord
{
    public required Guid GroupId { get; init; }
    public required Guid MemberId { get; init; }
    public SyncMemberState State { get; init; } = SyncMemberState.Initializing;

    /// <summary>The next first copy copies the data even if the destination was added as already in sync.</summary>
    public bool CopyRequested { get; init; }

    /// <summary>The next first copy drops and recreates the destination tables.</summary>
    public bool RecreateTables { get; init; }
    public DateTimeOffset? LastRunUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public string? LastError { get; init; }
    public int ConsecutiveFailures { get; init; }
    public long RowsToMember { get; init; }
    public long RowsToSource { get; init; }
    public long Conflicts { get; init; }
}

/// <summary>
/// The agent's SQLite database: the groups it syncs, the servers they use (passwords encrypted), where
/// each destination stands, and the runs that did something. It lives in a folder only the system
/// and administrators can open.
/// </summary>
public sealed class AgentStore(string databasePath, ICredentialProtector protector)
{
    private const int SchemaVersion = 2;

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
    }.ToString();

    public string DatabasePath { get; } = databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
        await using var connection = await OpenAsync(cancellationToken);
        var version = Convert.ToInt32(await ScalarAsync(connection, "PRAGMA user_version;", null, cancellationToken), CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException($"The agent's database at '{DatabasePath}' was written by a newer version of the agent. Install that version again.");
        }

        if (version < 1)
        {
            await ExecAsync(connection,
                """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS servers (id TEXT PRIMARY KEY, json TEXT NOT NULL, protected_password TEXT NULL);
                CREATE TABLE IF NOT EXISTS groups (id TEXT PRIMARY KEY, json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS members (
                    group_id TEXT NOT NULL,
                    member_id TEXT NOT NULL,
                    json TEXT NOT NULL,
                    PRIMARY KEY (group_id, member_id));
                CREATE TABLE IF NOT EXISTS runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    group_id TEXT NOT NULL,
                    member_id TEXT NOT NULL,
                    finished_utc TEXT NOT NULL,
                    json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_runs_member ON runs (group_id, member_id, id);
                PRAGMA user_version = 1;
                """, null, cancellationToken);
        }

        if (version < 2)
        {
            await ExecAsync(connection,
                """
                CREATE TABLE IF NOT EXISTS settings (name TEXT PRIMARY KEY, value TEXT NOT NULL);
                PRAGMA user_version = 2;
                """, null, cancellationToken);
        }
    }

    /// <summary>A value the agent keeps for itself, such as the newest settings revision it applied.</summary>
    public async Task<string?> GetSettingAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ScalarAsync(connection, "SELECT value FROM settings WHERE name = $name;", [("$name", name)], cancellationToken) as string;
    }

    /// <summary>Stores a value; null removes it.</summary>
    public async Task SetSettingAsync(string name, string? value, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (value is null)
        {
            await ExecAsync(connection, "DELETE FROM settings WHERE name = $name;", [("$name", name)], cancellationToken);
        }
        else
        {
            await ExecAsync(connection,
                "INSERT INTO settings (name, value) VALUES ($name, $value) ON CONFLICT (name) DO UPDATE SET value = excluded.value;",
                [("$name", name), ("$value", value)], cancellationToken);
        }
    }

    /// <summary>Saves a server. Without a password, the one already stored is kept.</summary>
    public async Task SaveServerAsync(ServerRegistration server, CancellationToken cancellationToken)
    {
        var copy = server.Clone();
        copy.Password = null;
        var json = JsonSerializer.Serialize(copy, AgentProtocol.Json);
        await using var connection = await OpenAsync(cancellationToken);
        if (string.IsNullOrEmpty(server.Password))
        {
            await ExecAsync(connection,
                "INSERT INTO servers (id, json) VALUES ($id, $json) ON CONFLICT (id) DO UPDATE SET json = excluded.json;",
                [("$id", server.Id.ToString()), ("$json", json)], cancellationToken);
        }
        else
        {
            await ExecAsync(connection,
                """
                INSERT INTO servers (id, json, protected_password) VALUES ($id, $json, $password)
                ON CONFLICT (id) DO UPDATE SET json = excluded.json, protected_password = excluded.protected_password;
                """,
                [("$id", server.Id.ToString()), ("$json", json), ("$password", protector.Protect(server.Password))], cancellationToken);
        }
    }

    /// <summary>Every stored server; with <paramref name="includePasswords"/>, with its password decrypted.</summary>
    public async Task<IReadOnlyDictionary<Guid, ServerRegistration>> GetServersAsync(bool includePasswords, CancellationToken cancellationToken)
    {
        var servers = new Dictionary<Guid, ServerRegistration>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT json, protected_password FROM servers;", null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var server = JsonSerializer.Deserialize<ServerRegistration>(reader.GetString(0), AgentProtocol.Json)!;
            server.Password = includePasswords && !reader.IsDBNull(1) ? protector.Unprotect(reader.GetString(1)) : null;
            servers[server.Id] = server;
        }

        return servers;
    }

    /// <summary>Forgets servers no group uses any more, with their passwords.</summary>
    public async Task DeleteServersExceptAsync(IReadOnlySet<Guid> used, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var ids = new List<string>();
        await using (var command = Command(connection, "SELECT id FROM servers;", null))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetString(0));
            }
        }

        foreach (var id in ids.Where(id => !used.Contains(Guid.Parse(id))))
        {
            await ExecAsync(connection, "DELETE FROM servers WHERE id = $id;", [("$id", id)], cancellationToken);
        }
    }

    public async Task SaveGroupAsync(SyncGroup group, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection,
            "INSERT INTO groups (id, json) VALUES ($id, $json) ON CONFLICT (id) DO UPDATE SET json = excluded.json;",
            [("$id", group.Id.ToString()), ("$json", JsonSerializer.Serialize(group, AgentProtocol.Json))], cancellationToken);
    }

    public async Task<IReadOnlyList<SyncGroup>> GetGroupsAsync(CancellationToken cancellationToken)
    {
        var groups = new List<SyncGroup>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT json FROM groups;", null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            groups.Add(JsonSerializer.Deserialize<SyncGroup>(reader.GetString(0), AgentProtocol.Json)!);
        }

        return groups;
    }

    /// <summary>Forgets a group, where its destinations stood and its run history.</summary>
    public async Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var table in new[] { "runs", "members" })
        {
            await ExecAsync(connection, $"DELETE FROM {table} WHERE group_id = $group;", [("$group", groupId.ToString())], cancellationToken, transaction);
        }

        await ExecAsync(connection, "DELETE FROM groups WHERE id = $group;", [("$group", groupId.ToString())], cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveMemberAsync(MemberRecord record, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection,
            """
            INSERT INTO members (group_id, member_id, json) VALUES ($group, $member, $json)
            ON CONFLICT (group_id, member_id) DO UPDATE SET json = excluded.json;
            """,
            [("$group", record.GroupId.ToString()), ("$member", record.MemberId.ToString()), ("$json", JsonSerializer.Serialize(record, AgentProtocol.Json))],
            cancellationToken);
    }

    public async Task DeleteMemberAsync(Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        foreach (var table in new[] { "runs", "members" })
        {
            await ExecAsync(connection, $"DELETE FROM {table} WHERE group_id = $group AND member_id = $member;",
                [("$group", groupId.ToString()), ("$member", memberId.ToString())], cancellationToken);
        }
    }

    public async Task<IReadOnlyList<MemberRecord>> GetMembersAsync(CancellationToken cancellationToken)
    {
        var records = new List<MemberRecord>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT json FROM members;", null);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(JsonSerializer.Deserialize<MemberRecord>(reader.GetString(0), AgentProtocol.Json)!);
        }

        return records;
    }

    public async Task AddRunAsync(SyncRunResult run, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection,
            "INSERT INTO runs (group_id, member_id, finished_utc, json) VALUES ($group, $member, $finished, $json);",
            [
                ("$group", run.GroupId.ToString()), ("$member", run.MemberId.ToString()),
                ("$finished", run.FinishedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
                ("$json", JsonSerializer.Serialize(run, AgentProtocol.Json)),
            ],
            cancellationToken);
    }

    /// <summary>The latest runs of a group (or one destination), newest first.</summary>
    public async Task<IReadOnlyList<SyncRunResult>> GetRunsAsync(Guid groupId, Guid? memberId, int count, CancellationToken cancellationToken)
    {
        var runs = new List<SyncRunResult>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection,
            memberId is null
                ? "SELECT json FROM runs WHERE group_id = $group ORDER BY id DESC LIMIT $count;"
                : "SELECT json FROM runs WHERE group_id = $group AND member_id = $member ORDER BY id DESC LIMIT $count;",
            [("$group", groupId.ToString()), ("$member", memberId?.ToString() ?? string.Empty), ("$count", Math.Clamp(count, 1, 1000))]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(JsonSerializer.Deserialize<SyncRunResult>(reader.GetString(0), AgentProtocol.Json)!);
        }

        return runs;
    }

    /// <summary>Runs recorded after the one numbered <paramref name="afterId"/>, oldest first, with their numbers.</summary>
    public async Task<IReadOnlyList<(long Id, SyncRunResult Run)>> GetRunsAfterAsync(long afterId, int count, CancellationToken cancellationToken)
    {
        var runs = new List<(long, SyncRunResult)>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, "SELECT id, json FROM runs WHERE id > $after ORDER BY id LIMIT $count;",
            [("$after", afterId), ("$count", Math.Clamp(count, 1, 1000))]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add((reader.GetInt64(0), JsonSerializer.Deserialize<SyncRunResult>(reader.GetString(1), AgentProtocol.Json)!));
        }

        return runs;
    }

    /// <summary>The number of the newest run recorded; 0 when there is none.</summary>
    public async Task<long> GetLastRunIdAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return Convert.ToInt64(await ScalarAsync(connection, "SELECT COALESCE(MAX(id), 0) FROM runs;", null, cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>Deletes runs that finished before <paramref name="before"/>.</summary>
    public async Task PruneRunsAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection, "DELETE FROM runs WHERE finished_utc < $before;",
            [("$before", before.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))], cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, (string Name, object Value)[]? parameters, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters ?? [])
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static async Task ExecAsync(
        SqliteConnection connection, string sql, (string Name, object Value)[]? parameters, CancellationToken cancellationToken, SqliteTransaction? transaction = null)
    {
        await using var command = Command(connection, sql, parameters, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, (string Name, object Value)[]? parameters, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
