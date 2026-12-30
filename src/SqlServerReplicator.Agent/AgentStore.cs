using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Backup;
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
    private const int SchemaVersion = 3;

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
    }.ToString();

    public string DatabasePath { get; } = databasePath;

    /// <summary>
    /// Held while sync groups, backup plans or servers change, so the changes reach the store in order and no server is
    /// forgotten between saving it and saving what uses it.
    /// </summary>
    public SemaphoreSlim Definitions { get; } = new(1, 1);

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

        if (version < 3)
        {
            await ExecAsync(connection,
                """
                CREATE TABLE IF NOT EXISTS backup_plans (id TEXT PRIMARY KEY, json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS backup_targets (
                    plan_id TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    json TEXT NOT NULL,
                    PRIMARY KEY (plan_id, target_id));
                CREATE TABLE IF NOT EXISTS backup_files (
                    id TEXT PRIMARY KEY,
                    plan_id TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_backup_files_target ON backup_files (plan_id, target_id);
                CREATE TABLE IF NOT EXISTS backup_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    plan_id TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    finished_utc TEXT NOT NULL,
                    json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_backup_runs_target ON backup_runs (plan_id, target_id, id);
                PRAGMA user_version = 3;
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

    /// <summary>Forgets servers that no sync group and no backup plan uses any more, with their passwords.</summary>
    public async Task DeleteUnusedServersAsync(CancellationToken cancellationToken)
    {
        var used = (await GetGroupsAsync(cancellationToken)).SelectMany(g => g.Members.Select(m => m.ServerId).Append(g.SourceServerId))
            .Concat((await GetBackupPlansAsync(cancellationToken)).SelectMany(p => p.Databases.Select(d => d.ServerId)))
            .ToHashSet();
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

    public async Task SaveBackupPlanAsync(BackupPlan plan, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection,
            "INSERT INTO backup_plans (id, json) VALUES ($id, $json) ON CONFLICT (id) DO UPDATE SET json = excluded.json;",
            [("$id", plan.Id.ToString()), ("$json", JsonSerializer.Serialize(plan, AgentProtocol.Json))], cancellationToken);
    }

    public Task<IReadOnlyList<BackupPlan>> GetBackupPlansAsync(CancellationToken cancellationToken) =>
        ListAsync<BackupPlan>("SELECT json FROM backup_plans;", null, cancellationToken);

    /// <summary>Forgets a plan, or with <paramref name="targetId"/> one of its databases: where it stood, its history and its files' names.</summary>
    public async Task DeleteBackupsAsync(Guid planId, Guid? targetId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var table in new[] { "backup_runs", "backup_files", "backup_targets" })
        {
            await ExecAsync(connection, $"DELETE FROM {table} WHERE plan_id = $plan{(targetId is null ? string.Empty : " AND target_id = $target")};",
                [("$plan", planId.ToString()), ("$target", targetId?.ToString() ?? string.Empty)], cancellationToken, transaction);
        }

        if (targetId is null)
        {
            await ExecAsync(connection, "DELETE FROM backup_plans WHERE id = $plan;", [("$plan", planId.ToString())], cancellationToken, transaction);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveBackupTargetAsync(BackupTargetRecord record, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection,
            """
            INSERT INTO backup_targets (plan_id, target_id, json) VALUES ($plan, $target, $json)
            ON CONFLICT (plan_id, target_id) DO UPDATE SET json = excluded.json;
            """,
            [("$plan", record.PlanId.ToString()), ("$target", record.TargetId.ToString()), ("$json", JsonSerializer.Serialize(record, AgentProtocol.Json))],
            cancellationToken);
    }

    public Task<IReadOnlyList<BackupTargetRecord>> GetBackupTargetsAsync(CancellationToken cancellationToken) =>
        ListAsync<BackupTargetRecord>("SELECT json FROM backup_targets;", null, cancellationToken);

    /// <summary>
    /// Adds what a run did, with the files it made. In one go: a file the agent doesn't know of would never be deleted, and
    /// one it doesn't have would be offered for a restore.
    /// </summary>
    public async Task AddBackupRunAsync(BackupRun run, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var file in run.Files)
        {
            await SaveBackupFileAsync(connection, file, transaction, cancellationToken);
        }

        await ExecAsync(connection,
            "INSERT INTO backup_runs (plan_id, target_id, finished_utc, json) VALUES ($plan, $target, $finished, $json);",
            [
                ("$plan", run.PlanId.ToString()), ("$target", run.TargetId.ToString()),
                ("$finished", run.FinishedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
                ("$json", JsonSerializer.Serialize(run, AgentProtocol.Json)),
            ],
            cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>A database's latest runs, newest first.</summary>
    public Task<IReadOnlyList<BackupRun>> GetBackupRunsAsync(Guid planId, Guid targetId, int count, CancellationToken cancellationToken) =>
        ListAsync<BackupRun>("SELECT json FROM backup_runs WHERE plan_id = $plan AND target_id = $target ORDER BY id DESC LIMIT $count;",
            [("$plan", planId.ToString()), ("$target", targetId.ToString()), ("$count", Math.Clamp(count, 1, 1000))], cancellationToken);

    /// <summary>The backup files there are, of one database or of all.</summary>
    public Task<IReadOnlyList<BackupFile>> GetBackupFilesAsync((Guid Plan, Guid Target)? target, CancellationToken cancellationToken) =>
        target is { } t
            ? ListAsync<BackupFile>("SELECT json FROM backup_files WHERE plan_id = $plan AND target_id = $target;",
                [("$plan", t.Plan.ToString()), ("$target", t.Target.ToString())], cancellationToken)
            : ListAsync<BackupFile>("SELECT json FROM backup_files;", null, cancellationToken);

    /// <summary>Takes a file that was deleted, or is no longer needed, off the list.</summary>
    public async Task DeleteBackupFileAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection, "DELETE FROM backup_files WHERE id = $id;", [("$id", fileId.ToString())], cancellationToken);
    }

    /// <summary>Deletes what's in the history from before <paramref name="before"/>.</summary>
    public async Task PruneBackupRunsAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await ExecAsync(connection, "DELETE FROM backup_runs WHERE finished_utc < $before;",
            [("$before", before.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))], cancellationToken);
    }

    private static Task SaveBackupFileAsync(SqliteConnection connection, BackupFile file, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        ExecAsync(connection, "INSERT INTO backup_files (id, plan_id, target_id, json) VALUES ($id, $plan, $target, $json);",
            [
                ("$id", file.Id.ToString()), ("$plan", file.PlanId.ToString()), ("$target", file.TargetId.ToString()),
                ("$json", JsonSerializer.Serialize(file, AgentProtocol.Json)),
            ],
            cancellationToken, transaction);

    private async Task<IReadOnlyList<T>> ListAsync<T>(string sql, (string Name, object Value)[]? parameters, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), AgentProtocol.Json)!);
        }

        return items;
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
