using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.SqlServer;

/// <summary>
/// Reads what uses the columns of some tables and would stop them being altered, dropped or
/// renamed: defaults, indexes, statistics, check constraints, foreign keys (from either side),
/// computed columns and schema-bound views and functions.
/// </summary>
public static class SyncColumnDependentReader
{
    public static async Task<SyncColumnDependents> ReadAsync(
        SqlConnection connection, IReadOnlyList<(string Schema, string Table)> tables, SqlTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (tables.Count == 0)
        {
            return new SyncColumnDependents();
        }

        await using var command = new SqlCommand(BuildQuery(tables.Count), connection, transaction) { CommandTimeout = 300 };
        for (var i = 0; i < tables.Count; i++)
        {
            command.Parameters.AddWithValue($"@t{i}", $"{TSql.QuoteName(tables[i].Schema)}.{TSql.QuoteName(tables[i].Table)}");
        }

        var items = new List<SyncColumnDependent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            items.Add(new SyncColumnDependent(
                row.String("kind") switch
                {
                    "D" => SyncColumnDependentKind.Default,
                    "I" => SyncColumnDependentKind.Index,
                    "X" => SyncColumnDependentKind.IndexFilter,
                    "S" => SyncColumnDependentKind.Statistics,
                    "K" => SyncColumnDependentKind.CheckConstraint,
                    "F" => SyncColumnDependentKind.ForeignKey,
                    "C" => SyncColumnDependentKind.ComputedColumn,
                    _ => SyncColumnDependentKind.Module,
                },
                row.String("table_schema")!, row.String("table_name")!, row.String("column_name")!, row.String("name")!,
                row.String("owner_schema")!, row.String("owner_name")!, row.String("owner_type")?.Trim() ?? ""));
        }

        var statistics = new List<(int ObjectId, int StatsId, string Schema, string Table, string Name, string? Filter, bool NoRecompute)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            statistics.Add((row.Int("object_id")!.Value, row.Int("stats_id")!.Value, row.String("table_schema")!, row.String("table_name")!,
                row.String("name")!, row.String("filter_definition"), row.Bool("no_recompute")));
        }

        var columns = new Dictionary<(int, int), List<string>>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetInt32(0), reader.GetInt32(1));
            if (!columns.TryGetValue(key, out var list))
            {
                columns[key] = list = [];
            }

            list.Add(reader.GetString(2));
        }

        return new SyncColumnDependents
        {
            Items = items,
            Statistics = statistics.Select(s => new SyncStatistics(s.Schema, s.Table, s.Name, columns.GetValueOrDefault((s.ObjectId, s.StatsId)) ?? [], s.Filter, s.NoRecompute)).ToList(),
        };
    }

    private static string BuildQuery(int count)
    {
        var ids = string.Join(", ", Enumerable.Range(0, count).Select(i => $"OBJECT_ID(@t{i})"));
        return $"""
            SELECT 'D' AS kind, s.name AS table_schema, t.name AS table_name, c.name AS column_name, dc.name,
                s.name AS owner_schema, t.name AS owner_name, '' AS owner_type
            FROM sys.default_constraints AS dc
            JOIN sys.tables AS t ON t.object_id = dc.parent_object_id
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE dc.parent_object_id IN ({ids})
            UNION ALL
            SELECT 'I', s.name, t.name, c.name, i.name, s.name, t.name, ''
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            JOIN sys.tables AS t ON t.object_id = i.object_id
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE i.is_primary_key = 0 AND i.type > 0 AND i.is_hypothetical = 0 AND i.object_id IN ({ids})
            UNION ALL
            SELECT 'S', s.name, t.name, c.name, st.name, s.name, t.name, ''
            FROM sys.stats AS st
            JOIN sys.stats_columns AS sc ON sc.object_id = st.object_id AND sc.stats_id = st.stats_id
            JOIN sys.columns AS c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            JOIN sys.tables AS t ON t.object_id = st.object_id
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE st.user_created = 1 AND st.object_id IN ({ids})
            UNION ALL
            SELECT 'F', rs.name, rt.name, rc.name, fk.name, ps.name, pt.name, ''
            FROM sys.foreign_key_columns AS fkc
            JOIN sys.foreign_keys AS fk ON fk.object_id = fkc.constraint_object_id
            JOIN sys.tables AS rt ON rt.object_id = fkc.referenced_object_id
            JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
            JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            JOIN sys.tables AS pt ON pt.object_id = fkc.parent_object_id
            JOIN sys.schemas AS ps ON ps.schema_id = pt.schema_id
            WHERE fkc.referenced_object_id IN ({ids})
            UNION ALL
            SELECT 'F', ps.name, pt.name, pc.name, fk.name, ps.name, pt.name, ''
            FROM sys.foreign_key_columns AS fkc
            JOIN sys.foreign_keys AS fk ON fk.object_id = fkc.constraint_object_id
            JOIN sys.tables AS pt ON pt.object_id = fkc.parent_object_id
            JOIN sys.schemas AS ps ON ps.schema_id = pt.schema_id
            JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            WHERE fkc.parent_object_id IN ({ids})
            UNION ALL
            SELECT
                CASE
                    WHEN d.referencing_class_desc = 'INDEX' THEN 'X'
                    WHEN d.referencing_id = d.referenced_id THEN 'C'
                    WHEN o.type = 'C' THEN 'K'
                    ELSE 'M'
                END,
                s.name, t.name, c.name,
                CASE
                    WHEN d.referencing_class_desc = 'INDEX' THEN ix.name
                    WHEN d.referencing_id = d.referenced_id THEN COL_NAME(d.referencing_id, d.referencing_minor_id)
                    ELSE o.name
                END,
                CASE WHEN o.type = 'C' THEN s.name ELSE os.name END,
                CASE WHEN o.type = 'C' THEN t.name ELSE o.name END,
                o.type
            FROM sys.sql_expression_dependencies AS d
            JOIN sys.tables AS t ON t.object_id = d.referenced_id
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            JOIN sys.columns AS c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
            JOIN sys.objects AS o ON o.object_id = d.referencing_id
            JOIN sys.schemas AS os ON os.schema_id = o.schema_id
            LEFT JOIN sys.indexes AS ix ON d.referencing_class_desc = 'INDEX' AND ix.object_id = d.referencing_id AND ix.index_id = d.referencing_minor_id
            WHERE d.referenced_minor_id > 0 AND d.is_schema_bound_reference = 1 AND d.referenced_id IN ({ids})
              AND (d.referencing_class_desc <> 'INDEX' OR ix.name IS NOT NULL)
              AND (d.referencing_id <> d.referenced_id OR d.referencing_class_desc = 'INDEX' OR d.referencing_minor_id > 0);

            SELECT st.object_id, st.stats_id, s.name AS table_schema, t.name AS table_name, st.name, st.filter_definition, st.no_recompute
            FROM sys.stats AS st
            JOIN sys.tables AS t ON t.object_id = st.object_id
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE st.user_created = 1 AND st.object_id IN ({ids});

            SELECT sc.object_id, sc.stats_id, c.name
            FROM sys.stats_columns AS sc
            JOIN sys.stats AS st ON st.object_id = sc.object_id AND st.stats_id = sc.stats_id
            JOIN sys.columns AS c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            WHERE st.user_created = 1 AND st.object_id IN ({ids})
            ORDER BY sc.object_id, sc.stats_id, sc.stats_column_id;
            """;
    }
}
