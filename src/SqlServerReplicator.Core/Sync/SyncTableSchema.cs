using System.Globalization;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>A column as the Sync Engine needs it: enough to recreate it and to copy its values.</summary>
public sealed record SyncColumn
{
    public required string Name { get; init; }

    /// <summary><c>sys.columns.column_id</c>. It stays the same when the column is renamed.</summary>
    public int ColumnId { get; init; }

    /// <summary>The system type (alias types are resolved to their base type), e.g. <c>nvarchar</c> or <c>geography</c>.</summary>
    public required string TypeName { get; init; }

    /// <summary><c>sys.columns.max_length</c>: bytes, -1 for (max).</summary>
    public short MaxLength { get; init; }
    public byte Precision { get; init; }
    public byte Scale { get; init; }
    public bool IsNullable { get; init; } = true;
    public string? Collation { get; init; }
    public bool IsIdentity { get; init; }
    public decimal IdentitySeed { get; init; } = 1;
    public decimal IdentityIncrement { get; init; } = 1;
    public bool IsComputed { get; init; }
    public string? ComputedDefinition { get; init; }
    public bool IsPersisted { get; init; }
    public bool IsSparse { get; init; }

    /// <summary>The XML column set of a table with sparse columns; it's computed from them and never copied.</summary>
    public bool IsColumnSet { get; init; }
    public bool IsRowGuidColumn { get; init; }

    /// <summary>A CLR type: SQL Server's own <c>geography</c>, <c>geometry</c> and <c>hierarchyid</c>, or a user CLR type.</summary>
    public bool IsClrType { get; init; }
    public string? DefaultDefinition { get; init; }

    /// <summary>Position in the primary key, from 1; 0 when the column isn't part of it.</summary>
    public int KeyOrdinal { get; init; }
    public bool KeyDescending { get; init; }

    public bool IsKey => KeyOrdinal > 0;
    public bool IsRowVersion => TypeName is "timestamp" or "rowversion";

    /// <summary>Whether the engine copies the column's values. Computed, rowversion and column-set columns get their own values.</summary>
    public bool IsCopied => !IsComputed && !IsRowVersion && !IsColumnSet;

    /// <summary>SQL Server's own CLR types, which travel as their binary form.</summary>
    public bool IsSystemClrType => IsClrType && TypeName is "geography" or "geometry" or "hierarchyid";

    /// <summary>The type as written in a column definition, e.g. <c>nvarchar(50)</c> or <c>decimal(10,2)</c>.</summary>
    public string TypeDeclaration => TypeName switch
    {
        "nvarchar" or "nchar" => $"{TypeName}({(MaxLength < 0 ? "max" : (MaxLength / 2).ToString(CultureInfo.InvariantCulture))})",
        "varchar" or "char" or "varbinary" or "binary" => $"{TypeName}({(MaxLength < 0 ? "max" : MaxLength.ToString(CultureInfo.InvariantCulture))})",
        "decimal" or "numeric" => $"{TypeName}({Precision},{Scale})",
        "datetime2" or "time" or "datetimeoffset" => $"{TypeName}({Scale})",
        "float" => $"float({Precision})",
        "timestamp" => "rowversion",
        _ when IsClrType && !IsSystemClrType => TSql.QuoteName(TypeName),
        _ => TypeName,
    };

    /// <summary>The type used to carry the value between servers: CLR types travel as varbinary(max).</summary>
    public string TransferTypeDeclaration => IsClrType ? "varbinary(max)" : TypeDeclaration;

    /// <summary>The collation clause for character columns, or an empty string.</summary>
    public string CollateClause => string.IsNullOrEmpty(Collation) ? string.Empty : $" COLLATE {Collation}";

    /// <summary>The largest value an identity column of this type can take, or null when ranges can't be given out.</summary>
    public decimal? IdentityMaximum => TypeName switch
    {
        "int" => int.MaxValue,
        "bigint" => long.MaxValue,
        _ => null,
    };
}

/// <summary>A table's columns and primary key, read from the source.</summary>
public sealed record SyncTableSchema
{
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>The table's object id; a new one means the table was dropped and created again.</summary>
    public int ObjectId { get; init; }
    public required IReadOnlyList<SyncColumn> Columns { get; init; }
    public bool KeyIsClustered { get; init; } = true;
    public bool IsMemoryOptimized { get; init; }
    public bool IsTemporal { get; init; }

