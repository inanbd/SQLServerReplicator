using System.Text;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.SqlServer;

/// <summary>
/// Reads the objects of a database that the Sync Engine can copy besides the rows: procedures,
/// functions, views, triggers, types, sequences, synonyms, and the tables' indexes, constraints and
/// sequence defaults. Works on SQL Server 2016 and later and on Azure SQL Database, at any
/// compatibility level.
/// </summary>
public static class SyncObjectReader
{
    private const int TimeoutSeconds = 300;

    /// <summary>
    /// Whether the sign-in sees the definitions of the database's objects. Without the VIEW DEFINITION
    /// permission SQL Server leaves out objects, and returns no T-SQL for others, without an error: they'd
    /// look dropped or emptied.
    /// </summary>
    public static async Task<bool> CanReadDefinitionsAsync(SqlConnection connection, SqlTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        // The function reads the database's name as T-SQL would, so one with a dot or a space needs its brackets.
        await using var command = new SqlCommand("SELECT HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), N'DATABASE', N'VIEW DEFINITION');", connection, transaction)
        {
            CommandTimeout = TimeoutSeconds,
        };
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    /// <summary>
    /// Reads the catalog. Indexes, constraints, defaults and triggers are read for
    /// <paramref name="tables"/> (and indexes and triggers for every view); with null, for every table.
    /// </summary>
    public static async Task<SyncObjectCatalog> ReadAsync(
        SqlConnection connection, IReadOnlyList<(string Schema, string Table)>? tables = null, CancellationToken cancellationToken = default)
    {
        var count = tables?.Count ?? 0;
        await using var command = new SqlCommand(BuildQuery(tables is null ? null : count), connection) { CommandTimeout = TimeoutSeconds };
        for (var i = 0; i < count; i++)
        {
            command.Parameters.AddWithValue($"@t{i}", $"{TSql.QuoteName(tables![i].Schema)}.{TSql.QuoteName(tables[i].Table)}");
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var modules = new List<SyncModule>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var type = row.String("type")!.Trim();
            modules.Add(new SyncModule
            {
                Kind = type switch
                {
                    "P" or "PC" => SyncObjectKind.Procedure,
                    "V" => SyncObjectKind.View,
                    "TR" or "TA" => SyncObjectKind.Trigger,
                    _ => SyncObjectKind.Function,
                },
                Schema = row.String("schema_name")!,
                Name = row.String("name")!,
                TypeCode = type,
                Definition = row.String("definition"),
                IsEncrypted = row.Bool("is_encrypted"),
                UsesAnsiNulls = row.Bool("uses_ansi_nulls"),
                UsesQuotedIdentifier = row.Bool("uses_quoted_identifier"),
                IsSchemaBound = row.Bool("is_schema_bound"),
                IsNativelyCompiled = row.Bool("uses_native_compilation"),
                ParentSchema = row.String("parent_schema"),
                ParentName = row.String("parent_name"),
                ParentIsView = row.Bool("parent_is_view"),
                IsDisabled = row.Bool("is_disabled"),
                IsInsteadOf = row.Bool("is_instead_of"),
            });
        }

        // Types, then the columns, constraints and indexes of table types.
        await reader.NextResultAsync(cancellationToken);
        var types = new List<(int TableId, SyncUserType Type)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var isTable = row.Bool("is_table_type");
            var baseType = new SyncColumn
            {
                Name = "",
                TypeName = row.String("base_name") ?? "",
                MaxLength = (short)(row.Int("max_length") ?? 0),
                Precision = (byte)(row.Int("precision") ?? 0),
                Scale = (byte)(row.Int("scale") ?? 0),
            };
            types.Add((row.Int("type_table_object_id") ?? 0, new SyncUserType
            {
                Schema = row.String("schema_name")!,
                Name = row.String("name")!,
                IsTableType = isTable,
                BaseType = isTable ? null : baseType.TypeDeclaration,
                IsNullable = row.Bool("is_nullable"),
                IsClr = row.Bool("is_assembly_type"),
                IsMemoryOptimized = row.Bool("is_memory_optimized"),
            }));
        }

        await reader.NextResultAsync(cancellationToken);
        var typeColumns = new Dictionary<int, List<SyncColumn>>();
        var typeKeyClustered = new Dictionary<int, bool>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var objectId = row.Int("object_id")!.Value;
            Add(typeColumns, objectId, SyncSchemaReader.ReadColumn(row));
            if (row.Int("key_ordinal") is > 0)
            {
                typeKeyClustered[objectId] = row.Bool("key_is_clustered");
            }
        }

