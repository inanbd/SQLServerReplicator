namespace SqlServerReplicator.Core.Models;

/// <summary>A node that another node sends its changes to.</summary>
public sealed record PeerLink(string Server, string Database)
{
    public string DisplayName => $"{Server}.{Database}";
}

/// <summary>A peer-to-peer publication as one node sees it.</summary>
/// <param name="NodeId">The node's ID in the topology (SQL Server's originator ID).</param>
/// <param name="ContinueOnConflict">False when a conflict stops the Distribution Agent until someone steps in.</param>
/// <param name="LastWriterWins">True when the most recent change wins conflicts.</param>
/// <param name="Peers">The nodes this node sends its changes to.</param>
public sealed record PeerTopology(int NodeId, bool ContinueOnConflict, bool LastWriterWins, IReadOnlyList<PeerLink> Peers)
{
    /// <summary>The highest node ID the topology has ever used; new nodes get higher ones.</summary>
    public int HighestNodeIdUsed { get; init; }

    public string ConflictText =>
        LastWriterWins ? "The most recent change wins"
        : ContinueOnConflict ? "The change from the node with the highest node ID wins"
        : "Syncing stops until someone resolves the conflict";
}
