using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.SqlServer;

/// <summary>What to back up now.</summary>
/// <param name="FullDue">The plan asks for a full backup now.</param>
/// <param name="Zone">The time zone file names are in.</param>
public sealed record BackupRequest(BackupPlan Plan, BackupTarget Target, ServerRegistration Server, BackupFile? LastFull, bool FullDue, TimeZoneInfo Zone);

/// <param name="IsLastFullMissing">The last full backup's file is gone.</param>
public sealed record BackupOutcome(BackupRun Run, bool IsLastFullMissing = false);

/// <summary>Makes the backups of one database and deletes old files. The agent decides when.</summary>
public interface IBackupRunner
{
    /// <summary>Backs up a database. Failures are in the result; only a cancellation throws.</summary>
    Task<BackupOutcome> RunAsync(BackupRequest request, IProgress<string> activity, CancellationToken cancellationToken);

    /// <summary>Deletes a file. Returns why it couldn't, or null when it's gone.</summary>
    Task<string?> DeleteAsync(ServerRegistration server, BackupFile file, CancellationToken cancellationToken);
}

/// <summary>Has SQL Server make the backups: it writes the files itself, wherever it runs.</summary>
public sealed class BackupRunner(ISqlConnectionFactory connections, TimeProvider? time = null) : IBackupRunner
{
    private const int PermissionDenied = 229;
    private const int CreateDatabaseDenied = 262;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>What a backup needs to know about the server and the database.</summary>
    private sealed record Facts(
        string ServerName, string MachineName, bool Compresses, int MajorVersion, bool IsManagedService, string? DefaultFolder, string? State, string? RecoveryModel)
    {
        public bool KeepsLog => RecoveryModel is "FULL" or "BULK_LOGGED";
    }

