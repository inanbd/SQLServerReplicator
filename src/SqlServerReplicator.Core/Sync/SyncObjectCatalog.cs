using System.Globalization;
using System.Text;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>A procedure, function, view or trigger, with its T-SQL.</summary>
public sealed record SyncModule
{
    public required SyncObjectKind Kind { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary><c>sys.objects.type</c>: P, FN, IF, TF, V, TR, or a CLR type (PC, FS, FT, TA).</summary>
    public required string TypeCode { get; init; }

    /// <summary>The T-SQL, or null when it's encrypted or the sign-in may not see it.</summary>
    public string? Definition { get; init; }
    public bool IsEncrypted { get; init; }
    public bool UsesAnsiNulls { get; init; } = true;
    public bool UsesQuotedIdentifier { get; init; } = true;
    public bool IsSchemaBound { get; init; }
    public bool IsNativelyCompiled { get; init; }

    /// <summary>For triggers: the table (or view) it's on.</summary>
    public string? ParentSchema { get; init; }
    public string? ParentName { get; init; }
    public bool ParentIsView { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsInsteadOf { get; init; }

    public bool IsClr => TypeCode is "PC" or "FS" or "FT" or "TA" or "AF";

    public SyncObjectName ObjectName => new(Kind, Schema, Name);

    /// <summary>Why it can't be copied, or null when it can.</summary>
    public string? Problem =>
        IsClr ? "It's a CLR object; its assembly isn't copied."
        : IsEncrypted ? "It's encrypted, so its T-SQL can't be read."
        : Definition is null ? "The source's sign-in may not see its T-SQL (it needs the VIEW DEFINITION permission)."
        : IsNativelyCompiled ? "It's natively compiled for memory-optimized tables, which the Sync Engine can't sync."
        : null;
}

/// <summary>A user-defined alias type (e.g. CREATE TYPE Phone FROM varchar(20)) or table type.</summary>
public sealed record SyncUserType
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public bool IsTableType { get; init; }

    /// <summary>For an alias type: the type it's made from, e.g. <c>varchar(20)</c>.</summary>
    public string? BaseType { get; init; }
    public bool IsNullable { get; init; } = true;

    /// <summary>For a table type: its columns, in order.</summary>
    public IReadOnlyList<SyncColumn> Columns { get; init; } = [];

    /// <summary>For a table type: PRIMARY KEY, UNIQUE and CHECK clauses, as written in CREATE TYPE.</summary>
    public IReadOnlyList<string> Constraints { get; init; } = [];
    public bool IsClr { get; init; }
    public bool IsMemoryOptimized { get; init; }

    public SyncObjectName ObjectName => new(SyncObjectKind.Type, Schema, Name);

    public string? Problem =>
        IsClr ? "It's a CLR type; its assembly isn't copied."
        : IsMemoryOptimized ? "It's a memory-optimized table type, which the Sync Engine doesn't copy."
        : null;

    public string CreateSql()
    {
        var name = $"{TSql.QuoteName(Schema)}.{TSql.QuoteName(Name)}";
        if (!IsTableType)
        {
            return $"CREATE TYPE {name} FROM {BaseType}{(IsNullable ? " NULL" : " NOT NULL")};";
        }

        var lines = Columns.Select(SyncObjectSql.ColumnDefinition).Concat(Constraints);
        return $"CREATE TYPE {name} AS TABLE\n(\n    {string.Join(",\n    ", lines)}\n);";
    }
}

public sealed record SyncSequence
{
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>e.g. <c>bigint</c> or <c>decimal(18,0)</c>.</summary>
    public required string TypeName { get; init; }
    public decimal StartValue { get; init; }
    public decimal Increment { get; init; } = 1;
    public decimal Minimum { get; init; }
    public decimal Maximum { get; init; }
    public bool IsCycling { get; init; }

    /// <summary>The cache size; null for the default cache, 0 for NO CACHE.</summary>
    public int? CacheSize { get; init; }
    public decimal CurrentValue { get; init; }

    public SyncObjectName ObjectName => new(SyncObjectKind.Sequence, Schema, Name);

