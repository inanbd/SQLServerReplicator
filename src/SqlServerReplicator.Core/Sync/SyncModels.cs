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

    /// <summary>
    /// The most recent change wins, by the servers' commit times. Ties go to the source. A change that came to the
    /// source from another destination counts from when it was made there, not from when it was synced.
    /// </summary>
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
    /// identity values, so rows inserted in different places never get the same number
    /// (see <see cref="SyncMemberNumbers"/>).
    /// </summary>
    public int Index { get; init; } = 1;

    /// <summary>
    /// For <see cref="SyncInitialization.AlreadyInSync"/>: the source's Change Tracking version when the person
    /// said the destination has the same data. Changes after it are synced, however long it takes until the
    /// agent's first run. Null: from that first run on.
    /// </summary>
    public long? StartVersion { get; init; }

    /// <summary>The same for the destination's own changes, in two-way groups.</summary>
    public long? OwnStartVersion { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>This destination doesn't sync until it's resumed; the group's other destinations go on.</summary>
    public bool IsPaused { get; init; }

    /// <summary>Seconds between this destination's runs, when it doesn't follow the group's schedule.</summary>
    public int? IntervalSeconds { get; init; }

    /// <summary>
    /// One-way groups: this destination's own row filters. It gets only the rows that match both the
    /// group's filter for the table (if any) and its own.
    /// </summary>
    public IReadOnlyList<SyncRowFilter> RowFilters { get; init; } = [];

    /// <summary>
    /// The objects this destination gets, when it doesn't get the group's. Null follows <see cref="SyncGroup.Objects"/>;
    /// options that are empty mean only the tables and their rows.
    /// </summary>
    public SyncObjectOptions? Objects { get; init; }

    public string? FindRowFilter(string schema, string table) =>
        RowFilters.FirstOrDefault(f => string.Equals(f.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                                       string.Equals(f.Table, table, StringComparison.OrdinalIgnoreCase))?.Filter;

    public bool HasOwnSettings => IsPaused || IntervalSeconds is not null || RowFilters.Count > 0 || Objects is not null;
}

/// <summary>A destination's own row filter for one source table: a WHERE condition without the WHERE.</summary>
public sealed record SyncRowFilter(string Schema, string Table, string Filter);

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
    /// keep up to date with the source. Null for a group that copies only the rows. A destination can
    /// have a choice of its own: see <see cref="ObjectsFor"/>.
    /// </summary>
    public SyncObjectOptions? Objects { get; init; }

    public bool IsPaused { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>What a destination gets besides the rows: its own choice, or the group's.</summary>
    public SyncObjectOptions? ObjectsFor(SyncMember member) => member.Objects ?? Objects;

    public bool CopiesObjectsTo(SyncMember member) => ObjectsFor(member) is { IsEmpty: false };

    public bool IsTwoWay => Direction == SyncDirection.TwoWay;

    public SyncMember? FindMember(Guid memberId) => Members.FirstOrDefault(m => m.Id == memberId);

    /// <summary>How often a destination runs: its own schedule, or the group's.</summary>
    public int IntervalFor(SyncMember member) => member.IntervalSeconds ?? IntervalSeconds;

    /// <summary>
    /// The tables as one destination gets them: its own row filters are added to the group's, so it
    /// gets the rows that match both.
    /// </summary>
    public IReadOnlyList<ArticleSelection> TablesFor(SyncMember member) =>
        member.RowFilters.Count == 0
            ? Tables
            : Tables.Select(t => member.FindRowFilter(t.Schema, t.Table) is { } own && !string.IsNullOrWhiteSpace(own)
                    ? t with { RowFilter = CombineFilters(t.RowFilter, own) }
                    : t)
                .ToList();

    /// <summary>Both conditions, each in brackets so OR inside either one keeps its meaning.</summary>
    public static string CombineFilters(string? group, string member) =>
        string.IsNullOrWhiteSpace(group) ? member.Trim() : $"({group.Trim()}) AND ({member.Trim()})";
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
