namespace SqlServerReplicator.App.ViewModels;

/// <summary>A publication as shown in lists, with ready-to-display text.</summary>
public sealed class PublicationRow(PublicationStatus status)
{
    public PublicationStatus Status { get; } = status;
    public string Name => Status.Publication;
    public string Location => $"{Status.Publisher} · {Status.PublisherDatabase}";
    public string TypeText => Status.Type.DisplayName();
    public HealthLevel Health => Status.Health;
    public string StateText => Status.Status.Describe();
    public string? WarningText => MonitorText.DescribeWarnings(Status.WarningFlags);
    public int? Latency => Status.WorstLatencySeconds;
    public DateTime? LastSync => Status.LastSync;
    public int SubscriptionCount => Status.SubscriptionCount;
    public string SubscriptionText => Status.SubscriptionCount == 1 ? "1 subscriber" : $"{Status.SubscriptionCount} subscribers";
    public bool IsTransactional => Status.Type == ReplicationType.Transactional;

    /// <summary>Tables and filters can be changed by the app for snapshot and transactional publications.</summary>
    public bool CanChangeTables => Status.Type is ReplicationType.Transactional or ReplicationType.Snapshot;

    public bool IsMerge => Status.Type == ReplicationType.Merge;
    public string? SnapshotMessage => Format(Status.SnapshotAgentMessage);
    public string? LogReaderMessage => Format(Status.LogReaderAgentMessage);

    public string? ErrorText =>
        Status.LogReaderAgentMessage?.ErrorText ?? Status.SnapshotAgentMessage?.ErrorText ??
        (Status.LogReaderAgentMessage?.RunStatus == AgentRunState.Failed ? Status.LogReaderAgentMessage.Comments : null) ??
        (Status.SnapshotAgentMessage?.RunStatus == AgentRunState.Failed ? Status.SnapshotAgentMessage.Comments : null);

    internal static string? Format(AgentMessage? message) =>
        message is null ? null : $"{message.Comments}{(message.Time is { } t ? $"  ({t:g})" : string.Empty)}";
}

/// <summary>A subscription as shown in lists, with ready-to-display text.</summary>
public sealed class SubscriptionRow(SubscriptionStatus status)
{
    public SubscriptionStatus Status { get; } = status;
    public string Name => $"{Status.Subscriber} · {Status.SubscriberDatabase}";
    public string Source => $"{Status.Publication} — {Status.Publisher} · {Status.PublisherDatabase}";
    public string TypeText => $"{Status.Type.DisplayName()}, {(Status.Kind == SubscriptionKind.Push ? "push" : "pull")}";
    public string AgentText => Status.Type.SubscriptionAgentName();
    public HealthLevel Health => Status.Health;
    public string StateText => Status.Status.Describe();
    public string? WarningText => MonitorText.DescribeWarnings(Status.WarningFlags);
    public int? Latency => Status.LatencySeconds;
    public DateTime? LastSync => Status.LastSync;
    public string? LastMessage => PublicationRow.Format(Status.LastMessage);

    public string? ErrorText =>
        Status.LastMessage?.ErrorText ?? (Status.LastMessage?.RunStatus is AgentRunState.Failed or AgentRunState.Retrying ? Status.LastMessage.Comments : null);
}
