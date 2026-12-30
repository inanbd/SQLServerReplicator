namespace SqlServerReplicator.Core.Scripting;

public sealed record DistributionSetupRequest
{
    public const string DefaultDatabase = "distribution";

    public required ScriptTarget Server { get; init; }

    /// <summary>The server's <c>@@SERVERNAME</c>.</summary>
    public required string ReplicationName { get; init; }
    public string DistributionDatabase { get; init; } = DefaultDatabase;

    /// <summary>Where the snapshot agent writes files. Use a UNC share if pull subscriptions will be used.</summary>
    public required string SnapshotFolder { get; init; }
    public string? DataFolder { get; init; }
    public string? LogFolder { get; init; }
    public int MaxRetentionHours { get; init; } = 72;
    public int HistoryRetentionHours { get; init; } = 48;

    /// <summary>
    /// Create a database master key in the distribution database so stored replication passwords are
    /// better protected (Microsoft's recommendation for SQL Server 2019 CU31+, 2022 CU18+ and 2025;
    /// without it SQL Server raises warning 14130).
    /// </summary>
    public bool CreateMasterKey { get; init; } = true;
}

/// <summary>
/// Configures a server as its own distributor (the most common setup). Each step does nothing when its part is
/// there already, so a setup that stopped halfway can be run again.
/// </summary>
public static class DistributionScriptBuilder
{
    public static ReplicationScript Build(DistributionSetupRequest request)
    {
        var s = request.Server;
        var script = new ReplicationScript($"Set up distribution on {s.DisplayName}");

        script.Add(StepFactory.Build(s, "master", $"Make {s.DisplayName} its own distributor",
        [
            "IF NOT EXISTS (SELECT 1 FROM sys.servers WHERE is_distributor = 1)",
            new ProcCall("sys.sp_adddistributor")
                .Arg("distributor", request.ReplicationName),
        ]));

        var createDb = new ProcCall("sys.sp_adddistributiondb")
            .Arg("database", request.DistributionDatabase);
        if (!string.IsNullOrWhiteSpace(request.DataFolder))
        {
            createDb.Arg("data_folder", request.DataFolder);
        }

        if (!string.IsNullOrWhiteSpace(request.LogFolder))
        {
            createDb.Arg("log_folder", request.LogFolder);
        }

        createDb
            .Arg("log_file_size", 2)
            .Arg("min_distretention", 0)
            .Arg("max_distretention", request.MaxRetentionHours)
            .Arg("history_retention", request.HistoryRetentionHours)
            .Arg("security_mode", 1);
        script.Add(StepFactory.Build(s, "master", $"Create the distribution database '{request.DistributionDatabase}'",
        [
            $"IF NOT EXISTS (SELECT 1 FROM msdb.dbo.MSdistributiondbs WHERE name = {TSql.Literal(request.DistributionDatabase)})",
            createDb,
        ]));

        if (request.CreateMasterKey)
        {
            script.Add(CreateMasterKeyStep(s, request.DistributionDatabase));
        }

        script.Add(StepFactory.Sql(s, "master", "Make sure the snapshot folder exists",
            $"EXEC master.dbo.xp_create_subdir {TSql.Literal(request.SnapshotFolder)};",
            continueOnError: true));

        // SSMS reads the default snapshot folder from this extended property; keep it in sync.
        var folder = TSql.Literal(request.SnapshotFolder);
        script.Add(StepFactory.Sql(s, request.DistributionDatabase, "Record the default snapshot folder",
            $"""
            IF OBJECT_ID(N'dbo.UIProperties', N'U') IS NULL
                CREATE TABLE dbo.UIProperties (id int);
            IF EXISTS (SELECT 1 FROM sys.fn_listextendedproperty(N'SnapshotFolder', N'user', N'dbo', N'table', N'UIProperties', NULL, NULL))
                EXEC sys.sp_updateextendedproperty N'SnapshotFolder', {folder}, N'user', N'dbo', N'table', N'UIProperties';
            ELSE
                EXEC sys.sp_addextendedproperty N'SnapshotFolder', {folder}, N'user', N'dbo', N'table', N'UIProperties';
            """));

        script.Add(StepFactory.Build(s, "master", $"Allow {s.DisplayName} to publish through this distributor",
        [
            $"IF NOT EXISTS (SELECT 1 FROM msdb.dbo.MSdistpublishers WHERE UPPER(name) = UPPER({TSql.Literal(request.ReplicationName)}))",
            new ProcCall("sys.sp_adddistpublisher")
                .Arg("publisher", request.ReplicationName)
                .Arg("distribution_db", request.DistributionDatabase)
                .Arg("security_mode", 1)
                .Arg("working_directory", request.SnapshotFolder)
                .TrueFalse("trusted", false)
                .Arg("thirdparty_flag", 0)
                .Arg("publisher_type", "MSSQLSERVER"),
        ]));

        return script;
    }

    /// <summary>
    /// Creates a database master key (if missing) with a random password. SQL Server also protects the key
    /// with the service master key, so nobody has to remember the password for normal operation.
    /// </summary>
    public static ScriptStep CreateMasterKeyStep(ScriptTarget server, string database)
    {
        const string sql =
            """
            IF NOT EXISTS (SELECT 1 FROM sys.symmetric_keys WHERE name = N'##MS_DatabaseMasterKey##')
            BEGIN
                DECLARE @create nvarchar(max) = N'CREATE MASTER KEY ENCRYPTION BY PASSWORD = ' + QUOTENAME(@key_password, N'''') + N';';
                EXEC (@create);
            END
            """;
        return StepFactory.Build(server, database,
            $"Protect stored replication passwords in '{database}' with a database master key",
            [sql],
            secrets: [new ScriptSecret("@key_password", GenerateKeyPassword(), $"Password for the new database master key in '{database}' (any strong password)")]);
    }

    private static string GenerateKeyPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!#%+=?";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(40);
        // Prefix guarantees every character class so the password meets Windows complexity rules.
        return "Aa1!" + new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray());
    }

    /// <summary>
    /// Suggests a snapshot folder next to the instance's data folder, e.g.
    /// <c>C:\Program Files\...\MSSQL\DATA\</c> → <c>C:\Program Files\...\MSSQL\ReplData</c>.
    /// Works for both Windows and Linux paths regardless of the OS the app runs on.
    /// </summary>
    public static string SuggestSnapshotFolder(string? defaultDataPath)
    {
        if (string.IsNullOrWhiteSpace(defaultDataPath))
        {
            return @"C:\ReplData";
        }

        var separator = defaultDataPath.Contains('/') && !defaultDataPath.Contains('\\') ? '/' : '\\';
        var trimmed = defaultDataPath.TrimEnd('/', '\\');
        var lastSeparator = trimmed.LastIndexOf(separator);
        if (lastSeparator <= 0)
        {
            return trimmed + separator + "ReplData";
        }

        return trimmed[..lastSeparator] + separator + "ReplData";
    }
}
