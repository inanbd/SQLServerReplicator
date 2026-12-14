namespace SqlServerReplicator.Core.Models;

public enum ReplicationType
{
    Transactional,
    Snapshot,
    Merge,
    PeerToPeer,
}

public enum SubscriptionKind
{
    /// <summary>The distributor runs the agent and pushes changes to the subscriber.</summary>
    Push,
    /// <summary>The subscriber runs the agent and pulls changes.</summary>
    Pull,
}

public static class ReplicationTypeText
{
    public static string DisplayName(this ReplicationType type) => type switch
    {
        ReplicationType.Transactional => "Transactional",
        ReplicationType.Snapshot => "Snapshot",
        ReplicationType.Merge => "Merge",
        ReplicationType.PeerToPeer => "Peer-to-peer",
        _ => type.ToString(),
    };

    public static string Summary(this ReplicationType type) => type switch
    {
        ReplicationType.Transactional =>
            "Copies every change to subscribers within seconds. Best for reporting copies and read scale-out. Tables need a primary key.",
        ReplicationType.Snapshot =>
            "Copies a full picture of the data on a schedule. Best for small tables or data that changes rarely.",
        ReplicationType.Merge =>
            "Two-way sync where subscribers can also change data, with conflict resolution. Best for branch offices and offline work.",
        ReplicationType.PeerToPeer =>
            "Every node accepts changes and sends them to all other nodes. Enterprise edition only.",
        _ => string.Empty,
    };

    /// <summary>Value of the <c>publication_type</c> argument used by monitoring procedures.</summary>
    public static int MonitorPublicationType(this ReplicationType type) => type switch
    {
        ReplicationType.Transactional or ReplicationType.PeerToPeer => 0,
        ReplicationType.Snapshot => 1,
        ReplicationType.Merge => 2,
        _ => 0,
    };

    public static ReplicationType FromMonitorPublicationType(int value) => value switch
    {
        1 => ReplicationType.Snapshot,
        2 => ReplicationType.Merge,
        _ => ReplicationType.Transactional,
    };

    /// <summary>Whether this version can create this type of replication.</summary>
    public static bool IsSetupSupported(this ReplicationType type) =>
        type is ReplicationType.Transactional or ReplicationType.Snapshot or ReplicationType.Merge;

    /// <summary>The agent that delivers data to a subscriber: "Merge Agent" or "Distribution Agent".</summary>
    public static string SubscriptionAgentName(this ReplicationType type) =>
        type == ReplicationType.Merge ? "Merge Agent" : "Distribution Agent";
}