    /// <summary>Everything that ALTER SEQUENCE can change, without its position.</summary>
    public string Options() =>
        string.Create(CultureInfo.InvariantCulture,
            $"INCREMENT BY {Increment} MINVALUE {Minimum} MAXVALUE {Maximum} {(IsCycling ? "CYCLE" : "NO CYCLE")} {(CacheSize switch { null => "CACHE", 0 => "NO CACHE", var n => $"CACHE {n}" })}");

    public string CreateSql(decimal start) =>
        string.Create(CultureInfo.InvariantCulture, $"CREATE SEQUENCE {TSql.QuoteName(Schema)}.{TSql.QuoteName(Name)} AS {TypeName} START WITH {start} {Options()};");

    /// <summary>
    /// Where a copy starts: just after the source's current value, so a copy that ever takes over
    /// doesn't hand out numbers the source already used.
    /// </summary>
    public decimal NextValue()
    {
        var next = CurrentValue + Increment;
        return next >= Minimum && next <= Maximum ? next : CurrentValue;
    }
}

public sealed record SyncSynonym
{
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>What it stands for, as stored (e.g. <c>[Sales].[dbo].[Orders]</c>).</summary>
    public required string BaseObject { get; init; }

    public SyncObjectName ObjectName => new(SyncObjectKind.Synonym, Schema, Name);

    public string CreateSql() => $"CREATE SYNONYM {TSql.QuoteName(Schema)}.{TSql.QuoteName(Name)} FOR {BaseObject};";
}

public enum SyncIndexType
{
    Clustered,
    Nonclustered,
    NonclusteredColumnstore,
    ClusteredColumnstore,

    /// <summary>XML, spatial, hash, JSON, vector and the like: not copied.</summary>
    Other,
}

public sealed record SyncIndexColumn(string Name, bool Descending = false);

/// <summary>An index other than the primary key, or a unique constraint.</summary>
public sealed record SyncIndex
{
    /// <summary>The table or view it's on.</summary>
    public required string TableSchema { get; init; }
    public required string TableName { get; init; }
    public required string Name { get; init; }
    public SyncIndexType Type { get; init; } = SyncIndexType.Nonclustered;
    public string TypeDescription { get; init; } = "";
    public bool IsUnique { get; init; }
    public bool IsUniqueConstraint { get; init; }
    public IReadOnlyList<SyncIndexColumn> Keys { get; init; } = [];
    public IReadOnlyList<string> Included { get; init; } = [];
    public string? Filter { get; init; }
    public bool IgnoreDuplicateKeys { get; init; }

    /// <summary>0 for the server's default.</summary>
    public int FillFactor { get; init; }
    public bool IsDisabled { get; init; }

    public string? Problem =>
        Type == SyncIndexType.Other ? $"It's a {TypeDescription.ToLowerInvariant()} index, which isn't copied."
        : IsDisabled ? "It's disabled."
        : null;

    public IEnumerable<string> Columns => Keys.Select(k => k.Name).Concat(Included);

    public string CreateSql()
    {
        var table = $"{TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)}";
        var keys = string.Join(", ", Keys.Select(k => $"{TSql.QuoteName(k.Name)}{(k.Descending ? " DESC" : " ASC")}"));
        var options = new List<string>();
        if (IgnoreDuplicateKeys)
        {
            options.Add("IGNORE_DUP_KEY = ON");
        }

        if (FillFactor is > 0 and < 100)
        {
            options.Add(string.Create(CultureInfo.InvariantCulture, $"FILLFACTOR = {FillFactor}"));
        }

        var with = options.Count > 0 ? $" WITH ({string.Join(", ", options)})" : string.Empty;
        var clustering = Type == SyncIndexType.Clustered ? "CLUSTERED" : "NONCLUSTERED";
        if (IsUniqueConstraint)
        {
            return $"ALTER TABLE {table} ADD CONSTRAINT {TSql.QuoteName(Name)} UNIQUE {clustering} ({keys}){with};";
        }

        if (Type == SyncIndexType.ClusteredColumnstore)
        {
            return $"CREATE CLUSTERED COLUMNSTORE INDEX {TSql.QuoteName(Name)} ON {table};";
        }

        if (Type == SyncIndexType.NonclusteredColumnstore)
        {
            var columns = string.Join(", ", Keys.Concat(Included.Select(i => new SyncIndexColumn(i))).Select(c => TSql.QuoteName(c.Name)));
            return $"CREATE NONCLUSTERED COLUMNSTORE INDEX {TSql.QuoteName(Name)} ON {table} ({columns}){(Filter is null ? string.Empty : $" WHERE {Filter}")};";
        }

        var sb = new StringBuilder($"CREATE {(IsUnique ? "UNIQUE " : string.Empty)}{clustering} INDEX {TSql.QuoteName(Name)} ON {table} ({keys})");
        if (Included.Count > 0)
        {
            sb.Append($" INCLUDE ({string.Join(", ", Included.Select(TSql.QuoteName))})");
        }

        if (Filter is not null)
        {
            sb.Append($" WHERE {Filter}");
        }

        return sb.Append(with).Append(';').ToString();
    }

