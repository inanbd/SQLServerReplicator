namespace SqlServerReplicator.Core.Models;

/// <summary>A user table that could become a replication article.</summary>
public sealed record TableInfo(
    string Schema,
    string Name,
    bool HasPrimaryKey,
    long RowCount,
    bool IsPublished,
    bool IsMemoryOptimized,
    bool IsTemporal,
    bool IsTemporalHistory,
    bool IsFileTable,
    bool HasIdentity)
{
    public string QualifiedName => $"{Schema}.{Name}";
}

/// <summary>A table the user chose to replicate, with optional destination names.</summary>
public sealed record ArticleSelection(string Schema, string Table, string? DestinationSchema = null, string? DestinationTable = null)
{
    public string ArticleName => Table;
    public string EffectiveDestinationSchema => string.IsNullOrWhiteSpace(DestinationSchema) ? Schema : DestinationSchema!;
    public string EffectiveDestinationTable => string.IsNullOrWhiteSpace(DestinationTable) ? Table : DestinationTable!;

    public static ArticleSelection From(TableInfo table) => new(table.Schema, table.Name);
}
