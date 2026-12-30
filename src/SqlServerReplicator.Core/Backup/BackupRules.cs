namespace SqlServerReplicator.Core.Backup;

/// <summary>What a plan must look like, and which kind of backup a database gets.</summary>
public static class BackupRules
{
    public const int MaxKeepDays = 3650;
    public const int MaxDatabases = 1000;

    /// <summary>The first version of SQL Server that saves backups to S3: 2022.</summary>
    public const int S3MajorVersion = 16;

    /// <summary>Why a plan can't be used, or null.</summary>
    public static string? Problem(BackupPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 128)
        {
            return "Give the plan a name of up to 128 characters.";
        }

        if (plan.Databases.Count == 0)
        {
            return "Choose at least one database.";
        }

        if (plan.Databases.Count > MaxDatabases)
        {
            return $"A plan can have up to {MaxDatabases} databases.";
        }

        if (plan.Databases.Any(d => string.IsNullOrWhiteSpace(d.Database) || d.Database.Length > 128) ||
            plan.Databases.Select(d => d.Id).Distinct().Count() != plan.Databases.Count)
        {
            return "The plan's list of databases isn't valid.";
        }

        if (plan.Databases.GroupBy(d => (d.ServerId, d.Database.ToUpperInvariant())).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            return $"{twice.First().Database} is in the plan twice.";
        }

        if (plan.KeepDays is < 1 or > MaxKeepDays)
        {
            return $"Keep backups for 1 to {MaxKeepDays} days.";
        }

        return plan.Schedule.Problem ?? BackupPaths.Problem(plan.Location);
    }

    /// <summary>
    /// A database can only be in one plan. Each full backup starts a new series of differential ones, so two plans would
    /// keep breaking each other's.
    /// </summary>
    public static string? Overlap(BackupPlan plan, IEnumerable<BackupPlan> others)
    {
        foreach (var other in others.Where(o => o.Id != plan.Id))
        {
            if (plan.Databases.FirstOrDefault(d => other.Databases.Any(o => o.IsSameDatabase(d.ServerId, d.Database))) is { } both)
            {
                return $"{both.Database} is already in the backup plan “{other.Name}”. A database can only be in one plan.";
            }
        }

        return null;
    }

    /// <summary>The kind of backup to make, and why it's a full one when the plan would have made do with less.</summary>
    /// <param name="fullDue">The plan asks for a full backup now.</param>
    /// <param name="lastFull">The last full backup the agent made.</param>
    /// <param name="isMissing">Its file is gone.</param>
    /// <param name="differentialBase">The full backup SQL Server would base a differential one on.</param>
    public static (BackupKind Kind, string? Note) Choose(bool fullDue, BackupFile? lastFull, bool isMissing, Guid? differentialBase)
    {
        if (fullDue || lastFull is null)
        {
            return (BackupKind.Full, null);
        }

        if (isMissing)
        {
            return (BackupKind.Full, "This is a full backup because the file of the last one is gone.");
        }

        if (differentialBase is null)
        {
            return (BackupKind.Full, "This is a full backup because the database was restored or created again since the last one.");
        }

        return differentialBase == lastFull.SetId
            ? (BackupKind.Differential, null)
            : (BackupKind.Full, "This is a full backup because another tool made one since the last, and a differential backup would need that tool's file.");
    }

    /// <summary>
    /// How long a rule in cloud storage has to keep files so that everything of the last <paramref name="keepDays"/> days
    /// can be restored: a differential backup needs its full one, which can be older.
    /// </summary>
    public static int CloudDays(BackupSchedule schedule, int keepDays) => keepDays + schedule.DaysBetweenFulls + 1;
}