    public string DropSql()
    {
        var table = $"{TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)}";
        return IsUniqueConstraint
            ? $"ALTER TABLE {table} DROP CONSTRAINT {TSql.QuoteName(Name)};"
            : $"DROP INDEX {TSql.QuoteName(Name)} ON {table};";
    }
}

public sealed record SyncCheckConstraint
{
    public required string TableSchema { get; init; }
    public required string TableName { get; init; }
    public required string Name { get; init; }

    /// <summary>As SQL Server stores it, e.g. <c>([Quantity]&gt;(0))</c>; empty when the sign-in may not see it.</summary>
    public required string Definition { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsNotTrusted { get; init; }

    /// <summary>Why it can't be copied, or null when it can.</summary>
    public string? Problem =>
        Definition.Length == 0 ? "The source's sign-in may not see its T-SQL (it needs the VIEW DEFINITION permission)." : null;

    public string CreateSql()
    {
        var table = $"{TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)}";
        var sql = $"ALTER TABLE {table} WITH {(IsNotTrusted || IsDisabled ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {TSql.QuoteName(Name)} CHECK {Definition};";
        return IsDisabled ? $"{sql}\nALTER TABLE {table} NOCHECK CONSTRAINT {TSql.QuoteName(Name)};" : sql;
    }
}

public sealed record SyncForeignKey
{
    public required string TableSchema { get; init; }
    public required string TableName { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }
    public required string ReferencedSchema { get; init; }
    public required string ReferencedTable { get; init; }
    public required IReadOnlyList<string> ReferencedColumns { get; init; }

    /// <summary>NO ACTION, CASCADE, SET NULL or SET DEFAULT.</summary>
    public string DeleteAction { get; init; } = "NO ACTION";
    public string UpdateAction { get; init; } = "NO ACTION";
    public bool IsDisabled { get; init; }
    public bool IsNotTrusted { get; init; }

    public string CreateSql()
    {
        var table = $"{TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)}";
        var sql = $"ALTER TABLE {table} WITH {(IsNotTrusted || IsDisabled ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {TSql.QuoteName(Name)} " +
                  $"FOREIGN KEY ({string.Join(", ", Columns.Select(TSql.QuoteName))}) " +
                  $"REFERENCES {TSql.QuoteName(ReferencedSchema)}.{TSql.QuoteName(ReferencedTable)} ({string.Join(", ", ReferencedColumns.Select(TSql.QuoteName))}) " +
                  $"ON DELETE {DeleteAction} ON UPDATE {UpdateAction};";
        return IsDisabled ? $"{sql}\nALTER TABLE {table} NOCHECK CONSTRAINT {TSql.QuoteName(Name)};" : sql;
    }
}

/// <summary>A column default that draws from a sequence.</summary>
public sealed record SyncSequenceDefault
{
    public required string TableSchema { get; init; }
    public required string TableName { get; init; }
    public required string Column { get; init; }
    public required string Name { get; init; }

    /// <summary>As stored, e.g. <c>(NEXT VALUE FOR [dbo].[OrderNumbers])</c>.</summary>
    public required string Definition { get; init; }
    public string? SequenceSchema { get; init; }
    public string? SequenceName { get; init; }

