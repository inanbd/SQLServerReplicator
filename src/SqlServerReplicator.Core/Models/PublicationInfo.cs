namespace SqlServerReplicator.Core.Models;

/// <summary>An existing publication read from a publication database (<c>syspublications</c>).</summary>
public sealed record PublicationInfo(
    string PublisherDatabase,
    string Name,
    string? Description,
    ReplicationType Type,
    bool ImmediateSync,
    bool AllowPush,
    bool AllowPull,
    int ArticleCount);

/// <summary>What already exists in a database regarding publishing.</summary>
public sealed record PublishingState(bool LogReaderAgentExists, IReadOnlyList<PublicationInfo> Publications)
{
    public static PublishingState Empty { get; } = new(false, []);

    public bool HasPublication(string name) =>
        Publications.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}
