namespace SqlServerReplicator.Core.Models;

/// <summary>Agent status codes returned by the replication monitor procedures.</summary>
public enum AgentRunState
{
    Unknown = 0,
    Started = 1,
    Succeeded = 2,
    InProgress = 3,
    Idle = 4,
    Retrying = 5,
    Failed = 6,
}

public enum HealthLevel
{
    Healthy,
    Warning,
    Error,
    Unknown,

    /// <summary>Paused on purpose: neither good nor bad, like <see cref="Unknown"/>, but shown as paused.</summary>
    Paused,
}

public static class MonitorText
{
    /// <summary>The words on a health badge, for screen readers.</summary>
    public static string Describe(this HealthLevel health) => health switch
    {
        HealthLevel.Healthy => "Healthy",
        HealthLevel.Warning => "Needs attention",
        HealthLevel.Error => "Error",
        HealthLevel.Paused => "Paused",
        _ => "Not started",
    };

    public static string Describe(this AgentRunState state) => state switch
    {
        AgentRunState.Started => "Starting",
        AgentRunState.Succeeded => "Last run succeeded",
        AgentRunState.InProgress => "Running",
        AgentRunState.Idle => "Running (no new changes)",
        AgentRunState.Retrying => "Retrying after an error",
        AgentRunState.Failed => "Failed",
        _ => "Not started yet",
    };

    public static HealthLevel ToHealth(AgentRunState state, int warningFlags) => state switch
    {
        AgentRunState.Failed => HealthLevel.Error,
        AgentRunState.Retrying => HealthLevel.Warning,
        _ when warningFlags != 0 => HealthLevel.Warning,
        AgentRunState.Unknown => HealthLevel.Unknown,
        _ => HealthLevel.Healthy,
    };

    /// <summary>Turns the monitor's warning bit mask into readable text.</summary>
    public static string? DescribeWarnings(int flags)
    {
        if (flags == 0)
        {
            return null;
        }

        var parts = new List<string>();
        if ((flags & 1) != 0) parts.Add("subscription is close to expiring");
        if ((flags & 2) != 0) parts.Add("latency is above the threshold");
        if ((flags & 4) != 0) parts.Add("merge subscription is close to expiring");
        if ((flags & 8) != 0) parts.Add("merge run took less time than expected");
        if ((flags & 16) != 0) parts.Add("merge run is slower than expected");
        if ((flags & 32) != 0) parts.Add("merge delivery rate is above expected");
        if ((flags & 64) != 0) parts.Add("merge delivery rate is below expected");
        return parts.Count == 0 ? "warning raised by replication monitor" : string.Join("; ", parts);
    }

    public static string FormatLatency(int? seconds) => seconds switch
    {
        null => "—",
        < 1 => "< 1 s",
        < 60 => $"{seconds} s",
        < 3600 => $"{seconds / 60} min {seconds % 60} s",
        _ => $"{seconds / 3600} h {seconds % 3600 / 60} min",
    };
}

/// <summary>The last message an agent wrote to its history.</summary>
public sealed record AgentMessage(string AgentName, AgentRunState RunStatus, DateTime? Time, string? Comments, string? ErrorText);

public sealed record PublicationStatus
{
    public required Guid DistributorServerId { get; init; }
    public required string DistributionDatabase { get; init; }
    public required string Publisher { get; init; }
    public required string PublisherDatabase { get; init; }
    public required string Publication { get; init; }
    public required ReplicationType Type { get; init; }
    public AgentRunState Status { get; init; }
    public int WarningFlags { get; init; }
    public int? WorstLatencySeconds { get; init; }
    public int? AverageLatencySeconds { get; init; }
    public int SubscriptionCount { get; init; }
    public DateTime? LastSync { get; init; }
    public string? SnapshotAgentName { get; init; }
    public string? LogReaderAgentName { get; init; }
    public AgentMessage? SnapshotAgentMessage { get; init; }
    public AgentMessage? LogReaderAgentMessage { get; init; }

    public HealthLevel Health
    {
        get
        {
            var health = MonitorText.ToHealth(Status, WarningFlags);
            if (LogReaderAgentMessage?.RunStatus == AgentRunState.Failed || SnapshotAgentMessage?.RunStatus == AgentRunState.Failed)
            {
                return HealthLevel.Error;
            }

            return health;
        }
    }

    public string Key => $"{Publisher}|{PublisherDatabase}|{Publication}".ToUpperInvariant();
}

public sealed record SubscriptionStatus
{
    public required Guid DistributorServerId { get; init; }
    public required string DistributionDatabase { get; init; }
    public required string Publisher { get; init; }
    public required string PublisherDatabase { get; init; }
    public required string Publication { get; init; }
    public required ReplicationType Type { get; init; }
    public required string Subscriber { get; init; }
    public required string SubscriberDatabase { get; init; }
    public SubscriptionKind Kind { get; init; }
    public AgentRunState Status { get; init; }
    public int WarningFlags { get; init; }
    public int? LatencySeconds { get; init; }
    public DateTime? LastSync { get; init; }
    public string? AgentName { get; init; }
    public AgentMessage? LastMessage { get; init; }

    public HealthLevel Health => MonitorText.ToHealth(Status, WarningFlags);

    public string Key => $"{Publisher}|{PublisherDatabase}|{Publication}|{Subscriber}|{SubscriberDatabase}".ToUpperInvariant();
}

/// <summary>A server that couldn't be monitored, with the reason in plain language.</summary>
public sealed record MonitorProblem(Guid ServerId, string ServerName, string Message);

/// <summary>One destination of a Sync Engine group, as the Sync Agent reports it.</summary>
public sealed record SyncDestinationStatus(
    Guid GroupId,
    Guid MemberId,
    string GroupName,
    string Source,
    string Destination,
    HealthLevel Health,
    string StateText,
    string? Error)
{
    /// <summary>The Sync Agent on another server that runs the group; null for the agent on this computer.</summary>
    public string? AgentName { get; init; }

    /// <summary>That agent emails its own alerts, so the app doesn't email about this destination too.</summary>
    public bool EmailedByAgent { get; init; }
}

/// <summary>The Sync Agent itself, when sync groups are set up on this computer.</summary>
public sealed record SyncAgentHealth(HealthLevel Health, string Message);

/// <summary>A Sync Agent on another server, as its reports in the control database show it.</summary>
public sealed record RemoteAgentHealth(Guid AgentId, string Name, HealthLevel Health, string Message);

public sealed record ReplicationOverview(
    IReadOnlyList<PublicationStatus> Publications,
    IReadOnlyList<SubscriptionStatus> Subscriptions,
    IReadOnlyList<MonitorProblem> Problems,
    DateTimeOffset RetrievedAt)
{
    public static ReplicationOverview Empty { get; } = new([], [], [], DateTimeOffset.MinValue);

    /// <summary>The destinations of the Sync Agent's groups.</summary>
    public IReadOnlyList<SyncDestinationStatus> Syncs { get; init; } = [];

    /// <summary>The Sync Agent; null when it isn't installed on this computer.</summary>
    public SyncAgentHealth? SyncAgent { get; init; }

    /// <summary>The Sync Agents on other servers this app manages.</summary>
    public IReadOnlyList<RemoteAgentHealth> RemoteAgents { get; init; } = [];
}
