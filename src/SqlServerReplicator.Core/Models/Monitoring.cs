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

/// <summary>A status pill with words of its own, e.g. "2 errors". A plain <see cref="HealthLevel"/> says its usual word.</summary>
public sealed record HealthBadge(HealthLevel Level, string Text)
{
    public override string ToString() => Text;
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
        AgentRunState.Succeeded => "Not running (last run succeeded)",
        AgentRunState.InProgress => "Running",
        AgentRunState.Idle => "Running (no new changes)",
        AgentRunState.Retrying => "Retrying after an error",
        AgentRunState.Failed => "Failed",
        _ => "Not started yet",
    };

    /// <param name="stopped">
    /// An agent that should run all the time doesn't. Between two scheduled runs that is normal, but nothing starts a
    /// continuous agent again by itself. Someone usually stopped it on purpose, so it counts as paused: not as a
    /// problem to send alerts about, and not as healthy either, because no changes arrive.
    /// </param>
    public static HealthLevel ToHealth(AgentRunState state, int warningFlags, bool stopped = false) => state switch
    {
        AgentRunState.Failed => HealthLevel.Error,
        AgentRunState.Retrying => HealthLevel.Warning,
        _ when warningFlags != 0 => HealthLevel.Warning,
        AgentRunState.Unknown => HealthLevel.Unknown,
        _ when stopped => HealthLevel.Paused,
        _ => HealthLevel.Healthy,
    };

    private const string LogReaderStopped = "No new changes: the Log Reader Agent is stopped";

    /// <summary>What the agents are doing, in a few words.</summary>
    internal static string DescribeState(AgentRunState state, bool agentStopped, bool logReaderStopped) => state switch
    {
        AgentRunState.Failed or AgentRunState.Retrying or AgentRunState.Unknown => state.Describe(),
        _ when agentStopped => logReaderStopped ? "Stopped, and so is the Log Reader Agent" : "Stopped",
        _ when logReaderStopped => LogReaderStopped,
        _ => state.Describe(),
    };

    /// <summary>
    /// Turns the monitor's warning bit mask into readable text. The bits are the ones SQL Server uses
    /// (warningbitstatus in msdb.dbo.MSreplmonthresholdmetrics), which aren't those on the documentation page of
    /// sp_replmonitorhelpsubscription: there everything from the merge expiration on is one bit lower. Every
    /// one of 16 (run time, fast connection), 32 (run time, slow connection), 64 (speed, fast connection) and
    /// 128 (speed, slow connection) means slower than the threshold; "fast" is the network, not the merge.
    /// </summary>
    public static string? DescribeWarnings(int flags)
    {
        if (flags == 0)
        {
            return null;
        }

        var parts = new List<string>();
        if ((flags & 1) != 0) parts.Add("subscription is close to expiring");
        if ((flags & 2) != 0) parts.Add("latency is above the threshold");
        if ((flags & (4 | 8)) != 0) parts.Add("merge subscription is close to expiring");
        if ((flags & (16 | 32 | 64 | 128)) != 0) parts.Add("merge is slower than its threshold");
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
public sealed record AgentMessage(string AgentName, AgentRunState RunStatus, DateTimeOffset? Time, string? Comments, string? ErrorText);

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
    public DateTimeOffset? LastSync { get; init; }
    public string? SnapshotAgentName { get; init; }
    public string? LogReaderAgentName { get; init; }
    public AgentMessage? SnapshotAgentMessage { get; init; }
    public AgentMessage? LogReaderAgentMessage { get; init; }

    /// <summary>The Log Reader Agent is set to run continuously, but isn't running: new changes don't leave the publisher.</summary>
    public bool LogReaderStopped { get; init; }

    /// <summary>The agents of all its subscriptions are set to run continuously, but none of them is running.</summary>
    public bool AgentsStopped { get; init; }

    public string StateText => AgentsStopped && Status is not (AgentRunState.Failed or AgentRunState.Retrying or AgentRunState.Unknown)
        ? LogReaderStopped ? "Its subscriptions and the Log Reader Agent are stopped" : "Its subscriptions are stopped"
        : MonitorText.DescribeState(Status, agentStopped: false, LogReaderStopped);

    public HealthLevel Health
    {
        get
        {
            var health = MonitorText.ToHealth(Status, WarningFlags, AgentsStopped || LogReaderStopped);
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
    public DateTimeOffset? LastSync { get; init; }
    public string? AgentName { get; init; }
    public AgentMessage? LastMessage { get; init; }

    /// <summary>Its agent is set to run continuously, but isn't running. Unknown for pull subscriptions, whose jobs are at the subscriber.</summary>
    public bool AgentStopped { get; init; }

    /// <summary>The publication's Log Reader Agent is set to run continuously, but isn't running.</summary>
    public bool LogReaderStopped { get; init; }

    public string StateText => MonitorText.DescribeState(Status, AgentStopped, LogReaderStopped);

    public HealthLevel Health => MonitorText.ToHealth(Status, WarningFlags, AgentStopped || LogReaderStopped);

    /// <summary>The <see cref="PublicationStatus.Key"/> of its publication.</summary>
    public string PublicationKey => $"{Publisher}|{PublisherDatabase}|{Publication}".ToUpperInvariant();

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

/// <summary>One database's backups, as the Sync Agent on this computer reports them.</summary>
public sealed record DatabaseBackupStatus(
    Guid PlanId,
    Guid TargetId,
    string PlanName,
    string ServerName,
    string Database,
    HealthLevel Health,
    string StateText,
    string? Message)
{
    /// <summary>"Orders on SQL1".</summary>
    public string Name => $"{Database} on {ServerName}";
}

/// <summary>The Sync Agent itself, when sync groups or backups are set up on this computer.</summary>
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

    /// <summary>The databases the Sync Agent on this computer backs up.</summary>
    public IReadOnlyList<DatabaseBackupStatus> Backups { get; init; } = [];

    /// <summary>The Sync Agent; null when it isn't installed on this computer.</summary>
    public SyncAgentHealth? SyncAgent { get; init; }

    /// <summary>The Sync Agents on other servers this app manages.</summary>
    public IReadOnlyList<RemoteAgentHealth> RemoteAgents { get; init; } = [];

    /// <summary>Everything together, for the top of the dashboard.</summary>
    public OverviewSummary Summarize()
    {
        var items = Publications.Select(p => p.Health)
            .Concat(Subscriptions.Select(s => s.Health))
            .Concat(Syncs.Select(s => s.Health))
            .Concat(Backups.Select(b => b.Health))
            .ToList();
        var agents = RemoteAgents.Select(a => a.Health).Append(SyncAgent?.Health ?? HealthLevel.Unknown).ToList();
        int Count(HealthLevel level) => items.Count(h => h == level);
        var healthy = Count(HealthLevel.Healthy);
        var paused = Count(HealthLevel.Paused);
        var warnings = Count(HealthLevel.Warning) + agents.Count(h => h == HealthLevel.Warning);
        var errors = Count(HealthLevel.Error) + Problems.Count + agents.Count(h => h == HealthLevel.Error);

        var (level, headline) = (errors, warnings, paused, items.Count) switch
        {
            ( > 0, _, _, _) => (HealthLevel.Error, errors == 1 ? "1 problem needs your attention" : $"{errors} problems need your attention"),
            (_, > 0, _, _) => (HealthLevel.Warning, warnings == 1 ? "Running, with 1 warning" : $"Running, with {warnings} warnings"),
            (_, _, > 0, _) => (HealthLevel.Paused, healthy == 0 ? "Everything is paused" : $"Running, with {paused} paused"),
            (_, _, _, > 0) => (HealthLevel.Healthy, "Everything is running smoothly"),
            _ => (HealthLevel.Unknown, "No replication yet"),
        };
        return new OverviewSummary(level, headline, healthy, warnings, errors, paused);
    }
}

/// <summary>The state of all replication and synchronization in one badge and one sentence.</summary>
public sealed record OverviewSummary(HealthLevel Health, string Headline, int Healthy, int Warnings, int Errors, int Paused);
