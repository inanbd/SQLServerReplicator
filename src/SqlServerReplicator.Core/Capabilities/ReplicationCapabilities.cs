using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Capabilities;

/// <summary>
/// Which replication roles each SQL Server edition supports. Based on Microsoft's
/// "Replication features supported by editions" documentation.
/// </summary>
public static class ReplicationCapabilities
{
    public const int MinimumSupportedMajorVersion = 13; // SQL Server 2016

    private const string SyncEngineNote = " Use the Sync Engine for this server instead: it needs neither a distributor nor SQL Server Agent.";

    public static Capability CanDistribute(ServerInfo server) => server.EngineEdition switch
    {
        EngineEdition.Standard or EngineEdition.Enterprise or EngineEdition.AzureManagedInstance => Capability.Yes,
        _ => Capability.No($"{ProductNames.ForEdition(server.EngineEdition)} can't act as a distributor."),
    };

    /// <summary>
    /// Whether SQL Server Agent on the server can email replication alerts. Editions without Agent
    /// can't, and Agent on Linux doesn't raise alerts; the app's own notifications still cover those.
    /// </summary>
    public static Capability CanEmailAlerts(ServerInfo server)
    {
        if (server.EngineEdition is EngineEdition.Express or EngineEdition.AzureSqlDatabase || server.AgentState == AgentServiceState.NotAvailable)
        {
            return Capability.No($"{ProductNames.ForEdition(server.EngineEdition)} has no SQL Server Agent to send alerts. This app's own notifications and emails still cover it.");
        }

        return string.Equals(server.HostPlatform, "Linux", StringComparison.OrdinalIgnoreCase)
            ? Capability.No("SQL Server Agent on Linux doesn't raise alerts. This app's own notifications and emails still cover this server.")
            : Capability.Yes;
    }

    public static Capability CanPublish(ServerInfo server, ReplicationType type)
    {
        var edition = ProductNames.ForEdition(server.EngineEdition);
        switch (server.EngineEdition)
        {
            case EngineEdition.Express:
            case EngineEdition.AzureSqlDatabase:
                return Capability.No($"{edition} can't publish with SQL Server replication; it can only receive data.{SyncEngineNote}", syncEngine: true);

            case EngineEdition.Standard:
                return type == ReplicationType.PeerToPeer
                    ? Capability.No("Peer-to-peer replication requires Enterprise edition on every node.")
                    : Capability.Yes;

            case EngineEdition.Enterprise:
                return Capability.Yes;

            case EngineEdition.AzureManagedInstance:
                return type is ReplicationType.Transactional or ReplicationType.Snapshot
                    ? Capability.Yes
                    : Capability.No($"Azure SQL Managed Instance supports only transactional and snapshot replication.");

            default:
                return Capability.No($"{edition} doesn't support publishing.");
        }
    }

    public static Capability CanSubscribe(ServerInfo server, ReplicationType type, SubscriptionKind kind)
    {
        var edition = ProductNames.ForEdition(server.EngineEdition);
        switch (server.EngineEdition)
        {
            case EngineEdition.AzureSqlDatabase:
                if (type is not (ReplicationType.Transactional or ReplicationType.Snapshot))
                {
                    return Capability.No("Azure SQL Database can only subscribe to transactional and snapshot publications.", syncEngine: true);
                }

                return kind == SubscriptionKind.Push
                    ? Capability.Yes
                    : Capability.No("Azure SQL Database supports push subscriptions only.");

            case EngineEdition.Express:
                if (type == ReplicationType.PeerToPeer)
                {
                    return Capability.No("Express edition can't take part in peer-to-peer replication.");
                }

                return kind == SubscriptionKind.Push
                    ? Capability.Yes
                    : Capability.No("Express edition has no SQL Server Agent, so it supports push subscriptions only.");

            case EngineEdition.AzureManagedInstance:
                return type is ReplicationType.Transactional or ReplicationType.Snapshot
                    ? Capability.Yes
                    : Capability.No("Azure SQL Managed Instance supports only transactional and snapshot replication.");

            case EngineEdition.Standard:
                return type == ReplicationType.PeerToPeer
                    ? Capability.No("Peer-to-peer replication requires Enterprise edition on every node.")
                    : Capability.Yes;

            case EngineEdition.Enterprise:
                return Capability.Yes;

            default:
                return Capability.No($"{edition} can't be a subscriber.");
        }
    }
}
