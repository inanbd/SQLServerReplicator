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

    /// <summary>At the source of a two-way group where the latest change wins: when the rows that came from a member were changed there.</summary>
    public const string ChangeTimeTable = "[replicator].[sync_change_times]";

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
    /// Creates the table of <see cref="ChangeTimeTable"/>, if it's missing, and drops what is older than the changes
    /// the source keeps. Rows are found by a hash of their key; the context says which write a time belongs to, so
    /// a later change at the source itself isn't mistaken for it. Parameter: @days.
    /// </summary>
    public static string KeepChangeTimes =>
        $"""
        IF OBJECT_ID(N'{ChangeTimeTable}', N'U') IS NULL
            CREATE TABLE {ChangeTimeTable}
            (
                table_id int NOT NULL,
                key_hash binary(32) NOT NULL,
                context varbinary(128) NOT NULL,
                changed_utc datetime NOT NULL,
                recorded_utc datetime2(3) NOT NULL INDEX IX_sync_change_times_recorded,
                CONSTRAINT PK_sync_change_times PRIMARY KEY (table_id, key_hash)
            );
        ELSE
            DELETE TOP (100000) FROM {ChangeTimeTable} WHERE recorded_utc < DATEADD(day, -@days - 1, SYSUTCDATETIME());
        """;

    /// <summary>
    /// At the source, after a member's changes were applied: notes when each was made. Parameter: @context (the one
    /// they were applied with).
    /// </summary>
    public static string NoteChangeTimes(SyncTablePlan table, string staging)
    {
        var hash = KeyHash(table, "s", fromStaging: true);
        return $"""
            DECLARE @table int = OBJECT_ID({TSql.Literal(table.SourceName)});
            DELETE t FROM {ChangeTimeTable} AS t JOIN {staging} AS s ON t.table_id = @table AND t.key_hash = {hash};
            INSERT {ChangeTimeTable} (table_id, key_hash, context, changed_utc, recorded_utc)
            SELECT @table, {hash}, @context, s.{Time}, SYSUTCDATETIME() FROM {staging} AS s WHERE s.{Time} IS NOT NULL;
            """;
    }

    /// <summary>A hash of a row's key, the same for a staged row and for the row in the source's table.</summary>
    private static string KeyHash(SyncTablePlan table, string alias, bool fromStaging) =>
        $"HASHBYTES('SHA2_256', {string.Join(" + ", table.Keys.Select(k =>
        {
            var value = $"{alias}.{TSql.QuoteName(k.Name)}";
            value = $"CONVERT(varbinary(max), {(k.IsClrType && !fromStaging ? $"CAST({value} AS {TransferType(k)})" : value)})";
            return $"CONVERT(binary(4), DATALENGTH({value})) + {value}";
        }))})";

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
    /// A table of one row that a two-way member's copy writes in the same transaction as the rows. Change
    /// Tracking tells which version that row was committed as (<see cref="ReadCopyMark"/>), which is exactly
    /// where the member's own changes begin: whatever its users wrote while they waited for the copy has a
    /// later one.
    /// </summary>
    public static string CopyMarkTable(Guid memberId) => $"[{StateSchema}].[copy_{memberId:N}]";

    public static string CreateCopyMark(Guid memberId) =>
        $"""
        {DropCopyMark(memberId)}
        CREATE TABLE {CopyMarkTable(memberId)} (id int NOT NULL PRIMARY KEY);
        ALTER TABLE {CopyMarkTable(memberId)} ENABLE CHANGE_TRACKING;
        """;

    public static string WriteCopyMark(Guid memberId) => $"INSERT {CopyMarkTable(memberId)} (id) VALUES (1);";

    public static string ReadCopyMark(Guid memberId) =>
        $"SELECT ct.SYS_CHANGE_VERSION FROM CHANGETABLE(VERSION {CopyMarkTable(memberId)}, (id), (1)) AS ct;";

    public static string DropCopyMark(Guid memberId) =>
        $"IF OBJECT_ID(N'{CopyMarkTable(memberId)}', N'U') IS NOT NULL DROP TABLE {CopyMarkTable(memberId)};";

    /// <summary>Holds a table for the rest of the transaction, so nobody else's rows get in, even while it's empty.</summary>
    public static string LockTable(string table) =>
        $"DECLARE @lock int; SELECT TOP (1) @lock = 1 FROM {table} WITH (TABLOCKX, HOLDLOCK);";

    /// <summary>The identity counters of tables (null for a table without one). Parameters: @table0, @table1…</summary>
    public static string ReadIdentities(int tableCount) =>
        $"SELECT {string.Join(", ", Enumerable.Range(0, tableCount).Select(i => $"CONVERT(decimal(38, 0), IDENT_CURRENT(@table{i})) AS identity_{i}"))};";

    /// <summary>The nullable columns of a table that are part of its foreign keys. Parameter: @table.</summary>
    public const string NullableForeignKeyColumns =
        """
        SELECT DISTINCT c.name
        FROM sys.foreign_keys AS fk
        JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.columns AS c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
        WHERE fk.parent_object_id = OBJECT_ID(@table) AND fk.is_disabled = 0 AND c.is_nullable = 1;
        """;

    /// <summary>
    /// Puts an identity counter that got into another database's range back into its own, which ends at @upper:
    /// SQL Server undoes a failed run's rows, and the DBCC CHECKIDENT that put the counter back, but not the
    /// counter's jump to the highest value inserted. It continues after @before (the counter before the run),
    /// or, without one, after the highest value in use up to @upper. Returns 1 when all values up to @upper are
    /// used, so there is nowhere to continue.
    /// <paramref name="unlessMember"/> leaves it alone in a database that is a destination itself: its range is
    /// its place in that other group then.
    /// </summary>
    public static string RestoreIdentity(string table, string column, bool unlessMember)
    {
        var name = TSql.QuoteName(column);
        return $"""
            BEGIN TRANSACTION;
            DECLARE @full bit = 0;
            {LockTable(table)}
            IF IDENT_CURRENT({TSql.Literal(table)}) > @upper{(unlessMember ? $"\n    AND NOT EXISTS (SELECT 1 FROM {StateTable} WHERE direction = '{FromSource}')" : string.Empty)}
            BEGIN
                -- Rows added by others since @before are right after it; further on there may be other databases' rows.
                DECLARE @reseed numeric(38, 0) = CASE WHEN @before IS NULL
                    THEN ISNULL((SELECT MAX({name}) FROM {table} WHERE {name} <= @upper), IDENT_SEED({TSql.Literal(table)}))
                    ELSE ISNULL((SELECT MAX({name}) FROM {table} WHERE {name} >= @before AND {name} <= @before + 1000000 AND {name} <= @upper), @before) END;
                IF @before IS NULL AND @reseed = @upper
                    SET @full = 1;
                ELSE IF @reseed <= @upper
                    DBCC CHECKIDENT ({TSql.Literal(table)}, RESEED, @reseed) WITH NO_INFOMSGS;
            END;
            COMMIT TRANSACTION;
            SELECT CONVERT(int, @full);
            """;
    }

    /// <summary>
    /// The current version, and for each table the oldest version it still has changes for (null when
    /// Change Tracking is off for it), the id of the internal table its changes are kept in, and the
    /// version its tracking began at. The id is new each time tracking is turned on, so it shows when
    /// tracking was turned off and on again, which loses the changes made in between without moving any
    /// version. TRUNCATE TABLE isn't recorded as a change either and may move no version at all, but it
    /// makes the table's tracking begin again, at the current version; only when that's where it began
    /// already does nothing but the table's modification date tell. Parameters @table0, @table1… are the
    /// quoted table names.
    /// </summary>
    public static string ReadVersions(int tableCount)
    {
        // One row per table and one join per catalog view: subqueries per table take minutes to compile for a few hundred tables.
        return "SELECT CHANGE_TRACKING_CURRENT_VERSION() AS current_version, n.i, CHANGE_TRACKING_MIN_VALID_VERSION(n.id) AS min_version,\n" +
               "    it.object_id AS tracking, tt.begin_version AS began, t.modify_date AS modified\n" +
               $"FROM (SELECT i, OBJECT_ID(name) AS id FROM (VALUES {string.Join(", ", Enumerable.Range(0, tableCount).Select(i => $"({i}, @table{i})"))}) AS v (i, name)) AS n\n" +
               "LEFT JOIN sys.internal_tables AS it ON it.parent_object_id = n.id AND it.internal_type = 209\n" +
               "LEFT JOIN sys.change_tracking_tables AS tt ON tt.object_id = n.id\n" +
               "LEFT JOIN sys.tables AS t ON t.object_id = n.id\n" +
               "ORDER BY n.i;";
    }

    /// <summary>
    /// The rows of a table that changed after @last, with their current values. Rows that no longer
    /// exist, or no longer match the row filter, come back as deletes. Changes whose context is
    /// @exclude (rows the engine itself wrote for the other side) are left out, so nothing echoes back.
    /// <paramref name="atMember"/> reads a member's copy of the table instead of the source's (two-way).
    /// <paramref name="withCommitTime"/> adds when each change was committed; SQL Server records that
    /// in UTC, so times from servers in different time zones compare correctly. For a change the source got
    /// from another member it's when that member committed it (<see cref="NoteChangeTimes"/>).
    /// </summary>
    public static string ChangesQuery(SyncTablePlan table, bool withCommitTime, bool atMember = false)
    {
        var name = atMember ? table.DestinationName : table.SourceName;
        var sb = new StringBuilder("SELECT ");
        sb.Append(string.Join(", ", table.Keys.Select(k => Out(k, "ct"))));
        sb.Append($",\n    CAST(CASE WHEN t.[__present] IS NULL THEN 1 ELSE 0 END AS bit) AS {Deleted}");
        sb.Append($",\n    {(!withCommitTime ? "CAST(NULL AS datetime)" : atMember ? "tc.commit_time" : "ISNULL(o.changed_utc, tc.commit_time)")} AS {Time}");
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
            if (!atMember)
            {
                sb.Append($"\nLEFT JOIN {ChangeTimeTable} AS o ON o.table_id = OBJECT_ID({TSql.Literal(name)}) AND o.context = ct.SYS_CHANGE_CONTEXT");
                sb.Append($"\n    AND o.key_hash = {KeyHash(table, "ct", fromStaging: false)}");
            }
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

    /// <summary>
    /// Whether a table (at the source, or with <paramref name="atMember"/> the member's) has a row that wasn't
    /// changed since @last. If so, it wasn't emptied with TRUNCATE TABLE since then. Rows whose change is left out
    /// of the run (written with the context @exclude) count as unchanged: nothing can be told from them.
    /// </summary>
    public static string HasUnchangedRow(SyncTablePlan table, bool atMember = false)
    {
        var name = atMember ? table.DestinationName : table.SourceName;
        return $"""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM {name} AS t
                WHERE NOT EXISTS (SELECT 1 FROM CHANGETABLE(CHANGES {name}, @last) AS ct WHERE {KeyJoin(table, "ct", "t")}
                    AND (ct.SYS_CHANGE_CONTEXT IS NULL OR @exclude IS NULL OR ct.SYS_CHANGE_CONTEXT <> @exclude))) THEN 1 ELSE 0 END;
            """;
    }

    /// <summary>
    /// How many rows of a member's table (with <paramref name="atSource"/>, the source's) are neither staged nor
    /// changed there since @last. When every row the other side has is staged, these are gone there.
    /// </summary>
    public static string CountLeftRows(SyncTablePlan table, string staging, bool atSource = false)
    {
        var name = atSource ? table.SourceName : table.DestinationName;
        return $"""
            SELECT COUNT_BIG(*) FROM {name} AS d
            WHERE NOT EXISTS (SELECT 1 FROM {staging} AS s WHERE {KeyJoin(table, "d", "s", fromStaging: true)})
                AND NOT EXISTS (SELECT 1 FROM CHANGETABLE(CHANGES {name}, @last) AS ct WHERE {KeyJoin(table, "ct", "d")});
            """;
    }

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

    /// <summary>
    /// A temporary table shaped like <see cref="ChangesQuery"/>'s result, keyed by the primary key. With
    /// <paramref name="from"/>, the member's table, its values keep the types they have there.
    /// </summary>
    public static string CreateStagingTable(SyncTablePlan table, string name, SyncTableSchema? from = null)
    {
        SyncColumn Typed(SyncColumn column) => !column.IsClrType && from?.Find(column.Name) is { IsCopied: true, IsClrType: false } own ? own : column;

        var columns = new List<string>();
        columns.AddRange(table.Keys.Select(k => $"{TSql.QuoteName(k.Name)} {TransferType(k)}{k.CollateClause} NOT NULL"));
        columns.Add($"{Deleted} bit NOT NULL");
        columns.Add($"{Time} datetime NULL");
        columns.AddRange(table.DataColumns.Select(c => $"{TSql.QuoteName(c.Name)} {TransferType(Typed(c))}{Typed(c).CollateClause} NULL"));
        columns.Add($"PRIMARY KEY ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))})");
        return $"CREATE TABLE {name}\n(\n    {string.Join(",\n    ", columns)}\n);";
    }

    /// <summary>A temporary table for the keys of rows that lost a conflict.</summary>
    public static string CreateKeyTable(SyncTablePlan table, string name) =>
        $"CREATE TABLE {name} ({string.Join(", ", table.Keys.Select(k => $"{TSql.QuoteName(k.Name)} {TransferType(k)}{k.CollateClause} NOT NULL"))}, " +
        $"PRIMARY KEY ({string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))}));";

    /// <summary>Deletes the staged deletes from <paramref name="target"/>. Parameter: @context.</summary>
    public static string ApplyDeletes(SyncTablePlan table, string staging, string target) =>
        $"""
        WITH CHANGE_TRACKING_CONTEXT (@context)
        DELETE d FROM {target} AS d
        JOIN {staging} AS s ON {KeyJoin(table, "d", "s", fromStaging: true)}
        WHERE s.{Deleted} = 1;
        """;

    /// <summary>
    /// Updates the staged rows <paramref name="target"/> already has; null when the table has nothing but its key.
    /// Parameter: @context.
    /// </summary>
    public static string? ApplyUpdates(SyncTablePlan table, string staging, string target)
    {
        var updatable = table.DataColumns.Where(c => !c.IsIdentity).ToList();
        return updatable.Count == 0 ? null :
            $"""
            WITH CHANGE_TRACKING_CONTEXT (@context)
            UPDATE d SET {string.Join(", ", updatable.Select(c => $"d.{TSql.QuoteName(c.Name)} = {In(c, "s")}"))}
            FROM {target} AS d
            JOIN {staging} AS s ON {KeyJoin(table, "d", "s", fromStaging: true)}
            WHERE s.{Deleted} = 0;
            """;
    }

    /// <summary>
    /// Inserts the staged rows <paramref name="target"/> doesn't have. <paramref name="destinationHasIdentity"/> wraps the
    /// insert in IDENTITY_INSERT; <paramref name="keepIdentityCounter"/> then puts the identity counter
    /// back where it was, so explicit values from elsewhere don't move this database's range (two-way).
    /// The columns in <paramref name="leaveEmpty"/> get no value yet: an update gives them theirs.
    /// Parameter: @context.
    /// </summary>
    public static string ApplyInserts(
        SyncTablePlan table, string staging, string target, bool destinationHasIdentity, bool keepIdentityCounter, IReadOnlyCollection<string>? leaveEmpty = null)
    {
        var sb = new StringBuilder();
        var columns = table.Columns.Where(c => c.IsKey || leaveEmpty?.Contains(c.Name, StringComparer.OrdinalIgnoreCase) != true).ToList();
        var identity = destinationHasIdentity && keepIdentityCounter;
        if (identity)
        {
            sb.AppendLine("DECLARE @identity numeric(38, 0);");
            // Hold the table while the counter is moved and put back, so no other insert takes a value in between.
            sb.AppendLine($"SELECT TOP (1) @identity = 0 FROM {target} WITH (TABLOCKX, HOLDLOCK);");
            sb.AppendLine($"SET @identity = IDENT_CURRENT({TSql.Literal(target)});");
            if (table.Source.IdentityColumn is { } own && table.Columns.Contains(own))
            {
                // Undoing the run undoes the reseed below, which would leave the counter in the other database's range, and inserts
                // that wait for this lock would get its numbers. This one is undone last, before the lock goes.
                sb.AppendLine($"IF IDENT_INCR({TSql.Literal(target)}) < 0 OR EXISTS (SELECT 1 FROM {staging} WHERE {Deleted} = 0 AND {TSql.QuoteName(own.Name)} > @identity)");
                sb.AppendLine($"    DBCC CHECKIDENT ({TSql.Literal(target)}, RESEED, @identity) WITH NO_INFOMSGS;");
            }
        }

        if (destinationHasIdentity)
        {
            sb.AppendLine($"SET IDENTITY_INSERT {target} ON;");
        }

        sb.AppendLine("WITH CHANGE_TRACKING_CONTEXT (@context)");
        // A column left empty is written as NULL, not left out, or its default would apply.
        var empty = table.Columns.Except(columns).ToList();
        sb.AppendLine($"INSERT {target} ({string.Join(", ", columns.Concat(empty).Select(c => TSql.QuoteName(c.Name)))})");
        sb.AppendLine($"SELECT {string.Join(", ", columns.Select(c => In(c, "s")).Concat(empty.Select(_ => "NULL")))}");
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

    /// <summary>The keys, as JSON, of the first staged rows without a value in a column that needs one; null when there are none.</summary>
    public static string? RowsWithoutValue(SyncTablePlan table, string staging)
    {
        var required = table.DataColumns.Where(c => !c.IsNullable).ToList();
        return required.Count == 0 ? null :
            $"SELECT (SELECT TOP (3) {string.Join(", ", table.Keys.Select(k => TSql.QuoteName(k.Name)))} FROM {staging} " +
            $"WHERE {Deleted} = 0 AND ({string.Join(" OR ", required.Select(c => $"{TSql.QuoteName(c.Name)} IS NULL"))}) FOR JSON PATH);";
    }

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
