namespace SqlServerReplicator.Core.Backup;

/// <summary>Which backup files of a database nobody needs any more.</summary>
public static class BackupRetention
{
    /// <summary>
    /// The files to delete so that every backup of the last <paramref name="keepDays"/> days can still be restored.
    /// A full backup goes together with the differential and log backups that need it, once the last of them is older
    /// than that. The newest full backup and what belongs to it always stay, however old they are: when backups have
    /// been failing for a month, the last good one is worth the most.
    /// </summary>
    public static IReadOnlyList<BackupFile> Expired(IEnumerable<BackupFile> files, int keepDays, DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromDays(keepDays);
        var present = files.OrderBy(f => f.StartedUtc).ToList();
        var fulls = present.Where(f => f.Kind == BackupKind.Full).ToList();
        if (fulls.Count == 0)
        {
            return [];
        }

        // Without its ID a differential backup's full one is taken to be the one before it.
        int ChainOf(BackupFile file)
        {
            if (file is { Kind: BackupKind.Differential, BaseSetId: { } id } && fulls.FindIndex(f => f.SetId == id) is >= 0 and var based)
            {
                return based;
            }

            return fulls.FindLastIndex(f => f.StartedUtc <= file.StartedUtc);
        }

        return present
            .GroupBy(f => f.Kind == BackupKind.Full ? fulls.IndexOf(f) : ChainOf(f))
            .Where(chain => chain.Key < fulls.Count - 1 && chain.All(f => f.FinishedUtc < cutoff))
            .SelectMany(chain => chain)
            .ToList();
    }
}
