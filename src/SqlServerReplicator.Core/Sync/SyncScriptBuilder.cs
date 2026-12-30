using System.Globalization;
using System.Text;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>Prepares a source database for the Sync Engine.</summary>
public sealed record SyncSourceRequest
{
    public required ScriptTarget Server { get; init; }
    public required string Database { get; init; }
    public required IReadOnlyList<ArticleSelection> Tables { get; init; }
    public SyncDirection Direction { get; init; }
    public int RetentionDays { get; init; } = SyncGroup.DefaultRetentionDays;
}

/// <summary>A table to create at a destination: the source's definition and the user's selection.</summary>
public sealed record SyncDestinationTable(SyncTableSchema Source, ArticleSelection Selection);

/// <summary>Prepares a destination database for the Sync Engine.</summary>
public sealed record SyncDestinationRequest
{
    public required ScriptTarget Server { get; init; }
    public required string Database { get; init; }
    public bool CreateDatabase { get; init; }
    public required IReadOnlyList<SyncDestinationTable> Tables { get; init; }
    public SyncInitialization Initialization { get; init; } = SyncInitialization.CopyData;

    /// <summary>For <see cref="SyncInitialization.CopyData"/>: recreate tables, or keep them (their rows are replaced).</summary>
    public ExistingTableAction ExistingTables { get; init; } = ExistingTableAction.DropAndRecreate;
    public SyncDirection Direction { get; init; }
    public int RetentionDays { get; init; } = SyncGroup.DefaultRetentionDays;
}

/// <summary>
/// The T-SQL the wizards show and run to set up the Sync Engine: Change Tracking and snapshot
/// isolation at the source, and the tables at each destination. The engine itself copies the data.
/// </summary>
public static class SyncScriptBuilder
{
    public const int MaxRetentionDays = 365;

    public static IReadOnlyList<ScriptStep> PrepareSource(SyncSourceRequest request)
    {
        Validate(request.Tables, request.RetentionDays, request.Direction);
        return SourceSteps(request).ToList();
    }

    public static IReadOnlyList<ScriptStep> PrepareDestination(SyncDestinationRequest request)
    {
        Validate(request.Tables.Select(t => t.Selection).ToList(), request.RetentionDays, request.Direction);
        return DestinationSteps(request).ToList();
    }

    private static IEnumerable<ScriptStep> SourceSteps(SyncSourceRequest request)
    {
        var server = request.Server;
        var database = request.Database;
        yield return TurnOnChangeTracking(server, database, request.RetentionDays);
        yield return AllowSnapshotIsolation(server, database);
        yield return TrackTables(server, database, request.Tables.Select(t => (t.Schema, t.Table)).ToList());
        if (request.Direction == SyncDirection.TwoWay)
        {
            yield return StepFactory.Sql(server, database, $"Create the Sync Engine's progress and conflict tables in {database}", SyncSql.CreateConflictTable);
        }
    }

    private static IEnumerable<ScriptStep> DestinationSteps(SyncDestinationRequest request)
    {
        var server = request.Server;
        var database = request.Database;
        if (request.CreateDatabase)
        {
            yield return SubscriptionScriptBuilder.CreateDatabaseIfMissing(server, database);
        }

        yield return StepFactory.Sql(server, database, $"Create the Sync Engine's progress table in {database}", SyncSql.CreateStateTable);
        var recreate = request.Initialization == SyncInitialization.CopyData && request.ExistingTables == ExistingTableAction.DropAndRecreate;
        // A destination that has the data already gets only what it misses, from the agent: a table made here
        // would be empty, and look like one that has its rows.
        foreach (var table in request.Initialization == SyncInitialization.AlreadyInSync ? [] : request.Tables)
        {
            var name = $"{table.Selection.EffectiveDestinationSchema}.{table.Selection.EffectiveDestinationTable}";
            yield return StepFactory.Sql(server, database,
                recreate ? $"Create table {name} in {database}" : $"Create table {name} in {database} if it doesn't exist",
                CreateTable(table.Source, table.Selection, recreate));
        }

        if (request.Direction == SyncDirection.TwoWay)
        {
            yield return TurnOnChangeTracking(server, database, request.RetentionDays);
            yield return AllowSnapshotIsolation(server, database);
            yield return TrackTables(server, database,
                request.Tables.Select(t => (t.Selection.EffectiveDestinationSchema, t.Selection.EffectiveDestinationTable)).ToList(),
                onlyExisting: request.Initialization == SyncInitialization.AlreadyInSync);
        }
    }

