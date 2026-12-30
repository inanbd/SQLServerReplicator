namespace SqlServerReplicator.Core.Backup;

/// <summary>One go at backing up a database: what came of it, for the history.</summary>
public sealed record BackupRun
{
    public required Guid PlanId { get; init; }
    public required Guid TargetId { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public required DateTimeOffset FinishedUtc { get; init; }

    /// <summary>What it made of the data; null when it failed before that was decided.</summary>
    public BackupKind? Kind { get; init; }
    public IReadOnlyList<BackupFile> Files { get; init; } = [];

    /// <summary>Why there is no new backup of the data.</summary>
    public string? Error { get; init; }

    /// <summary>The data was backed up, but something needs a look.</summary>
    public string? Warning { get; init; }

    public bool Succeeded => Error is null;
    public long SizeBytes => Files.Sum(f => f.SizeBytes);
}

/// <summary>Where a database of a plan stands, as the agent keeps it between runs and restarts.</summary>
public sealed record BackupTargetRecord
{
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromHours(4);

    public required Guid PlanId { get; init; }
    public required Guid TargetId { get; init; }

    /// <summary>Times the plan had before this moment don't count: it was made, resumed or got another schedule then.</summary>
    public required DateTimeOffset ScheduledFromUtc { get; init; }

    /// <summary>The same for full backups alone; null when the schedule never changed.</summary>
    public DateTimeOffset? FullsFromUtc { get; init; }

    /// <summary>When someone asked for a backup that hasn't been made yet.</summary>
    public DateTimeOffset? RequestedUtc { get; init; }
    public bool FullRequested { get; init; }

    public DateTimeOffset? LastStartedUtc { get; init; }
    public DateTimeOffset? LastFinishedUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public string? LastError { get; init; }
    public string? Warning { get; init; }
    public int ConsecutiveFailures { get; init; }

    /// <summary>The full backup that differential ones build on; null when the next backup has to be a full one.</summary>
    public BackupFile? LastFull { get; init; }
    public DateTimeOffset? LastDifferentialUtc { get; init; }
    public DateTimeOffset? LastLogUtc { get; init; }

    /// <summary>
    /// When the database is backed up next. After a failure it's tried again soon, and then less and less often. A time
    /// that passed while the computer was off is in the past, so the backup is made as soon as it's on again.
    /// </summary>
    public DateTimeOffset NextRun(BackupSchedule schedule, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (RequestedUtc is { } requested)
        {
            return requested < now ? requested : now;
        }

        // A clock that was set back must not put the next backup off until it's where it was.
        var from = LastStartedUtc is { } started && started > ScheduledFromUtc ? started : ScheduledFromUtc;
        var next = schedule.Next(from < now ? from : now, zone);
        if (ConsecutiveFailures > 0 && LastFinishedUtc is { } finished)
        {
            var delay = FirstRetry * Math.Pow(2, Math.Min(ConsecutiveFailures - 1, 10));
            var retry = (finished < now ? finished : now) + (delay < LongestRetry ? delay : LongestRetry);
            return retry < next ? retry : next;
        }

        return next;
    }

    /// <summary>Whether a backup at this time has to be a full one, going by the plan alone.</summary>
    public bool IsFullDue(BackupSchedule schedule, DateTimeOffset time, TimeZoneInfo zone)
    {
        if (LastFull is not { } last || (FullRequested && RequestedUtc is not null))
        {
            return true;
        }

        var from = FullsFromUtc is { } since && since > last.StartedUtc ? since : last.StartedUtc;
        return schedule.IsFullDue(from, time, zone);
    }
}

/// <summary>Where a database of a plan stands, for the app.</summary>
public sealed record BackupTargetStatus
{
    public required Guid TargetId { get; init; }
    public bool IsRunning { get; init; }

    /// <summary>What a backup in progress is doing, e.g. "Full backup, 35%".</summary>
    public string? Activity { get; init; }

    /// <summary>It's this database's turn, but another one is busy.</summary>
    public bool IsWaiting { get; init; }
    public DateTimeOffset? LastRunUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }

    /// <summary>The last backup's error; null once one succeeds.</summary>
    public string? LastError { get; init; }
    public string? Warning { get; init; }
    public int ConsecutiveFailures { get; init; }
    public DateTimeOffset? LastFullUtc { get; init; }
    public DateTimeOffset? LastDifferentialUtc { get; init; }
    public DateTimeOffset? LastLogUtc { get; init; }
    public DateTimeOffset? NextRunUtc { get; init; }
    public bool NextIsFull { get; init; }

    /// <summary>The backup files the agent keeps of it.</summary>
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
}

public sealed record BackupPlanStatus(BackupPlan Plan, IReadOnlyList<BackupTargetStatus> Databases);

/// <summary>The backups of one database: the files there are, and what the latest runs did, newest first.</summary>
public sealed record BackupDetails(IReadOnlyList<BackupFile> Files, IReadOnlyList<BackupRun> Runs);
