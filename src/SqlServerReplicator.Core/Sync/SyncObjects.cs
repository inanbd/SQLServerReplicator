namespace SqlServerReplicator.Core.Sync;

/// <summary>The kinds of database objects the Sync Engine can copy besides the tables' rows.</summary>
public enum SyncObjectKind
{
    Procedure,
    Function,
    View,
    Trigger,

    /// <summary>A user-defined alias type or table type.</summary>
    Type,
    Sequence,
    Synonym,
    Index,
    CheckConstraint,
    ForeignKey,

    /// <summary>A column default that draws from a sequence (the tables are created without them).</summary>
    Default,
}

/// <summary>A procedure, function, view, type, sequence or synonym, as a sync group names it.</summary>
public sealed record SyncObjectName(SyncObjectKind Kind, string Schema, string Name)
{
    public string QualifiedName => $"{Schema}.{Name}";

    public bool Matches(SyncObjectName other) =>
        Kind == other.Kind &&
        string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Kind.DisplayName()} {QualifiedName}";
}

/// <summary>
/// What a sync group copies to its destinations besides the rows: procedures, functions, views,
/// types, sequences and synonyms chosen by name, and the tables' indexes, check constraints, foreign
/// keys and triggers. The Sync Agent copies them after a destination's first copy and keeps them
/// up to date with the source.
/// </summary>
public sealed record SyncObjectOptions
{
    /// <summary>
    /// Takes every procedure, function, view, type, sequence and synonym of the source except
    /// <see cref="Excluded"/>, including ones created later. Otherwise only <see cref="Included"/>.
    /// </summary>
    public bool IncludeNew { get; init; }

    public IReadOnlyList<SyncObjectName> Included { get; init; } = [];

    public IReadOnlyList<SyncObjectName> Excluded { get; init; } = [];

    /// <summary>The tables' indexes other than the primary key, unique constraints included.</summary>
    public bool Indexes { get; init; }

    public bool CheckConstraints { get; init; }

    /// <summary>Foreign keys between tables of the group whose rows aren't filtered.</summary>
    public bool ForeignKeys { get; init; }

    /// <summary>
    /// Triggers on the synced tables. One-way copies get them switched off, because their effects
    /// arrive with the synced rows; two-way destinations get them on, skipping the Sync Engine's own changes.
    /// </summary>
    public bool Triggers { get; init; }

    /// <summary>The first Sync Agent version that copies objects; older agents sync only the rows.</summary>
    public const string MinimumAgentVersion = "0.5.0";

    /// <summary>The first Sync Agent version that knows a destination's own choice; older agents give it the group's.</summary>
    public const string MinimumDestinationAgentVersion = "0.7.0";

    /// <summary>Everything: every object, including new ones, and every part of the tables.</summary>
    public static SyncObjectOptions Everything { get; } = new()
    {
        IncludeNew = true,
        Indexes = true,
        CheckConstraints = true,
        ForeignKeys = true,
        Triggers = true,
    };

    public bool IsEmpty => !IncludeNew && Included.Count == 0 && !Indexes && !CheckConstraints && !ForeignKeys && !Triggers;

    public bool Takes(SyncObjectName name) => IncludeNew ? !Excluded.Any(name.Matches) : Included.Any(name.Matches);

    /// <summary>A stable text for noticing that the options changed.</summary>
    public string Key() =>
        $"{IncludeNew}|{Indexes}|{CheckConstraints}|{ForeignKeys}|{Triggers}|" +
        string.Join(",", Included.Select(n => $"{n.Kind}:{n.Schema}.{n.Name}".ToUpperInvariant()).Order(StringComparer.Ordinal)) + "|" +
        string.Join(",", Excluded.Select(n => $"{n.Kind}:{n.Schema}.{n.Name}".ToUpperInvariant()).Order(StringComparer.Ordinal));

    /// <summary>A short description, e.g. "12 objects, indexes, foreign keys and triggers".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (IncludeNew)
        {
            parts.Add(Excluded.Count == 0 ? "every procedure, function and view" : $"every procedure, function and view but {Excluded.Count}");
        }
        else if (Included.Count > 0)
        {
            parts.Add(Included.Count == 1 ? Included[0].ToString() : $"{Included.Count} procedures, functions, views and other objects");
        }

        if (Indexes)
        {
            parts.Add("indexes");
        }

        if (CheckConstraints)
        {
            parts.Add("check constraints");
        }

        if (ForeignKeys)
        {
            parts.Add("foreign keys");
        }

        if (Triggers)
        {
            parts.Add("triggers");
        }

        return parts.Count switch
        {
            0 => "no objects",
            1 => parts[0],
            _ => string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1],
        };
    }
}

public static class SyncObjectText
{
    public static string DisplayName(this SyncObjectKind kind) => kind switch
    {
        SyncObjectKind.Procedure => "procedure",
        SyncObjectKind.Function => "function",
        SyncObjectKind.View => "view",
        SyncObjectKind.Trigger => "trigger",
        SyncObjectKind.Type => "type",
        SyncObjectKind.Sequence => "sequence",
        SyncObjectKind.Synonym => "synonym",
        SyncObjectKind.Index => "index",
        SyncObjectKind.CheckConstraint => "check constraint",
        SyncObjectKind.ForeignKey => "foreign key",
        _ => "default",
    };

    /// <summary>The kinds a sync group chooses by name; the others come with the tables.</summary>
    public static bool IsChosenByName(this SyncObjectKind kind) =>
        kind is SyncObjectKind.Procedure or SyncObjectKind.Function or SyncObjectKind.View or
            SyncObjectKind.Type or SyncObjectKind.Sequence or SyncObjectKind.Synonym;
}

/// <summary>Where a destination's copied objects stand after the Sync Agent last checked them.</summary>
public sealed record SyncObjectStatus
{
    public DateTimeOffset CheckedUtc { get; init; }

    /// <summary>How many objects the destination should have from the source.</summary>
    public int Wanted { get; init; }

    /// <summary>Created or changed in the last check that found differences.</summary>
    public int Applied { get; init; }
    public int Dropped { get; init; }

    /// <summary>Objects that aren't copied, and why (encrypted, CLR, a column that isn't synced…).</summary>
    public IReadOnlyList<SyncObjectIssue> Skipped { get; init; } = [];

    /// <summary>Objects the destination should have but couldn't get, with SQL Server's reason.</summary>
    public IReadOnlyList<SyncObjectIssue> Failed { get; init; } = [];

    public bool HasProblems => Failed.Count > 0;

    /// <summary>e.g. "24 objects up to date" or "22 of 24 objects up to date; 2 couldn't be copied".</summary>
    public string Headline =>
        Failed.Count == 0
            ? $"{Count(Wanted, "object")} up to date{(Skipped.Count > 0 ? $"; {Count(Skipped.Count, "isn't", "aren't")} copied" : string.Empty)}"
            : $"{Math.Max(0, Wanted - Failed.Count)} of {Count(Wanted, "object")} up to date; {Failed.Count} couldn't be copied";

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
}
