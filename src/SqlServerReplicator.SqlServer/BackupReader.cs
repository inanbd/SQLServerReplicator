using System.Data;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.SqlServer;

/// <summary>A database that can be backed up, and what the server knows of its backups so far.</summary>
/// <param name="LastFull">The last full backup by any tool. A copy-only one counts: it restores just as well.</param>
/// <param name="LastFullByOthers">
/// The last full backup another tool made in the last week, on the server itself. Copy-only ones don't count: they
/// aren't what differential backups build on.
/// </param>
/// <param name="HasOtherLogBackups">Another tool backs up the log.</param>
public sealed record BackupCandidate(
    string Database, string State, string RecoveryModel, long SizeBytes, long LogBytes, DateTimeOffset? LastFull, DateTimeOffset? LastFullByOthers, bool HasOtherLogBackups)
{
    public bool IsOnline => State == "ONLINE";
    public bool KeepsLog => RecoveryModel is "FULL" or "BULK_LOGGED";
}

/// <summary>What a server has to say about where backups go.</summary>
/// <param name="CanCreateFolders">The sign-in is a sysadmin, which SQL Server wants for making folders and deleting files.</param>
public sealed record BackupServerFacts(string ServerName, string? DefaultFolder, bool Compresses, int MajorVersion, bool IsManagedService, bool CanCreateFolders);

/// <summary>A backup file someone picked by its path, as SQL Server reads it.</summary>
public sealed record BackupHeader(BackupFile File, string ServerName);

/// <summary>Reads what the backup plans and restores need to know from a server.</summary>
public sealed class BackupReader(ISqlConnectionFactory connections)
{
    public async Task<BackupServerFacts> GetFactsAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            BackupSql.ReadDefaultFolder +
            """

            SELECT @@SERVERNAME AS server_name, @folder AS backup_folder, CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition,
                CAST(SERVERPROPERTY('EngineEdition') AS int) AS engine_edition, CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS product_version,
                CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS bit) AS is_sysadmin;
            """, connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var row = new ColumnMap(reader);
        var engine = (EngineEdition)(row.Int("engine_edition") ?? 0);
        return new BackupServerFacts(
            row.String("server_name") ?? server.Address,
            row.String("backup_folder") is { Length: > 0 } folder ? folder : null,
            BackupSql.Compresses(engine, row.String("edition") ?? string.Empty),
            int.TryParse((row.String("product_version") ?? string.Empty).Split('.')[0], out var major) ? major : 0,
            engine is EngineEdition.AzureSqlDatabase or EngineEdition.AzureManagedInstance,
            row.Bool("is_sysadmin"));
    }

    /// <summary>The user databases, by name, with their size and the backups the server remembers.</summary>
    public async Task<IReadOnlyList<BackupCandidate>> GetDatabasesAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT d.name, d.state_desc, d.recovery_model_desc,
                CAST(ISNULL(f.data_pages, 0) AS bigint) * 8192 AS data_bytes, CAST(ISNULL(f.log_pages, 0) AS bigint) * 8192 AS log_bytes,
                b.last_full, b.last_full_others, ISNULL(b.other_logs, 0) AS other_logs
            FROM sys.databases AS d
            LEFT JOIN (
                SELECT database_id, SUM(CASE WHEN type <> 1 THEN CAST(size AS bigint) END) AS data_pages, SUM(CASE WHEN type = 1 THEN CAST(size AS bigint) END) AS log_pages
                FROM sys.master_files GROUP BY database_id) AS f ON f.database_id = d.database_id
            LEFT JOIN (
                SELECT database_name,
                    MAX(CASE WHEN type = 'D' THEN backup_finish_date END) AS last_full,
                    MAX(CASE WHEN type = 'D' AND is_copy_only = 0 AND ISNULL(name, N'') <> N'{BackupSql.SetName}' AND backup_finish_date > DATEADD(day, -8, GETDATE()) THEN backup_finish_date END) AS last_full_others,
                    SUM(CASE WHEN type = 'L' AND is_copy_only = 0 AND ISNULL(name, N'') <> N'{BackupSql.SetName}' AND backup_finish_date > DATEADD(day, -7, GETDATE()) THEN 1 ELSE 0 END) AS other_logs
                FROM msdb.dbo.backupset WHERE server_name = @@SERVERNAME GROUP BY database_name) AS b ON b.database_name = d.name
            WHERE d.database_id > 4 AND d.is_distributor = 0 AND d.source_database_id IS NULL
            ORDER BY d.name;
            """, connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var databases = new List<BackupCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            databases.Add(new BackupCandidate(
                row.String("name")!, row.String("state_desc") ?? string.Empty, row.String("recovery_model_desc") ?? string.Empty,
                (long)row.Value("data_bytes")!, (long)row.Value("log_bytes")!,
                clock.At(row.DateTime("last_full")), clock.At(row.DateTime("last_full_others")), row.Int("other_logs") >= BackupSql.OtherLogBackupsToMatter));
        }

        return databases;
    }

    /// <summary>The database files inside a backup. Reading them also shows whether the backup's own file is still there.</summary>
    public async Task<IReadOnlyList<BackupFileEntry>> GetFileListAsync(ServerRegistration server, BackupFile file, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(BackupSql.FileList(file), connection) { CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var files = new List<BackupFileEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            files.Add(new BackupFileEntry(row.String("LogicalName")!, row.String("Type") ?? "D", Convert.ToInt64(row.Value("Size") ?? 0L, System.Globalization.CultureInfo.InvariantCulture)));
        }

        return files;
    }

    /// <summary>What's in a backup file, wherever it came from. Of several backups in one file, the first is read.</summary>
    public async Task<BackupHeader> GetHeaderAsync(ServerRegistration server, BackupLocation location, string path, CancellationToken cancellationToken = default)
    {
        var file = new BackupFile
        {
            PlanId = Guid.Empty, TargetId = Guid.Empty, ServerId = server.Id, Database = string.Empty, Kind = BackupKind.Full, Path = path,
            Storage = location.Storage, Region = location.Region, StartedUtc = default, FinishedUtc = default,
        };
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        await using var command = new SqlCommand(BackupSql.Header(file), connection) { CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("There is no backup in that file.");
        }

        var row = new ColumnMap(reader);
        var kind = row.Int("BackupType") switch
        {
            1 => BackupKind.Full,
            5 => BackupKind.Differential,
            2 => BackupKind.Log,
            _ => throw new InvalidOperationException("That file holds a backup of some of a database's files. Choose a full backup of the whole database."),
        };
        return new BackupHeader(
            file with
            {
                Database = row.String("DatabaseName") ?? string.Empty,
                Kind = kind,
                StartedUtc = clock.At(row.DateTime("BackupStartDate")) ?? default,
                FinishedUtc = clock.At(row.DateTime("BackupFinishDate")) ?? default,
                SizeBytes = Convert.ToInt64(row.Value("CompressedBackupSize") ?? row.Value("BackupSize") ?? 0L, System.Globalization.CultureInfo.InvariantCulture),
                SetId = row.Guid("BackupSetGUID"),
                BaseSetId = row.Guid("DifferentialBaseGUID"),
            },
            row.String("ServerName") ?? string.Empty);
    }

    /// <summary>Whether a server has a database of this name already.</summary>
    public async Task<bool> DatabaseExistsAsync(ServerRegistration server, string database, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END;", connection) { CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@db", SqlDbType.NVarChar, 128) { Value = database });
        return (int)(await command.ExecuteScalarAsync(cancellationToken))! == 1;
    }
}
