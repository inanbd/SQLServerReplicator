using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.SqlServer;

/// <summary>Reads the conflicts merge replication recorded in a publication database.</summary>
public sealed class MergeConflictReader(ISqlConnectionFactory connections)
{
    private const int MaxDisplayLength = 2000;

    public async Task<IReadOnlyList<MergeConflict>> GetConflictsAsync(
        ServerRegistration server, string database, string publication, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        var clock = await ServerClock.ReadAsync(connection, cancellationToken);
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.MSmerge_conflicts_info', N'U') IS NOT NULL
                SELECT a.name AS article, OBJECT_SCHEMA_NAME(a.objid) AS source_schema, OBJECT_NAME(a.objid) AS source_table,
                       a.conflict_table, c.rowguid, c.origin_datasource, c.origin_datasource_id, c.conflict_type,
                       c.reason_text, c.MSrepl_create_time
                FROM dbo.MSmerge_conflicts_info AS c
                JOIN dbo.sysmergepublications AS p ON p.name = @publication
                JOIN dbo.sysmergearticles AS a ON a.nickname = c.tablenick AND a.pubid = p.pubid
                WHERE (c.pubid IS NULL OR c.pubid = p.pubid)
                  AND UPPER(p.publisher) = UPPER(@@SERVERNAME) AND p.publisher_db = DB_NAME()
                ORDER BY c.MSrepl_create_time DESC;
            """, connection);
        command.Parameters.Add(new SqlParameter("@publication", System.Data.SqlDbType.NVarChar, 128) { Value = publication });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var conflicts = new List<MergeConflict>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            conflicts.Add(new MergeConflict(
                Article: row.String("article")!,
                SourceSchema: row.String("source_schema") ?? "dbo",
                SourceTable: row.String("source_table") ?? row.String("article")!,
                ConflictTable: row.String("conflict_table"),
                RowGuid: row.Value("rowguid") is Guid rowGuid ? rowGuid : Guid.Empty,
                OriginDatasource: row.String("origin_datasource") ?? string.Empty,
                OriginDatasourceId: row.Value("origin_datasource_id") as Guid?,
                ConflictType: row.Int("conflict_type") ?? 0,
                Reason: row.String("reason_text"),
                Time: clock.At(row.DateTime("MSrepl_create_time"))));
        }

        return conflicts;
    }

    /// <summary>Reads the current (winning) row and the losing version, column by column.</summary>
    public async Task<MergeConflictDetail> GetDetailAsync(
        ServerRegistration server, string database, MergeConflict conflict, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);

        var source = await GetColumnsAsync(connection, conflict.SourceSchema, conflict.SourceTable, cancellationToken);
        var rowGuidColumn = source.FirstOrDefault(c => c.IsRowGuid)?.Name
            ?? throw new InvalidOperationException($"{conflict.QualifiedTable} has no ROWGUIDCOL column, so it isn't a merge article any more.");
        var sourceName = $"{TSql.QuoteName(conflict.SourceSchema)}.{TSql.QuoteName(conflict.SourceTable)}";
        var winning = await ReadRowAsync(connection,
            $"SELECT TOP (1) {SelectList(source)} FROM {sourceName} WHERE {TSql.QuoteName(rowGuidColumn)} = @rowguid;", conflict, cancellationToken);

        Dictionary<string, string?>? losing = null;
        var conflictColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (conflict.ConflictTable is { } conflictTable &&
            await ScalarAsync(connection, "SELECT OBJECT_ID(@name, N'U');", cancellationToken, ("@name", $"dbo.{TSql.QuoteName(conflictTable)}")) is not null)
        {
            var stored = await GetColumnsAsync(connection, "dbo", conflictTable, cancellationToken);
            conflictColumns.UnionWith(stored.Select(c => c.Name));
            losing = await ReadRowAsync(connection,
                $"SELECT TOP (1) {SelectList(stored)} FROM dbo.{TSql.QuoteName(conflictTable)} WHERE {TSql.QuoteName(rowGuidColumn)} = @rowguid" +
                (conflict.OriginDatasourceId is null ? ";" : " AND origin_datasource_id = @origin;"),
                conflict, cancellationToken);
        }

        var columns = source.Select(c => new ConflictColumnValue(
                c.Name,
                winning is null ? null : winning.GetValueOrDefault(c.Name),
                losing is null ? null : losing.GetValueOrDefault(c.Name),
                CanApply: conflictColumns.Contains(c.Name) && !c.IsRowGuid && !c.IsIdentity && !c.IsComputed && !c.IsRowVersion))
            .ToList();
        return new MergeConflictDetail(conflict, rowGuidColumn, winning is not null, losing is not null, columns);
    }

    private sealed record SourceColumn(string Name, bool IsRowGuid, bool IsIdentity, bool IsComputed, bool IsRowVersion, bool IsClrType, bool IsSystemType);

    /// <summary>
    /// The columns as this app can read them. Values of CLR types arrive as .NET objects that need the type's assembly,
    /// which isn't here. SQL Server's own ones (geography, geometry, hierarchyid) become their text, such as
    /// "POINT (4.9 52.4)"; types from a database's own assembly their bytes, which don't need that assembly to run.
    /// </summary>
    private static string SelectList(IEnumerable<SourceColumn> columns) => string.Join(", ", columns.Select(c =>
    {
        var name = TSql.QuoteName(c.Name);
        return !c.IsClrType ? name
            : c.IsSystemType ? $"CONVERT(nvarchar(max), {name}.ToString()) AS {name}"
            : $"CONVERT(varbinary(max), {name}) AS {name}";
    }));

    private static async Task<IReadOnlyList<SourceColumn>> GetColumnsAsync(SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT c.name, c.is_rowguidcol, c.is_identity, c.is_computed,
                   CAST(CASE WHEN c.system_type_id = 189 THEN 1 ELSE 0 END AS bit) AS is_rowversion,
                   t.is_assembly_type, CAST(CASE WHEN t.is_user_defined = 0 THEN 1 ELSE 0 END AS bit) AS is_system_type
            FROM sys.columns AS c
            JOIN sys.types AS t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@table))
            ORDER BY c.column_id;
            """, connection);
        command.Parameters.Add(new SqlParameter("@schema", System.Data.SqlDbType.NVarChar, 128) { Value = schema });
        command.Parameters.Add(new SqlParameter("@table", System.Data.SqlDbType.NVarChar, 128) { Value = table });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new List<SourceColumn>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            columns.Add(new SourceColumn(row.String("name")!, row.Bool("is_rowguidcol"), row.Bool("is_identity"), row.Bool("is_computed"), row.Bool("is_rowversion"),
                row.Bool("is_assembly_type"), row.Bool("is_system_type")));
        }

        return columns;
    }

    private static async Task<Dictionary<string, string?>?> ReadRowAsync(SqlConnection connection, string sql, MergeConflict conflict, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(new SqlParameter("@rowguid", System.Data.SqlDbType.UniqueIdentifier) { Value = conflict.RowGuid });
        if (conflict.OriginDatasourceId is { } origin)
        {
            command.Parameters.Add(new SqlParameter("@origin", System.Data.SqlDbType.UniqueIdentifier) { Value = origin });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            values[reader.GetName(i)] = Format(reader.IsDBNull(i) ? null : reader.GetValue(i));
        }

        return values;
    }

    /// <summary>Formats a value for display; NULL stays null.</summary>
    internal static string? Format(object? value)
    {
        var text = value switch
        {
            null => null,
            byte[] bytes => "0x" + Convert.ToHexString(bytes.Length > 64 ? bytes[..64] : bytes) + (bytes.Length > 64 ? "…" : string.Empty),
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

        return text is { Length: > MaxDisplayLength } ? text[..MaxDisplayLength] + "…" : text;
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull ? null : result;
    }
}
