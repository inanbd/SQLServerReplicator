using System.Text;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Backup;

/// <summary>A data, log or container file inside a backup.</summary>
public sealed record BackupFileEntry(string LogicalName, string Type, long SizeBytes)
{
    public bool IsLog => Type == "L";

    /// <summary>FILESTREAM and memory-optimized data: a folder instead of a file.</summary>
    public bool IsContainer => Type == "S";
}

/// <summary>The T-SQL behind backups and restores.</summary>
public static class BackupSql
{
    /// <summary>The largest pieces cloud storage takes, so one file can hold about 195 GB.</summary>
    private const int AzureTransferSize = 4_194_304;
    private const int S3TransferSize = 20_971_520;

    /// <summary>The name every backup of ours carries, so those of other tools can be told apart.</summary>
    public const string SetName = "SQL Server Replicator";

    /// <summary>One log backup by hand doesn't make another tool.</summary>
    public const int OtherLogBackupsToMatter = 2;

    /// <summary>How many log backups other tools made of @db in the last week.</summary>
    public const string OtherLogBackups =
        $"""
        SELECT COUNT(*) FROM msdb.dbo.backupset
        WHERE database_name = @db AND server_name = @@SERVERNAME AND type = 'L' AND is_copy_only = 0
          AND backup_finish_date > DATEADD(day, -7, GETDATE()) AND (name IS NULL OR name <> N'{SetName}');
        """;

    /// <summary>Puts the server's own backup folder in @folder. Before SQL Server 2019 only the registry has it.</summary>
    public const string ReadDefaultFolder =
        """
        DECLARE @folder nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000));
        IF @folder IS NULL
        BEGIN TRY
            EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'Software\Microsoft\MSSQLServer\MSSQLServer', N'BackupDirectory', @folder OUTPUT, N'no_output';
        END TRY
        BEGIN CATCH
            SET @folder = NULL;
        END CATCH;
        """;

    /// <summary>The Express and Web editions can read compressed backups but not make them.</summary>
    public static bool Compresses(EngineEdition engine, string edition) =>
        engine != EngineEdition.Express && !edition.StartsWith("Web", StringComparison.OrdinalIgnoreCase);

    /// <param name="compress">Not in the Express and Web editions.</param>
    public static string Backup(string database, BackupKind kind, BackupLocation location, string path, bool compress, bool copyOnly = false)
    {
        var options = new List<string>();
        if (kind == BackupKind.Differential)
        {
            options.Add("DIFFERENTIAL");
        }

        if (copyOnly)
        {
            options.Add("COPY_ONLY");
        }

        options.Add("FORMAT");
        if (!location.IsCloud)
        {
            options.Add("INIT"); // The cloud doesn't take it; FORMAT is enough there.
        }

        options.Add("CHECKSUM");
        options.Add(compress ? "COMPRESSION" : "NO_COMPRESSION");
        switch (location.Storage)
        {
            case BackupStorage.AzureBlob:
                options.Add($"BLOCKSIZE = 65536, MAXTRANSFERSIZE = {AzureTransferSize}");
                break;
            case BackupStorage.S3:
                if (compress)
                {
                    options.Add($"MAXTRANSFERSIZE = {S3TransferSize}"); // Only allowed with compression.
                }

                if (S3Region(location.Region) is { } region)
                {
                    options.Add($"BACKUP_OPTIONS = {region}");
                }

                break;
        }

        // How far along a copy-only one is, the test of a place, interests nobody.
        options.Add($"NAME = {TSql.Literal(SetName)}, STATS = {(copyOnly ? 100 : 5)}");
        return $"BACKUP {(kind == BackupKind.Log ? "LOG" : "DATABASE")} {TSql.QuoteName(database)}\n    TO {Device(location.IsCloud, path)}\n    WITH {string.Join(", ", options)};";
    }

