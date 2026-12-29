using System.Text;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>One synced table: its source schema, the user's selection and where it goes.</summary>
public sealed record SyncTablePlan
{
    public required SyncTableSchema Source { get; init; }
    public required ArticleSelection Selection { get; init; }

    /// <summary>Position in the group's table list; names the table's temporary staging tables.</summary>
    public int Index { get; init; }

    public IReadOnlyList<SyncColumn> Columns => Source.CopiedColumns(Selection);
    public IReadOnlyList<SyncColumn> Keys => Source.KeyColumns;
    public IReadOnlyList<SyncColumn> DataColumns => Columns.Where(c => !c.IsKey).ToList();
    public string SourceName => Source.QualifiedName;
    public string DestinationName => $"{TSql.QuoteName(Selection.EffectiveDestinationSchema)}.{TSql.QuoteName(Selection.EffectiveDestinationTable)}";
    public string DisplayName => Source.DisplayName;
    public bool HasIdentity => Columns.Any(c => c.IsIdentity);
    public bool HasClrColumns => Columns.Any(c => c.IsClrType);

    /// <summary>Holds the changes on their way in (rows from the source, or from the member at the source).</summary>
    public string StagingTable(char direction) => $"#sr_{char.ToLowerInvariant(direction)}_{Index}";

    /// <summary>Holds a column's values on their way to a destination that just got the column.</summary>
    public string FillTable => $"#sr_f_{Index}";

    /// <summary>Holds the keys of rows whose change lost a conflict.</summary>
    public string LosersTable => $"#sr_l_{Index}";
}

/// <summary>
/// The Sync Engine's T-SQL. Every statement here is generated from table metadata, with names
/// quoted; values are always parameters. The engine runs it, and the unit tests read it.
/// </summary>
public static class SyncSql
{
    public const string StateSchema = "replicator";
    public const string StateTable = "[replicator].[sync_state]";
    public const string ConflictTable = "[replicator].[sync_conflicts]";

    /// <summary>Marks rows that came from the source, in the state table.</summary>
    public const string FromSource = "D";

    /// <summary>Marks rows that came from a member (two-way), in the source's state table.</summary>
    public const string FromMember = "U";

    private const string Deleted = "[__deleted]";
    private const string Time = "[__time]";

    /// <summary>Creates the schema and state table the engine keeps its progress in, if they're missing.</summary>
    public static string CreateStateTable =>
        $"""
        IF SCHEMA_ID(N'{StateSchema}') IS NULL EXEC (N'CREATE SCHEMA [{StateSchema}] AUTHORIZATION [dbo]');
        IF OBJECT_ID(N'{StateTable}', N'U') IS NULL
            CREATE TABLE {StateTable}
            (
                group_id uniqueidentifier NOT NULL,
                member_id uniqueidentifier NOT NULL,
                direction char(1) NOT NULL,
                last_version bigint NOT NULL,
                last_sync_utc datetime2(3) NOT NULL,
                rows_applied bigint NOT NULL,
                tracking varchar(max) NULL,
                source_columns nvarchar(max) NULL,
                CONSTRAINT PK_sync_state PRIMARY KEY (group_id, member_id, direction)
            );
        {AddColumnRecord}
        """;

    /// <summary>
    /// Gives a state table made by version 0.5 or older the column the engine records the destination's
    /// columns in (see <see cref="SyncKnownColumns"/>).
    /// </summary>
    public static string AddColumnRecord =>
        $"IF OBJECT_ID(N'{StateTable}', N'U') IS NOT NULL AND COL_LENGTH(N'{StateTable}', N'source_columns') IS NULL\n" +
        $"    ALTER TABLE {StateTable} ADD source_columns nvarchar(max) NULL;";

    /// <summary>The destination's recorded columns. Parameters: @group, @member, @direction.</summary>
    public static string ReadColumnRecord =>
        $"""
        IF COL_LENGTH(N'{StateTable}', N'source_columns') IS NOT NULL
            SELECT source_columns FROM {StateTable} WHERE group_id = @group AND member_id = @member AND direction = @direction;
        """;

