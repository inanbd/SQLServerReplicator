namespace SqlServerReplicator.Core.Models;

public enum ActivityOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A record of something the app did, kept so users can review what changed and when.</summary>
public sealed record ActivityEntry
{
    public long Id { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public required string Title { get; init; }
    public ActivityOutcome Outcome { get; init; }
    public string? Servers { get; init; }
    public string? Details { get; init; }

    /// <summary>The T-SQL that ran, with passwords masked.</summary>
    public string? Script { get; init; }

    /// <summary>What a screen reader says for the entry in a list: never the script or details.</summary>
    public override string ToString() =>
        $"{Title}, {Outcome switch { ActivityOutcome.Failed => "failed", ActivityOutcome.Cancelled => "cancelled", _ => "succeeded" }}, {Timestamp.LocalDateTime:g}";
}
