using System.Text;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.SqlServer;

/// <summary>Reads table definitions for the Sync Engine and the wizards that set it up.</summary>
public static class SyncSchemaReader
{
    /// <summary>
    /// Reads the columns and primary keys of the given tables, in one round trip. Tables that don't
    /// exist are left out of the result.
    /// </summary>
    public static async Task<IReadOnlyList<SyncTableSchema>> ReadAsync(
        SqlConnection connection, IReadOnlyList<(string Schema, string Table)> tables, SqlTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (tables.Count == 0)
        {
            return [];
        }

        await using var command = new SqlCommand(BuildQuery(tables.Count), connection, transaction) { CommandTimeout = 120 };
        for (var i = 0; i < tables.Count; i++)
        {
            command.Parameters.AddWithValue($"@t{i}", $"{TSql.QuoteName(tables[i].Schema)}.{TSql.QuoteName(tables[i].Table)}");
        }

        var tableRows = new List<(int ObjectId, string Schema, string Name, bool MemoryOptimized, bool Temporal)>();
        var columns = new Dictionary<int, List<SyncColumn>>();
        var clustered = new Dictionary<int, bool>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tableRows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetByte(4) == 2));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var objectId = row.Int("object_id")!.Value;
            if (!columns.TryGetValue(objectId, out var list))
            {
                columns[objectId] = list = [];
            }

            list.Add(ReadColumn(row));
            if (row.Int("key_ordinal") is > 0)
            {
                clustered[objectId] = row.Bool("key_is_clustered");
            }
        }

        return tableRows.Select(t => new SyncTableSchema
        {
            Schema = t.Schema,
            Name = t.Name,
            ObjectId = t.ObjectId,
            Columns = columns.GetValueOrDefault(t.ObjectId) ?? [],
            KeyIsClustered = clustered.GetValueOrDefault(t.ObjectId, true),
            IsMemoryOptimized = t.MemoryOptimized,
            IsTemporal = t.Temporal,
        }).ToList();
    }

    /// <summary>Foreign keys among the given tables (a table referencing itself is left out).</summary>
    public static async Task<IReadOnlyList<TableDependency>> ReadDependenciesAsync(
        SqlConnection connection, IReadOnlyList<(string Schema, string Table)> tables, SqlTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (tables.Count < 2)
        {
            return [];
        }

        var ids = string.Join(", ", Enumerable.Range(0, tables.Count).Select(i => $"OBJECT_ID(@t{i})"));
        await using var command = new SqlCommand(
            $"""
            SELECT DISTINCT OBJECT_SCHEMA_NAME(fk.parent_object_id), OBJECT_NAME(fk.parent_object_id),
                OBJECT_SCHEMA_NAME(fk.referenced_object_id), OBJECT_NAME(fk.referenced_object_id)
            FROM sys.foreign_keys AS fk
            WHERE fk.parent_object_id IN ({ids}) AND fk.referenced_object_id IN ({ids})
              AND fk.parent_object_id <> fk.referenced_object_id;
            """, connection, transaction);
        for (var i = 0; i < tables.Count; i++)
        {
            command.Parameters.AddWithValue($"@t{i}", $"{TSql.QuoteName(tables[i].Schema)}.{TSql.QuoteName(tables[i].Table)}");
        }

        var result = new List<TableDependency>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new TableDependency(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return result;
    }

    /// <summary>
    /// The columns of tables (or table types) as <see cref="ReadColumn"/> reads them; the caller
    /// adds WHERE (on c.object_id) and ORDER BY c.object_id, c.column_id.
    /// </summary>
    internal const string ColumnSelect =
        """
        SELECT
            c.object_id,
            c.column_id,
            c.name,
            CASE WHEN ty.is_assembly_type = 1 THEN ty.name ELSE TYPE_NAME(c.system_type_id) END AS type_name,
            ty.is_assembly_type,
            c.max_length, c.precision, c.scale, c.is_nullable, c.collation_name,
            c.is_identity,
            CAST(ic.seed_value AS decimal(38, 0)) AS seed_value,
            CAST(ic.increment_value AS decimal(38, 0)) AS increment_value,
            c.is_computed, cc.definition AS computed_definition, cc.is_persisted,
            c.is_sparse, c.is_column_set, c.is_rowguidcol,
            dc.definition AS default_definition,
            pk.key_ordinal, pk.is_descending_key, pk.key_is_clustered
        FROM sys.columns AS c
        JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns AS ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints AS dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
        LEFT JOIN
        (
            SELECT i.object_id, ixc.column_id, ixc.key_ordinal, ixc.is_descending_key,
                CAST(CASE WHEN i.type = 1 THEN 1 ELSE 0 END AS bit) AS key_is_clustered
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ixc ON ixc.object_id = i.object_id AND ixc.index_id = i.index_id
            WHERE i.is_primary_key = 1 AND ixc.key_ordinal > 0
        ) AS pk ON pk.object_id = c.object_id AND pk.column_id = c.column_id
        """;

    internal static SyncColumn ReadColumn(ColumnMap row) => new()
    {
        Name = row.String("name")!,
        ColumnId = row.Int("column_id") ?? 0,
        TypeName = row.String("type_name")!,
        MaxLength = (short)(row.Int("max_length") ?? 0),
        Precision = (byte)(row.Int("precision") ?? 0),
        Scale = (byte)(row.Int("scale") ?? 0),
        IsNullable = row.Bool("is_nullable"),
        Collation = row.String("collation_name"),
        IsIdentity = row.Bool("is_identity"),
        IdentitySeed = row.Value("seed_value") is decimal seed ? seed : 1,
        IdentityIncrement = row.Value("increment_value") is decimal increment ? increment : 1,
        IsComputed = row.Bool("is_computed"),
        ComputedDefinition = row.String("computed_definition"),
        IsPersisted = row.Bool("is_persisted"),
        IsSparse = row.Bool("is_sparse"),
        IsColumnSet = row.Bool("is_column_set"),
        IsRowGuidColumn = row.Bool("is_rowguidcol"),
        IsClrType = row.Bool("is_assembly_type"),
        DefaultDefinition = row.String("default_definition"),
        KeyOrdinal = row.Int("key_ordinal") ?? 0,
        KeyDescending = row.Bool("is_descending_key"),
    };

    private static string BuildQuery(int count)
    {
        var ids = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            ids.Append(i == 0 ? string.Empty : ", ").Append($"OBJECT_ID(@t{i})");
        }

        return $"""
            SELECT t.object_id, s.name, t.name, t.is_memory_optimized, t.temporal_type
            FROM sys.tables AS t
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE t.object_id IN ({ids});

            {ColumnSelect}
            WHERE c.object_id IN ({ids})
            ORDER BY c.object_id, c.column_id;
            """;
    }
}