    public async Task<BackupOutcome> RunAsync(BackupRequest request, IProgress<string> activity, CancellationToken cancellationToken)
    {
        var started = _time.GetUtcNow();
        BackupKind? kind = null;
        var files = new List<BackupFile>();
        var isMissing = false;
        string? error = null;
        string? warning = null;
        try
        {
            activity.Report("Connecting");
            await using var connection = connections.Create(request.Server, "master");
            await connection.OpenAsync(cancellationToken);
            var facts = await ReadFactsAsync(connection, request.Target.Database, cancellationToken);
            Check(facts, request);

            var folder = BackupPaths.Folder(request.Plan.Location, Root(request.Plan.Location, facts), facts.ServerName, request.Target.Database);
            string? note = null;
            if (!request.FullDue && request.LastFull is { } last)
            {
                isMissing = await IsMissingAsync(connection, last, cancellationToken);
                var differentialBase = isMissing ? null : await ReadDifferentialBaseAsync(connection, request.Target.Database, cancellationToken);
                (kind, note) = BackupRules.Choose(fullDue: false, last, isMissing, differentialBase);
            }
            else
            {
                kind = BackupKind.Full;
            }

            var folderProblem = request.Plan.Location.IsCloud ? null : await CreateFolderAsync(connection, facts, folder, cancellationToken);
            BackupFile file;
            try
            {
                file = await BackUpAsync(connection, facts, request, folder, kind.Value, note, activity, cancellationToken);
            }
            catch (SqlException ex) when (folderProblem is not null && ex.Number == 3201)
            {
                throw new InvalidOperationException($"{SqlErrorTranslator.ToFriendlyMessage(ex)}\n\nThe folder couldn't be made either: {folderProblem}", ex);
            }

            if (kind == BackupKind.Differential && file.BaseSetId is { } based && based != request.LastFull!.SetId)
            {
                // Someone made a full backup in the last moments. This differential one belongs to theirs.
                await DeleteAsync(request.Server, file, CancellationToken.None);
                kind = BackupKind.Full;
                (_, note) = BackupRules.Choose(fullDue: false, request.LastFull, isMissing: false, based);
                file = await BackUpAsync(connection, facts, request, folder, BackupKind.Full, note, activity, cancellationToken);
            }

            if (request.Plan.Verify)
            {
                activity.Report($"Checking the {kind.Value.Describe().ToLowerInvariant()} backup");
                try
                {
                    await ExecuteAsync(connection, BackupSql.Verify(file), 0, cancellationToken);
                    file = file with { IsVerified = true };
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    // Stopped while it was being checked: the backup itself is there.
                    return Outcome([file], null, null);
                }
                catch (SqlException ex) when (ex.Number is CreateDatabaseDenied or PermissionDenied)
                {
                    warning = Join(warning, "The backup was made, but not checked: the agent's sign-in needs the CREATE ANY DATABASE permission for that.");
                }
                catch (SqlException ex)
                {
                    var left = await DeleteAsync(request.Server, file, CancellationToken.None) is null ? string.Empty : $" Its file is still there: {file.Path}";
                    throw new InvalidOperationException($"The backup was made, but SQL Server couldn't read it back, so it can't be relied on.{left}\n\n{SqlErrorTranslator.ToFriendlyMessage(ex)}", ex);
                }
            }

            files.Add(file);
            if (request.Plan.BackUpLog && facts.KeepsLog)
            {
                warning = Join(warning, await BackUpLogAsync(connection, facts, request, folder, files, activity, cancellationToken));
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && files.Count == 0)
        {
            throw new OperationCanceledException("The backup was stopped.", ex, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Stopped while the log was being backed up: the data is safe, and that's what counts.
            if (files.Count == 0)
            {
                error = SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }

        return Outcome(files, error, warning);

        BackupOutcome Outcome(IReadOnlyList<BackupFile> made, string? problem, string? note) => new(
            new BackupRun
            {
                PlanId = request.Plan.Id,
                TargetId = request.Target.Id,
                StartedUtc = started,
                FinishedUtc = _time.GetUtcNow(),
                Kind = kind,
                Files = made,
                Error = problem,
                Warning = note,
            },
            isMissing);
    }

    private static string? Join(string? first, string? second) => first is null ? second : second is null ? first : $"{first}\n{second}";

    private static void Check(Facts facts, BackupRequest request)
    {
        var problem = facts switch
        {
            { IsManagedService: true } => "This is a cloud service that makes its own backups. Backup plans are for SQL Server on your own or virtual machines.",
            { State: null } => $"There is no database {request.Target.Database} on this server any more, or the agent's sign-in can't see it. Take it out of the plan if it's gone.",
            { State: not "ONLINE" } => $"{request.Target.Database} can't be backed up while it's {facts.State.Replace('_', ' ').ToLowerInvariant()}.",
            { MajorVersion: < BackupRules.S3MajorVersion } when request.Plan.Location.Storage == BackupStorage.S3 => "Saving backups to S3 needs SQL Server 2022 or later. Use a folder or Azure Blob Storage for this server.",
            _ => null,
        };
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }

    private static string Root(BackupLocation location, Facts facts) =>
        !string.IsNullOrWhiteSpace(location.Path) ? location.Path.Trim()
        : facts.DefaultFolder ?? throw new InvalidOperationException("Couldn't find the server's own backup folder. Give the plan a folder instead.");

    private static async Task<Facts> ReadFactsAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            BackupSql.ReadDefaultFolder +
            """

            SELECT @@SERVERNAME AS server_name, CAST(SERVERPROPERTY('MachineName') AS nvarchar(256)) AS machine_name,
                CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition, CAST(SERVERPROPERTY('EngineEdition') AS int) AS engine_edition,
                CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS product_version, @folder AS backup_folder,
                (SELECT state_desc FROM sys.databases WHERE name = @db) AS state_desc,
                (SELECT recovery_model_desc FROM sys.databases WHERE name = @db) AS recovery_model;
            """, connection) { CommandTimeout = 60 };
        command.Parameters.Add(new SqlParameter("@db", SqlDbType.NVarChar, 128) { Value = database });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var row = new ColumnMap(reader);
        var engine = (EngineEdition)(row.Int("engine_edition") ?? 0);
        var edition = row.String("edition") ?? string.Empty;
        return new Facts(
            ServerName: row.String("server_name") ?? row.String("machine_name") ?? "server",
            MachineName: row.String("machine_name") ?? string.Empty,
            Compresses: BackupSql.Compresses(engine, edition),
            MajorVersion: int.TryParse((row.String("product_version") ?? string.Empty).Split('.')[0], out var major) ? major : 0,
            IsManagedService: engine is EngineEdition.AzureSqlDatabase or EngineEdition.AzureManagedInstance,
            DefaultFolder: row.String("backup_folder") is { Length: > 0 } folder ? folder : null,
            State: row.String("state_desc"),
            RecoveryModel: row.String("recovery_model"));
    }

    /// <summary>The full backup a differential one would be based on now.</summary>
    private static async Task<Guid?> ReadDifferentialBaseAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"SELECT TOP (1) differential_base_guid FROM {Core.Scripting.TSql.QuoteName(database)}.sys.database_files WHERE type = 0 ORDER BY file_id;", connection) { CommandTimeout = 60 };
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>Whether a backup's file is gone. When that can't be told, e.g. because the network is down, it isn't.</summary>
    private static async Task<bool> IsMissingAsync(SqlConnection connection, BackupFile file, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, BackupSql.Label(file), 120, cancellationToken);
            return false;
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return IsNotFound(ex.Message);
        }
    }

    /// <summary>Windows says error 2 (no such file) or 3 (no such folder), web storage 404.</summary>
    private static bool IsNotFound(string message) =>
        message.Contains("error 2(", StringComparison.OrdinalIgnoreCase) || message.Contains("error 3(", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("error 2,", StringComparison.OrdinalIgnoreCase) || message.Contains("error 3,", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("(404)", StringComparison.Ordinal);

    /// <summary>Makes the folder if it isn't there. Returns why it couldn't; the backup itself shows whether that matters.</summary>
    private static async Task<string?> CreateFolderAsync(SqlConnection connection, Facts facts, string folder, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, BackupSql.CreateFolder(folder), 60, cancellationToken);
            return null;
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (!BackupFolders.CanReach(folder, facts.MachineName))
            {
                return ex.Number == PermissionDenied ? "that needs the sysadmin role, or make the folder yourself." : ex.Message;
            }

            try
            {
                Directory.CreateDirectory(folder);
                return null;
            }
            catch (Exception io) when (io is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return io.Message;
            }
        }
    }

    private async Task<BackupFile> BackUpAsync(
        SqlConnection connection, Facts facts, BackupRequest request, string folder, BackupKind kind, string? note, IProgress<string> activity, CancellationToken cancellationToken)
    {
        activity.Report($"{kind.Describe()} backup");
        var started = _time.GetUtcNow();
        var path = BackupPaths.File(folder, request.Target.Database, kind, TimeZoneInfo.ConvertTime(started, request.Zone));
        if (path.Length > BackupPaths.MaxLength)
        {
            throw new InvalidOperationException($"The backup file's path has {path.Length} characters, and SQL Server takes up to {BackupPaths.MaxLength}. Use a shorter folder: {path}");
        }

        SqlInfoMessageEventHandler report = (_, e) => ReportPercent(e, kind, activity);
        connection.InfoMessage += report;
        try
        {
            await ExecuteAsync(connection, BackupSql.Backup(request.Target.Database, kind, request.Plan.Location, path, facts.Compresses), 0, cancellationToken);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or OperationCanceledException)
        {
            // SQL Server takes the unfinished file away, but not when it had just finished, or ran out of space.
            await DeleteAsync(request.Server, Made(path, started, kind, request), CancellationToken.None);
            throw;
        }
        finally
        {
            connection.InfoMessage -= report;
        }

        // The backup is there now: stopping doesn't undo it, and it has to be written down.
        var (setId, baseId, size) = await ReadSetAsync(connection, request.Target.Database, path);
        return Made(path, started, kind, request) with { SizeBytes = size, SetId = setId, BaseSetId = baseId, Note = note };
    }

    private BackupFile Made(string path, DateTimeOffset started, BackupKind kind, BackupRequest request) => new()
    {
        PlanId = request.Plan.Id,
        TargetId = request.Target.Id,
        ServerId = request.Server.Id,
        Database = request.Target.Database,
        Kind = kind,
        Path = path,
        Storage = request.Plan.Location.Storage,
        Region = request.Plan.Location.Region,
        StartedUtc = started,
        FinishedUtc = _time.GetUtcNow(),
    };

    /// <summary>What SQL Server wrote down about a backup it just made.</summary>
    private static async Task<(Guid? SetId, Guid? BaseId, long Size)> ReadSetAsync(SqlConnection connection, string database, string path)
    {
        try
        {
            await using var command = new SqlCommand(
                """
                SELECT TOP (1) s.backup_set_uuid, s.differential_base_guid, CAST(COALESCE(s.compressed_backup_size, s.backup_size) AS bigint)
                FROM msdb.dbo.backupset AS s
                JOIN msdb.dbo.backupmediafamily AS f ON f.media_set_id = s.media_set_id
                WHERE s.database_name = @db AND f.physical_device_name = @path
                ORDER BY s.backup_set_id DESC;
                """, connection) { CommandTimeout = 60 };
            command.Parameters.Add(new SqlParameter("@db", SqlDbType.NVarChar, 128) { Value = database });
            command.Parameters.Add(new SqlParameter("@path", SqlDbType.NVarChar, 260) { Value = path });
            await using var reader = await command.ExecuteReaderAsync();
            return await reader.ReadAsync()
                ? (reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? 0 : reader.GetInt64(2))
                : (null, null, 0);
        }
        catch (SqlException)
        {
            // Without the history the backup is still good; the next one is a full one again.
            return (null, null, 0);
        }
    }

    /// <summary>
    /// Backs up the log, unless another tool does: two tools would each have only some of the log backups, and neither
    /// could restore with them. Returns what needs a look.
    /// </summary>
    private async Task<string?> BackUpLogAsync(
        SqlConnection connection, Facts facts, BackupRequest request, string folder, List<BackupFile> files, IProgress<string> activity, CancellationToken cancellationToken)
    {
        try
        {
            if (await IsLogBackedUpElsewhereAsync(connection, request.Target.Database, cancellationToken))
            {
                files[^1] = files[^1] with { Note = Join(files[^1].Note, "The log is left to the other tool that backs it up.") };
                return null;
            }

            files.Add(await BackUpAsync(connection, facts, request, folder, BackupKind.Log, null, activity, cancellationToken));
            return null;
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return $"The data was backed up, but not the log, which keeps growing until it is. {SqlErrorTranslator.ToFriendlyMessage(ex)}";
        }
    }

    private static async Task<bool> IsLogBackedUpElsewhereAsync(SqlConnection connection, string database, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(BackupSql.OtherLogBackups, connection) { CommandTimeout = 60 };
            command.Parameters.Add(new SqlParameter("@db", SqlDbType.NVarChar, 128) { Value = database });
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) >= BackupSql.OtherLogBackupsToMatter;
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<string?> DeleteAsync(ServerRegistration server, BackupFile file, CancellationToken cancellationToken)
    {
        if (file.IsCloud)
        {
            return "SQL Server can't delete files from cloud storage.";
        }

        try
        {
            await using var connection = connections.Create(server, "master");
            await connection.OpenAsync(cancellationToken);
            try
            {
                await ExecuteAsync(connection, BackupSql.DeleteFile(file.Path), 120, cancellationToken);
                return null;
            }
            catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (IsNotFound(ex.Message))
                {
                    return null;
                }

                await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(256));", connection) { CommandTimeout = 60 };
                var machine = await command.ExecuteScalarAsync(cancellationToken) as string ?? string.Empty;
                if (BackupFolders.CanReach(file.Path, machine))
                {
                    return BackupFolders.Delete(file.Path);
                }

                return ex.Number == PermissionDenied ? "The agent's sign-in needs the sysadmin role on the server to delete files there." : SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
            return SqlErrorTranslator.ToFriendlyMessage(ex);
        }
    }

    private static void ReportPercent(SqlInfoMessageEventArgs e, BackupKind kind, IProgress<string> activity)
    {
        // "35 percent processed." Quick ones arrive together.
        foreach (SqlError message in e.Errors)
        {
            if (message.Message.Contains("percent", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(message.Message.Split(' ', 2)[0], NumberStyles.None, CultureInfo.InvariantCulture, out var percent) && percent <= 100)
            {
                activity.Report($"{kind.Describe()} backup, {percent}%");
            }
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// Backup folders this computer sees itself. SQL Server only makes folders and deletes files for a sysadmin; the agent can
/// often do it instead, when the server is on the same computer or the files are on a network folder.
/// </summary>
internal static class BackupFolders
{
    public static bool CanReach(string path, string serverMachine) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || string.Equals(serverMachine, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Deletes a file, but only one that is a backup inside: whatever else took its name isn't the agent's to delete.</summary>
    public static string? Delete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return Directory.Exists(Path.GetDirectoryName(path)) ? null : $"The folder {Path.GetDirectoryName(path)} can't be reached.";
            }

            if (!IsBackup(path))
            {
                return $"{path} isn't a SQL Server backup any more, so it was left alone.";
            }

            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    /// <summary>Backups start with TAPE, compressed ones with MSSQLBAK.</summary>
    private static bool IsBackup(string path)
    {
        Span<byte> start = stackalloc byte[8];
        using var stream = File.OpenRead(path);
        return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && (start[..4].SequenceEqual("TAPE"u8) || start.SequenceEqual("MSSQLBAK"u8));
    }
}
