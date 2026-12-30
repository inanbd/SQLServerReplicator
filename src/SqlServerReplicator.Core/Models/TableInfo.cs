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
    bool HasIdentity,
    bool HasRowGuidColumn = false,
    int ColumnCount = 0)
{
    public string QualifiedName => $"{Schema}.{Name}";
}

/// <summary>A table the user chose to replicate, with optional destination names and filters.</summary>
public sealed record ArticleSelection(string Schema, string Table, string? DestinationSchema = null, string? DestinationTable = null)
{
    /// <summary>Row filter: a WHERE clause without the word WHERE, e.g. <c>[Region] = N'EU'</c>. Null replicates every row.</summary>
    public string? RowFilter { get; init; }

    /// <summary>Columns to replicate. Null replicates every column.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>The table has an identity column (merge replication then hands out identity ranges).</summary>
    public bool HasIdentity { get; init; }

    public string ArticleName => Table;
    public string QualifiedName => $"{Schema}.{Table}";
    public string EffectiveDestinationSchema => string.IsNullOrWhiteSpace(DestinationSchema) ? Schema : DestinationSchema!;
    public string EffectiveDestinationTable => string.IsNullOrWhiteSpace(DestinationTable) ? Table : DestinationTable!;
    public bool HasRowFilter => !string.IsNullOrWhiteSpace(RowFilter);
    public bool HasColumnFilter => Columns is not null;
    public bool IsFiltered => HasRowFilter || HasColumnFilter;

    /// <summary>Whether both refer to the same source table (names compare case-insensitively, like SQL Server's default collation).</summary>
    public bool IsSameTable(string schema, string table) =>
        string.Equals(Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(Table, table, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the filters are the same (whitespace around the row filter and column order don't matter).</summary>
    public bool HasSameFilters(ArticleSelection other) =>
        string.Equals(RowFilter?.Trim() ?? string.Empty, other.RowFilter?.Trim() ?? string.Empty, StringComparison.Ordinal) &&
        (Columns is null) == (other.Columns is null) &&
        (Columns is null || Columns.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Columns!));

    /// <summary>Short description of the filters for summaries, e.g. "rows where [Amount] > 10 · 3 columns".</summary>
    public string? DescribeFilters()
    {
        var parts = new List<string>();
        if (HasRowFilter)
        {
            parts.Add($"rows where {RowFilter!.Trim()}");
        }

        if (HasColumnFilter)
        {
            parts.Add(Columns!.Count == 1 ? "1 column" : $"{Columns.Count} columns");
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    public static ArticleSelection From(TableInfo table) => new(table.Schema, table.Name) { HasIdentity = table.HasIdentity };
}

/// <summary>A column of a table, with the facts needed to decide whether it can be left out of a filter.</summary>
public sealed record ColumnInfo(
    string Name,
    string TypeName,
    bool IsNullable,
    bool IsPrimaryKey,
    bool IsIdentity,
    bool IsComputed,
    bool HasDefault)
{
    /// <summary>Columns that must always be replicated: the primary key identifies rows at the subscriber.</summary>
    public bool IsRequired => IsPrimaryKey;

    /// <summary>
    /// Columns a column filter must keep. Always the primary key; for merge replication also NOT NULL
    /// columns without a default, because rows inserted at a subscriber without them could not be
    /// inserted at the publisher; for the others a rowversion, which SQL Server puts into every article.
    /// </summary>
    public bool IsRequiredFor(ReplicationType type) =>
        IsPrimaryKey || (type == ReplicationType.Merge ? IsNeededForInserts : IsRowVersion);

    public bool IsRowVersion => TypeName is "timestamp" or "rowversion";

    private bool IsNeededForInserts => !IsNullable && !HasDefault && !IsIdentity && !IsComputed && !IsRowVersion;
}

/// <summary>An article (table) that is already part of a snapshot or transactional publication.</summary>
public sealed record ArticleInfo(
    string Name,
    string SourceSchema,
    string SourceTable,
    string DestinationSchema,
    string DestinationTable,
    string? RowFilter,
    IReadOnlyList<string>? Columns,
    int SubscriptionCount,
    bool IsTable = true)
{
    public string QualifiedName => $"{SourceSchema}.{SourceTable}";

    public ArticleSelection ToSelection() =>
        new(SourceSchema, SourceTable, DestinationSchema, DestinationTable) { RowFilter = RowFilter, Columns = Columns };
}