        await reader.NextResultAsync(cancellationToken);
        var typeConstraints = new Dictionary<int, List<string>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            Add(typeConstraints, reader.GetInt32(0), reader.GetString(1));
        }

        await reader.NextResultAsync(cancellationToken);
        var typeIndexes = new Dictionary<(int ObjectId, int IndexId), (string Clause, List<string> Columns)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var key = (row.Int("object_id")!.Value, row.Int("index_id")!.Value);
            if (!typeIndexes.TryGetValue(key, out var index))
            {
                var clustering = row.Int("type") == 1 ? "CLUSTERED" : "NONCLUSTERED";
                var clause = row.Bool("is_unique_constraint")
                    ? $"UNIQUE {clustering}"
                    : $"INDEX {TSql.QuoteName(row.String("name")!)}{(row.Bool("is_unique") ? " UNIQUE" : string.Empty)} {clustering}";
                typeIndexes[key] = index = (clause, []);
            }

            index.Columns.Add($"{TSql.QuoteName(row.String("column_name")!)}{(row.Bool("is_descending_key") ? " DESC" : " ASC")}");
        }

        var userTypes = types.Select(t =>
        {
            if (!t.Type.IsTableType)
            {
                return t.Type;
            }

            var columns = typeColumns.GetValueOrDefault(t.TableId) ?? [];
            var clauses = new List<string>();
            var keys = columns.Where(c => c.IsKey).OrderBy(c => c.KeyOrdinal).ToList();
            if (keys.Count > 0)
            {
                clauses.Add($"PRIMARY KEY {(typeKeyClustered.GetValueOrDefault(t.TableId, true) ? "CLUSTERED" : "NONCLUSTERED")} " +
                            $"({string.Join(", ", keys.Select(k => $"{TSql.QuoteName(k.Name)}{(k.KeyDescending ? " DESC" : " ASC")}"))})");
            }

            clauses.AddRange(typeIndexes.Where(i => i.Key.ObjectId == t.TableId).OrderBy(i => i.Key.IndexId)
                .Select(i => $"{i.Value.Clause} ({string.Join(", ", i.Value.Columns)})"));
            clauses.AddRange(typeConstraints.GetValueOrDefault(t.TableId) ?? []);
            return t.Type with { Columns = columns, Constraints = clauses };
        }).ToList();

        await reader.NextResultAsync(cancellationToken);
        var sequences = new List<SyncSequence>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var typeName = row.String("type_name")!;
            sequences.Add(new SyncSequence
            {
                Schema = row.String("schema_name")!,
                Name = row.String("name")!,
                TypeName = typeName is "decimal" or "numeric" ? $"{typeName}({row.Int("precision")},0)" : typeName,
                StartValue = Decimal(row, "start_value"),
                Increment = Decimal(row, "increment"),
                Minimum = Decimal(row, "minimum_value"),
                Maximum = Decimal(row, "maximum_value"),
                IsCycling = row.Bool("is_cycling"),
                CacheSize = !row.Bool("is_cached") ? 0 : row.Int("cache_size"),
                CurrentValue = Decimal(row, "current_value"),
            });
        }

        await reader.NextResultAsync(cancellationToken);
        var synonyms = new List<SyncSynonym>();
        while (await reader.ReadAsync(cancellationToken))
        {
            synonyms.Add(new SyncSynonym { Schema = reader.GetString(0), Name = reader.GetString(1), BaseObject = reader.GetString(2) });
        }

        // Indexes, then their columns.
        await reader.NextResultAsync(cancellationToken);
        var indexes = new List<(int ObjectId, int IndexId, SyncIndex Index)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            indexes.Add((row.Int("object_id")!.Value, row.Int("index_id")!.Value, new SyncIndex
            {
                TableSchema = row.String("table_schema")!,
                TableName = row.String("table_name")!,
                Name = row.String("name")!,
                Type = row.Int("type") switch
                {
                    1 => SyncIndexType.Clustered,
                    2 => SyncIndexType.Nonclustered,
                    5 => SyncIndexType.ClusteredColumnstore,
                    6 => SyncIndexType.NonclusteredColumnstore,
                    _ => SyncIndexType.Other,
                },
                TypeDescription = (row.String("type_desc") ?? "").Replace('_', ' '),
                IsUnique = row.Bool("is_unique"),
                IsUniqueConstraint = row.Bool("is_unique_constraint"),
                IgnoreDuplicateKeys = row.Bool("ignore_dup_key"),
                FillFactor = row.Int("fill_factor") ?? 0,
                IsDisabled = row.Bool("is_disabled"),
                Filter = row.String("filter_definition"),
            }));
        }

        await reader.NextResultAsync(cancellationToken);
        var indexKeys = new Dictionary<(int, int), List<SyncIndexColumn>>();
        var indexIncluded = new Dictionary<(int, int), List<string>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var key = (row.Int("object_id")!.Value, row.Int("index_id")!.Value);
            if (row.Int("key_ordinal") is > 0)
            {
                Add(indexKeys, key, new SyncIndexColumn(row.String("column_name")!, row.Bool("is_descending_key")));
            }
            else
            {
                // Included columns, and the columns of a columnstore index.
                Add(indexIncluded, key, row.String("column_name")!);
            }
        }

        var syncIndexes = indexes.Select(i => i.Index with
        {
            Keys = indexKeys.GetValueOrDefault((i.ObjectId, i.IndexId)) ?? [],
            Included = indexIncluded.GetValueOrDefault((i.ObjectId, i.IndexId)) ?? [],
        }).ToList();

        await reader.NextResultAsync(cancellationToken);
        var checks = new List<SyncCheckConstraint>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            checks.Add(new SyncCheckConstraint
            {
                TableSchema = row.String("table_schema")!,
                TableName = row.String("table_name")!,
                Name = row.String("name")!,
                Definition = row.String("definition") ?? "",
                IsDisabled = row.Bool("is_disabled"),
                IsNotTrusted = row.Bool("is_not_trusted"),
            });
        }

        // Foreign keys, then their columns.
        await reader.NextResultAsync(cancellationToken);
        var keys = new List<(int ObjectId, SyncForeignKey Key)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            keys.Add((row.Int("object_id")!.Value, new SyncForeignKey
            {
                TableSchema = row.String("table_schema")!,
                TableName = row.String("table_name")!,
                Name = row.String("name")!,
                Columns = [],
                ReferencedSchema = row.String("referenced_schema")!,
                ReferencedTable = row.String("referenced_table")!,
                ReferencedColumns = [],
                DeleteAction = (row.String("delete_action") ?? "NO_ACTION").Replace('_', ' '),
                UpdateAction = (row.String("update_action") ?? "NO_ACTION").Replace('_', ' '),
                IsDisabled = row.Bool("is_disabled"),
                IsNotTrusted = row.Bool("is_not_trusted"),
            }));
        }

        await reader.NextResultAsync(cancellationToken);
        var keyColumns = new Dictionary<int, List<(string Column, string Referenced)>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            Add(keyColumns, reader.GetInt32(0), (reader.GetString(1), reader.GetString(2)));
        }

        var foreignKeys = keys.Select(k =>
        {
            var columns = keyColumns.GetValueOrDefault(k.ObjectId) ?? [];
            return k.Key with { Columns = columns.Select(c => c.Column).ToList(), ReferencedColumns = columns.Select(c => c.Referenced).ToList() };
        }).ToList();

        await reader.NextResultAsync(cancellationToken);
        var defaults = new List<SyncSequenceDefault>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            defaults.Add(new SyncSequenceDefault
            {
                TableSchema = row.String("table_schema")!,
                TableName = row.String("table_name")!,
                Column = row.String("column_name")!,
                Name = row.String("name")!,
                Definition = row.String("definition")!,
                SequenceSchema = row.String("sequence_schema"),
                SequenceName = row.String("sequence_name"),
            });
        }

        await reader.NextResultAsync(cancellationToken);
        var dependencies = new List<SyncDependency>();
        while (await reader.ReadAsync(cancellationToken))
        {
            dependencies.Add(new SyncDependency(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4).Trim(),
                reader.GetString(5) switch
                {
                    "K" => SyncTablePart.CheckConstraint,
                    "D" => SyncTablePart.Default,
                    "C" => SyncTablePart.ComputedColumn,
                    "T" => SyncTablePart.Column,
                    _ => SyncTablePart.None,
                },
                reader.GetString(6)));
        }

        return new SyncObjectCatalog
        {
            Modules = modules,
            Types = userTypes,
            Sequences = sequences,
            Synonyms = synonyms,
            Indexes = syncIndexes,
            CheckConstraints = checks,
            ForeignKeys = foreignKeys,
            SequenceDefaults = defaults,
            Dependencies = dependencies,
        };
    }

    /// <summary>
    /// A cheap summary of the database's objects that changes whenever one is created, changed,
    /// dropped, switched on or off: the Sync Agent reads the whole catalog only when it changes.
    /// </summary>
    public static async Task<string> FingerprintAsync(SqlConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new SqlCommand(FingerprintQuery, connection) { CommandTimeout = TimeoutSeconds };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var parts = new object[reader.FieldCount];
        reader.GetValues(parts);
        return string.Join("|", parts.Select(p => p is DBNull ? "" : Convert.ToString(p, System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>The objects the Sync Agent noted as its own at this destination for one group member.</summary>
    public static Task<IReadOnlyList<SyncObjectRecord>> ReadRecordsAsync(
        SqlConnection connection, Guid groupId, Guid memberId, CancellationToken cancellationToken = default) =>
        ReadRecordsAsync(connection, "group_id = @group AND member_id = @member", groupId, memberId, cancellationToken);

    /// <summary>The objects the Sync Agent noted as its own at this destination for other group members.</summary>
    public static Task<IReadOnlyList<SyncObjectRecord>> ReadOtherRecordsAsync(
        SqlConnection connection, Guid groupId, Guid memberId, CancellationToken cancellationToken = default) =>
        ReadRecordsAsync(connection, "group_id <> @group OR member_id <> @member", groupId, memberId, cancellationToken);

    private static async Task<IReadOnlyList<SyncObjectRecord>> ReadRecordsAsync(
        SqlConnection connection, string where, Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"""
            IF OBJECT_ID(N'{SyncObjectSql.RecordTable}', N'U') IS NOT NULL
                SELECT kind, object_schema, object_name, parent FROM {SyncObjectSql.RecordTable}
                WHERE {where};
            """, connection) { CommandTimeout = TimeoutSeconds };
        command.Parameters.AddWithValue("@group", groupId);
        command.Parameters.AddWithValue("@member", memberId);
        var result = new List<SyncObjectRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (Enum.TryParse<SyncObjectKind>(reader.GetString(0), out var kind))
            {
                result.Add(new SyncObjectRecord(kind, reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        return result;
    }

    private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> map, TKey key, TValue value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        list.Add(value);
    }

    private static decimal Decimal(ColumnMap row, string column) => row.Value(column) is decimal value ? value : 0;

    private const string FingerprintQuery =
        """
        SELECT
            (SELECT COUNT_BIG(*) FROM sys.objects WHERE is_ms_shipped = 0),
            (SELECT CHECKSUM_AGG(CHECKSUM(object_id, name, schema_id, type, parent_object_id, modify_date)) FROM sys.objects WHERE is_ms_shipped = 0),
            (SELECT CHECKSUM_AGG(CHECKSUM(user_type_id, name, schema_id, system_type_id, max_length, precision, scale, is_nullable)) FROM sys.types WHERE is_user_defined = 1),
            (SELECT CHECKSUM_AGG(CHECKSUM(object_id, is_disabled)) FROM sys.triggers),
            (SELECT CHECKSUM_AGG(CHECKSUM(object_id, is_disabled, is_not_trusted)) FROM sys.foreign_keys),
            (SELECT CHECKSUM_AGG(CHECKSUM(object_id, is_disabled, is_not_trusted)) FROM sys.check_constraints),
            (SELECT CHECKSUM_AGG(CHECKSUM(object_id, index_id, name, is_disabled)) FROM sys.indexes WHERE object_id > 100),
            (SELECT CHECKSUM_AGG(CHECKSUM(schema_id, name)) FROM sys.schemas);
        """;

    private static string BuildQuery(int? tableCount)
    {
        // A null count means every table.
        string OnTables(string objectId)
        {
            if (tableCount is null)
            {
                return "1 = 1";
            }

            if (tableCount == 0)
            {
                return "1 = 0";
            }

            var ids = new StringBuilder();
            for (var i = 0; i < tableCount; i++)
            {
                ids.Append(i == 0 ? string.Empty : ", ").Append($"OBJECT_ID(@t{i})");
            }

            return $"{objectId} IN ({ids})";
        }

        return $"""
            SELECT s.name AS schema_name, o.name, o.type, m.definition,
                CAST(ISNULL(m.uses_ansi_nulls, 1) AS bit) AS uses_ansi_nulls,
                CAST(ISNULL(m.uses_quoted_identifier, 1) AS bit) AS uses_quoted_identifier,
                CAST(ISNULL(m.is_schema_bound, 0) AS bit) AS is_schema_bound,
                CAST(ISNULL(m.uses_native_compilation, 0) AS bit) AS uses_native_compilation,
                CAST(ISNULL(OBJECTPROPERTY(o.object_id, 'IsEncrypted'), 0) AS bit) AS is_encrypted,
                ps.name AS parent_schema, po.name AS parent_name,
                CAST(CASE WHEN po.type = 'V' THEN 1 ELSE 0 END AS bit) AS parent_is_view,
                CAST(ISNULL(tr.is_disabled, 0) AS bit) AS is_disabled,
                CAST(ISNULL(tr.is_instead_of_trigger, 0) AS bit) AS is_instead_of
            FROM sys.objects AS o
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            LEFT JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            LEFT JOIN sys.triggers AS tr ON tr.object_id = o.object_id
            LEFT JOIN sys.objects AS po ON po.object_id = o.parent_object_id AND o.type IN ('TR', 'TA')
            LEFT JOIN sys.schemas AS ps ON ps.schema_id = po.schema_id
            WHERE o.is_ms_shipped = 0
              AND o.type IN ('P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT', 'V', 'TR', 'TA')
              AND (o.type NOT IN ('TR', 'TA') OR (tr.parent_class = 1 AND (po.type = 'V' OR {OnTables("o.parent_object_id")})))
              AND s.name <> N'{SyncSql.StateSchema}'
              AND o.name NOT LIKE N'sp[_]MS%' AND o.name NOT LIKE N'MSmerge[_]%' AND o.name NOT LIKE N'syncobj[_]0x%'
            ORDER BY s.name, o.name;

            SELECT t.user_type_id, s.name AS schema_name, t.name, t.is_table_type, t.is_assembly_type, t.is_nullable,
                TYPE_NAME(t.system_type_id) AS base_name, t.max_length, t.precision, t.scale,
                CAST(ISNULL(tt.is_memory_optimized, 0) AS bit) AS is_memory_optimized, tt.type_table_object_id
            FROM sys.types AS t
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            LEFT JOIN sys.table_types AS tt ON tt.user_type_id = t.user_type_id
            WHERE t.is_user_defined = 1
            ORDER BY s.name, t.name;

            {SyncSchemaReader.ColumnSelect}
            WHERE c.object_id IN (SELECT type_table_object_id FROM sys.table_types)
            ORDER BY c.object_id, c.column_id;

            SELECT cc.parent_object_id, N'CHECK ' + cc.definition
            FROM sys.check_constraints AS cc
            WHERE cc.parent_object_id IN (SELECT type_table_object_id FROM sys.table_types)
            ORDER BY cc.parent_object_id, cc.object_id;

            SELECT i.object_id, i.index_id, i.name, i.type, i.is_unique, i.is_unique_constraint, c.name AS column_name, ic.is_descending_key
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id IN (SELECT type_table_object_id FROM sys.table_types)
              AND i.is_primary_key = 0 AND i.type IN (1, 2) AND ic.key_ordinal > 0
            ORDER BY i.object_id, i.index_id, ic.key_ordinal;

            SELECT s.name AS schema_name, q.name, TYPE_NAME(q.system_type_id) AS type_name, q.precision,
                CAST(q.start_value AS decimal(38, 0)) AS start_value, CAST(q.increment AS decimal(38, 0)) AS increment,
                CAST(q.minimum_value AS decimal(38, 0)) AS minimum_value, CAST(q.maximum_value AS decimal(38, 0)) AS maximum_value,
                q.is_cycling, q.is_cached, q.cache_size, CAST(q.current_value AS decimal(38, 0)) AS current_value
            FROM sys.sequences AS q
            JOIN sys.schemas AS s ON s.schema_id = q.schema_id
            WHERE q.is_ms_shipped = 0
            ORDER BY s.name, q.name;

            SELECT s.name, sy.name, sy.base_object_name
            FROM sys.synonyms AS sy
            JOIN sys.schemas AS s ON s.schema_id = sy.schema_id
            WHERE sy.is_ms_shipped = 0
            ORDER BY s.name, sy.name;

            SELECT i.object_id, i.index_id, s.name AS table_schema, o.name AS table_name, i.name, i.type, i.type_desc,
                i.is_unique, i.is_unique_constraint, i.ignore_dup_key, i.fill_factor, i.is_disabled, i.filter_definition
            FROM sys.indexes AS i
            JOIN sys.objects AS o ON o.object_id = i.object_id
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            WHERE i.is_primary_key = 0 AND i.type > 0 AND i.is_hypothetical = 0 AND o.is_ms_shipped = 0
              AND (o.type = 'V' OR (o.type = 'U' AND {OnTables("o.object_id")}))
            ORDER BY s.name, o.name, i.index_id;

            SELECT ic.object_id, ic.index_id, c.name AS column_name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
            FROM sys.index_columns AS ic
            JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            JOIN sys.objects AS o ON o.object_id = i.object_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.is_primary_key = 0 AND i.type > 0 AND i.is_hypothetical = 0 AND o.is_ms_shipped = 0
              AND (o.type = 'V' OR (o.type = 'U' AND {OnTables("o.object_id")}))
            ORDER BY ic.object_id, ic.index_id, CASE WHEN ic.key_ordinal > 0 THEN 0 ELSE 1 END, ic.key_ordinal, ic.index_column_id;

            SELECT s.name AS table_schema, o.name AS table_name, cc.name, cc.definition, cc.is_disabled, cc.is_not_trusted
            FROM sys.check_constraints AS cc
            JOIN sys.objects AS o ON o.object_id = cc.parent_object_id AND o.type = 'U'
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            WHERE cc.is_ms_shipped = 0 AND {OnTables("cc.parent_object_id")}
            ORDER BY s.name, o.name, cc.name;

            SELECT fk.object_id, s.name AS table_schema, o.name AS table_name, fk.name,
                rs.name AS referenced_schema, ro.name AS referenced_table,
                fk.delete_referential_action_desc AS delete_action, fk.update_referential_action_desc AS update_action,
                fk.is_disabled, fk.is_not_trusted
            FROM sys.foreign_keys AS fk
            JOIN sys.objects AS o ON o.object_id = fk.parent_object_id
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            JOIN sys.objects AS ro ON ro.object_id = fk.referenced_object_id
            JOIN sys.schemas AS rs ON rs.schema_id = ro.schema_id
            WHERE fk.is_ms_shipped = 0 AND ({OnTables("fk.parent_object_id")} OR {OnTables("fk.referenced_object_id")})
            ORDER BY s.name, o.name, fk.name;

            SELECT fkc.constraint_object_id, pc.name, rc.name
            FROM sys.foreign_key_columns AS fkc
            JOIN sys.foreign_keys AS fk ON fk.object_id = fkc.constraint_object_id
            JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE fk.is_ms_shipped = 0 AND ({OnTables("fk.parent_object_id")} OR {OnTables("fk.referenced_object_id")})
            ORDER BY fkc.constraint_object_id, fkc.constraint_column_id;

            SELECT s.name AS table_schema, o.name AS table_name, c.name AS column_name, dc.name, dc.definition,
                qs.name AS sequence_schema, q.name AS sequence_name
            FROM sys.default_constraints AS dc
            JOIN sys.objects AS o ON o.object_id = dc.parent_object_id AND o.type = 'U'
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            OUTER APPLY
            (
                SELECT TOP (1) d.referenced_id
                FROM sys.sql_expression_dependencies AS d
                JOIN sys.sequences AS sq ON sq.object_id = d.referenced_id
                WHERE d.referencing_id = dc.object_id
            ) AS used
            LEFT JOIN sys.sequences AS q ON q.object_id = used.referenced_id
            LEFT JOIN sys.schemas AS qs ON qs.schema_id = q.schema_id
            WHERE dc.definition LIKE N'%NEXT VALUE FOR%' AND {OnTables("dc.parent_object_id")}
            ORDER BY s.name, o.name, c.name;

            SELECT COALESCE(ps.name, rs.name), COALESCE(po.name, ro.name), COALESCE(ts.name, ys.name), COALESCE(t.name, y.name),
                CASE WHEN y.user_type_id IS NOT NULL THEN 'TY' ELSE t.type END,
                CASE WHEN po.object_id IS NOT NULL AND ro.type = 'C' THEN 'K' WHEN po.object_id IS NOT NULL THEN 'D' WHEN rc.column_id IS NOT NULL THEN 'C' ELSE '' END,
                COALESCE(CASE WHEN po.object_id IS NOT NULL THEN ro.name END, rc.name, N'')
            FROM sys.sql_expression_dependencies AS d
            JOIN sys.objects AS ro ON ro.object_id = d.referencing_id
            JOIN sys.schemas AS rs ON rs.schema_id = ro.schema_id
            LEFT JOIN sys.objects AS po ON ro.type IN ('D', 'C') AND po.object_id = ro.parent_object_id
            LEFT JOIN sys.schemas AS ps ON ps.schema_id = po.schema_id
            LEFT JOIN sys.columns AS rc ON ro.type = 'U' AND rc.object_id = ro.object_id AND rc.column_id = d.referencing_minor_id
            LEFT JOIN sys.objects AS t ON d.referenced_class = 1 AND t.object_id = d.referenced_id
            LEFT JOIN sys.schemas AS ts ON ts.schema_id = t.schema_id
            LEFT JOIN sys.types AS y ON d.referenced_class = 6 AND y.user_type_id = d.referenced_id
            LEFT JOIN sys.schemas AS ys ON ys.schema_id = y.schema_id
            WHERE d.referencing_class = 1 AND d.referenced_server_name IS NULL AND d.referenced_database_name IS NULL
              AND (t.object_id IS NOT NULL OR y.user_type_id IS NOT NULL) AND COALESCE(po.object_id, ro.object_id) <> ISNULL(t.object_id, 0)
            UNION
            SELECT os.name, o.name, ys.name, y.name, 'TY', 'T', c.name
            FROM sys.columns AS c
            JOIN sys.objects AS o ON o.object_id = c.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            JOIN sys.schemas AS os ON os.schema_id = o.schema_id
            JOIN sys.types AS y ON y.user_type_id = c.user_type_id AND y.is_user_defined = 1
            JOIN sys.schemas AS ys ON ys.schema_id = y.schema_id;
            """;
    }
}