    public static string Verify(BackupFile file) =>
        $"RESTORE VERIFYONLY FROM {Device(file.IsCloud, file.Path)} WITH CHECKSUM{RestoreRegion(file)};";

    public static string Label(BackupFile file) => Read("LABELONLY", file);

    public static string FileList(BackupFile file) => Read("FILELISTONLY", file);

    public static string Header(BackupFile file) => Read("HEADERONLY", file);

    private static string Read(string what, BackupFile file) =>
        $"RESTORE {what} FROM {Device(file.IsCloud, file.Path)}{(RestoreRegion(file) is { Length: > 0 } region ? " WITH " + region[2..] : string.Empty)};";

    private static string Device(bool isCloud, string path) => $"{(isCloud ? "URL" : "DISK")} = {TSql.Literal(path)}";

    private static string RestoreRegion(BackupFile file) =>
        file.Storage == BackupStorage.S3 && S3Region(file.Region) is { } region ? $", RESTORE_OPTIONS = {region}" : string.Empty;

    private static string? S3Region(string? region) =>
        string.IsNullOrWhiteSpace(region) || region.Trim() == "us-east-1" ? null : TSql.Literal($"{{\"s3\": {{\"region\":\"{region.Trim()}\"}}}}");

    /// <summary>Makes a folder and the ones above it. Nothing happens when it's there already. Needs the sysadmin role.</summary>
    public static string CreateFolder(string folder) => $"EXEC master.dbo.xp_create_subdir {TSql.Literal(folder)};";

    /// <summary>
    /// Deletes one backup file. SQL Server looks inside first and refuses anything that isn't a backup. Needs the
    /// sysadmin role.
    /// </summary>
    public static string DeleteFile(string path) => $"EXEC master.dbo.xp_delete_file 0, {TSql.Literal(path)};";

    /// <summary>
    /// Keeps the key of a cloud place at the server, under the place's own address: that's where BACKUP looks for it.
    /// CREATE CREDENTIAL takes no parameters, so the statement is put together at the server, out of sight of previews
    /// and logs.
    /// </summary>
    public static ScriptStep SaveCredential(ScriptTarget server, BackupLocation location, string secret)
    {
        var identity = location.Storage == BackupStorage.S3 ? "S3 Access Key" : "SHARED ACCESS SIGNATURE";
        secret = location.Storage == BackupStorage.AzureBlob ? secret.Trim().TrimStart('?') : secret.Trim(); // Azure's portal copies the token with its question mark.
        var name = CredentialName(location);
        return StepFactory.Sql(server, "master", $"Save the key for {name} on {server.DisplayName}",
            $"""
            DECLARE @name sysname = {TSql.Literal(name)}, @sql nvarchar(max);
            SET @sql = CASE WHEN EXISTS (SELECT 1 FROM sys.credentials WHERE name = @name) THEN N'ALTER' ELSE N'CREATE' END
                + N' CREDENTIAL ' + QUOTENAME(@name) + N' WITH IDENTITY = ''{identity}'', SECRET = N''' + REPLACE(@secret, N'''', N'''''') + N''';';
            EXEC sys.sp_executesql @sql;
            """) with
        {
            Secrets = [new ScriptSecret("@secret", secret, $"Access key for {name}")],
        };
    }

    /// <summary>The container or bucket, without a folder inside it: SQL Server also finds a key that is saved for a part of the address.</summary>
    public static string CredentialName(BackupLocation location)
    {
        var path = (location.Path ?? string.Empty).Trim().TrimEnd('/');
        if (location.Storage != BackupStorage.AzureBlob || !Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            return path;
        }

        return $"https://{uri.Authority}/{uri.AbsolutePath.Trim('/').Split('/')[0]}";
    }

    /// <summary>The name of the small backup that <see cref="Test"/> writes.</summary>
    public const string TestFileName = "replicator_test.bak";