    /// <summary>Records the destination's columns with its state. Parameters: @group, @member, @direction, @columns.</summary>
    public static string WriteColumnRecord =>
        $"UPDATE {StateTable} SET source_columns = @columns WHERE group_id = @group AND member_id = @member AND direction = @direction;";

    /// <summary>Creates the log of two-way conflicts at the source, if it's missing.</summary>
    public static string CreateConflictTable =>
        $"""
        {CreateStateTable}
        IF OBJECT_ID(N'{ConflictTable}', N'U') IS NULL
            CREATE TABLE {ConflictTable}
            (
                id bigint IDENTITY NOT NULL CONSTRAINT PK_sync_conflicts PRIMARY KEY,
                group_id uniqueidentifier NOT NULL,
                member_id uniqueidentifier NOT NULL,
                table_name nvarchar(300) NOT NULL,
                row_key nvarchar(max) NOT NULL,
                winner char(1) NOT NULL,
                losing_operation char(1) NOT NULL,
                losing_values nvarchar(max) NULL,
                detected_utc datetime2(3) NOT NULL
            );
        """;

    /// <summary>
    /// Reads the last applied version and the tracking marks it was read under; returns no row before
    /// the first sync. Parameters: @group, @member, @direction.
    /// </summary>
    public static string ReadState =>
        $"""
        IF OBJECT_ID(N'{StateTable}', N'U') IS NOT NULL
            SELECT last_version, tracking FROM {StateTable} WHERE group_id = @group AND member_id = @member AND direction = @direction;
        """;

    /// <summary>Records the version applied up to. Parameters: @group, @member, @direction, @version, @rows, @tracking.</summary>
    public static string WriteState =>
        $"""
        UPDATE {StateTable}
        SET last_version = @version, tracking = @tracking, last_sync_utc = SYSUTCDATETIME(), rows_applied = rows_applied + @rows
        WHERE group_id = @group AND member_id = @member AND direction = @direction;
        IF @@ROWCOUNT = 0
            INSERT {StateTable} (group_id, member_id, direction, last_version, tracking, last_sync_utc, rows_applied)
            VALUES (@group, @member, @direction, @version, @tracking, SYSUTCDATETIME(), @rows);
        """;

    /// <summary>
    /// The current version, and for each table the oldest version it still has changes for (null when
    /// Change Tracking is off for it) and the id of the internal table its changes are kept in. That id
    /// is new each time tracking is turned on, so it shows when tracking was turned off and on again,
    /// which loses the changes made in between without moving any version. Parameters @table0,
    /// @table1… are the quoted table names.
    /// </summary>
    public static string ReadVersions(int tableCount)
    {
        var sb = new StringBuilder("SELECT CHANGE_TRACKING_CURRENT_VERSION() AS current_version");
        for (var i = 0; i < tableCount; i++)
        {
            sb.Append($",\n    CHANGE_TRACKING_MIN_VALID_VERSION(OBJECT_ID(@table{i})) AS min_version_{i}");
            sb.Append($",\n    (SELECT it.object_id FROM sys.internal_tables AS it WHERE it.parent_object_id = OBJECT_ID(@table{i}) AND it.internal_type = 209) AS tracking_{i}");
        }

        return sb.Append(';').ToString();
    }