    /// <summary>
    /// Makes a database keep its changes at least <paramref name="retentionDays"/> days (Change Tracking
    /// is turned on if it's off). A longer retention that's already set is kept.
    /// </summary>
    public static ScriptStep KeepChanges(ScriptTarget server, string database, int retentionDays, bool continueOnError = false)
    {
        if (retentionDays is < 1 or > MaxRetentionDays)
        {
            throw new ArgumentException($"Keep changes for 1 to {MaxRetentionDays} days.", nameof(retentionDays));
        }

        return TurnOnChangeTracking(server, database, retentionDays) with { ContinueOnError = continueOnError };
    }

    /// <summary>Forgets a member's progress. Its tables and data stay where they are.</summary>
    public static IEnumerable<ScriptStep> RemoveMember(
        Guid groupId, SyncMember member, ScriptTarget memberServer, ScriptTarget sourceServer, string sourceDatabase, SyncDirection direction)
    {
        yield return StepFactory.Sql(memberServer, member.Database, $"Remove the Sync Engine's progress from {member.Database}",
            ForgetState(groupId, member.Id) + $"\nPRINT N'The tables and their data stay in {member.Database.Replace("'", "''")}.';",
            continueOnError: true);
        if (direction == SyncDirection.TwoWay)
        {
            yield return StepFactory.Sql(sourceServer, sourceDatabase, $"Remove what the source kept for {member.Database}",
                ForgetState(groupId, member.Id) + "\n" + ForgetConflicts(groupId, member.Id), continueOnError: true);
        }
    }

    /// <summary>The CREATE TABLE statement for a destination table, guarded so it can be run again.</summary>
    public static string CreateTable(SyncTableSchema source, ArticleSelection selection, bool dropExisting)
    {
        var schema = selection.EffectiveDestinationSchema;
        var target = $"{TSql.QuoteName(schema)}.{TSql.QuoteName(selection.EffectiveDestinationTable)}";
        var sb = new StringBuilder();
        sb.AppendLine($"IF SCHEMA_ID({TSql.Literal(schema)}) IS NULL EXEC (N'CREATE SCHEMA {TSql.QuoteName(schema).Replace("'", "''")}');");
        if (dropExisting)
        {
            sb.AppendLine($"IF OBJECT_ID({TSql.Literal(target)}, N'U') IS NOT NULL DROP TABLE {target};");
        }

        sb.AppendLine($"IF OBJECT_ID({TSql.Literal(target)}, N'U') IS NULL");
        sb.AppendLine($"    CREATE TABLE {target}");
        sb.AppendLine("    (");
        var lines = DestinationColumns(source, selection).Select(ColumnDefinition).ToList();
        var keys = source.KeyColumns.Select(k => $"{TSql.QuoteName(k.Name)}{(k.KeyDescending ? " DESC" : string.Empty)}");
        lines.Add($"PRIMARY KEY {(source.KeyIsClustered ? "CLUSTERED" : "NONCLUSTERED")} ({string.Join(", ", keys)})");
        sb.AppendLine("        " + string.Join(",\n        ", lines));
        sb.Append("    );");
        return sb.ToString();
    }