    public string CreateSql() =>
        $"ALTER TABLE {TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)} ADD CONSTRAINT {TSql.QuoteName(Name)} DEFAULT {Definition} FOR {TSql.QuoteName(Column)};";
}

/// <summary>The part of a table that uses another object.</summary>
public enum SyncTablePart
{
    /// <summary>It isn't a table that uses it, but a procedure, function, view or trigger.</summary>
    None,
    CheckConstraint,
    Default,
    ComputedColumn,

    /// <summary>A column of a user-defined type.</summary>
    Column,
}

/// <summary>
/// One object using another, from <c>sys.sql_expression_dependencies</c>. What a table's defaults,
/// check constraints and computed columns use counts as used by the table; a table's columns of a
/// user-defined type count as the table using the type.
/// </summary>
/// <param name="ReferencedType">The used object's <c>sys.objects.type</c> (U, V, P, FN, SO, SN…), or TY for a type.</param>
/// <param name="Part">For a table: the part of it that uses the object.</param>
/// <param name="PartName">For a table: the constraint's or column's name; otherwise empty.</param>
public sealed record SyncDependency(
    string Schema, string Name, string ReferencedSchema, string ReferencedName, string ReferencedType,
    SyncTablePart Part = SyncTablePart.None, string PartName = "")
{
    public bool UsesType => ReferencedType == "TY";

    public bool IsOn(string schema, string name) =>
        string.Equals(Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(Name, name, StringComparison.OrdinalIgnoreCase);

    public bool Uses(string schema, string name) =>
        string.Equals(ReferencedSchema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(ReferencedName, name, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The objects of one database that the Sync Engine can copy, read by SyncObjectReader.</summary>
public sealed record SyncObjectCatalog
{
    /// <summary>Procedures, functions, views, and the triggers on the tables (and views) asked about.</summary>
    public IReadOnlyList<SyncModule> Modules { get; init; } = [];
    public IReadOnlyList<SyncUserType> Types { get; init; } = [];
    public IReadOnlyList<SyncSequence> Sequences { get; init; } = [];
    public IReadOnlyList<SyncSynonym> Synonyms { get; init; } = [];

    /// <summary>On the tables asked about, and on views.</summary>
    public IReadOnlyList<SyncIndex> Indexes { get; init; } = [];
    public IReadOnlyList<SyncCheckConstraint> CheckConstraints { get; init; } = [];
    public IReadOnlyList<SyncForeignKey> ForeignKeys { get; init; } = [];
    public IReadOnlyList<SyncSequenceDefault> SequenceDefaults { get; init; } = [];
    public IReadOnlyList<SyncDependency> Dependencies { get; init; } = [];
}

/// <summary>T-SQL pieces shared by the object builders.</summary>
public static class SyncObjectSql
{
    public const string RecordTable = "[replicator].[sync_objects]";

    /// <summary>
    /// The key in <c>SESSION_CONTEXT</c> that the Sync Engine sets on its connections. Copies of
    /// triggers at two-way destinations return straight away when they see it.
    /// </summary>
    public const string SessionKey = "SqlServerReplicator.Sync";

    /// <summary>The line put at the start of a two-way destination's trigger copies.</summary>
    public const string TriggerGuard =
        "IF CONVERT(int, SESSION_CONTEXT(N'" + SessionKey + "')) = 1 RETURN; -- Added by SQL Server Replicator: changes the Sync Engine applies don't run this trigger.";

    public const string SetSessionContext = "EXEC sys.sp_set_session_context @key = N'" + SessionKey + "', @value = 1;";

    public static string EnsureSchema(string schema) =>
        $"IF SCHEMA_ID({TSql.Literal(schema)}) IS NULL EXEC ({TSql.Literal("CREATE SCHEMA " + TSql.QuoteName(schema))});";

    public static string Drop(SyncObjectKind kind, string schema, string name, string? table = null)
    {
        var qualified = $"{TSql.QuoteName(schema)}.{TSql.QuoteName(name)}";
        return kind switch
        {
            SyncObjectKind.Procedure => $"DROP PROCEDURE {qualified};",
            SyncObjectKind.Function => $"DROP FUNCTION {qualified};",
            SyncObjectKind.View => $"DROP VIEW {qualified};",
            SyncObjectKind.Trigger => $"DROP TRIGGER {qualified};",
            SyncObjectKind.Type => $"DROP TYPE {qualified};",
            SyncObjectKind.Sequence => $"DROP SEQUENCE {qualified};",
            SyncObjectKind.Synonym => $"DROP SYNONYM {qualified};",
            SyncObjectKind.Index => $"DROP INDEX {TSql.QuoteName(name)} ON {table};",
            _ => $"ALTER TABLE {table} DROP CONSTRAINT {TSql.QuoteName(name)};",
        };
    }

    /// <summary>Records which objects the Sync Agent made at a destination, so it only ever drops its own.</summary>
    public static string CreateRecordTable =>
        $"""
        IF SCHEMA_ID(N'{SyncSql.StateSchema}') IS NULL EXEC (N'CREATE SCHEMA [{SyncSql.StateSchema}]');
        IF OBJECT_ID(N'{RecordTable}', N'U') IS NULL
            CREATE TABLE {RecordTable}
            (
                group_id uniqueidentifier NOT NULL,
                member_id uniqueidentifier NOT NULL,
                kind varchar(20) NOT NULL,
                object_schema sysname NOT NULL,
                object_name sysname NOT NULL,
                parent nvarchar(300) NOT NULL,
                applied_utc datetime2(0) NOT NULL,
                CONSTRAINT PK_sync_objects PRIMARY KEY (group_id, member_id, kind, object_schema, object_name, parent)
            );
        """;

    public const string ReadRecords =
        $"SELECT group_id, member_id, kind, object_schema, object_name, parent FROM {RecordTable};";

    public const string WriteRecord =
        $"""
        MERGE {RecordTable} AS r
        USING (SELECT @group AS group_id, @member AS member_id, @kind AS kind, @schema AS object_schema, @name AS object_name, @parent AS parent) AS s
            ON r.group_id = s.group_id AND r.member_id = s.member_id AND r.kind = s.kind
               AND r.object_schema = s.object_schema AND r.object_name = s.object_name AND r.parent = s.parent
        WHEN MATCHED THEN UPDATE SET applied_utc = SYSUTCDATETIME()
        WHEN NOT MATCHED THEN INSERT (group_id, member_id, kind, object_schema, object_name, parent, applied_utc)
            VALUES (s.group_id, s.member_id, s.kind, s.object_schema, s.object_name, s.parent, SYSUTCDATETIME());
        """;

    public const string DeleteRecord =
        $"""
        DELETE FROM {RecordTable}
        WHERE group_id = @group AND member_id = @member AND kind = @kind AND object_schema = @schema AND object_name = @name AND parent = @parent;
        """;

    public static string ForgetRecords =>
        $"IF OBJECT_ID(N'{RecordTable}', N'U') IS NOT NULL DELETE FROM {RecordTable} WHERE group_id = @group AND member_id = @member;";

    /// <summary>A column of a table type, as written in CREATE TYPE … AS TABLE.</summary>
    public static string ColumnDefinition(SyncColumn column)
    {
        var name = TSql.QuoteName(column.Name);
        if (column.IsComputed)
        {
            return $"{name} AS {column.ComputedDefinition}{(column.IsPersisted ? " PERSISTED" : string.Empty)}";
        }

        var sb = new StringBuilder($"{name} {column.TypeDeclaration}{column.CollateClause}");
        if (column.IsIdentity)
        {
            sb.Append(CultureInfo.InvariantCulture, $" IDENTITY({column.IdentitySeed:0}, {column.IdentityIncrement:0})");
        }

        sb.Append(column.IsNullable ? " NULL" : " NOT NULL");
        if (!string.IsNullOrWhiteSpace(column.DefaultDefinition))
        {
            sb.Append($" DEFAULT {column.DefaultDefinition}");
        }

        return sb.ToString();
    }
}