    public string QualifiedName => $"{TSql.QuoteName(Schema)}.{TSql.QuoteName(Name)}";
    public string DisplayName => $"{Schema}.{Name}";

    public IReadOnlyList<SyncColumn> KeyColumns => Columns.Where(c => c.IsKey).OrderBy(c => c.KeyOrdinal).ToList();
    public SyncColumn? IdentityColumn => Columns.FirstOrDefault(c => c.IsIdentity);

    public SyncColumn? Find(string column) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase));

    public bool Is(string schema, string name) =>
        string.Equals(Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The columns a selection copies: every copied column, or the chosen ones plus the primary key.
    /// </summary>
    public IReadOnlyList<SyncColumn> CopiedColumns(ArticleSelection selection) =>
        Columns.Where(c => c.IsCopied && (selection.Columns is null || c.IsKey ||
                                          selection.Columns.Contains(c.Name, StringComparer.OrdinalIgnoreCase)))
            .ToList();

    /// <summary>Why the Sync Engine can't sync this table, or null when it can.</summary>
    public string? Problem(SyncDirection direction)
    {
        if (KeyColumns.Count == 0)
        {
            return "The Sync Engine needs a primary key to recognize rows. Add one to this table.";
        }

        if (IsMemoryOptimized)
        {
            return "Change Tracking doesn't support memory-optimized tables.";
        }

        if (IsTemporal)
        {
            return "System-versioned (temporal) tables can't be synced yet.";
        }

        if (Columns.FirstOrDefault(c => c.IsClrType && !c.IsSystemClrType) is { } clr)
        {
            return $"Column {clr.Name} has the CLR type {clr.TypeName}, which the Sync Engine can't copy.";
        }

        if (direction == SyncDirection.TwoWay && IdentityColumn is { } identity)
        {
            if (identity.IdentityMaximum is null)
            {
                return $"In two-way sync every database gets its own range of identity values, which needs an int or bigint identity column. {identity.Name} is {identity.TypeDeclaration}.";
            }

            if (identity.IdentityIncrement <= 0)
            {
                return $"In two-way sync identity values must count upwards; {identity.Name} has an increment of {identity.IdentityIncrement.ToString(CultureInfo.InvariantCulture)}.";
            }
        }

        return null;
    }
}

/// <summary>
/// Identity ranges for two-way sync. Rows inserted at different databases must not get the same
/// identity value, so each destination counts in its own block at the top of the type's range,
/// counted down from the maximum: destination 1 gets the highest block, destination 2 the one
/// below it, and so on. The source keeps counting up from where it is.
/// </summary>
public static class IdentityRanges
{
    /// <summary>Values per destination for int identity columns.</summary>
    public const long IntBlock = 100_000_000;

    /// <summary>Values per destination for bigint identity columns.</summary>
    public const long BigIntBlock = 1_000_000_000_000_000;

    public static long BlockSize(SyncColumn identity) => identity.TypeName == "bigint" ? BigIntBlock : IntBlock;

    /// <summary>The value a destination's identity is reseeded to; its next row gets the value after it.</summary>
    public static decimal ReseedValue(SyncColumn identity, int memberIndex)
    {
        var maximum = identity.IdentityMaximum ?? throw new InvalidOperationException($"{identity.Name} can't have identity ranges.");
        return maximum - memberIndex * (decimal)BlockSize(identity);
    }

    /// <summary>The last value of a destination's own range.</summary>
    public static decimal HighestValue(SyncColumn identity, int memberIndex) => ReseedValue(identity, memberIndex) + BlockSize(identity);

    /// <summary>Whether a value (or an identity counter) is in a destination's own range; the value the range is reseeded to counts too.</summary>
    public static bool IsInRange(SyncColumn identity, int memberIndex, decimal value) =>
        value >= ReseedValue(identity, memberIndex) && value <= HighestValue(identity, memberIndex);

    /// <summary>The largest member number the type has room for, keeping at least one block for the source.</summary>
    public static int MaxMembers(SyncColumn identity) =>
        (int)Math.Min(1000, decimal.Floor((identity.IdentityMaximum ?? 0) / BlockSize(identity)) - 1);
}
