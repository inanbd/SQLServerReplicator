using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// What the Sync Engine knows about a destination's copies of the source tables from its last
/// successful run: per source table, the table's object id, its primary key, and for every column
/// the destination has from the source, the source column's id and a fingerprint of its definition.
/// Comparing that with the source shows what changed there since; columns the destination has that
/// aren't in it aren't the engine's and are never touched.
/// </summary>
public sealed class SyncKnownColumns
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public Dictionary<string, SyncKnownTable> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SyncKnownTable? Find(string schema, string table) => Tables.GetValueOrDefault(Key(schema, table));

    public void Set(string schema, string table, SyncKnownTable known) => Tables[Key(schema, table)] = known;

    /// <summary>
    /// What to note while a run's changes to the tables are made but the values of <paramref name="changes"/>'
    /// columns aren't copied yet: this record without those columns. A run that fails in between then finds
    /// them unknown, and fills them in; noted as they are, they would stay empty for good.
    /// </summary>
    public SyncKnownColumns WithoutFilled(IEnumerable<SyncTableColumnChanges> changes)
    {
        var result = new SyncKnownColumns();
        foreach (var (name, table) in Tables)
        {
            result.Tables[name] = table;
        }

        foreach (var change in changes)
        {
            if (change.Fill.Count == 0 || Find(change.Plan.Source.Schema, change.Plan.Source.Name) is not { } table)
            {
                continue;
            }

            // By name, and by id: a column that was renamed and made again is still noted under its old name.
            var columns = table.Columns
                .Where(c => !change.Fill.Any(f => string.Equals(f.Name, c.Key, StringComparison.OrdinalIgnoreCase) ||
                                                  (table.ObjectId == change.Plan.Source.ObjectId && f.ColumnId == c.Value.Id)))
                .ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);
            result.Set(change.Plan.Source.Schema, change.Plan.Source.Name, table with { Columns = columns });
        }

        return result;
    }

    /// <summary>This record without some tables, so a run that fails while making them again copies them next time.</summary>
    public SyncKnownColumns Without(IEnumerable<SyncTablePlan> tables)
    {
        var gone = tables.Select(t => Key(t.Source.Schema, t.Source.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new SyncKnownColumns();
        foreach (var (name, table) in Tables.Where(t => !gone.Contains(t.Key)))
        {
            result.Tables[name] = table;
        }

        return result;
    }

    public string Serialize() => JsonSerializer.Serialize(
        Tables.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(
            t => t.Key,
            t => new TableDto
            {
                ObjectId = t.Value.ObjectId,
                Key = [.. t.Value.Key],
                RowFilter = t.Value.RowFilter,
                Columns = t.Value.Columns.OrderBy(c => c.Value.Id).ToDictionary(c => c.Key, c => new ColumnDto { Id = c.Value.Id, Shape = c.Value.Shape }),
            }),
        Json);

    /// <summary>Reads a record written by <see cref="Serialize"/>; null for none, or for one this version can't read.</summary>
    public static SyncKnownColumns? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            var tables = JsonSerializer.Deserialize<Dictionary<string, TableDto>>(text, Json);
            if (tables is null)
            {
                return null;
            }

            var known = new SyncKnownColumns();
            foreach (var (name, table) in tables)
            {
                known.Tables[name] = new SyncKnownTable(
                    table.ObjectId,
                    table.Key ?? [],
                    (table.Columns ?? []).ToDictionary(c => c.Key, c => new SyncKnownColumn(c.Value.Id, c.Value.Shape ?? ""), StringComparer.OrdinalIgnoreCase),
                    table.RowFilter);
            }

            return known;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A short fingerprint of how a source column is defined at its destinations (type, collation,
    /// nullability, default, computed definition…), without its name, so a rename doesn't change it.
    /// </summary>
    public static string Shape(SyncColumn column)
    {
        var definition = SyncScriptBuilder.ColumnDefinition(column with { Name = "" });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition)), 0, 8);
    }

    private static string Key(string schema, string table) => $"{schema}.{table}";

    private sealed class TableDto
    {
        [JsonPropertyName("o")] public int ObjectId { get; set; }
        [JsonPropertyName("k")] public List<string>? Key { get; set; }
        [JsonPropertyName("c")] public Dictionary<string, ColumnDto>? Columns { get; set; }
        [JsonPropertyName("r")] public string? RowFilter { get; set; }
    }

    private sealed class ColumnDto
    {
        [JsonPropertyName("i")] public int Id { get; set; }
        [JsonPropertyName("s")] public string? Shape { get; set; }
    }
}

/// <param name="RowFilter">The row filter the destination's rows were copied with ("" for none); null when it wasn't recorded.</param>
public sealed record SyncKnownTable(int ObjectId, IReadOnlyList<string> Key, IReadOnlyDictionary<string, SyncKnownColumn> Columns, string? RowFilter = null);

public sealed record SyncKnownColumn(int Id, string Shape);

public enum SyncColumnChangeKind
{
    Add,

    /// <summary>ALTER COLUMN: a new type, collation or nullability.</summary>
    Alter,

    /// <summary>Dropped and added again, for changes ALTER COLUMN can't make (computed definitions, sparse, legacy LOB and CLR types).</summary>
    Replace,
    Rename,
    Drop,

    /// <summary>Only the column's default changed.</summary>
    Default,

    /// <summary>No change to the table: the column's values are filled in from the source.</summary>
    Fill,
}

/// <summary>One change to one destination column.</summary>
/// <param name="Source">The source column, as the destination should have it (null when dropped).</param>
/// <param name="Destination">The destination column as it is (null when added), under its old name when renamed.</param>
public sealed record SyncColumnChange(SyncColumnChangeKind Kind, SyncColumn? Source, SyncColumn? Destination, string Description)
{
    public string Name => Source?.Name ?? Destination!.Name;

    /// <summary>What was recorded about the column before; null for one the engine didn't know.</summary>
    public SyncKnownColumn? Was { get; init; }
}

