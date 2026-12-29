using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync;

public enum SyncRunKind
{
    /// <summary>The first copy of the data (or a later full copy).</summary>
    Initialize,

    /// <summary>Changes since the last run.</summary>
    Sync,
}

/// <summary>What one run did for one destination.</summary>
public sealed record SyncRunResult
{
    public required Guid GroupId { get; init; }
    public required Guid MemberId { get; init; }
    public required SyncRunKind Kind { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset FinishedUtc { get; init; }
    public bool Succeeded { get; init; }

    /// <summary>Rows written at the destination (copied, or changes from the source).</summary>
    public long RowsToMember { get; init; }

    /// <summary>Changes from the destination written at the source (two-way).</summary>
    public long RowsToSource { get; init; }
    public int Conflicts { get; init; }

    /// <summary>The source's Change Tracking version the destination is now up to date with.</summary>
    public long? SourceVersion { get; init; }

    /// <summary>The destination's Change Tracking version the source is now up to date with (two-way).</summary>
    public long? MemberVersion { get; init; }

    /// <summary>Why the run failed, in plain language.</summary>
    public string? Error { get; init; }

    /// <summary>The destination must be copied again before it can sync.</summary>
    public bool NeedsReinitialization { get; init; }

    /// <summary>Procedures, views, indexes and other objects created, changed or dropped at the destination by this run.</summary>
    public int ObjectsChanged { get; init; }

    /// <summary>The changes to the destination's tables that followed column changes at the source, e.g. "Added column Discount to dbo.Orders".</summary>
    public IReadOnlyList<string> TableChanges { get; init; } = [];

    /// <summary>
    /// Where the destination's copied objects stand after the run; null when the group copies none.
    /// Kept on the destination's status, not in the run history.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SyncObjectStatus? Objects { get; init; }

    public TimeSpan Duration => FinishedUtc - StartedUtc;
}

/// <summary>A problem with the setup that retrying won't fix; the message says what to change.</summary>
public sealed class SyncSetupException(string message) : Exception(message);

/// <summary>The destination can't catch up with changes alone and must be copied again.</summary>
public sealed class SyncReinitializationRequiredException(string message) : Exception(message);
