namespace SqlServerReplicator.App.ViewModels;

/// <summary>A publication as shown in lists, with ready-to-display text.</summary>
public sealed class PublicationRow(PublicationStatus status)
{
    public PublicationStatus Status { get; } = status;
    public string Name => Status.Publication;
    public string Location => $"{Status.Publisher} · {Status.PublisherDatabase}";
    public string TypeText => Status.Type.DisplayName();
    public HealthLevel Health => Status.Health;
    public string StateText => Status.StateText;
    public string? WarningText => MonitorText.DescribeWarnings(Status.WarningFlags);
    public int? Latency => Status.WorstLatencySeconds;
    public DateTimeOffset? LastSync => Status.LastSync;
    public int SubscriptionCount => Status.SubscriptionCount;
    public string SubscriptionText => Status.SubscriptionCount == 1 ? "1 subscriber" : $"{Status.SubscriptionCount} subscribers";
    /// <summary>Has a Log Reader Agent (transactional and peer-to-peer publications).</summary>
    public bool IsTransactional => Status.Type is ReplicationType.Transactional or ReplicationType.PeerToPeer;

    /// <summary>Tables and filters can be changed by the app for snapshot and transactional publications.</summary>
    public bool CanChangeTables => Status.Type is ReplicationType.Transactional or ReplicationType.Snapshot;

    public bool IsMerge => Status.Type == ReplicationType.Merge;
    public bool IsPeerToPeer => Status.Type == ReplicationType.PeerToPeer;

    /// <summary>Peer-to-peer nodes are added with the peer-to-peer wizard and start without snapshots.</summary>
    public bool CanAddSubscribers => !IsPeerToPeer;
    public bool CanCreateSnapshot => !IsPeerToPeer;
    public string DeleteText => IsPeerToPeer ? "Remove this node from the topology…" : "Delete publication…";
    public string? SnapshotMessage => Format(Status.SnapshotAgentMessage);
    public string? LogReaderMessage => Format(Status.LogReaderAgentMessage);

    public string? ErrorText =>
        Status.LogReaderAgentMessage?.ErrorText ?? Status.SnapshotAgentMessage?.ErrorText ??
        (Status.LogReaderAgentMessage?.RunStatus == AgentRunState.Failed ? Status.LogReaderAgentMessage.Comments : null) ??
        (Status.SnapshotAgentMessage?.RunStatus == AgentRunState.Failed ? Status.SnapshotAgentMessage.Comments : null);

    internal static string? Format(AgentMessage? message) =>
        message is null ? null : $"{message.Comments}{(message.Time is { } t ? $"  ({t.LocalDateTime:g})" : string.Empty)}";
}

/// <summary>A subscription as shown in lists, with ready-to-display text.</summary>
public sealed class SubscriptionRow(SubscriptionStatus status)
{
    public SubscriptionStatus Status { get; } = status;
    public string Name => $"{Status.Subscriber} · {Status.SubscriberDatabase}";
    public string Source => $"{Status.Publication} — {Status.Publisher} · {Status.PublisherDatabase}";
    public string TypeText => $"{Status.Type.DisplayName()}, {(Status.Kind == SubscriptionKind.Push ? "push" : "pull")}";

    /// <summary>Links between peer-to-peer nodes are managed from the publication (remove the node instead).</summary>
    public bool IsPeerToPeer => Status.Type == ReplicationType.PeerToPeer;
    public bool CanReinitialize => !IsPeerToPeer;
    public bool CanRemove => !IsPeerToPeer;
    public HealthLevel Health => Status.Health;
    public string StateText => Status.StateText;

    /// <summary>The state with the agent it is about, unless the text already names another one.</summary>
    public string AgentStateText => Status is { LogReaderStopped: true, AgentStopped: false } ? StateText : $"{StateText} ({Status.Type.SubscriptionAgentName()})";
    public string? WarningText => MonitorText.DescribeWarnings(Status.WarningFlags);
    public int? Latency => Status.LatencySeconds;
    public DateTimeOffset? LastSync => Status.LastSync;
    public string? LastMessage => PublicationRow.Format(Status.LastMessage);

    public string? ErrorText =>
        Status.LastMessage?.ErrorText ?? (Status.LastMessage?.RunStatus is AgentRunState.Failed or AgentRunState.Retrying ? Status.LastMessage.Comments : null);

    /// <summary>What a screen reader says for the row in a list.</summary>
    public override string ToString() => $"{Name}, from {Source}, {Health.Describe()}";
}