    /// <summary>
    /// The columns a destination table gets: with no column filter every column (computed columns
    /// keep their definition); with one, the chosen columns and the primary key.
    /// </summary>
    public static IReadOnlyList<SyncColumn> DestinationColumns(SyncTableSchema source, ArticleSelection selection) =>
        selection.Columns is null
            ? source.Columns.Where(c => !c.IsColumnSet).ToList()
            : source.CopiedColumns(selection);

    /// <summary>A destination column as CREATE TABLE and ALTER TABLE … ADD write it.</summary>
    public static string ColumnDefinition(SyncColumn column)
    {
        var name = TSql.QuoteName(column.Name);
        if (column.IsComputed)
        {
            return $"{name} AS {column.ComputedDefinition}{(column.IsPersisted ? " PERSISTED" : string.Empty)}";
        }

        var sb = new StringBuilder($"{name} {column.TypeDeclaration}{column.CollateClause}");
        if (column.IsSparse)
        {
            sb.Append(" SPARSE");
        }

        if (column.IsIdentity)
        {
            sb.Append(CultureInfo.InvariantCulture, $" IDENTITY({column.IdentitySeed:0}, {column.IdentityIncrement:0})");
        }

        if (column.IsRowGuidColumn)
        {
            sb.Append(" ROWGUIDCOL");
        }

        sb.Append(column.IsNullable ? " NULL" : " NOT NULL");

        // A default that draws from a sequence would need the sequence at the destination too.
        if (!string.IsNullOrWhiteSpace(column.DefaultDefinition) &&
            !column.DefaultDefinition.Contains("NEXT VALUE FOR", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($" DEFAULT {column.DefaultDefinition}");
        }

        return sb.ToString();
    }

    private static ScriptStep TurnOnChangeTracking(ScriptTarget server, string database, int retentionDays)
    {
        var minutes = retentionDays * 1440;
        return StepFactory.Sql(server, database, $"Turn on Change Tracking in {database} (keeps changes {DescribeDays(retentionDays)})",
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID())
            BEGIN
                ALTER DATABASE CURRENT SET CHANGE_TRACKING = ON (CHANGE_RETENTION = {retentionDays} DAYS, AUTO_CLEANUP = ON);
                PRINT N'Change Tracking is on.';
            END
            ELSE IF (SELECT CASE retention_period_units WHEN 1 THEN retention_period / 60 WHEN 2 THEN retention_period
                            WHEN 3 THEN retention_period * 60 ELSE retention_period * 1440 END
                     FROM sys.change_tracking_databases WHERE database_id = DB_ID()) < {minutes}
            BEGIN
                ALTER DATABASE CURRENT SET CHANGE_TRACKING (CHANGE_RETENTION = {retentionDays} DAYS);
                PRINT N'Change Tracking was already on; it now keeps changes {DescribeDays(retentionDays)}.';
            END
            ELSE
                PRINT N'Change Tracking was already on, keeping changes at least as long as needed.';
            """);
    }

    /// <summary>The account the Sync Agent on a server's own computer signs in as with Windows sign-in.</summary>
    public const string LocalSystemAccount = @"NT AUTHORITY\SYSTEM";

    /// <summary>
    /// Lets the Sync Agent, signing in with Windows sign-in as <paramref name="account"/>, use a database: a login if
    /// it has none, a user, and db_owner, which covers reading changes, creating tables and writing rows. SQL Server
    /// doesn't let NT AUTHORITY\SYSTEM or a computer account (DOMAIN\COMPUTER$) into databases by default.
    /// Nothing changes for an account that is already a sysadmin or the database's owner.
    /// </summary>
    public static ScriptStep GrantAgentAccess(ScriptTarget server, string database, string account)
    {
        // EXEC (...) takes only strings and variables, so each statement is put together in @sql first.
        return StepFactory.Sql(server, database, $"Let the Sync Agent ({account}) use {database}",
            $"""
            DECLARE @login sysname = {TSql.Literal(account)}, @user sysname, @sql nvarchar(max);
            IF SUSER_ID(@login) IS NULL
            BEGIN
                SET @sql = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS;';
                EXEC sys.sp_executesql @sql;
            END;
            IF IS_SRVROLEMEMBER(N'sysadmin', @login) = 1
                PRINT N'It is a sysadmin, which covers every database.';
            ELSE
            BEGIN
                SET @user = (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@login));
                IF @user IS NULL
                BEGIN
                    SET @user = @login;
                    SET @sql = N'CREATE USER ' + QUOTENAME(@user) + N' FOR LOGIN ' + QUOTENAME(@login) + N';';
                    EXEC sys.sp_executesql @sql;
                END;
                IF @user = N'dbo'
                    PRINT N'It owns the database already.';
                ELSE IF IS_ROLEMEMBER(N'db_owner', @user) = 1
                    PRINT N'It is in db_owner already.';
                ELSE
                BEGIN
                    SET @sql = N'ALTER ROLE db_owner ADD MEMBER ' + QUOTENAME(@user) + N';';
                    EXEC sys.sp_executesql @sql;
                END;
            END;
            """);
    }

    private static ScriptStep AllowSnapshotIsolation(ScriptTarget server, string database) =>
        StepFactory.Sql(server, database, $"Allow snapshot isolation in {database}, so the engine reads consistent data",
            """
            IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) = 0
                ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
            ELSE
                PRINT N'Snapshot isolation was already allowed.';
            """);

    private static ScriptStep TrackTables(ScriptTarget server, string database, IReadOnlyList<(string Schema, string Table)> tables, bool onlyExisting = false)
    {
        var sb = new StringBuilder();
        foreach (var (schema, table) in tables)
        {
            var name = $"{TSql.QuoteName(schema)}.{TSql.QuoteName(table)}";
            sb.AppendLine($"IF {(onlyExisting ? $"OBJECT_ID({TSql.Literal(name)}, N'U') IS NOT NULL AND " : string.Empty)}NOT EXISTS (SELECT 1 FROM sys.change_tracking_tables WHERE object_id = OBJECT_ID({TSql.Literal(name)}))");
            sb.AppendLine($"    ALTER TABLE {name} ENABLE CHANGE_TRACKING;");
        }

        return StepFactory.Sql(server, database,
            tables.Count == 1 ? $"Track changes to {tables[0].Schema}.{tables[0].Table}" : $"Track changes to {tables.Count} tables in {database}",
            sb.ToString().TrimEnd());
    }

    private static string ForgetState(Guid groupId, Guid memberId) =>
        $"""
        IF OBJECT_ID(N'{SyncSql.StateTable}', N'U') IS NOT NULL
            DELETE FROM {SyncSql.StateTable} WHERE group_id = '{groupId}' AND member_id = '{memberId}';
        """;

    private static string ForgetConflicts(Guid groupId, Guid memberId) =>
        $"""
        IF OBJECT_ID(N'{SyncSql.ConflictTable}', N'U') IS NOT NULL
            DELETE FROM {SyncSql.ConflictTable} WHERE group_id = '{groupId}' AND member_id = '{memberId}';
        """;

    private static string DescribeDays(int days) => days == 1 ? "1 day" : $"{days} days";

    private static void Validate(IReadOnlyList<ArticleSelection> tables, int retentionDays, SyncDirection direction)
    {
        if (tables.Count == 0)
        {
            throw new ArgumentException("Choose at least one table.", nameof(tables));
        }

        if (retentionDays is < 1 or > MaxRetentionDays)
        {
            throw new ArgumentException($"Keep changes for 1 to {MaxRetentionDays} days.", nameof(retentionDays));
        }

        if (direction == SyncDirection.TwoWay && tables.FirstOrDefault(t => t.IsFiltered) is { } filtered)
        {
            throw new ArgumentException($"Two-way sync can't filter rows or columns ({filtered.QualifiedName}).", nameof(tables));
        }
    }
}
