using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Capabilities;

/// <summary>Decides whether a table can be published, with a reason the user can act on.</summary>
public static class ArticleEligibility
{
    /// <summary>The most columns a merge article can have.</summary>
    public const int MaxMergeColumns = 246;

    public static Capability Evaluate(TableInfo table, ReplicationType type)
    {
        if (table.IsFileTable)
        {
            return Capability.No("FileTables can't be replicated.");
        }

        if (table.IsMemoryOptimized)
        {
            return Capability.No("Memory-optimized tables can't be published (they can only be subscriber tables).");
        }

        if (table.IsTemporalHistory)
        {
            return Capability.No("This is the history table of a system-versioned (temporal) table.");
        }

        if (table.IsTemporal)
        {
            return Capability.No("System-versioned (temporal) tables aren't supported by this version.");
        }

        if (type == ReplicationType.Merge && table.ColumnCount > MaxMergeColumns)
        {
            return Capability.No($"Merge replication supports at most {MaxMergeColumns} columns per table; this table has {table.ColumnCount}.");
        }

        if (type is ReplicationType.Transactional or ReplicationType.PeerToPeer && !table.HasPrimaryKey)
        {
            return Capability.No("Transactional replication needs a primary key. Add one, or use snapshot replication for this table.");
        }

        return Capability.Yes;
    }

    /// <summary>Whether the Sync Engine can sync a table. Column types are checked when the setup is reviewed.</summary>
    public static Capability EvaluateForSync(TableInfo table)
    {
        if (table.IsFileTable)
        {
            return Capability.No("FileTables can't be synced.");
        }

        if (table.IsMemoryOptimized)
        {
            return Capability.No("Change Tracking doesn't support memory-optimized tables.");
        }

        if (table.IsTemporalHistory)
        {
            return Capability.No("This is the history table of a system-versioned (temporal) table.");
        }

        if (table.IsTemporal)
        {
            return Capability.No("System-versioned (temporal) tables can't be synced yet.");
        }

        return table.HasPrimaryKey
            ? Capability.Yes
            : Capability.No("The Sync Engine needs a primary key to recognize rows. Add one to this table.");
    }
}
