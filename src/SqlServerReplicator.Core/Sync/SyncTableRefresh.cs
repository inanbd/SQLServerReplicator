namespace SqlServerReplicator.Core.Sync;

/// <summary>Why a run copies a table whole instead of by its changes.</summary>
public enum SyncTableCopyReason
{
    /// <summary>The table was added to the group since the destination's last run.</summary>
    Added,

    /// <summary>The table's row filter (the group's or the destination's own) changed.</summary>
    FilterChanged,

    /// <summary>The destination's copy of the table is gone.</summary>
    Missing,

    /// <summary>The source table was emptied with TRUNCATE TABLE, which Change Tracking doesn't record.</summary>
    Truncated,
}

/// <summary>A table a run copies whole, so the destination gets it without copying everything again.</summary>
public sealed record SyncTableCopy(SyncTablePlan Plan, SyncTableCopyReason Reason)
{
    public string Description => Reason switch
    {
        SyncTableCopyReason.Added => $"Copied {Plan.DisplayName}, which was added to the group",
        SyncTableCopyReason.FilterChanged => $"Copied {Plan.DisplayName} again for its new row filter",
        SyncTableCopyReason.Truncated => $"Copied {Plan.DisplayName} again, because it was emptied with TRUNCATE TABLE at the source",
        _ => $"Created {Plan.DisplayName} again and copied its rows, because the table was missing",
    };
}

public static class SyncTableRefresh
{
    /// <summary>
    /// The tables a destination gets whole in this run: those added to the group since its last run,
    /// those whose row filter changed, and those its copy of is missing. It's decided from what the
    /// destination recorded at its last run; without a record nothing can be told, so nothing is copied.
    /// </summary>
    public static IReadOnlyList<SyncTableCopy> Find(IReadOnlyList<SyncTablePlan> plans, SyncKnownColumns? known, IReadOnlyList<SyncTableSchema> destinations)
    {
        if (known is null)
        {
            return [];
        }

        var copies = new List<SyncTableCopy>();
        foreach (var plan in plans)
        {
            var entry = known.Find(plan.Source.Schema, plan.Source.Name);
            var present = destinations.Any(d => d.Is(plan.Selection.EffectiveDestinationSchema, plan.Selection.EffectiveDestinationTable));
            if (entry is null)
            {
                copies.Add(new SyncTableCopy(plan, SyncTableCopyReason.Added));
            }
            else if (!present)
            {
                copies.Add(new SyncTableCopy(plan, SyncTableCopyReason.Missing));
            }
            else if (entry.RowFilter is { } recorded && !string.Equals(recorded, Normalize(plan.Selection.RowFilter), StringComparison.Ordinal))
            {
                copies.Add(new SyncTableCopy(plan, SyncTableCopyReason.FilterChanged));
            }
        }

        return copies;
    }

    /// <summary>A row filter as it's recorded and compared: trimmed, "" for none.</summary>
    public static string Normalize(string? filter) => filter?.Trim() ?? string.Empty;
}
