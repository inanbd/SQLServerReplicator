using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Sync;

/// <summary>Which way changes flow between the source and its destinations.</summary>
public enum SyncDirection
{
    /// <summary>Changes flow from the source to every destination; destinations are read-only copies.</summary>
    OneWay,

    /// <summary>The source and every destination accept changes; the source passes them on to the others.</summary>
    TwoWay,
}

/// <summary>Which change survives when a row was changed at the source and at a destination between two syncs.</summary>
public enum SyncConflictPolicy
{
    /// <summary>The source's version wins.</summary>
    SourceWins,

    /// <summary>The destination's version wins.</summary>
    DestinationWins,

    /// <summary>The most recent change wins, by the servers' commit times. Ties go to the source.</summary>
    LatestChangeWins,
}

/// <summary>How a new destination gets its first copy of the data.</summary>
public enum SyncInitialization
{
    /// <summary>Copy every row from the source. Rows already in the destination tables are replaced.</summary>
    CopyData,

    /// <summary>The destination already holds the same data; only changes made from now on are synced.</summary>
    AlreadyInSync,

    /// <summary>
    /// Another Sync Agent kept the destination in sync until now: carry on from the position stored
    /// in the databases. Used when a group moves to another agent, for example with an imported setup.
    /// </summary>
    Resume,
}

/// <summary>Where a destination stands.</summary>
public enum SyncMemberState
{
    /// <summary>The first copy hasn't completed yet.</summary>
    Initializing,

    /// <summary>The destination is synced on every run.</summary>
    Ready,

    /// <summary>
    /// The destination fell further behind than the source keeps changes (its change tracking
    /// retention), or its tables no longer match. It must be copied again.
    /// </summary>
    NeedsReinitialization,
}

/// <summary>A destination database of a sync group.</summary>
public sealed record SyncMember
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ServerId { get; init; }
    public required string Database { get; init; }
    public SyncInitialization Initialization { get; init; } = SyncInitialization.CopyData;
    public SyncMemberState State { get; init; } = SyncMemberState.Initializing;

    /// <summary>
    /// The member's number in the group, from 1. In two-way groups it picks the member's own range of
    /// identity values, so rows inserted in different places never get the same number.
    /// </summary>
    public int Index { get; init; } = 1;

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A source database, the tables it shares and the destinations that receive them. The Sync Engine
/// keeps the destinations up to date with SQL Server Change Tracking, without a distributor or
/// SQL Server Agent, so it also works for Express and Azure SQL Database.
/// </summary>
public sealed record SyncGroup
{
    public const int DefaultIntervalSeconds = 30;
    public const int DefaultRetentionDays = 7;

    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public string? Description { get; init; }
    public SyncDirection Direction { get; init; } = SyncDirection.OneWay;
    public SyncConflictPolicy ConflictPolicy { get; init; } = SyncConflictPolicy.SourceWins;
    public required Guid SourceServerId { get; init; }
    public required string SourceDatabase { get; init; }

    /// <summary>The synced tables. Row and column filters apply to one-way groups only.</summary>
    public required IReadOnlyList<ArticleSelection> Tables { get; init; }

    public IReadOnlyList<SyncMember> Members { get; init; } = [];

    /// <summary>Seconds between the end of one run and the start of the next.</summary>
    public int IntervalSeconds { get; init; } = DefaultIntervalSeconds;

    /// <summary>How long the source keeps changes; a destination offline for longer must be copied again.</summary>
    public int RetentionDays { get; init; } = DefaultRetentionDays;

    /// <summary>
    /// Procedures, functions, views, triggers, indexes and the like that the destinations get too, and
    /// keep up to date with the source. Null for a group that copies only the rows.
    /// </summary>
    public SyncObjectOptions? Objects { get; init; }

    public bool IsPaused { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool CopiesObjects => Objects is { IsEmpty: false };

    public bool IsTwoWay => Direction == SyncDirection.TwoWay;

    public SyncMember? FindMember(Guid memberId) => Members.FirstOrDefault(m => m.Id == memberId);

    /// <summary>The next free member number.</summary>
    public int NextMemberIndex => Members.Count == 0 ? 1 : Members.Max(m => m.Index) + 1;
}

public static class SyncText
{
    public static string DisplayName(this SyncDirection direction) => direction switch
    {
        SyncDirection.TwoWay => "Two-way sync",
        _ => "One-way sync",
    };

    public static string DisplayName(this SyncConflictPolicy policy) => policy switch
    {
        SyncConflictPolicy.DestinationWins => "The destination's change wins",
        SyncConflictPolicy.LatestChangeWins => "The latest change wins",
        _ => "The source's change wins",
    };
}