    /// <summary>
    /// Makes the folders of a server's databases, writes a small backup to the first and deletes it again, so a place
    /// SQL Server can't write to shows up now and not at night. It's a copy-only backup of the model database, which no
    /// other backup notices.
    /// </summary>
    public static ScriptStep Test(ScriptTarget server, BackupLocation location, IReadOnlyList<string> folders, bool compress)
    {
        var folder = folders[0];
        var path = $"{folder}{(folder.Contains('/') ? '/' : '\\')}{TestFileName}";
        var sql = new StringBuilder();
        if (!location.IsCloud)
        {
            foreach (var each in folders)
            {
                sql.Append(CreateFolder(each)).Append('\n');
            }
        }

        sql.Append(Backup("model", BackupKind.Full, location, path, compress, copyOnly: true)).Append('\n');
        if (!location.IsCloud)
        {
            // A failed BACKUP doesn't end the batch, and its message is the one to see.
            sql.Append("IF @@ERROR = 0\n    ").Append(DeleteFile(path));
        }

        return StepFactory.Sql(server, "master", $"Check that {server.DisplayName} can save backups to {folder}{(folders.Count > 1 ? $" and make {folders.Count - 1} more folder{(folders.Count > 2 ? "s" : string.Empty)}" : string.Empty)}",
            sql.ToString().TrimEnd());
    }

    /// <summary>
    /// Lets <paramref name="account"/> have backups checked: SQL Server wants the permission to create databases for
    /// reading one back, although nothing is created.
    /// </summary>
    public static ScriptStep GrantVerify(ScriptTarget server, string account) =>
        StepFactory.Sql(server, "master", $"Let the Sync Agent ({account}) check backups on {server.DisplayName}",
            $"""
            DECLARE @login sysname = {TSql.Literal(account)}, @sql nvarchar(max);
            IF IS_SRVROLEMEMBER(N'sysadmin', @login) = 1 OR IS_SRVROLEMEMBER(N'dbcreator', @login) = 1
                PRINT N'It can check backups already.';
            ELSE
            BEGIN
                SET @sql = N'GRANT CREATE ANY DATABASE TO ' + QUOTENAME(@login) + N';';
                EXEC sys.sp_executesql @sql;
            END;
            """);

    /// <summary>
    /// Lets the Sync Agent, signing in with Windows sign-in as <paramref name="account"/>, back up a database: a login,
    /// a user and db_backupoperator. Nothing changes for an account that is a sysadmin.
    /// </summary>
    public static ScriptStep GrantAccess(ScriptTarget server, string database, string account) =>
        StepFactory.Sql(server, database, $"Let the Sync Agent ({account}) back up {database}",
            $"""
            DECLARE @login sysname = {TSql.Literal(account)}, @user sysname, @sql nvarchar(max);
            IF SUSER_ID(@login) IS NULL
            BEGIN
                SET @sql = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS;';
                EXEC sys.sp_executesql @sql;
            END;
            IF IS_SRVROLEMEMBER(N'sysadmin', @login) = 1
                PRINT N'It is a sysadmin, which covers every database.';
            ELSE
            BEGIN
                SET @user = (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@login));
                IF @user IS NULL
                BEGIN
                    SET @user = @login;
                    SET @sql = N'CREATE USER ' + QUOTENAME(@user) + N' FOR LOGIN ' + QUOTENAME(@login) + N';';
                    EXEC sys.sp_executesql @sql;
                END;
                IF @user = N'dbo' OR IS_ROLEMEMBER(N'db_owner', @user) = 1 OR IS_ROLEMEMBER(N'db_backupoperator', @user) = 1
                    PRINT N'It can back up the database already.';
                ELSE
                BEGIN
                    SET @sql = N'ALTER ROLE db_backupoperator ADD MEMBER ' + QUOTENAME(@user) + N';';
                    EXEC sys.sp_executesql @sql;
                END;
            END;
            """);