/// <summary>The changes one destination table needs to match its source table again.</summary>
public sealed record SyncTableColumnChanges(SyncTablePlan Plan, SyncTableSchema Destination, IReadOnlyList<SyncColumnChange> Changes)
{
    public string TableName => $"{TSql.QuoteName(Destination.Schema)}.{TSql.QuoteName(Destination.Name)}";
    public string DisplayName => Destination.DisplayName;
    public bool ChangesTable => Changes.Any(c => c.Kind != SyncColumnChangeKind.Fill);

    /// <summary>The columns whose values are copied from the source for every row once the table has them.</summary>
    public IReadOnlyList<SyncColumn> Fill =>
        Changes.Where(c => c.Kind is SyncColumnChangeKind.Add or SyncColumnChangeKind.Replace or SyncColumnChangeKind.Fill &&
                           c.Source is { IsCopied: true, IsKey: false } &&
                           Plan.Columns.Any(p => string.Equals(p.Name, c.Source.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Source!)
            .ToList();

    /// <summary>
    /// NOT NULL columns that may still allow nulls when the rows arrive: those added allowing nulls, to be
    /// filled in first, and those whose empty rows get a value in this very run. Made NOT NULL afterwards.
    /// </summary>
    public IReadOnlyList<SyncColumn> MakeNotNull =>
        Changes.Where(c => c.Source is { } s && c.Kind switch
            {
                SyncColumnChangeKind.Add or SyncColumnChangeKind.Replace => SyncColumnPlanner.AddsNullableFirst(s),
                SyncColumnChangeKind.Alter or SyncColumnChangeKind.Fill =>
                    s is { IsNullable: false, IsComputed: false, IsRowVersion: false } && c.Destination is { IsNullable: true },
                _ => false,
            })
            .Select(c => c.Source!)
            .DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>How a destination's tables compare with the source's.</summary>
public sealed record SyncColumnComparison
{
    public IReadOnlyList<SyncTableColumnChanges> Tables { get; init; } = [];

    /// <summary>Why the destination must be copied again instead; null when column changes are enough.</summary>
    public string? CopyRequired { get; init; }

    /// <summary>What to record once the changes are made and the run succeeds.</summary>
    public SyncKnownColumns Known { get; init; } = new();

    public bool ChangesTables => Tables.Any(t => t.ChangesTable);

    /// <summary>
    /// The columns a destination can only change once its rows fit the new definition (a narrower type, a number
    /// instead of text): the source's rows were cleaned up first, and those changes may still be on their way.
    /// </summary>
    public IEnumerable<SyncColumnChange> Conversions =>
        Tables.SelectMany(t => t.Changes.Where(c => c is { Kind: SyncColumnChangeKind.Alter, Was: not null }));

    /// <summary>
    /// This comparison without its <see cref="Conversions"/>, which stay recorded as they were, so the next
    /// run finds them again, after this one brought the rows.
    /// </summary>
    public SyncColumnComparison Postpone()
    {
        var known = Known.Without([]);
        var tables = new List<SyncTableColumnChanges>();
        foreach (var table in Tables)
        {
            var later = table.Changes.Where(c => c is { Kind: SyncColumnChangeKind.Alter, Was: not null }).ToList();
            if (later.Count == 0)
            {
                tables.Add(table);
                continue;
            }

            var source = table.Plan.Source;
            var entry = known.Find(source.Schema, source.Name)!;
            var columns = new Dictionary<string, SyncKnownColumn>(entry.Columns, StringComparer.OrdinalIgnoreCase);
            foreach (var change in later)
            {
                columns[change.Source!.Name] = new SyncKnownColumn(change.Source.ColumnId, change.Was!.Shape);
            }

            known.Set(source.Schema, source.Name, entry with { Columns = columns });
            if (later.Count < table.Changes.Count)
            {
                tables.Add(table with { Changes = table.Changes.Except(later).ToList() });
            }
        }

        return this with { Tables = tables, Known = known };
    }

    /// <summary>
    /// The same with its <see cref="Conversions"/> made by dropping the column and adding it again, for a
    /// destination whose rows are all replaced anyway.
    /// </summary>
    public SyncColumnComparison ReplaceConverted() => this with
    {
        Tables = Tables.Select(t => t with
        {
            Changes = t.Changes.Select(c => c is { Kind: SyncColumnChangeKind.Alter, Was: not null } ? c with { Kind = SyncColumnChangeKind.Replace } : c).ToList(),
        }).ToList(),
    };
}

public enum SyncColumnDependentKind
{
    Default,

    /// <summary>An index (or unique constraint) with the column as a key or included column.</summary>
    Index,

    /// <summary>A filtered index whose filter uses the column.</summary>
    IndexFilter,
    Statistics,
    CheckConstraint,
    ForeignKey,
    ComputedColumn,

    /// <summary>A view or function created WITH SCHEMABINDING.</summary>
    Module,
}

/// <summary>
/// Something at the destination that uses a column and stops it being changed, dropped or renamed.
/// <paramref name="Name"/> is the index, constraint, statistics, computed column or module name;
/// <paramref name="OwnerSchema"/> and <paramref name="OwnerName"/> name the table it's on (for a
/// foreign key, its referencing table), or the module itself.
/// </summary>
/// <param name="OwnerType">The module's <c>sys.objects.type</c> (V, FN, IF, TF…); empty otherwise.</param>
public sealed record SyncColumnDependent(
    SyncColumnDependentKind Kind, string TableSchema, string TableName, string Column, string Name, string OwnerSchema, string OwnerName, string OwnerType = "")
{
    public bool IsOn(string schema, string table, string column) =>
        string.Equals(TableSchema, schema, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(TableName, table, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Column, column, StringComparison.OrdinalIgnoreCase);

    /// <summary>Indexes and their filters are one object.</summary>
    public (int, string, string, string) Identity =>
        (Kind == SyncColumnDependentKind.IndexFilter ? (int)SyncColumnDependentKind.Index : (int)Kind,
         OwnerSchema.ToUpperInvariant(), OwnerName.ToUpperInvariant(), Name.ToUpperInvariant());
}

/// <summary>Statistics someone created on a destination table (CREATE STATISTICS).</summary>
public sealed record SyncStatistics(string TableSchema, string TableName, string Name, IReadOnlyList<string> Columns, string? Filter, bool NoRecompute)
{
    private string Table => $"{TSql.QuoteName(TableSchema)}.{TSql.QuoteName(TableName)}";

    public string CreateSql() =>
        $"CREATE STATISTICS {TSql.QuoteName(Name)} ON {Table} ({string.Join(", ", Columns.Select(TSql.QuoteName))})" +
        (Filter is null ? string.Empty : $" WHERE {Filter}") +
        (NoRecompute ? " WITH NORECOMPUTE" : string.Empty) + ";";

    public string DropSql() => $"DROP STATISTICS {Table}.{TSql.QuoteName(Name)};";
}

/// <summary>What uses the columns of some destination tables, read by SyncColumnDependentReader.</summary>
public sealed record SyncColumnDependents
{
    public IReadOnlyList<SyncColumnDependent> Items { get; init; } = [];
    public IReadOnlyList<SyncStatistics> Statistics { get; init; } = [];
}

/// <summary>The T-SQL that brings a destination's tables in line with the source, run in one transaction.</summary>
public sealed record SyncColumnScript
{
    public IReadOnlyList<string> Statements { get; init; } = [];

    /// <summary>What changed, for the run's history, e.g. "Added column Discount to dbo.Orders".</summary>
    public IReadOnlyList<string> Changes { get; init; } = [];

    /// <summary>Copied objects were dropped on the way; the objects pass puts them back.</summary>
    public bool ObjectsDropped { get; init; }

    /// <summary>Something the person has to change first; nothing is run.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Works out how a destination follows column changes at the source without copying the data again:
/// new columns are added and filled in from the source, changed columns are altered, renamed columns
/// renamed and dropped columns dropped. Only columns the engine knows came from the source are
/// changed. A new primary key or identity column still needs a new copy.
/// </summary>
public static class SyncColumnPlanner
{
    /// <summary>
    /// Compares the source tables with their destination copies and with what the engine recorded
    /// last time (<paramref name="known"/>; null before the first record, when only missing columns
    /// are added). Destination tables that don't exist are left to the table check.
    /// </summary>
    /// <param name="definitionsVisible">
    /// Whether the source's sign-in may see the T-SQL of defaults and computed columns. SQL Server shows them
    /// as missing otherwise, which mustn't be taken for a change.
    /// </param>
    public static SyncColumnComparison Compare(
        IReadOnlyList<SyncTablePlan> plans, IReadOnlyList<SyncTableSchema> destinations, SyncKnownColumns? known, string database, bool definitionsVisible = true)
    {
        var tables = new List<SyncTableColumnChanges>();
        var record = new SyncKnownColumns();
        foreach (var plan in plans)
        {
            var source = plan.Source;
            var entry = known?.Find(source.Schema, source.Name);
            var destination = destinations.FirstOrDefault(d => d.Is(plan.Selection.EffectiveDestinationSchema, plan.Selection.EffectiveDestinationTable));
            if (destination is null)
            {
                if (entry is not null)
                {
                    record.Set(source.Schema, source.Name, entry);
                }

                continue;
            }

            var target = destination.DisplayName;
            var key = source.KeyColumns.Select(k => k.Name).ToList();
            if (entry is not null && !key.SequenceEqual(entry.Key, StringComparer.OrdinalIgnoreCase) &&
                !SameKeyRenamed(source, entry))
            {
                return Copy($"The primary key of {source.DisplayName} changed at the source. {database} can't follow that with column changes alone; copy the data again with the tables recreated.");
            }

            // Column ids only mean something while the source table is the same table.
            var sameTable = entry is not null && entry.ObjectId != 0 && entry.ObjectId == source.ObjectId;
            var changes = new List<SyncColumnChange>();
            var columns = new Dictionary<string, SyncKnownColumn>(StringComparer.OrdinalIgnoreCase);
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var defined in SyncScriptBuilder.DestinationColumns(source, plan.Selection))
            {
                var column = defined;
                if (!definitionsVisible)
                {
                    if (destination.Find(column.Name) is { } own)
                    {
                        column = column with
                        {
                            DefaultDefinition = own.DefaultDefinition,
                            ComputedDefinition = column.IsComputed ? own.ComputedDefinition : null,
                            IsPersisted = column.IsComputed ? own.IsPersisted : column.IsPersisted,
                        };
                    }

                    if (column is { IsComputed: true, ComputedDefinition: null })
                    {
                        continue; // Added when its definition can be read again.
                    }
                }

                var shape = SyncKnownColumns.Shape(column);
                columns[column.Name] = new SyncKnownColumn(column.ColumnId, shape);
                var was = entry?.Columns.GetValueOrDefault(column.Name);
                string? renamedFrom = null;
                if (was is null && sameTable)
                {
                    var old = entry!.Columns.FirstOrDefault(c => c.Value.Id == column.ColumnId && source.Find(c.Key) is null);
                    if (old.Value is not null)
                    {
                        (renamedFrom, was) = (old.Key, old.Value);
                    }
                }

                if (was is not null)
                {
                    matched.Add(renamedFrom ?? column.Name);
                }

                // The same name with another id is another column: the old one was renamed or dropped, and a new one took its name.
                var reused = sameTable && was is not null && was.Id != column.ColumnId;

                // After a rename, the destination column keeps its old name until the rename runs.
                var present = destination.Find(column.Name);
                SyncColumnChange? rename = null;
                if (renamedFrom is not null && present is null && destination.Find(renamedFrom) is { } before)
                {
                    rename = new SyncColumnChange(SyncColumnChangeKind.Rename, column, before, $"Renamed column {before.Name} to {column.Name} in {target}");
                    changes.Add(rename);
                    present = before;
                }

                if (present is null)
                {
                    if (column.IsIdentity || column.IsKey)
                    {
                        return Copy($"{source.DisplayName} has a new {(column.IsKey ? "primary key" : "identity")} column {column.Name} at the source. {database} can't follow that with column changes alone; copy the data again with the tables recreated.");
                    }

                    changes.Add(new SyncColumnChange(SyncColumnChangeKind.Add, column, null, $"Added column {column.Name} to {target}"));
                    continue;
                }

                if (entry is null)
                {
                    continue; // The first record: what's there is taken as it is.
                }

                var changedAtSource = was is null || reused || was.Shape != shape;
                if (!changedAtSource)
                {
                    continue;
                }

                if (column.IsKey || present.IsKey)
                {
                    if (reused || TypeDiffers(column, present) || column.IsKey != present.IsKey)
                    {
                        return Copy($"Key column {column.Name} of {source.DisplayName} changed at the source. {database} can't follow that with column changes alone; copy the data again with the tables recreated.");
                    }

                    continue;
                }

                if (column.IsIdentity != present.IsIdentity)
                {
                    return Copy($"Column {column.Name} of {source.DisplayName} {(column.IsIdentity ? "became" : "is no longer")} an identity column at the source. {database} can't follow that with column changes alone; copy the data again with the tables recreated.");
                }

                // A column that only took over the name gets its own values; the old one's aren't converted to its type.
                var differences = reused && column.IsCopied && present.IsCopied && TypeDiffers(column, present)
                    ? [new SyncColumnChange(SyncColumnChangeKind.Replace, column, present, $"Changed column {column.Name} in {target} (now {Describe(column)})")]
                    : Differences(column, present, target).Select(d => d with { Was = was }).ToList();
                if (rename is not null && differences.Any(d => d.Kind == SyncColumnChangeKind.Replace))
                {
                    // Renamed and changed so much it has to be made again: drop it and add the new one.
                    changes.Remove(rename);
                    changes.Insert(0, new SyncColumnChange(SyncColumnChangeKind.Drop, null, present, $"Dropped column {present.Name} from {target}"));
                    changes.Add(new SyncColumnChange(SyncColumnChangeKind.Add, column, null, $"Added column {column.Name} to {target}"));
                    continue;
                }

                changes.AddRange(differences);

                // A column the engine didn't know it had (for example one it added in a run that then
                // failed), or one that took another's name: its values may not match the source's.
                if ((was is null || reused) && column.IsCopied && !differences.Any(d => d.Kind == SyncColumnChangeKind.Replace))
                {
                    changes.Add(new SyncColumnChange(SyncColumnChangeKind.Fill, column, present, $"Filled in column {column.Name} of {target} from the source"));
                }
            }

            if (entry is not null)
            {
                foreach (var name in entry.Columns.Keys)
                {
                    if (!matched.Contains(name) && !columns.ContainsKey(name) && destination.Find(name) is { IsKey: false } gone)
                    {
                        changes.Insert(0, new SyncColumnChange(SyncColumnChangeKind.Drop, null, gone, $"Dropped column {gone.Name} from {target}"));
                    }
                }
            }

            record.Set(source.Schema, source.Name, new SyncKnownTable(source.ObjectId, key, columns, SyncTableRefresh.Normalize(plan.Selection.RowFilter)));
            if (changes.Count > 0)
            {
                tables.Add(new SyncTableColumnChanges(plan, destination, changes));
            }
        }

        return new SyncColumnComparison { Tables = tables, Known = record };

        static SyncColumnComparison Copy(string reason) => new() { CopyRequired = reason };
    }

    /// <summary>
    /// The statements that make the changes: what uses the changed columns at the destination is
    /// dropped first and created again afterwards (under the new names, for renamed columns), unless
    /// it used a column that's gone. Schema-bound views and functions the agent copied are dropped and
    /// left to the objects pass; anyone else's stop the change.
    /// </summary>
    public static SyncColumnScript Script(
        SyncColumnComparison comparison, SyncColumnDependents dependents, SyncObjectCatalog catalog, IReadOnlyList<SyncObjectRecord> records, string database)
    {
        var tables = comparison.Tables.Where(t => t.ChangesTable).ToList();
        var byTable = tables.ToDictionary(t => (t.Destination.Schema.ToUpperInvariant(), t.Destination.Name.ToUpperInvariant()));
        SyncTableColumnChanges? TableOf(string schema, string name) => byTable.GetValueOrDefault((schema.ToUpperInvariant(), name.ToUpperInvariant()));

        // What has to go before the columns change.
        var drop = new List<SyncColumnDependent>();
        var dropped = new HashSet<(int, string, string, string)>();
        var pending = new Queue<(string Schema, string Table, string Column, bool RenameOnly)>();
        foreach (var table in tables)
        {
            foreach (var change in table.Changes)
            {
                switch (change.Kind)
                {
                    case SyncColumnChangeKind.Alter or SyncColumnChangeKind.Replace or SyncColumnChangeKind.Drop:
                        pending.Enqueue((table.Destination.Schema, table.Destination.Name, change.Destination!.Name, false));
                        break;
                    case SyncColumnChangeKind.Rename:
                        pending.Enqueue((table.Destination.Schema, table.Destination.Name, change.Destination!.Name, true));
                        break;
                    case SyncColumnChangeKind.Default:
                        foreach (var item in dependents.Items.Where(d => d.Kind == SyncColumnDependentKind.Default && d.IsOn(table.Destination.Schema, table.Destination.Name, change.Destination!.Name)))
                        {
                            if (dropped.Add(item.Identity))
                            {
                                drop.Add(item);
                            }
                        }

                        break;
                }
            }
        }

        while (pending.TryDequeue(out var next))
        {
            foreach (var item in dependents.Items.Where(d => d.IsOn(next.Schema, next.Table, next.Column)))
            {
                // A rename carries indexes, statistics, defaults and foreign keys along.
                if (next.RenameOnly && item.Kind is not (SyncColumnDependentKind.CheckConstraint or SyncColumnDependentKind.ComputedColumn
                        or SyncColumnDependentKind.IndexFilter or SyncColumnDependentKind.Module))
                {
                    continue;
                }

                if (!dropped.Add(item.Identity))
                {
                    continue;
                }

                drop.Add(item);
                if (item.Kind == SyncColumnDependentKind.ComputedColumn)
                {
                    // What uses the computed column has to go too.
                    pending.Enqueue((item.OwnerSchema, item.OwnerName, item.Name, false));
                }
            }
        }

        var statements = new List<string>();
        var notes = new List<string>();
        var objectsDropped = false;

        // Views and functions bound to the columns, after the ones bound to those.
        foreach (var (module, uses) in BoundModules(drop, catalog))
        {
            if (!records.Any(r => r.Matches(new SyncObjectRecord(module.Kind, module.Schema, module.Name))))
            {
                var what = module.Kind == SyncObjectKind.View ? "view" : module.Kind.ToString().ToLowerInvariant();
                return new SyncColumnScript
                {
                    Problem = $"{module.Schema}.{module.Name} in {database} is a schema-bound {what} that uses {uses}, " +
                              $"so the column can't be changed to match the source. Drop the {what} or remove WITH SCHEMABINDING from it; the sync tries again on its next run.",
                };
            }

            statements.Add(SyncObjectSql.Drop(module.Kind, module.Schema, module.Name));
            objectsDropped = true;
        }

        // Indexes of a type the engine can't create again would be lost.
        foreach (var item in drop.Where(d => d.Kind is SyncColumnDependentKind.Index or SyncColumnDependentKind.IndexFilter))
        {
            if (FindIndex(catalog, item) is null or { Type: SyncIndexType.Other })
            {
                return new SyncColumnScript
                {
                    Problem = $"Index {item.Name} on {item.OwnerSchema}.{item.OwnerName} in {database} uses column {item.Column}, and the Sync Engine can't create that kind of index again " +
                              "after changing the column to match the source. Drop the index; the sync tries again on its next run.",
                };
            }
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.ForeignKey))
        {
            statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} DROP CONSTRAINT {TSql.QuoteName(item.Name)};");
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.Statistics))
        {
            statements.Add($"DROP STATISTICS {Table(item.OwnerSchema, item.OwnerName)}.{TSql.QuoteName(item.Name)};");
        }

        foreach (var item in drop.Where(d => d.Kind is SyncColumnDependentKind.Index or SyncColumnDependentKind.IndexFilter).DistinctBy(d => d.Identity))
        {
            statements.Add(FindIndex(catalog, item)!.DropSql());
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.CheckConstraint))
        {
            statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} DROP CONSTRAINT {TSql.QuoteName(item.Name)};");
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.ComputedColumn))
        {
            // A computed column the change itself drops or replaces is dropped there.
            if (TableOf(item.OwnerSchema, item.OwnerName)?.Changes.Any(c => c.Kind is SyncColumnChangeKind.Replace or SyncColumnChangeKind.Drop &&
                    string.Equals(c.Destination?.Name, item.Name, StringComparison.OrdinalIgnoreCase)) != true)
            {
                statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} DROP COLUMN {TSql.QuoteName(item.Name)};");
            }
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.Default))
        {
            statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} DROP CONSTRAINT {TSql.QuoteName(item.Name)};");
            if (catalog.SequenceDefaults.Any(s => string.Equals(s.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
            {
                objectsDropped = true;
            }
        }

        // The columns: drops first, so a renamed or new column can take a dropped one's name.
        foreach (var table in tables)
        {
            var name = table.TableName;
            // Computed columns first: they may use a column that goes too.
            foreach (var change in table.Changes.Where(c => c.Kind is SyncColumnChangeKind.Drop or SyncColumnChangeKind.Replace)
                         .OrderByDescending(c => c.Destination!.IsComputed))
            {
                statements.Add($"ALTER TABLE {name} DROP COLUMN {TSql.QuoteName(change.Destination!.Name)};");
            }

            foreach (var change in table.Changes.Where(c => c.Kind == SyncColumnChangeKind.Rename))
            {
                var from = $"{TSql.QuoteName(table.Destination.Schema)}.{TSql.QuoteName(table.Destination.Name)}.{TSql.QuoteName(change.Destination!.Name)}";
                statements.Add($"EXEC sys.sp_rename {TSql.Literal(from)}, {TSql.Literal(change.Source!.Name)}, 'COLUMN';");
            }

            foreach (var change in table.Changes.Where(c => c.Kind == SyncColumnChangeKind.Alter))
            {
                statements.AddRange(AlterColumn(name, change.Source!, change.Destination!));
            }

            foreach (var change in table.Changes.Where(c => c.Kind is SyncColumnChangeKind.Add or SyncColumnChangeKind.Replace))
            {
                var column = change.Source!;
                statements.Add($"ALTER TABLE {name} ADD {SyncScriptBuilder.ColumnDefinition(AddsNullableFirst(column) ? column with { IsNullable = true } : column)};");
            }
        }

        // Then what was dropped on the way, under the columns' new names, unless it used a column that's gone.
        var gone = new HashSet<(string, string, string)>(
            tables.SelectMany(t => t.Changes.Where(c => c.Kind == SyncColumnChangeKind.Drop)
                .Select(c => (t.Destination.Schema.ToUpperInvariant(), t.Destination.Name.ToUpperInvariant(), c.Destination!.Name.ToUpperInvariant()))));
        bool Gone(string schema, string table, string column) => gone.Contains((schema.ToUpperInvariant(), table.ToUpperInvariant(), column.ToUpperInvariant()));
        string NewName(string schema, string table, string column) =>
            TableOf(schema, table)?.Changes.FirstOrDefault(c => c.Kind == SyncColumnChangeKind.Rename &&
                                                                string.Equals(c.Destination!.Name, column, StringComparison.OrdinalIgnoreCase))?.Source!.Name ?? column;
        string Renamed(string schema, string table, string definition)
        {
            foreach (var rename in TableOf(schema, table)?.Changes.Where(c => c.Kind == SyncColumnChangeKind.Rename) ?? [])
            {
                definition = definition.Replace(TSql.QuoteName(rename.Destination!.Name), TSql.QuoteName(rename.Source!.Name), StringComparison.OrdinalIgnoreCase);
            }

            return definition;
        }

        bool Lost(SyncColumnDependent item, string what)
        {
            var uses = dependents.Items.Where(d => d.Identity == item.Identity).ToList();
            var column = uses.FirstOrDefault(d => Gone(d.TableSchema, d.TableName, d.Column));
            if (column is null)
            {
                return false;
            }

            notes.Add($"Dropped {what} {item.Name} on {item.OwnerSchema}.{item.OwnerName}, which used column {column.Column}");
            return true;
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.ComputedColumn))
        {
            var table = TableOf(item.OwnerSchema, item.OwnerName);
            if (table?.Changes.Any(c => c.Kind is SyncColumnChangeKind.Replace or SyncColumnChangeKind.Drop &&
                                        string.Equals(c.Destination?.Name, item.Name, StringComparison.OrdinalIgnoreCase)) == true)
            {
                continue;
            }

            // The source's definition when it's one of the source's columns; otherwise the destination's own.
            var fromSource = table is null ? null : SyncScriptBuilder.DestinationColumns(table.Plan.Source, table.Plan.Selection)
                .FirstOrDefault(c => c.IsComputed && string.Equals(c.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (fromSource is not null)
            {
                statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} ADD {SyncScriptBuilder.ColumnDefinition(fromSource)};");
            }
            else if (table?.Destination.Find(item.Name) is { IsComputed: true } own && !Lost(item, "computed column"))
            {
                var column = own with { ComputedDefinition = Renamed(item.OwnerSchema, item.OwnerName, own.ComputedDefinition ?? "") };
                statements.Add($"ALTER TABLE {Table(item.OwnerSchema, item.OwnerName)} ADD {SyncScriptBuilder.ColumnDefinition(column)};");
            }
        }

        // Defaults: the source's, or the destination's sequence default when the source's draws from a sequence too.
        var defaulted = new HashSet<(string, string, string)>();
        foreach (var table in tables)
        {
            var columns = table.Changes.Where(c => c.Kind is SyncColumnChangeKind.Alter or SyncColumnChangeKind.Default).Select(c => c.Source!.Name)
                .Concat(drop.Where(d => d.Kind == SyncColumnDependentKind.Default && d.IsOn(table.Destination.Schema, table.Destination.Name, d.Column))
                    .Where(d => !Gone(d.TableSchema, d.TableName, d.Column) &&
                                !table.Changes.Any(c => c.Kind == SyncColumnChangeKind.Replace && string.Equals(c.Destination!.Name, d.Column, StringComparison.OrdinalIgnoreCase)))
                    .Select(d => NewName(d.TableSchema, d.TableName, d.Column)));
            foreach (var name in columns.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!defaulted.Add((table.Destination.Schema.ToUpperInvariant(), table.Destination.Name.ToUpperInvariant(), name.ToUpperInvariant())) ||
                    table.Plan.Source.Find(name) is not { } source)
                {
                    continue;
                }

                if (PlainDefault(source) is { } definition)
                {
                    statements.Add($"ALTER TABLE {table.TableName} ADD DEFAULT {definition} FOR {TSql.QuoteName(name)};");
                }
                else if (source.DefaultDefinition is not null &&
                         drop.FirstOrDefault(d => d.Kind == SyncColumnDependentKind.Default && d.IsOn(table.Destination.Schema, table.Destination.Name, OldName(table, name))) is { } old &&
                         catalog.SequenceDefaults.FirstOrDefault(s => string.Equals(s.Name, old.Name, StringComparison.OrdinalIgnoreCase)) is { } sequence)
                {
                    statements.Add((sequence with { Column = name }).CreateSql());
                }
            }
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.CheckConstraint))
        {
            if (catalog.CheckConstraints.FirstOrDefault(c => Same(c.TableSchema, c.TableName, c.Name, item)) is { } check && !Lost(item, "check constraint"))
            {
                statements.Add((check with { Definition = Renamed(item.OwnerSchema, item.OwnerName, check.Definition) }).CreateSql());
            }
        }

        foreach (var item in drop.Where(d => d.Kind is SyncColumnDependentKind.Index or SyncColumnDependentKind.IndexFilter).DistinctBy(d => d.Identity))
        {
            var index = FindIndex(catalog, item)!;
            if (Lost(item, index.IsUniqueConstraint ? "unique constraint" : "index"))
            {
                continue;
            }

            var renamed = index with
            {
                Keys = index.Keys.Select(k => k with { Name = NewName(index.TableSchema, index.TableName, k.Name) }).ToList(),
                Included = index.Included.Select(i => NewName(index.TableSchema, index.TableName, i)).ToList(),
                Filter = index.Filter is null ? null : Renamed(index.TableSchema, index.TableName, index.Filter),
            };
            statements.Add(renamed.CreateSql());
            if (index.IsDisabled)
            {
                statements.Add($"ALTER INDEX {TSql.QuoteName(index.Name)} ON {Table(index.TableSchema, index.TableName)} DISABLE;");
            }
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.Statistics))
        {
            if (dependents.Statistics.FirstOrDefault(s => Same(s.TableSchema, s.TableName, s.Name, item)) is { } statistics && !Lost(item, "statistics"))
            {
                statements.Add((statistics with
                {
                    Columns = statistics.Columns.Select(c => NewName(statistics.TableSchema, statistics.TableName, c)).ToList(),
                    Filter = statistics.Filter is null ? null : Renamed(statistics.TableSchema, statistics.TableName, statistics.Filter),
                }).CreateSql());
            }
        }

        foreach (var item in Unique(drop, SyncColumnDependentKind.ForeignKey))
        {
            if (catalog.ForeignKeys.FirstOrDefault(f => Same(f.TableSchema, f.TableName, f.Name, item)) is { } key && !Lost(item, "foreign key"))
            {
                statements.Add((key with
                {
                    Columns = key.Columns.Select(c => NewName(key.TableSchema, key.TableName, c)).ToList(),
                    ReferencedColumns = key.ReferencedColumns.Select(c => NewName(key.ReferencedSchema, key.ReferencedTable, c)).ToList(),
                }).CreateSql());
            }
        }

        return new SyncColumnScript
        {
            Statements = statements,
            Changes = [.. tables.SelectMany(t => t.Changes.Where(c => c.Kind != SyncColumnChangeKind.Fill).Select(c => c.Description)), .. notes],
            ObjectsDropped = objectsDropped,
        };

        static string OldName(SyncTableColumnChanges table, string name) =>
            table.Changes.FirstOrDefault(c => c.Kind == SyncColumnChangeKind.Rename && string.Equals(c.Source!.Name, name, StringComparison.OrdinalIgnoreCase))?.Destination!.Name ?? name;
    }

    /// <summary>
    /// A NOT NULL column without a plain default can't be added to a table that has rows: it's added
    /// allowing nulls, filled in, and then made NOT NULL.
    /// </summary>
    public static bool AddsNullableFirst(SyncColumn column) =>
        column is { IsNullable: false, IsComputed: false, IsRowVersion: false } && PlainDefault(column) is null;

    /// <summary>
    /// What to record for a destination that has the source's rows already (a restored backup, say): the tables and
    /// columns it really has. A run then copies the tables it doesn't have and fills in the missing columns.
    /// </summary>
    public static SyncKnownColumns Present(IReadOnlyList<SyncTablePlan> plans, IReadOnlyList<SyncTableSchema> destinations)
    {
        var known = new SyncKnownColumns();
        foreach (var plan in plans)
        {
            var source = plan.Source;
            if (destinations.FirstOrDefault(d => d.Is(plan.Selection.EffectiveDestinationSchema, plan.Selection.EffectiveDestinationTable)) is not { } destination)
            {
                continue;
            }

            known.Set(source.Schema, source.Name, new SyncKnownTable(
                source.ObjectId,
                source.KeyColumns.Select(k => k.Name).ToList(),
                SyncScriptBuilder.DestinationColumns(source, plan.Selection)
                    .Where(c => destination.Find(c.Name) is not null)
                    .ToDictionary(c => c.Name, c => new SyncKnownColumn(c.ColumnId, SyncKnownColumns.Shape(c)), StringComparer.OrdinalIgnoreCase),
                SyncTableRefresh.Normalize(plan.Selection.RowFilter)));
        }

        return known;
    }

    /// <summary>
    /// The changes that make columns NOT NULL once every row has a value. <paramref name="table"/> is the
    /// destination table as it is now; <paramref name="hasNulls"/> says which columns still have empty rows.
    /// </summary>
    public static SyncTableColumnChanges NotNullChanges(SyncTableColumnChanges changes, SyncTableSchema table, IReadOnlyCollection<string> hasNulls) =>
        new(changes.Plan, table, changes.MakeNotNull
            .Select(c => table.Find(c.Name))
            .OfType<SyncColumn>()
            .Where(c => c.IsNullable && !hasNulls.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
            .Select(c => new SyncColumnChange(SyncColumnChangeKind.Alter, c with { IsNullable = false }, c, $"Made column {c.Name} in {table.DisplayName} NOT NULL"))
            .ToList());

    /// <summary>
    /// The schema-bound modules in the way of changing columns, with what each of them uses, in the order they
    /// can be dropped in: SQL Server refuses to drop one while another is bound to it.
    /// </summary>
    private static List<((SyncObjectKind Kind, string Schema, string Name) Module, string Uses)> BoundModules(IReadOnlyList<SyncColumnDependent> drop, SyncObjectCatalog catalog)
    {
        var found = new Dictionary<string, ((SyncObjectKind Kind, string Schema, string Name) Module, string Uses)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in drop.Where(d => d.Kind == SyncColumnDependentKind.Module))
        {
            var kind = item.OwnerType.Trim() switch
            {
                "V" => SyncObjectKind.View,
                "P" => SyncObjectKind.Procedure,
                "TR" => SyncObjectKind.Trigger,
                _ => SyncObjectKind.Function,
            };
            found.TryAdd(Name(item.OwnerSchema, item.OwnerName),
                ((kind, item.OwnerSchema, item.OwnerName), $"column {item.Column} of {item.TableSchema}.{item.TableName}"));
        }

        var modules = catalog.Modules.Where(m => m.IsSchemaBound && m.Kind != SyncObjectKind.Trigger).DistinctBy(m => Name(m.Schema, m.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(m => Name(m.Schema, m.Name), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<((SyncObjectKind Kind, string Schema, string Name) Module, string Uses)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in found.Keys.ToList())
        {
            Visit(name);
        }

        return ordered;

        void Visit(string name)
        {
            if (!visited.Add(name))
            {
                return;
            }

            var (module, _) = found[name];
            foreach (var dependency in catalog.Dependencies.Where(d => string.Equals(Name(d.ReferencedSchema, d.ReferencedName), name, StringComparison.OrdinalIgnoreCase)))
            {
                if (modules.TryGetValue(Name(dependency.Schema, dependency.Name), out var user))
                {
                    found.TryAdd(Name(user.Schema, user.Name), ((user.Kind, user.Schema, user.Name), $"{module.Schema}.{module.Name}, which uses a column that changes"));
                    Visit(Name(user.Schema, user.Name));
                }
            }

            ordered.Add(found[name]);
        }

        static string Name(string schema, string name) => $"{schema}\u0001{name}";
    }

    /// <summary>A default the destination table gets as it is; defaults that draw from a sequence are left to the objects pass.</summary>
    private static string? PlainDefault(SyncColumn column) =>
        string.IsNullOrWhiteSpace(column.DefaultDefinition) || column.DefaultDefinition.Contains("NEXT VALUE FOR", StringComparison.OrdinalIgnoreCase)
            ? null
            : column.DefaultDefinition;

    /// <summary>What it takes to turn a destination column into the source's.</summary>
    private static List<SyncColumnChange> Differences(SyncColumn source, SyncColumn destination, string target)
    {
        var changes = new List<SyncColumnChange>();
        var describe = $"Changed column {source.Name} in {target}";
        if (source.IsComputed || destination.IsComputed)
        {
            if (!(source.IsComputed && destination.IsComputed &&
                  string.Equals(source.ComputedDefinition, destination.ComputedDefinition, StringComparison.Ordinal) &&
                  source.IsPersisted == destination.IsPersisted))
            {
                changes.Add(new SyncColumnChange(SyncColumnChangeKind.Replace, source, destination,
                    source.IsComputed ? $"{describe} (now computed as {source.ComputedDefinition})" : $"{describe} (now {Describe(source)})"));
            }

            return changes;
        }

        if (source.IsRowVersion || destination.IsRowVersion || source.IsClrType || destination.IsClrType || IsLegacyLob(source) || IsLegacyLob(destination) ||
            source.IsSparse != destination.IsSparse)
        {
            if (TypeDiffers(source, destination) || source.IsSparse != destination.IsSparse)
            {
                changes.Add(new SyncColumnChange(SyncColumnChangeKind.Replace, source, destination, $"{describe} (now {Describe(source)})"));
                return changes;
            }
        }
        else if (TypeDiffers(source, destination) || !string.Equals(source.Collation, destination.Collation, StringComparison.OrdinalIgnoreCase) ||
                 source.IsNullable != destination.IsNullable || source.IsRowGuidColumn != destination.IsRowGuidColumn)
        {
            changes.Add(new SyncColumnChange(SyncColumnChangeKind.Alter, source, destination, $"{describe} (now {Describe(source)})"));
        }

        if (!string.Equals(PlainDefault(source), PlainDefault(destination), StringComparison.Ordinal))
        {
            if (changes.Count == 0)
            {
                changes.Add(new SyncColumnChange(SyncColumnChangeKind.Default, source, destination,
                    PlainDefault(source) is { } definition ? $"Changed the default of column {source.Name} in {target} to {definition}" : $"Removed the default of column {source.Name} in {target}"));
            }
        }

        return changes;
    }

    private static IEnumerable<string> AlterColumn(string table, SyncColumn source, SyncColumn destination)
    {
        var column = TSql.QuoteName(source.Name);
        var type = $"{source.TypeDeclaration}{source.CollateClause}";
        if (TypeDiffers(source, destination) || !string.Equals(source.Collation, destination.Collation, StringComparison.OrdinalIgnoreCase) ||
            source.IsNullable != destination.IsNullable)
        {
            // A row somebody wrote at a two-way destination may have no value yet; the column then keeps allowing nulls.
            yield return source.IsNullable
                ? $"ALTER TABLE {table} ALTER COLUMN {column} {type} NULL;"
                : $"IF EXISTS (SELECT 1 FROM {table} WHERE {column} IS NULL)\n    ALTER TABLE {table} ALTER COLUMN {column} {type} NULL;\n" +
                  $"ELSE\n    ALTER TABLE {table} ALTER COLUMN {column} {type} NOT NULL;";
        }

        if (source.IsRowGuidColumn != destination.IsRowGuidColumn)
        {
            yield return $"ALTER TABLE {table} ALTER COLUMN {column} {(source.IsRowGuidColumn ? "ADD" : "DROP")} ROWGUIDCOL;";
        }
    }

    private static string Describe(SyncColumn column) =>
        $"{column.TypeDeclaration}{(column.IsNullable ? string.Empty : " NOT NULL")}";

    private static bool TypeDiffers(SyncColumn a, SyncColumn b) =>
        !string.Equals(a.TypeDeclaration, b.TypeDeclaration, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyLob(SyncColumn column) => column.TypeName is "text" or "ntext" or "image";

    /// <summary>The key's columns kept their ids (they were renamed, not replaced).</summary>
    private static bool SameKeyRenamed(SyncTableSchema source, SyncKnownTable entry) =>
        entry.ObjectId == source.ObjectId && source.ObjectId != 0 &&
        source.KeyColumns.Count == entry.Key.Count &&
        source.KeyColumns.Select(k => k.ColumnId).SequenceEqual(entry.Key.Select(k => entry.Columns.GetValueOrDefault(k)?.Id ?? -1));

    private static IEnumerable<SyncColumnDependent> Unique(IEnumerable<SyncColumnDependent> items, SyncColumnDependentKind kind) =>
        items.Where(d => d.Kind == kind).DistinctBy(d => d.Identity);

    private static SyncIndex? FindIndex(SyncObjectCatalog catalog, SyncColumnDependent item) =>
        catalog.Indexes.FirstOrDefault(i => Same(i.TableSchema, i.TableName, i.Name, item));

    private static bool Same(string schema, string table, string name, SyncColumnDependent item) =>
        string.Equals(schema, item.OwnerSchema, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(table, item.OwnerName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase);

    private static string Table(string schema, string name) => $"{TSql.QuoteName(schema)}.{TSql.QuoteName(name)}";
}