    /// <summary>
    /// The rows of a table that changed after @last, with their current values. Rows that no longer
    /// exist, or no longer match the row filter, come back as deletes. Changes whose context is
    /// @exclude (rows the engine itself wrote for the other side) are left out, so nothing echoes back.
    /// <paramref name="atMember"/> reads a member's copy of the table instead of the source's (two-way).
    /// <paramref name="withCommitTime"/> adds when each change was committed; SQL Server records that
    /// in UTC, so times from servers in different time zones compare correctly.
    /// </summary>
    public static string ChangesQuery(SyncTablePlan table, bool withCommitTime, bool atMember = false)
    {
        var name = atMember ? table.DestinationName : table.SourceName;
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Keys.Select(k => Out(k, "ct"))));
        sb.Append($",\n    CAST(CASE WHEN t.[__present] IS NULL THEN 1 ELSE 0 END AS bit) AS {Deleted}");
        sb.Append($",\n    {(withCommitTime ? "tc.commit_time" : "CAST(NULL AS datetime)")} AS {Time}");
        foreach (var column in table.DataColumns)
        {
            sb.Append($",\n    {Out(column, "t")}");
        }

        sb.Append($"\nFROM CHANGETABLE(CHANGES {name}, @last) AS ct");
        sb.Append($"\nLEFT JOIN (SELECT {string.Join(", ", table.Columns.Select(c => TSql.QuoteName(c.Name)))}, 1 AS [__present] FROM {name}");
        if (table.Selection.HasRowFilter)
        {
            sb.Append($" WHERE ({table.Selection.RowFilter!.Trim()})");
        }

        sb.Append($") AS t ON {KeyJoin(table, "t", "ct")}");
        if (withCommitTime)
        {
            sb.Append("\nLEFT JOIN sys.dm_tran_commit_table AS tc ON tc.commit_ts = ct.SYS_CHANGE_VERSION");
        }

        sb.Append("\nWHERE ct.SYS_CHANGE_CONTEXT IS NULL OR @exclude IS NULL OR ct.SYS_CHANGE_CONTEXT <> @exclude;");
        return sb.ToString();
    }

    /// <summary>Every row of a table (that matches its row filter), for the first copy.</summary>
    public static string InitialLoadQuery(SyncTablePlan table)
    {
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Columns.Select(c => Out(c))));
        sb.Append($"\nFROM {table.SourceName}");
        if (table.Selection.HasRowFilter)
        {
            sb.Append($"\nWHERE ({table.Selection.RowFilter!.Trim()})");
        }

        return sb.Append(';').ToString();
    }

    /// <summary>
    /// Every row of a table (that matches its row filter), shaped like <see cref="ChangesQuery"/>'s result,
    /// for a table a run copies whole: one added to the group, or one whose row filter changed.
    /// </summary>
    public static string CopyQuery(SyncTablePlan table)
    {
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Keys.Select(k => Out(k))));
        sb.Append($",\n    CAST(0 AS bit) AS {Deleted},\n    CAST(NULL AS datetime) AS {Time}");
        foreach (var column in table.DataColumns)
        {
            sb.Append($",\n    {Out(column)}");
        }

        sb.Append($"\nFROM {table.SourceName}");
        if (table.Selection.HasRowFilter)
        {
            sb.Append($"\nWHERE ({table.Selection.RowFilter!.Trim()})");
        }

        return sb.Append(';').ToString();
    }

    /// <summary>
    /// After <see cref="CopyQuery"/> filled <paramref name="staging"/>: stages the destination's rows the
    /// source doesn't have (or that no longer match the row filter) as deletes, so applying the staging
    /// table leaves the destination table exactly like the source's.
    /// </summary>
    public static string StageMissingRows(SyncTablePlan table, string staging) =>
        $"""
        INSERT {staging} ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))}, {Deleted})
        SELECT {string.Join(", ", table.Keys.Select(k => Out(k, "d")))}, 1
        FROM {table.DestinationName} AS d
        WHERE NOT EXISTS (SELECT 1 FROM {staging} AS s WHERE {KeyJoin(table, "d", "s", fromStaging: true)});
        """;

    /// <summary>The keys and the given columns of every row (that matches the row filter), to fill in columns a destination just got.</summary>
    public static string FillQuery(SyncTablePlan table, IReadOnlyList<SyncColumn> columns)
    {
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Keys.Concat(columns).Select(c => Out(c))));
        sb.Append($"\nFROM {table.SourceName}");
        if (table.Selection.HasRowFilter)
        {
            sb.Append($"\nWHERE ({table.Selection.RowFilter!.Trim()})");
        }

        return sb.Append(';').ToString();
    }

    /// <summary>A temporary table for <see cref="FillQuery"/>'s rows.</summary>
    public static string CreateFillTable(SyncTablePlan table, IReadOnlyList<SyncColumn> columns, string name)
    {
        var definitions = new List<string>();
        definitions.AddRange(table.Keys.Select(k => $"{TSql.QuoteName(k.Name)} {TransferType(k)}{k.CollateClause} NOT NULL"));
        definitions.AddRange(columns.Select(c => $"{TSql.QuoteName(c.Name)} {TransferType(c)}{c.CollateClause} NULL"));
        definitions.Add($"PRIMARY KEY ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))})");
        return $"CREATE TABLE {name}\n(\n    {string.Join(",\n    ", definitions)}\n);";
    }

    /// <summary>
    /// Copies the staged values into the destination's rows, marked with @context so a two-way
    /// destination doesn't send them back, then drops the staging table.
    /// </summary>
    public static string ApplyFill(SyncTablePlan table, IReadOnlyList<SyncColumn> columns, string name) =>
        $"""
        WITH CHANGE_TRACKING_CONTEXT (@context)
        UPDATE t SET {string.Join(", ", columns.Select(c => $"t.{TSql.QuoteName(c.Name)} = {In(c, "s")}"))}
        FROM {table.DestinationName} AS t
        JOIN {name} AS s ON {KeyJoin(table, "t", "s", fromStaging: true)};
        DROP TABLE {name};
        """;

    /// <summary>A temporary table shaped like <see cref="ChangesQuery"/>'s result, keyed by the primary key.</summary>
    public static string CreateStagingTable(SyncTablePlan table, string name)
    {
        var columns = new List<string>();
        columns.AddRange(table.Keys.Select(k => $"{TSql.QuoteName(k.Name)} {TransferType(k)}{k.CollateClause} NOT NULL"));
        columns.Add($"{Deleted} bit NOT NULL");
        columns.Add($"{Time} datetime NULL");
        columns.AddRange(table.DataColumns.Select(c => $"{TSql.QuoteName(c.Name)} {TransferType(c)}{c.CollateClause} NULL"));
        columns.Add($"PRIMARY KEY ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))})");
        return $"CREATE TABLE {name}\n(\n    {string.Join(",\n    ", columns)}\n);";
    }

    /// <summary>A temporary table for the keys of rows that lost a conflict.</summary>
    public static string CreateKeyTable(SyncTablePlan table, string name) =>
        $"CREATE TABLE {name} ({string.Join(", ", table.Keys.Select(k => $"{TSql.QuoteName(k.Name)} {TransferType(k)}{k.CollateClause} NOT NULL"))}, " +
        $"PRIMARY KEY ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))}));";

    /// <summary>
    /// Deletes the staged deletes from <paramref name="target"/>. Parameter: @context.
    /// <para>
    /// With <paramref name="laterIfReferenced"/>, a delete that a foreign key blocks (error 547)
    /// is left for later and the batch returns 1: the rows still pointing at the deleted ones may be
    /// pointed elsewhere by the updates that follow (orders moved to another customer, then the
    /// customer deleted). The engine then deletes again after the updates.
    /// </para>
    /// </summary>
    public static string ApplyDeletes(SyncTablePlan table, string staging, string target, bool laterIfReferenced = false)
    {
        var delete = $"""
            WITH CHANGE_TRACKING_CONTEXT (@context)
            DELETE d FROM {target} AS d
            JOIN {staging} AS s ON {KeyJoin(table, "d", "s", fromStaging: true)}
            WHERE s.{Deleted} = 1;
            """;
        return laterIfReferenced ? WhenNotReferenced(delete, "@later = 1") + "\nSELECT @later;" : delete;
    }

    /// <summary>
    /// Runs <paramref name="statement"/>, and if a foreign key or check constraint stops it (error 547),
    /// runs <paramref name="onConflict"/> instead of failing. Any other error fails the batch as before.
    /// A transaction stays usable after error 547. The block ends with a semicolon, so a statement
    /// starting with WITH can follow it.
    /// </summary>
    private static string WhenNotReferenced(string statement, string onConflict) =>
        $"""
        DECLARE {onConflict.Split(' ')[0]} bit = 0;
        BEGIN TRY
        {statement}
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER() <> 547 THROW;
            SET {onConflict};
        END CATCH;
        """;

    /// <summary>
    /// Updates rows of <paramref name="target"/> that exist and inserts the rest. <paramref name="destinationHasIdentity"/> wraps the
    /// insert in IDENTITY_INSERT; <paramref name="keepIdentityCounter"/> then puts the identity counter
    /// back where it was, so explicit values from elsewhere don't move this database's range (two-way).
    /// Parameter: @context.
    /// </summary>
    public static string ApplyUpserts(SyncTablePlan table, string staging, string target, bool destinationHasIdentity, bool keepIdentityCounter)
    {
        var sb = new StringBuilder();
        var updatable = table.DataColumns.Where(c => !c.IsIdentity).ToList();
        var update = updatable.Count == 0 ? null :
            $"""
            WITH CHANGE_TRACKING_CONTEXT (@context)
            UPDATE d SET {string.Join(", ", updatable.Select(c => $"d.{TSql.QuoteName(c.Name)} = {In(c, "s")}"))}
            FROM {target} AS d
            JOIN {staging} AS s ON {KeyJoin(table, "d", "s", fromStaging: true)}
            WHERE s.{Deleted} = 0;
            """;
        if (update is not null)
        {
            // A row may point at a row of the same table that the insert below adds (a new manager,
            // say): if a foreign key stops the update, it's repeated after the insert.
            sb.AppendLine(WhenNotReferenced(update, "@again = 1"));
        }

        var identity = destinationHasIdentity && keepIdentityCounter;
        if (identity)
        {
            sb.AppendLine("DECLARE @identity numeric(38, 0);");
            // Hold the table while the counter is moved and put back, so no other insert takes a value in between.
            sb.AppendLine($"SELECT TOP (1) @identity = 0 FROM {target} WITH (TABLOCKX, HOLDLOCK);");
            sb.AppendLine($"SET @identity = IDENT_CURRENT({TSql.Literal(target)});");
        }

        if (destinationHasIdentity)
        {
            sb.AppendLine($"SET IDENTITY_INSERT {target} ON;");
        }

        sb.AppendLine("WITH CHANGE_TRACKING_CONTEXT (@context)");
        sb.AppendLine($"INSERT {target} ({string.Join(", ", table.Columns.Select(c => TSql.QuoteName(c.Name)))})");
        sb.AppendLine($"SELECT {string.Join(", ", table.Columns.Select(c => In(c, "s")))}");
        sb.AppendLine($"FROM {staging} AS s");
        sb.AppendLine($"WHERE s.{Deleted} = 0 AND NOT EXISTS (SELECT 1 FROM {target} AS d WHERE {KeyJoin(table, "d", "s", fromStaging: true)});");
        if (destinationHasIdentity)
        {
            sb.AppendLine($"SET IDENTITY_INSERT {target} OFF;");
        }

        if (identity)
        {
            sb.AppendLine($"IF IDENT_CURRENT({TSql.Literal(target)}) <> @identity");
            sb.AppendLine($"    DBCC CHECKIDENT ({TSql.Literal(target)}, RESEED, @identity) WITH NO_INFOMSGS;");
        }

        if (update is not null)
        {
            sb.AppendLine("IF @again = 1");
            sb.AppendLine("BEGIN");
            sb.AppendLine(update);
            sb.AppendLine("END;");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// At a member: the staged source changes whose rows the member also changed since @last (two-way).
    /// Changes the engine wrote there itself (context @exclude) don't count.
    /// </summary>
    public static string ConflictQuery(SyncTablePlan table, string staging, bool withCommitTime)
    {
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Keys.Select(k => $"s.{TSql.QuoteName(k.Name)}")));
        sb.Append($",\n    s.{Deleted} AS [__source_deleted], s.{Time} AS [__source_time]");
        sb.Append($",\n    CAST(CASE WHEN t.{TSql.QuoteName(table.Keys[0].Name)} IS NULL THEN 1 ELSE 0 END AS bit) AS [__member_deleted]");
        sb.Append($",\n    {(withCommitTime ? "tc.commit_time" : "CAST(NULL AS datetime)")} AS [__member_time]");
        sb.Append($"\nFROM {staging} AS s");
        sb.Append($"\nJOIN CHANGETABLE(CHANGES {table.DestinationName}, @last) AS ct ON {KeyJoin(table, "ct", "s", fromStaging: true)}");
        sb.Append($"\nLEFT JOIN {table.DestinationName} AS t ON {KeyJoin(table, "t", "ct")}");
        if (withCommitTime)
        {
            sb.Append("\nLEFT JOIN sys.dm_tran_commit_table AS tc ON tc.commit_ts = ct.SYS_CHANGE_VERSION");
        }

        sb.Append("\nWHERE ct.SYS_CHANGE_CONTEXT IS NULL OR ct.SYS_CHANGE_CONTEXT <> @exclude;");
        return sb.ToString();
    }

    /// <summary>The losing versions of conflicting rows, as JSON, before they are dropped from the staging table.</summary>
    public static string LosingRows(SyncTablePlan table, string staging, string losers) =>
        $"""
        SELECT
            (SELECT {string.Join(", ", table.Keys.Select(k => $"s.{TSql.QuoteName(k.Name)}"))} FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) AS row_key,
            CASE WHEN s.{Deleted} = 1 THEN 'D' ELSE 'U' END AS losing_operation,
            CASE WHEN s.{Deleted} = 1 THEN NULL ELSE
                (SELECT {string.Join(", ", table.Columns.Select(c => $"s.{TSql.QuoteName(c.Name)}"))} FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES) END AS losing_values
        FROM {staging} AS s
        JOIN {losers} AS l ON {KeyJoin(table, "s", "l")};
        """;

    /// <summary>Drops the losing changes from a staging table.</summary>
    public static string RemoveLosers(SyncTablePlan table, string staging, string losers) =>
        $"DELETE s FROM {staging} AS s JOIN {losers} AS l ON {KeyJoin(table, "s", "l")};";

    /// <summary>Clears a destination table before a full copy, keeping its definition.</summary>
    public static string ClearTable(SyncTablePlan table) =>
        $"""
        IF EXISTS (SELECT 1 FROM {table.DestinationName})
        BEGIN
            BEGIN TRY
                TRUNCATE TABLE {table.DestinationName};
            END TRY
            BEGIN CATCH
                -- Tables referenced by foreign keys can't be truncated.
                DELETE FROM {table.DestinationName};
            END CATCH
        END;
        """;

    /// <summary>The type a column has while it travels: SQL Server's CLR types go as their binary form.</summary>
    public static string TransferType(SyncColumn column) => column.TypeName switch
    {
        "hierarchyid" => "varbinary(892)",
        _ when column.IsClrType => "varbinary(max)",
        _ => column.TypeDeclaration,
    };

    /// <summary>A column read from a source table, with CLR values turned into binary.</summary>
    private static string Out(SyncColumn column, string? alias = null)
    {
        var name = TSql.QuoteName(column.Name);
        var qualified = alias is null ? name : $"{alias}.{name}";
        return column.IsClrType ? $"CAST({qualified} AS {TransferType(column)}) AS {name}" : qualified;
    }

    /// <summary>A staged value written to a destination table, with binary turned back into the CLR type.</summary>
    private static string In(SyncColumn column, string alias)
    {
        var qualified = $"{alias}.{TSql.QuoteName(column.Name)}";
        return column.IsClrType ? $"CAST({qualified} AS {column.TypeDeclaration})" : qualified;
    }

    /// <summary>Joins two row sources on the primary key. With <paramref name="fromStaging"/>, the right side is staged.</summary>
    private static string KeyJoin(SyncTablePlan table, string left, string right, bool fromStaging = false) =>
        string.Join(" AND ", table.Keys.Select(k =>
            $"{left}.{TSql.QuoteName(k.Name)} = {(fromStaging ? In(k, right) : $"{right}.{TSql.QuoteName(k.Name)}")}"));
}