    /// <summary>
    /// Restores a database under a new name, from a full backup and the differential one on top of it. An existing
    /// database is never touched, and neither are the files of one: the copy gets files with its own name.
    /// </summary>
    public static ReplicationScript Restore(
        ScriptTarget server, RestorePoint point, string newName, IReadOnlyList<BackupFileEntry> fullFiles, IReadOnlyList<BackupFileEntry> differentialFiles)
    {
        var script = new ReplicationScript($"Restore {point.Latest.Database} as {newName} on {server.DisplayName}");
        var names = FileNames(newName, fullFiles.Concat(differentialFiles));
        var sql = new StringBuilder();
        sql.Append($"IF DB_ID({TSql.Literal(newName)}) IS NOT NULL\n");
        sql.Append($"    THROW 50000, {TSql.Literal($"There is already a database named '{newName}' on this server. Choose another name.")}, 1;\n");
        AppendRestore(sql, newName, point.Full, fullFiles, names, recover: point.Differential is null);
        script.Add(StepFactory.Sql(server, "master", $"Restore the full backup as {newName}", sql.ToString().TrimEnd()) with { TimeoutSeconds = 0 });

        if (point.Differential is { } differential)
        {
            sql.Clear();

            // Files that came after the full backup are the only ones that still need a place.
            var added = differentialFiles.Where(f => fullFiles.All(o => o.LogicalName != f.LogicalName)).ToList();
            AppendRestore(sql, newName, differential, added, names, recover: true);
            script.Add(StepFactory.Sql(server, "master", $"Bring {newName} up to {differential.StartedUtc.ToLocalTime():g}", sql.ToString().TrimEnd()) with { TimeoutSeconds = 0 });
        }

        // The copy brings along the owner it had, a login this server may not have.
        script.Add(MaintenanceScriptBuilder.FixDatabaseOwner(server, newName) with { ContinueOnError = true });
        return script;
    }

    private static void AppendRestore(
        StringBuilder sql, string name, BackupFile backup, IReadOnlyList<BackupFileEntry> files, IReadOnlyDictionary<string, string> names, bool recover)
    {
        if (files.Count > 0)
        {
            sql.Append("DECLARE @data nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000));\n");
            sql.Append("DECLARE @log nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000));\n");
        }

        var moves = new List<string>();
        foreach (var (file, i) in files.Select((f, i) => (f, i)))
        {
            sql.Append($"DECLARE @file{i} nvarchar(4000) = {(file.IsLog ? "@log" : "@data")} + {TSql.Literal(names[file.LogicalName])};\n");
            moves.Add($",\n        MOVE {TSql.Literal(file.LogicalName)} TO @file{i}");
        }

        sql.Append($"RESTORE DATABASE {TSql.QuoteName(name)}\n    FROM {Device(backup.IsCloud, backup.Path)}\n");
        sql.Append($"    WITH CHECKSUM, {(recover ? "RECOVERY" : "NORECOVERY")}, STATS = 10{RestoreRegion(backup)}{string.Concat(moves)};\n");
    }

    private static Dictionary<string, string> FileNames(string database, IEnumerable<BackupFileEntry> files)
    {
        var prefix = BackupPaths.Name(database);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.DistinctBy(f => f.LogicalName))
        {
            var first = names.Count == 0 || (file.IsLog && !used.Contains($"{prefix}_log.ldf"));
            var extension = file.IsContainer ? string.Empty : file.IsLog ? ".ldf" : names.Count == 0 ? ".mdf" : ".ndf";
            var name = first ? $"{prefix}{(file.IsLog ? "_log" : string.Empty)}{extension}" : $"{prefix}_{BackupPaths.Name(file.LogicalName)}{extension}";
            for (var i = 2; !used.Add(name); i++)
            {
                name = $"{prefix}_{BackupPaths.Name(file.LogicalName)}_{i}{extension}";
            }

            names[file.LogicalName] = name;
        }

        return names;
    }
}
