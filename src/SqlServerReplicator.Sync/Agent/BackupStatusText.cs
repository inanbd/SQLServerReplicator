using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>Turns what the Sync Agent reports about backups into health and plain words.</summary>
public static class BackupStatusText
{
    /// <summary>
    /// How a database's backups are doing. One that failed is an error at once: the next try may be hours away, and until
    /// then there is less to go back to than the plan promises.
    /// </summary>
    public static HealthLevel Health(BackupPlan plan, BackupTargetStatus status) =>
        plan.IsPaused ? HealthLevel.Paused
        : status.LastError is not null ? HealthLevel.Error
        : status.Warning is not null ? HealthLevel.Warning
        : status.LastSuccessUtc is null && !status.IsRunning ? HealthLevel.Unknown
        : HealthLevel.Healthy;

    /// <summary>Where a database's backups stand, in a few words.</summary>
    public static string State(BackupPlan plan, BackupTargetStatus status) =>
        status.IsRunning ? status.Activity ?? "Backing up"
        : plan.IsPaused ? "Paused"
        : status.IsWaiting ? "Waiting for its turn"
        : status.LastError is not null ? status.LastSuccessUtc is null ? "The first backup failed" : "The last backup failed"
        : status.LastSuccessUtc is null ? "Waiting for its first backup"
        : status.Warning is not null ? "Backed up, with a warning"
        : "Backed up";

    /// <summary>What to do about a failed backup, after its error.</summary>
    public static string? Retry(BackupPlan plan, BackupTargetStatus status, DateTimeOffset now) =>
        status.LastError is null || plan.IsPaused || status.IsRunning || status.NextRunUtc is null ? null
        : $"It's tried again {When(status.NextRunUtc, now, TimeZoneInfo.Local)}.";

    /// <summary>
    /// When the next backup is made, with the day when it isn't today: "in 5 minutes", "at 17:00", "tomorrow at 01:00",
    /// "Sunday at 01:00".
    /// </summary>
    public static string When(DateTimeOffset? time, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (time is not { } value || value - now < TimeSpan.FromMinutes(90))
        {
            return AgentStatusText.Until(time, now);
        }

        var local = TimeZoneInfo.ConvertTime(value, zone);
        var days = DateOnly.FromDateTime(local.DateTime).DayNumber - DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).DayNumber;
        return days switch
        {
            0 => $"at {local:t}",
            1 => $"tomorrow at {local:t}",
            < 7 => $"{local:dddd} at {local:t}",
            _ => $"on {local:d} at {local:t}",
        };
    }

    /// <summary>When the last backup was made, short enough for a list: "2 hours ago", "Sun 01:00", or the date after a week.</summary>
    public static string Last(DateTimeOffset? time, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (time is not { } value)
        {
            return "never";
        }

        var local = TimeZoneInfo.ConvertTime(value, zone);
        return now - value < TimeSpan.FromDays(1) ? AgentStatusText.Ago(value, now)
            : now - value < TimeSpan.FromDays(6) ? $"{local:ddd} {local:t}"
            : $"{local:d}";
    }

    /// <summary>Every database of every plan, for the overview that feeds the dashboard and alerts.</summary>
    public static IReadOnlyList<DatabaseBackupStatus> Databases(AgentStatus agent) =>
        (agent.Backups ?? [])
        .SelectMany(p => p.Plan.Databases.Select(target =>
        {
            var status = p.Databases.FirstOrDefault(d => d.TargetId == target.Id) ?? new BackupTargetStatus { TargetId = target.Id };
            return new DatabaseBackupStatus(
                p.Plan.Id, target.Id, p.Plan.Name, AgentStatusText.ServerName(agent, target.ServerId), target.Database,
                Health(p.Plan, status), State(p.Plan, status), status.LastError ?? status.Warning);
        }))
        .ToList();

    /// <summary>What a run did, for the history.</summary>
    public static string Describe(BackupRun run)
    {
        if (run.Error is { } error)
        {
            return error;
        }

        var made = string.Join(" and ", run.Files.Select((f, i) => i == 0 ? f.Kind.Describe() : f.Kind.Describe().ToLowerInvariant()));
        var notes = run.Files.Select(f => f.Note).Append(run.Warning).Where(n => n is not null);
        return string.Join(" ", notes.Prepend($"{made}, {BackupText.Size(run.SizeBytes)}."));
    }
}
