namespace SqlServerReplicator.Core.Backup;

public enum BackupKind
{
    /// <summary>The whole database.</summary>
    Full,

    /// <summary>What changed since the last full backup, which is needed to restore it.</summary>
    Differential,

    /// <summary>The transaction log since the last log backup. It keeps the log file from growing.</summary>
    Log,
}

public enum BackupStorage
{
    /// <summary>A folder on each SQL Server itself.</summary>
    ServerFolder,

    /// <summary>One network folder for all servers.</summary>
    SharedFolder,

    /// <summary>A container in Azure Blob Storage.</summary>
    AzureBlob,

    /// <summary>A bucket in Amazon S3, or storage that works the same way. SQL Server 2022 and later.</summary>
    S3,
}

/// <summary>Where a plan's backup files go. SQL Server writes them, so a folder is one it sees, not this app.</summary>
public sealed record BackupLocation
{
    public BackupStorage Storage { get; init; }

    /// <summary>The folder, share, container or bucket; null for each server's own default backup folder.</summary>
    public string? Path { get; init; }

    /// <summary>The region of an S3 bucket, when it isn't us-east-1.</summary>
    public string? Region { get; init; }

    public bool IsCloud => Storage is BackupStorage.AzureBlob or BackupStorage.S3;

    public string Describe() => Storage switch
    {
        BackupStorage.ServerFolder => string.IsNullOrWhiteSpace(Path) ? "Each server's own backup folder" : $"{Path} on each server",
        _ => Path ?? string.Empty,
    };
}

/// <summary>A database a plan backs up.</summary>
public sealed record BackupTarget
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ServerId { get; init; }
    public required string Database { get; init; }

    public bool IsSameDatabase(Guid serverId, string database) =>
        ServerId == serverId && string.Equals(Database, database, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Which databases are backed up, when, where to, and for how long the files are kept.</summary>
public sealed record BackupPlan
{
    /// <summary>The first Sync Agent version that makes backups.</summary>
    public const string MinimumAgentVersion = "0.8.0";

    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public IReadOnlyList<BackupTarget> Databases { get; init; } = [];
    public BackupLocation Location { get; init; } = new();
    public BackupSchedule Schedule { get; init; } = new();

    /// <summary>
    /// Backs up the log along with the data in databases that keep it until then (the full and bulk-logged recovery
    /// models). Once such a database has a full backup, its log file grows until someone backs up the log.
    /// </summary>
    public bool BackUpLog { get; init; } = true;

    /// <summary>Reads each backup of the data back to check it.</summary>
    public bool Verify { get; init; } = true;

    /// <summary>How many days back a database can be restored. Files nobody needs for that are deleted.</summary>
    public int KeepDays { get; init; } = 14;
    public bool IsPaused { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public BackupTarget? FindTarget(Guid targetId) => Databases.FirstOrDefault(d => d.Id == targetId);
}

/// <summary>One backup file that was made.</summary>
public sealed record BackupFile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid PlanId { get; init; }
    public required Guid TargetId { get; init; }
    public required Guid ServerId { get; init; }
    public required string Database { get; init; }
    public required BackupKind Kind { get; init; }
    public required string Path { get; init; }
    public BackupStorage Storage { get; init; }
    public string? Region { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public required DateTimeOffset FinishedUtc { get; init; }

    /// <summary>The file's size, after compression.</summary>
    public long SizeBytes { get; init; }

    /// <summary>SQL Server's own ID of the backup.</summary>
    public Guid? SetId { get; init; }

    /// <summary>For a differential backup: the full backup it's based on.</summary>
    public Guid? BaseSetId { get; init; }

    /// <summary>It was read back after it was made, and SQL Server found nothing wrong.</summary>
    public bool IsVerified { get; init; }

    /// <summary>Something worth knowing about it, e.g. why it was a full backup when a differential one was due.</summary>
    public string? Note { get; init; }

    public bool IsCloud => Storage is BackupStorage.AzureBlob or BackupStorage.S3;
}

/// <summary>A moment a database can be restored to, and the files that takes.</summary>
public sealed record RestorePoint(BackupFile Full, BackupFile? Differential)
{
    public BackupFile Latest => Differential ?? Full;

    /// <summary>The files, in the order they're restored.</summary>
    public IReadOnlyList<BackupFile> Files => Differential is null ? [Full] : [Full, Differential];

    /// <summary>What the files on hand allow, newest first. A differential backup whose full backup is gone can't be restored.</summary>
    public static IReadOnlyList<RestorePoint> From(IEnumerable<BackupFile> files)
    {
        var present = files.ToList();
        var fulls = present.Where(f => f is { Kind: BackupKind.Full, SetId: not null }).DistinctBy(f => f.SetId).ToDictionary(f => f.SetId!.Value);
        return present
            .Select(f => f.Kind switch
            {
                BackupKind.Full => new RestorePoint(f, null),
                BackupKind.Differential when f.BaseSetId is { } id && fulls.TryGetValue(id, out var full) => new RestorePoint(full, f),
                _ => null,
            })
            .OfType<RestorePoint>()
            .OrderByDescending(p => p.Latest.StartedUtc)
            .ToList();
    }
}

public static class BackupText
{
    public static string Describe(this BackupKind kind) => kind switch
    {
        BackupKind.Full => "Full",
        BackupKind.Differential => "Differential",
        _ => "Log",
    };

    /// <summary>"812 KB", "3.4 GB".</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{Math.Max(1, bytes / 1024)} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        < 1024L * 1024 * 1024 * 1024 => $"{bytes / 1024.0 / 1024 / 1024:0.#} GB",
        _ => $"{bytes / 1024.0 / 1024 / 1024 / 1024:0.##} TB",
    };
}
