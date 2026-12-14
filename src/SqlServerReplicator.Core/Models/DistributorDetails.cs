namespace SqlServerReplicator.Core.Models;

/// <summary>A publisher a distributor serves (a row of <c>msdb.dbo.MSdistpublishers</c> on the distributor).</summary>
public sealed record DistributorPublisher(string Name, string DistributionDatabase, string? SnapshotFolder, bool IsActive);

/// <summary>What a distributor offers to the publishers that use it.</summary>
public sealed record DistributorDetails(
    string ServerName,
    IReadOnlyList<string> DistributionDatabases,
    IReadOnlyList<DistributorPublisher> Publishers)
{
    /// <summary>Publishers on other servers that use this distributor.</summary>
    public IEnumerable<DistributorPublisher> RemotePublishers =>
        Publishers.Where(p => !string.Equals(p.Name, ServerName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The snapshot folder the distributor uses for its own publications, or for the first publisher it serves.</summary>
    public string? DefaultSnapshotFolder =>
        (Publishers.FirstOrDefault(p => string.Equals(p.Name, ServerName, StringComparison.OrdinalIgnoreCase)) ?? Publishers.FirstOrDefault())?.SnapshotFolder;

    public DistributorPublisher? FindPublisher(string name) =>
        Publishers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}
