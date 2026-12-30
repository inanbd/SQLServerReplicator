using System.Globalization;
using System.Text.RegularExpressions;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// An object the Sync Agent made or changed at a destination, as it notes it in
/// <see cref="SyncObjectSql.RecordTable"/>. It only ever drops objects it noted.
/// </summary>
/// <param name="Parent">For indexes, constraints, defaults and triggers: the table, as schema.table; otherwise empty.</param>
public sealed record SyncObjectRecord(SyncObjectKind Kind, string Schema, string Name, string Parent = "")
{
    public bool Matches(SyncObjectRecord other) =>
        Kind == other.Kind &&
        string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Parent, other.Parent, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What happens to the agent's notes when a step succeeds.</summary>
public enum SyncObjectNote
{
    /// <summary>The object is the agent's: note it.</summary>
    Keep,

    /// <summary>The object is gone: remove the note.</summary>
    Forget,

    /// <summary>Removed only to be made again: leave the note as it is.</summary>
    Leave,
}

/// <summary>One object to drop, create or change, as T-SQL batches run one after another.</summary>
public sealed record SyncObjectStep
{
    public required SyncObjectRecord Object { get; init; }

    /// <summary>e.g. "procedure dbo.GetOrders" or "index IX_Date on dbo.Orders".</summary>
    public required string Description { get; init; }
    public required IReadOnlyList<string> Statements { get; init; }
    public SyncObjectNote Note { get; init; } = SyncObjectNote.Keep;

    /// <summary>The settings procedures, functions, views and triggers keep from when they're made.</summary>
    public bool AnsiNulls { get; init; } = true;
    public bool QuotedIdentifier { get; init; } = true;
}

/// <summary>An object that isn't copied, or couldn't be, and why.</summary>
public sealed record SyncObjectIssue(string Object, string Reason)
{
    public override string ToString() => $"{Object}: {Reason}";
}

/// <summary>What one destination needs so its objects match the source's.</summary>
public sealed record SyncObjectPlan
{
    /// <summary>Schemas the new objects go in; they're created when missing.</summary>
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>In order: what uses something is dropped before it.</summary>
    public IReadOnlyList<SyncObjectStep> Drops { get; init; } = [];

    /// <summary>In order: what something uses is made before it.</summary>
    public IReadOnlyList<SyncObjectStep> Creates { get; init; } = [];

    /// <summary>Notes about objects that are gone and no longer wanted.</summary>
    public IReadOnlyList<SyncObjectRecord> Stale { get; init; } = [];

    /// <summary>Copies the destination already had and that are the agent's from now on (see <see cref="SyncObjectPlanRequest.AlreadyInSync"/>).</summary>
    public IReadOnlyList<SyncObjectRecord> Adopted { get; init; } = [];

    /// <summary>Objects the destination doesn't get, with the reason.</summary>
    public IReadOnlyList<SyncObjectIssue> Skipped { get; init; } = [];

    /// <summary>How many objects the destination should have from the source.</summary>
    public int Wanted { get; init; }

    public bool HasWork => Drops.Count > 0 || Creates.Count > 0 || Stale.Count > 0 || Adopted.Count > 0;
}

/// <summary>Which objects a pass deals with.</summary>
public enum SyncObjectStage
{
    /// <summary>Everything.</summary>
    All,

    /// <summary>
    /// Before a destination's tables are created: types and functions only, so computed columns
    /// that use a function can be made. Nothing is dropped, except what stops a function being changed:
    /// the pass after the copy makes that again.
    /// </summary>
    BeforeTables,
}

public sealed record SyncObjectPlanRequest
{
    public required SyncObjectOptions Options { get; init; }
    public bool TwoWay { get; init; }

    /// <summary>The destination's number in the group (from 1); places two-way sequences in their own range.</summary>
    public int MemberIndex { get; init; } = 1;
    public required IReadOnlyList<SyncTablePlan> Tables { get; init; }
    public required SyncObjectCatalog Source { get; init; }
    public required SyncObjectCatalog Destination { get; init; }
    public IReadOnlyList<SyncObjectRecord> Records { get; init; } = [];

    /// <summary>What the agent made at this destination for other sync groups.</summary>
    public IReadOnlyList<SyncObjectRecord> OtherRecords { get; init; } = [];

    /// <summary>
    /// The person said that the destination already has the source's data (a restored backup, say), so
    /// objects there that are identical to the source's are copies of them.
    /// </summary>
    public bool AlreadyInSync { get; init; }
    public SyncObjectStage Stage { get; init; } = SyncObjectStage.All;
}

/// <summary>
/// Works out what a destination needs so the objects a sync group copies match the source: what to
/// create, what changed and is changed with it, and what the agent made earlier that the source no
/// longer has (or the group no longer takes) and is dropped. Objects the agent didn't make are never
/// changed or dropped, whatever their name: they're reported instead. A copy whose source can't be read
/// any more stays as it is.
/// </summary>
public static partial class SyncObjectPlanner
{
    // The order objects are made in; they're dropped in the reverse order.
    private const int RankType = 1;
    private const int RankSequence = 2;
    private const int RankSynonym = 3;
    private const int RankModule = 4;
    private const int RankIndex = 5;
    private const int RankCheck = 6;
    private const int RankDefault = 7;
    private const int RankTrigger = 8;
    private const int RankForeignKey = 9;

    private sealed record Item(SyncObjectStep Step, int Rank);

    public static SyncObjectPlan Plan(SyncObjectPlanRequest request)
    {
        // Something at the destination can be in the way of a change. Then everything is planned again
        // knowing that: one more object to move aside, or one change less, can matter to other objects.
        var obstacles = new Obstacles();
        while (true)
        {
            var planner = new Planner(request, obstacles);
            var plan = planner.Run();
            if (!planner.FindObstacles())
            {
                return plan;
            }
        }
    }

    /// <summary>
    /// Before a destination's tables are emptied or recreated for a new copy: drops the foreign keys
    /// and check constraints the agent made on them (they're made again after the copy) and the
    /// schema-bound views and functions it made that use them, which would stop a table being dropped.
    /// </summary>
    public static IReadOnlyList<SyncObjectStep> BeforeCopy(
        IReadOnlyList<SyncTablePlan> tables, SyncObjectCatalog destination, IReadOnlyList<SyncObjectRecord> records)
    {
        var steps = new List<Item>();
        var tableKeys = tables.Select(t => Key(t.Selection.EffectiveDestinationSchema, t.Selection.EffectiveDestinationTable)).ToHashSet();
        bool Ours(SyncObjectRecord record) => records.Any(record.Matches);

        foreach (var fk in destination.ForeignKeys.Where(f => tableKeys.Contains(Key(f.TableSchema, f.TableName)) || tableKeys.Contains(Key(f.ReferencedSchema, f.ReferencedTable))))
        {
            var record = new SyncObjectRecord(SyncObjectKind.ForeignKey, fk.TableSchema, fk.Name, Parent(fk.TableSchema, fk.TableName));
            if (Ours(record))
            {
                steps.Add(new Item(DropStep(record, DescribeOn("foreign key", fk.Name, fk.TableSchema, fk.TableName), SyncObjectNote.Leave), RankForeignKey));
            }
        }

        foreach (var check in destination.CheckConstraints.Where(c => tableKeys.Contains(Key(c.TableSchema, c.TableName))))
        {
            var record = new SyncObjectRecord(SyncObjectKind.CheckConstraint, check.TableSchema, check.Name, Parent(check.TableSchema, check.TableName));
            if (Ours(record))
            {
                steps.Add(new Item(DropStep(record, DescribeOn("check constraint", check.Name, check.TableSchema, check.TableName), SyncObjectNote.Leave), RankCheck));
            }
        }

        // Schema-bound modules that use the tables, and the schema-bound modules that use those.
        var modules = destination.Modules.Where(m => m.Kind != SyncObjectKind.Trigger).ToDictionary(m => Key(m.Schema, m.Name));
        var used = new HashSet<string>(tableKeys);
        var blocking = new List<SyncModule>();
        bool added;
        do
        {
            added = false;
            foreach (var dependency in destination.Dependencies)
            {
                var key = Key(dependency.Schema, dependency.Name);
                if (used.Contains(Key(dependency.ReferencedSchema, dependency.ReferencedName)) &&
                    modules.TryGetValue(key, out var module) && module.IsSchemaBound && used.Add(key))
                {
                    blocking.Add(module);
                    added = true;
                }
            }
        }
        while (added);

        foreach (var module in DependentsFirst(blocking, destination.Dependencies))
        {
            var record = new SyncObjectRecord(module.Kind, module.Schema, module.Name);
            if (Ours(record))
            {
                steps.Add(new Item(DropStep(record, Describe(module), SyncObjectNote.Leave), RankModule));
            }
        }

        return steps.OrderByDescending(s => s.Rank).Select(s => s.Step).ToList();
    }

    public static string Describe(SyncModule module) =>
        module.Kind == SyncObjectKind.Trigger
            ? $"trigger {module.Schema}.{module.Name} on {module.ParentSchema}.{module.ParentName}"
            : $"{module.Kind.DisplayName()} {module.Schema}.{module.Name}";

    private static string DescribeOn(string what, string name, string schema, string table) => $"{what} {name} on {schema}.{table}";

    private static string Key(string schema, string name) => $"{schema}\u0001{name}".ToUpperInvariant();

    private static string Key(SyncObjectRecord record) => $"{record.Kind}\u0001{Key(record.Schema, record.Name)}\u0001{record.Parent.ToUpperInvariant()}";

    private static string Parent(string schema, string table) => $"{schema}.{table}";

    private static string Table(string schema, string table) => $"{TSql.QuoteName(schema)}.{TSql.QuoteName(table)}";

    private static SyncObjectStep DropStep(SyncObjectRecord record, string description, SyncObjectNote note)
    {
        string? table = null;
        if (record.Parent.Length > 0)
        {
            // Parent is schema.table as noted; the schema is the record's own.
            table = Table(record.Schema, record.Parent[(record.Schema.Length + 1)..]);
        }

        return new SyncObjectStep
        {
            Object = record,
            Description = description,
            Statements = [SyncObjectSql.Drop(record.Kind, record.Schema, record.Name, table)],
            Note = note,
        };
    }

    /// <summary>Modules ordered so that what uses another comes first.</summary>
    private static IEnumerable<SyncModule> DependentsFirst(IReadOnlyList<SyncModule> modules, IReadOnlyList<SyncDependency> dependencies) =>
        DependenciesFirst(modules, m => (m.Schema, m.Name), dependencies).Reverse();

    /// <summary>Items ordered so that what another uses comes first; cycles keep the given order.</summary>
    private static IReadOnlyList<T> DependenciesFirst<T>(IReadOnlyList<T> items, Func<T, (string Schema, string Name)> name, IReadOnlyList<SyncDependency> dependencies)
    {
        var byKey = new Dictionary<string, T>();
        foreach (var item in items)
        {
            var (schema, n) = name(item);
            byKey.TryAdd(Key(schema, n), item);
        }

        var uses = dependencies
            .GroupBy(d => Key(d.Schema, d.Name))
            .ToDictionary(g => g.Key, g => g.Select(d => Key(d.ReferencedSchema, d.ReferencedName)).Distinct().ToList());
        var result = new List<T>();
        var state = new Dictionary<string, int>(); // 1 = visiting, 2 = done

        void Visit(string key)
        {
            if (state.TryGetValue(key, out var s))
            {
                return; // Done, or a cycle.
            }

            state[key] = 1;
            foreach (var used in uses.GetValueOrDefault(key) ?? [])
            {
                if (byKey.ContainsKey(used))
                {
                    Visit(used);
                }
            }

            state[key] = 2;
            result.Add(byKey[key]);
        }

        foreach (var item in items)
        {
            var (schema, n) = name(item);
            Visit(Key(schema, n));
        }

        return result;
    }

    [GeneratedRegex(@"\[((?:[^\]]|\]\])+)\]")]
    private static partial Regex BracketedName();

    /// <summary>The bracketed names in a definition as SQL Server stores it, e.g. the columns of <c>([Quantity]&gt;(0))</c>.</summary>
    private static IEnumerable<string> NamesIn(string? definition) =>
        definition is null ? [] : BracketedName().Matches(definition).Select(m => m.Groups[1].Value.Replace("]]", "]"));

    /// <summary>Something at the destination that stops what it uses from being changed or dropped.</summary>
    private sealed record Blocker(SyncObjectRecord Object, string Description, int Rank, SyncTablePart Part = SyncTablePart.None);

    /// <summary>What earlier rounds of planning found in the way at the destination.</summary>
    private sealed class Obstacles
    {
        /// <summary>Copies to drop and make again around a change, by key.</summary>
        public Dictionary<string, Blocker> Moved { get; } = [];

        /// <summary>Copies that can't be changed or dropped, by key, with the reason.</summary>
        public Dictionary<string, string> Stuck { get; } = [];
    }

    private sealed class Planner(SyncObjectPlanRequest request, Obstacles obstacles)
    {
        private readonly SyncObjectOptions _options = request.Options;
        private readonly SyncObjectCatalog _source = request.Source;
        private readonly SyncObjectCatalog _destination = request.Destination;
        private readonly bool _all = request.Stage == SyncObjectStage.All;

        private readonly List<Item> _drops = [];
        private readonly List<Item> _creates = [];
        private readonly List<SyncObjectIssue> _skipped = [];
        private readonly List<SyncObjectRecord> _wanted = [];
        private readonly List<SyncObjectRecord> _adopted = [];

        // Still at the source, but they can't be copied now: the copies made earlier stay as they are.
        private readonly HashSet<string> _kept = [];
        private readonly HashSet<string> _schemas = new(StringComparer.OrdinalIgnoreCase);

        // Modules the destination gets, by key; the views changed in a way that drops their indexes; and those
        // of them that are dropped and made again, which drops their triggers too.
        private readonly Dictionary<string, SyncModule> _wantedModules = [];
        private readonly HashSet<string> _rebuiltViews = [];
        private readonly HashSet<string> _remadeViews = [];
        private readonly List<SyncObjectRecord> _altered = [];

        private Dictionary<string, SyncTablePlan> _tables = [];
        private Dictionary<string, SyncModule> _destinationModules = [];
        private Dictionary<string, SyncModule> _destinationTriggers = [];

        public SyncObjectPlan Run()
        {
            _tables = request.Tables.ToDictionary(t => Key(t.Source.Schema, t.Source.Name));
            _destinationModules = _destination.Modules.Where(m => m.Kind != SyncObjectKind.Trigger)
                .GroupBy(m => Key(m.Schema, m.Name)).ToDictionary(g => g.Key, g => g.First());
            _destinationTriggers = _destination.Modules.Where(m => m.Kind == SyncObjectKind.Trigger)
                .GroupBy(m => Key(m.Schema, m.Name)).ToDictionary(g => g.Key, g => g.First());

            PlanTypes();
            if (_all)
            {
                PlanSequences();
                PlanSynonyms();
            }

            PlanModules();
            if (_all)
            {
                PlanIndexes();
                PlanCheckConstraints();
                PlanDefaults();
                PlanTriggers();
                PutBackOnRebuiltViews();
                PlanForeignKeys();
            }

            var stale = new List<SyncObjectRecord>();
            if (_all)
            {
                PlanRemovals(stale);
            }

            // What's in the way but isn't part of this stage is made again by the pass after the copy.
            foreach (var blocker in obstacles.Moved.Values.Where(b => !IsDropped(b.Object)))
            {
                Drop(blocker.Object, blocker.Description, blocker.Rank, SyncObjectNote.Leave);
            }

            var creates = _creates.Where(c => c.Rank != RankModule).ToList();
            var modules = _creates.Where(c => c.Rank == RankModule).ToList();
            var ordered = DependenciesFirst(modules, c => (c.Step.Object.Schema, c.Step.Object.Name), _source.Dependencies);
            creates.AddRange(ordered);

            var dropModules = _drops.Where(d => d.Rank == RankModule).ToList();
            var orderedDrops = DependenciesFirst(dropModules, d => (d.Step.Object.Schema, d.Step.Object.Name), _destination.Dependencies).Reverse();
            var drops = _drops.Where(d => d.Rank != RankModule).Concat(orderedDrops).ToList();

            return new SyncObjectPlan
            {
                Schemas = _schemas.Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Drops = drops.OrderByDescending(d => d.Rank).Select(d => d.Step).ToList(),
                Creates = creates.OrderBy(c => c.Rank).Select(c => c.Step).ToList(),
                Stale = stale,
                Adopted = _adopted,
                Skipped = _skipped,
                Wanted = _wanted.Count,
            };
        }

        private bool IsOurs(SyncObjectRecord record) => request.Records.Any(record.Matches);

        private bool IsDropped(SyncObjectRecord record) => _drops.Any(d => d.Step.Object.Matches(record));

        private bool IsMoved(SyncObjectRecord record) => obstacles.Moved.ContainsKey(Key(record));

        private void Want(SyncObjectRecord record) => _wanted.Add(record);

        private void Skip(string description, string reason) => _skipped.Add(new SyncObjectIssue(description, reason));

        /// <summary>
        /// Whether the object with this name at the destination is a copy, so the agent may change it. The
        /// destination's own is left alone and reported. An identical one counts as a copy when the agent
        /// made it for another group, or when the person said the destination already has the source's data:
        /// then it's noted as the agent's, so later changes follow.
        /// </summary>
        private bool IsCopy(SyncObjectRecord record, string description, bool identical)
        {
            if (IsOurs(record))
            {
                return true;
            }

            var shared = request.OtherRecords.Any(record.Matches);
            if (identical && (shared || request.AlreadyInSync))
            {
                _adopted.Add(record);
                return true;
            }

            Skip(description,
                shared ? "The Sync Agent already made a different one with this name for another sync group. Drop it there to copy this one."
                : identical ? "The destination has its own, the same as the source's now, but changes at the source won't reach it. Drop it there to have the Sync Agent copy it."
                : "The destination has its own with this name, which is left alone. Drop it there to copy this one.");
            return false;
        }

        /// <summary>
        /// The object is still at the source but can't be copied now (it was encrypted or disabled, say): it's
        /// reported, and a copy made earlier stays as it is.
        /// </summary>
        private void Keep(SyncObjectRecord record, string description, string reason)
        {
            _kept.Add(Key(record));
            Skip(description, IsOurs(record) && Find(record).Exists ? $"{reason} The copy at the destination stays as it is." : reason);
        }

        /// <summary>Whether something at the destination stops this copy being changed; then it's reported and stays as it is.</summary>
        private bool IsStuck(SyncObjectRecord record, string description)
        {
            if (!obstacles.Stuck.TryGetValue(Key(record), out var reason))
            {
                return false;
            }

            _kept.Add(Key(record));
            Skip(description, reason);
            return true;
        }

        private void Create(
            SyncObjectRecord record, string description, int rank, IReadOnlyList<string> statements, SyncModule? module = null, SyncObjectNote note = SyncObjectNote.Keep)
        {
            if (record.Parent.Length == 0)
            {
                _schemas.Add(record.Schema);
            }

            _creates.Add(new Item(new SyncObjectStep
            {
                Object = record,
                Description = description,
                Statements = statements,
                Note = note,
                AnsiNulls = module?.UsesAnsiNulls ?? true,
                QuotedIdentifier = module?.UsesQuotedIdentifier ?? true,
            }, rank));
        }

        private void Drop(SyncObjectRecord record, string description, int rank, SyncObjectNote note, string? statement = null)
        {
            var step = DropStep(record, description, note);
            if (statement is not null)
            {
                step = step with { Statements = [statement] };
            }

            _drops.Add(new Item(step, rank));
        }

        /// <summary>Drops a copy and makes it again.</summary>
        private void Remake(SyncObjectRecord record, string description, int rank, string sql, string? dropStatement = null)
        {
            Drop(record, description, rank, SyncObjectNote.Leave, dropStatement);
            Create(record, description, rank, [sql]);
        }

        private (string Schema, string Table)? DestinationOf(string schema, string table) =>
            _tables.TryGetValue(Key(schema, table), out var plan)
                ? (plan.Selection.EffectiveDestinationSchema, plan.Selection.EffectiveDestinationTable)
                : null;

        /// <summary>Columns of a synced table that its destination doesn't have (column filters).</summary>
        private List<string> Missing(SyncTablePlan plan, IEnumerable<string> names)
        {
            var copied = SyncScriptBuilder.DestinationColumns(plan.Source, plan.Selection).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return names
                .Where(n => plan.Source.Find(n) is not null && !copied.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string NotSynced(List<string> columns) =>
            columns.Count == 1
                ? $"It uses column {columns[0]}, which isn't synced."
                : $"It uses columns {string.Join(", ", columns)}, which aren't synced.";

        private void PlanTypes()
        {
            var destination = _destination.Types.GroupBy(t => Key(t.Schema, t.Name)).ToDictionary(g => g.Key, g => g.First());
            foreach (var type in _source.Types.Where(t => _options.Takes(t.ObjectName)))
            {
                var description = $"type {type.Schema}.{type.Name}";
                var record = new SyncObjectRecord(SyncObjectKind.Type, type.Schema, type.Name);
                if (type.Problem is { } problem)
                {
                    Keep(record, description, problem);
                    continue;
                }

                var sql = type.CreateSql();
                if (!destination.TryGetValue(Key(type.Schema, type.Name), out var existing))
                {
                    Want(record);
                    Create(record, description, RankType, [sql]);
                    continue;
                }

                var same = existing.CreateSql() == sql;
                if (!IsCopy(record, description, same) || (!same && IsStuck(record, description)))
                {
                    continue;
                }

                Want(record);
                if (!same && _all)
                {
                    // Types can't be changed, only dropped and made again.
                    Remake(record, description, RankType, sql);
                }
            }
        }

        private void PlanSequences()
        {
            var destination = _destination.Sequences.GroupBy(s => Key(s.Schema, s.Name)).ToDictionary(g => g.Key, g => g.First());
            foreach (var sequence in _source.Sequences.Where(s => _options.Takes(s.ObjectName)))
            {
                var description = $"sequence {sequence.Schema}.{sequence.Name}";
                var record = new SyncObjectRecord(SyncObjectKind.Sequence, sequence.Schema, sequence.Name);
                var ranged = request.TwoWay ? RangeStart(sequence) : null;
                if (!destination.TryGetValue(Key(sequence.Schema, sequence.Name), out var existing))
                {
                    Want(record);
                    Create(record, description, RankSequence, [sequence.CreateSql(ranged ?? sequence.NextValue())]);
                    continue;
                }

                // Its position doesn't make it a different sequence: the source's moves with every number taken.
                var sameType = string.Equals(existing.TypeName, sequence.TypeName, StringComparison.OrdinalIgnoreCase);
                if (!IsCopy(record, description, sameType && existing.Options() == sequence.Options()) || (!sameType && IsStuck(record, description)))
                {
                    continue;
                }

                Want(record);
                if (!sameType)
                {
                    // The type can't be changed: make it again, carrying on from where the copy was.
                    var start = ranged is { } r && existing.CurrentValue + sequence.Increment > r ? existing.CurrentValue + sequence.Increment : ranged ?? sequence.NextValue();
                    Remake(record, description, RankSequence, sequence.CreateSql(start));
                    continue;
                }

                // One-way copies catch up with the source's position, so a copy that ever takes over carries on from there.
                var behind = !request.TwoWay &&
                             (sequence.Increment > 0 ? existing.CurrentValue < sequence.CurrentValue : existing.CurrentValue > sequence.CurrentValue);
                if (existing.Options() != sequence.Options() || behind)
                {
                    var restart = behind ? string.Create(CultureInfo.InvariantCulture, $" RESTART WITH {sequence.NextValue()}") : string.Empty;
                    Create(record, description, RankSequence,
                        [$"ALTER SEQUENCE {Table(sequence.Schema, sequence.Name)}{restart} {sequence.Options()};"]);
                }
            }
        }

        /// <summary>
        /// For two-way groups: where an int or bigint sequence starts at this destination, in the
        /// destination's own range at the top of the type (as for identity columns), so rows inserted at
        /// different databases don't get the same number. Null when the sequence can't have ranges.
        /// </summary>
        private decimal? RangeStart(SyncSequence sequence)
        {
            var column = new SyncColumn { Name = sequence.Name, TypeName = sequence.TypeName.ToLowerInvariant() };
            if (column.IdentityMaximum is not { } maximum || sequence.Increment <= 0 || sequence.Maximum != maximum ||
                request.MemberIndex < 1 || request.MemberIndex > IdentityRanges.MaxMembers(column))
            {
                return null;
            }

            return IdentityRanges.ReseedValue(column, request.MemberIndex) + sequence.Increment;
        }

        private void PlanSynonyms()
        {
            var destination = _destination.Synonyms.GroupBy(s => Key(s.Schema, s.Name)).ToDictionary(g => g.Key, g => g.First());
            foreach (var synonym in _source.Synonyms.Where(s => _options.Takes(s.ObjectName)))
            {
                var description = $"synonym {synonym.Schema}.{synonym.Name}";
                var record = new SyncObjectRecord(SyncObjectKind.Synonym, synonym.Schema, synonym.Name);
                if (!destination.TryGetValue(Key(synonym.Schema, synonym.Name), out var existing))
                {
                    Want(record);
                    Create(record, description, RankSynonym, [synonym.CreateSql()]);
                    continue;
                }

                var same = string.Equals(existing.BaseObject, synonym.BaseObject, StringComparison.Ordinal);
                if (IsCopy(record, description, same))
                {
                    Want(record);
                    if (!same)
                    {
                        Remake(record, description, RankSynonym, synonym.CreateSql());
                    }
                }
            }
        }

        private void PlanModules()
        {
            foreach (var module in _source.Modules.Where(m => m.Kind is not SyncObjectKind.Trigger && _options.Takes(m.ObjectName)))
            {
                // Before tables are made again, only functions their computed columns may need: ones
                // that use the tables themselves would stop them being dropped.
                if (!_all && (module.Kind != SyncObjectKind.Function || UsesGroupTables(module)))
                {
                    continue;
                }

                var key = Key(module.Schema, module.Name);
                var record = new SyncObjectRecord(module.Kind, module.Schema, module.Name);
                var description = Describe(module);
                if (!TryBuild(module, record, description, out var desired))
                {
                    continue;
                }

                if (!_destinationModules.TryGetValue(key, out var existing))
                {
                    Want(record);
                    _wantedModules[key] = module;
                    Create(record, description, RankModule, [desired], module);
                    continue;
                }

                var existingRecord = new SyncObjectRecord(existing.Kind, existing.Schema, existing.Name);
                if (existing.TypeCode != module.TypeCode)
                {
                    // ALTER can't turn one kind of module into another (a scalar function into a table-valued one, say).
                    if (!IsOurs(existingRecord))
                    {
                        Skip(description, $"The destination has its own {existing.Kind.DisplayName()} with this name. Drop it there to copy this one.");
                    }
                    else if (!IsStuck(existingRecord, description))
                    {
                        Want(record);
                        _wantedModules[key] = module;
                        if (_all)
                        {
                            RemakeModule(existingRecord, Describe(existing), record, module, desired);
                        }
                    }

                    continue;
                }

                var same = SameModule(existing, module, desired);
                if (!IsCopy(record, description, same || SameModule(existing, module, SyncModuleScript.Normalize(module.Definition, module.UsesQuotedIdentifier))) ||
                    (!same && IsStuck(record, description)))
                {
                    continue;
                }

                Want(record);
                _wantedModules[key] = module;
                if (IsMoved(record))
                {
                    RemakeModule(record, description, record, module, desired);
                }
                else if (!same)
                {
                    Create(record, description, RankModule, [SyncModuleScript.Build(module, alter: true)], module);
                    _altered.Add(record);
                    if (module.Kind == SyncObjectKind.View)
                    {
                        _rebuiltViews.Add(key); // ALTER VIEW drops the view's indexes, but not its triggers.
                    }
                }
            }
        }

        /// <summary>The statement that makes a module's copy, or false when it can't be copied, which is reported.</summary>
        private bool TryBuild(
            SyncModule module, SyncObjectRecord record, string description, out string sql, string? triggerSchema = null, string? triggerTable = null, bool guard = false)
        {
            sql = string.Empty;
            var problem = module.Problem;
            if (problem is null)
            {
                try
                {
                    sql = SyncModuleScript.Build(module, alter: false, triggerSchema, triggerTable, guard);
                    return true;
                }
                catch (SyncObjectException ex)
                {
                    problem = ex.Message;
                }
            }

            Keep(record, description, problem);
            return false;
        }

        private static bool SameModule(SyncModule existing, SyncModule source, string? text) =>
            text is not null && SyncModuleScript.Normalize(existing.Definition, existing.UsesQuotedIdentifier) == text &&
            existing.UsesAnsiNulls == source.UsesAnsiNulls && existing.UsesQuotedIdentifier == source.UsesQuotedIdentifier;

        private void RemakeModule(SyncObjectRecord existing, string existingDescription, SyncObjectRecord record, SyncModule module, string sql)
        {
            Drop(existing, existingDescription, RankModule, existing.Kind == record.Kind ? SyncObjectNote.Leave : SyncObjectNote.Forget);
            Create(record, Describe(module), RankModule, [sql], module);
            if (record.Kind == SyncObjectKind.View && existing.Kind == SyncObjectKind.View)
            {
                // Dropping a view drops its indexes and triggers.
                _rebuiltViews.Add(Key(module.Schema, module.Name));
                _remadeViews.Add(Key(module.Schema, module.Name));
            }
        }

        /// <summary>Whether a module uses one of the group's tables, directly or through other objects.</summary>
        private bool UsesGroupTables(SyncModule module)
        {
            var seen = new HashSet<string> { Key(module.Schema, module.Name) };
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                var key = queue.Dequeue();
                foreach (var dependency in _source.Dependencies.Where(d => Key(d.Schema, d.Name) == key))
                {
                    var used = Key(dependency.ReferencedSchema, dependency.ReferencedName);
                    if (_tables.ContainsKey(used))
                    {
                        return true;
                    }

                    if (seen.Add(used))
                    {
                        queue.Enqueue(used);
                    }
                }
            }

            return false;
        }

        private void PlanIndexes()
        {
            if (!_options.Indexes)
            {
                return;
            }

            var destination = _destination.Indexes
                .GroupBy(i => $"{Key(i.TableSchema, i.TableName)}\u0001{i.Name.ToUpperInvariant()}")
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var index in _source.Indexes)
            {
                var onView = _wantedModules.TryGetValue(Key(index.TableSchema, index.TableName), out var view) && view.Kind == SyncObjectKind.View;
                var target = DestinationOf(index.TableSchema, index.TableName) ?? (onView ? (index.TableSchema, index.TableName) : null);
                if (target is not { } t)
                {
                    KeepOnKeptView(SyncObjectKind.Index, index.Name, index.TableSchema, index.TableName);
                    continue;
                }

                var description = DescribeOn("index", index.Name, t.Schema, t.Table);
                var record = new SyncObjectRecord(SyncObjectKind.Index, t.Schema, index.Name, Parent(t.Schema, t.Table));
                if (index.Problem is { } problem)
                {
                    Keep(record, description, problem);
                    continue;
                }

                if (_tables.TryGetValue(Key(index.TableSchema, index.TableName), out var plan) &&
                    Missing(plan, index.Columns.Concat(NamesIn(index.Filter))) is { Count: > 0 } missing)
                {
                    _skipped.Add(new SyncObjectIssue(description, NotSynced(missing)));
                    continue;
                }

                var sql = (index with { TableSchema = t.Schema, TableName = t.Table }).CreateSql();
                destination.TryGetValue($"{Key(t.Schema, t.Table)}\u0001{index.Name.ToUpperInvariant()}", out var existing);
                var same = existing?.CreateSql() == sql;
                if (existing is not null && !IsCopy(record, description, same))
                {
                    continue;
                }

                Want(record);
                if (existing is null || (onView && _rebuiltViews.Contains(Key(t.Schema, t.Table))))
                {
                    Create(record, description, RankIndex, [sql]);
                }
                else if (!same)
                {
                    Remake(record, description, RankIndex, sql, existing.DropSql());
                }
            }
        }

        /// <summary>An index or trigger of a view whose copy stays as it is stays too.</summary>
        private void KeepOnKeptView(SyncObjectKind kind, string name, string viewSchema, string viewName)
        {
            if (_kept.Contains(Key(new SyncObjectRecord(SyncObjectKind.View, viewSchema, viewName))))
            {
                _kept.Add(Key(new SyncObjectRecord(kind, viewSchema, name, Parent(viewSchema, viewName))));
            }
        }

        /// <summary>
        /// Changing a view at the destination drops its indexes, and making it again its triggers. The ones the
        /// source has are planned with the others; the destination's own, and copies that stay as they are, are
        /// put back from the destination's definitions.
        /// </summary>
        private void PutBackOnRebuiltViews()
        {
            foreach (var index in _destination.Indexes.Where(i => _rebuiltViews.Contains(Key(i.TableSchema, i.TableName))))
            {
                var record = new SyncObjectRecord(SyncObjectKind.Index, index.TableSchema, index.Name, Parent(index.TableSchema, index.TableName));
                if (GoesWithItsView(record))
                {
                    Create(record, DescribeOn("index", index.Name, index.TableSchema, index.TableName), RankIndex, [index.CreateSql()], note: SyncObjectNote.Leave);
                }
            }

            foreach (var trigger in _destinationTriggers.Values.Where(t => _remadeViews.Contains(Key(t.ParentSchema ?? "", t.ParentName ?? ""))))
            {
                var record = new SyncObjectRecord(SyncObjectKind.Trigger, trigger.Schema, trigger.Name, Parent(trigger.ParentSchema!, trigger.ParentName!));
                if (!GoesWithItsView(record))
                {
                    continue;
                }

                try
                {
                    var create = SyncModuleScript.Build(trigger, alter: false);
                    var off = $"DISABLE TRIGGER {Table(trigger.Schema, trigger.Name)} ON {Table(trigger.ParentSchema!, trigger.ParentName!)};";
                    Create(record, Describe(trigger), RankTrigger, trigger.IsDisabled ? [create, off] : [create], trigger, SyncObjectNote.Leave);
                }
                catch (SyncObjectException ex)
                {
                    Skip(Describe(trigger), $"Its view had to be made again at the destination, which drops the trigger, and it couldn't be put back: {ex.Message}");
                }
            }

            bool GoesWithItsView(SyncObjectRecord record) => !_wanted.Any(record.Matches) && (!IsOurs(record) || _kept.Contains(Key(record)));
        }

        private void PlanCheckConstraints()
        {
            if (!_options.CheckConstraints)
            {
                return;
            }

            var destination = _destination.CheckConstraints
                .GroupBy(c => $"{Key(c.TableSchema, c.TableName)}\u0001{c.Name.ToUpperInvariant()}")
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var check in _source.CheckConstraints)
            {
                if (!_tables.TryGetValue(Key(check.TableSchema, check.TableName), out var plan))
                {
                    continue;
                }

                var (schema, table) = DestinationOf(check.TableSchema, check.TableName)!.Value;
                var description = DescribeOn("check constraint", check.Name, schema, table);
                var record = new SyncObjectRecord(SyncObjectKind.CheckConstraint, schema, check.Name, Parent(schema, table));
                if (check.Problem is { } problem)
                {
                    Keep(record, description, problem);
                    continue;
                }

                if (Missing(plan, NamesIn(check.Definition)) is { Count: > 0 } missing)
                {
                    _skipped.Add(new SyncObjectIssue(description, NotSynced(missing)));
                    continue;
                }

                var sql = (check with { TableSchema = schema, TableName = table }).CreateSql();
                if (!destination.TryGetValue($"{Key(schema, table)}\u0001{check.Name.ToUpperInvariant()}", out var existing))
                {
                    Want(record);
                    Create(record, description, RankCheck, [sql]);
                    continue;
                }

                var same = existing.CreateSql() == sql;
                if (IsCopy(record, description, same))
                {
                    Want(record);
                    if (!same || IsMoved(record))
                    {
                        Remake(record, description, RankCheck, sql);
                    }
                }
            }
        }

        private void PlanDefaults()
        {
            var destination = _destination.SequenceDefaults
                .GroupBy(d => $"{Key(d.TableSchema, d.TableName)}\u0001{d.Column.ToUpperInvariant()}")
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var @default in _source.SequenceDefaults)
            {
                if (!_tables.TryGetValue(Key(@default.TableSchema, @default.TableName), out var plan) ||
                    @default.SequenceSchema is null || @default.SequenceName is null ||
                    !_options.Takes(new SyncObjectName(SyncObjectKind.Sequence, @default.SequenceSchema, @default.SequenceName)) ||
                    Missing(plan, [@default.Column]).Count > 0)
                {
                    continue;
                }

                var (schema, table) = DestinationOf(@default.TableSchema, @default.TableName)!.Value;
                var description = $"default of {schema}.{table}.{@default.Column}";
                var record = new SyncObjectRecord(SyncObjectKind.Default, schema, @default.Name, Parent(schema, table));
                var sql = (@default with { TableSchema = schema, TableName = table }).CreateSql();
                if (!destination.TryGetValue($"{Key(schema, table)}\u0001{@default.Column.ToUpperInvariant()}", out var existing))
                {
                    Want(record);
                    Create(record, description, RankDefault, [sql]);
                    continue;
                }

                // A column has one default, whatever its name.
                var existingRecord = record with { Name = existing.Name };
                var same = existing.Definition == @default.Definition && existingRecord.Matches(record);
                if (IsCopy(existingRecord, description, same))
                {
                    Want(record);
                    if (!same || IsMoved(existingRecord))
                    {
                        Drop(existingRecord, description, RankDefault, SyncObjectNote.Forget);
                        Create(record, description, RankDefault, [sql]);
                    }
                }
            }
        }

        private void PlanTriggers()
        {
            if (!_options.Triggers)
            {
                return;
            }

            foreach (var trigger in _source.Modules.Where(m => m.Kind == SyncObjectKind.Trigger && m.ParentSchema is not null && m.ParentName is not null))
            {
                var onView = trigger.ParentIsView && _wantedModules.ContainsKey(Key(trigger.ParentSchema!, trigger.ParentName!));
                var target = DestinationOf(trigger.ParentSchema!, trigger.ParentName!) ?? (onView ? (trigger.ParentSchema!, trigger.ParentName!) : null);
                if (target is not { } t)
                {
                    KeepOnKeptView(SyncObjectKind.Trigger, trigger.Name, trigger.ParentSchema!, trigger.ParentName!);
                    continue;
                }

                var description = $"trigger {t.Schema}.{trigger.Name} on {t.Schema}.{t.Table}";
                var record = new SyncObjectRecord(SyncObjectKind.Trigger, t.Schema, trigger.Name, Parent(t.Schema, t.Table));
                if (request.TwoWay && trigger.IsInsteadOf && !onView)
                {
                    _skipped.Add(new SyncObjectIssue(description,
                        "INSTEAD OF triggers on synced tables aren't copied to two-way destinations: the changes the Sync Engine applies would go through them."));
                    continue;
                }

                // One-way copies get triggers switched off: what they do arrives with the synced rows.
                var enabled = request.TwoWay && !trigger.IsDisabled;
                var guard = request.TwoWay && !onView;
                if (!TryBuild(trigger, record, description, out var desired, t.Schema, t.Table, guard))
                {
                    continue;
                }

                var table = Table(t.Schema, t.Table);
                var name = Table(t.Schema, trigger.Name);
                var switchOff = $"DISABLE TRIGGER {name} ON {table};";
                var switchOn = $"ENABLE TRIGGER {name} ON {table};";
                if (!_destinationTriggers.TryGetValue(Key(t.Schema, trigger.Name), out var existing))
                {
                    Want(record);
                    Create(record, description, RankTrigger, enabled ? [desired] : [desired, switchOff], trigger);
                    continue;
                }

                if (!string.Equals(existing.ParentSchema, t.Schema, StringComparison.OrdinalIgnoreCase) ||
                         !string.Equals(existing.ParentName, t.Table, StringComparison.OrdinalIgnoreCase))
                {
                    var existingRecord = new SyncObjectRecord(SyncObjectKind.Trigger, existing.Schema, existing.Name, Parent(existing.ParentSchema ?? existing.Schema, existing.ParentName ?? ""));
                    if (!IsOurs(existingRecord))
                    {
                        Skip(description,
                            $"The destination has its own trigger with this name, on {existing.ParentSchema}.{existing.ParentName}. Drop it there to copy this one.");
                        continue;
                    }

                    Want(record);
                    Drop(existingRecord, Describe(existing), RankTrigger, SyncObjectNote.Forget);
                    Create(record, description, RankTrigger, enabled ? [desired] : [desired, switchOff], trigger);
                    continue;
                }

                // Identical to the source's, or already as the copy should be.
                var same = SameModule(existing, trigger, desired);
                var identical = (same || SameModule(existing, trigger, SyncModuleScript.Normalize(trigger.Definition, trigger.UsesQuotedIdentifier))) &&
                                (existing.IsDisabled == trigger.IsDisabled || existing.IsDisabled != enabled);
                if (!IsCopy(record, description, identical))
                {
                    continue;
                }

                Want(record);
                if (onView && _remadeViews.Contains(Key(t.Schema, t.Table)))
                {
                    Create(record, description, RankTrigger, enabled ? [desired] : [desired, switchOff], trigger);
                }
                else if (!same)
                {
                    // ALTER TRIGGER keeps a trigger switched off, so it's switched on again when it should be.
                    var alter = SyncModuleScript.Build(trigger, alter: true, t.Schema, t.Table, guard);
                    Create(record, description, RankTrigger, enabled ? [alter, switchOn] : [alter, switchOff], trigger);
                }
                else if (existing.IsDisabled == enabled)
                {
                    Create(record, description, RankTrigger, [enabled ? switchOn : switchOff]);
                }
            }
        }

        private void PlanForeignKeys()
        {
            if (!_options.ForeignKeys)
            {
                return;
            }

            var destination = _destination.ForeignKeys
                .GroupBy(f => $"{Key(f.TableSchema, f.TableName)}\u0001{f.Name.ToUpperInvariant()}")
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var fk in _source.ForeignKeys)
            {
                if (!_tables.TryGetValue(Key(fk.TableSchema, fk.TableName), out var child) ||
                    !_tables.TryGetValue(Key(fk.ReferencedSchema, fk.ReferencedTable), out var parent))
                {
                    continue; // Only keys between the group's tables are copied.
                }

                var (schema, table) = DestinationOf(fk.TableSchema, fk.TableName)!.Value;
                var (referencedSchema, referencedTable) = DestinationOf(fk.ReferencedSchema, fk.ReferencedTable)!.Value;
                var description = DescribeOn("foreign key", fk.Name, schema, table);
                if (parent.Selection.HasRowFilter)
                {
                    _skipped.Add(new SyncObjectIssue(description,
                        $"It points at {parent.DisplayName}, whose rows are filtered, so some rows it needs may not be at the destination."));
                    continue;
                }

                var missing = Missing(child, fk.Columns).Concat(Missing(parent, fk.ReferencedColumns)).ToList();
                if (missing.Count > 0)
                {
                    _skipped.Add(new SyncObjectIssue(description, NotSynced(missing)));
                    continue;
                }

                var record = new SyncObjectRecord(SyncObjectKind.ForeignKey, schema, fk.Name, Parent(schema, table));
                var sql = (fk with { TableSchema = schema, TableName = table, ReferencedSchema = referencedSchema, ReferencedTable = referencedTable }).CreateSql();
                if (!destination.TryGetValue($"{Key(schema, table)}\u0001{fk.Name.ToUpperInvariant()}", out var existing))
                {
                    Want(record);
                    Create(record, description, RankForeignKey, [sql]);
                    continue;
                }

                var same = existing.CreateSql() == sql;
                if (IsCopy(record, description, same))
                {
                    Want(record);
                    if (!same)
                    {
                        Remake(record, description, RankForeignKey, sql);
                    }
                }
            }
        }

        /// <summary>
        /// Drops what the agent made that the source no longer has or the group no longer takes, and forgets
        /// notes about objects that are gone.
        /// </summary>
        private void PlanRemovals(List<SyncObjectRecord> stale)
        {
            foreach (var record in request.Records)
            {
                if (_wanted.Any(record.Matches) || IsDropped(record))
                {
                    continue;
                }

                var (exists, description, rank, statement) = Find(record);
                if (!exists)
                {
                    stale.Add(record);
                }
                else if (!_kept.Contains(Key(record)) && !IsStuck(record, description))
                {
                    Drop(record, description, rank, SyncObjectNote.Forget, statement);
                }
            }
        }

        private (bool Exists, string Description, int Rank, string? Statement) Find(SyncObjectRecord record)
        {
            var parentTable = record.Parent.Length > record.Schema.Length ? record.Parent[(record.Schema.Length + 1)..] : "";
            bool OnTable(string schema, string table) =>
                string.Equals(schema, record.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(table, parentTable, StringComparison.OrdinalIgnoreCase);
            bool Named(string name) => string.Equals(name, record.Name, StringComparison.OrdinalIgnoreCase);
            var key = Key(record.Schema, record.Name);
            if (record.Kind == SyncObjectKind.Index)
            {
                // A unique constraint is dropped as a constraint.
                var index = _destination.Indexes.FirstOrDefault(i => OnTable(i.TableSchema, i.TableName) && Named(i.Name));
                return (index is not null, $"index {record.Name} on {record.Parent}", RankIndex, index?.DropSql());
            }

            var (exists, description, rank) = record.Kind switch
            {
                SyncObjectKind.Procedure or SyncObjectKind.Function or SyncObjectKind.View =>
                    (_destinationModules.TryGetValue(key, out var m) && m.Kind == record.Kind, $"{record.Kind.DisplayName()} {record.Schema}.{record.Name}", RankModule),
                SyncObjectKind.Trigger =>
                    (_destinationTriggers.TryGetValue(key, out var t) && OnTable(t.ParentSchema ?? "", t.ParentName ?? ""),
                        $"trigger {record.Schema}.{record.Name} on {record.Parent}", RankTrigger),
                SyncObjectKind.Type => (_destination.Types.Any(t => Key(t.Schema, t.Name) == key), $"type {record.Schema}.{record.Name}", RankType),
                SyncObjectKind.Sequence => (_destination.Sequences.Any(s => Key(s.Schema, s.Name) == key), $"sequence {record.Schema}.{record.Name}", RankSequence),
                SyncObjectKind.Synonym => (_destination.Synonyms.Any(s => Key(s.Schema, s.Name) == key), $"synonym {record.Schema}.{record.Name}", RankSynonym),
                SyncObjectKind.CheckConstraint =>
                    (_destination.CheckConstraints.Any(c => OnTable(c.TableSchema, c.TableName) && Named(c.Name)), $"check constraint {record.Name} on {record.Parent}", RankCheck),
                SyncObjectKind.ForeignKey =>
                    (_destination.ForeignKeys.Any(f => OnTable(f.TableSchema, f.TableName) && Named(f.Name)), $"foreign key {record.Name} on {record.Parent}", RankForeignKey),
                _ => (_destination.SequenceDefaults.Any(d => OnTable(d.TableSchema, d.TableName) && Named(d.Name)), $"default {record.Name} on {record.Parent}", RankDefault),
            };
            return (exists, description, rank, null);
        }

        /// <summary>
        /// Looks for what stops the planned changes at the destination: schema-bound views and functions, check
        /// constraints, defaults and computed columns that use a function or sequence, and anything that uses a
        /// type. Copies the agent made are dropped first and made again; anything else means the change can't be
        /// made. Returns true when it found something the plan doesn't take into account yet.
        /// </summary>
        public bool FindObstacles()
        {
            // The blockers of a moved copy are among those of the change it's moved for.
            var targets = _drops.Where(d => d.Rank is RankModule or RankType or RankSequence)
                .Select(d => d.Step.Object)
                .Where(o => !IsMoved(o))
                .Concat(_altered)
                .ToList();
            var moved = new List<Blocker>();
            var stuck = false;
            foreach (var target in targets)
            {
                var comesBack = _altered.Any(target.Matches) || _creates.Any(c => c.Step.Object.Matches(target));
                var blockers = Blockers(target);
                if (blockers.FirstOrDefault(b => !CanMove(b)) is { } foreign)
                {
                    stuck |= obstacles.Stuck.TryAdd(Key(target), WhyStuck(target, foreign, comesBack));
                }
                else if (!comesBack && blockers.FirstOrDefault(b => StillUses(b, target)) is { } user)
                {
                    stuck |= obstacles.Stuck.TryAdd(Key(target), $"It's no longer copied, but {user.Description} still uses it, so it stays at the destination.");
                }
                else
                {
                    moved.AddRange(blockers.Where(b => !IsDropped(b.Object)));
                }
            }

            if (stuck)
            {
                // Fewer changes than planned: what's in the way of the remaining ones is found again.
                obstacles.Moved.Clear();
                return true;
            }

            foreach (var blocker in moved)
            {
                obstacles.Moved[Key(blocker.Object)] = blocker;
            }

            return moved.Count > 0;
        }

        /// <summary>Whether the agent made something that's in the way, and can make it again.</summary>
        private bool CanMove(Blocker blocker) =>
            blocker.Part is SyncTablePart.None or SyncTablePart.CheckConstraint or SyncTablePart.Default &&
            (IsOurs(blocker.Object) || _adopted.Any(blocker.Object.Matches)) && !_kept.Contains(Key(blocker.Object));

        /// <summary>Whether something the destination gets uses <paramref name="target"/> at the source too.</summary>
        private bool StillUses(Blocker blocker, SyncObjectRecord target)
        {
            if (!_wanted.Any(blocker.Object.Matches))
            {
                return false;
            }

            return _source.Dependencies.Any(d =>
                d.Uses(target.Schema, target.Name) && d.UsesType == (target.Kind == SyncObjectKind.Type) && d.Part == blocker.Part &&
                (d.Part == SyncTablePart.None
                    ? d.IsOn(blocker.Object.Schema, blocker.Object.Name)
                    : string.Equals(d.PartName, blocker.Object.Name, StringComparison.OrdinalIgnoreCase) &&
                      DestinationOf(d.Schema, d.Name) is { } table && string.Equals(Parent(table.Schema, table.Table), blocker.Object.Parent, StringComparison.OrdinalIgnoreCase)));
        }

        private string WhyStuck(SyncObjectRecord target, Blocker blocker, bool comesBack)
        {
            var what = target.Kind.DisplayName();
            var start = $"It can't be {(comesBack ? "changed" : "dropped")} at the destination: ";
            if (_kept.Contains(Key(blocker.Object)))
            {
                return $"{start}{blocker.Description} depends on it and can't be made again now.";
            }

            // Computed columns and plain defaults come with the table, so the agent has no say over them here.
            if (blocker.Part == SyncTablePart.ComputedColumn || (blocker.Part == SyncTablePart.Default && target.Kind != SyncObjectKind.Sequence))
            {
                var part = blocker.Part == SyncTablePart.Default ? "default" : "column";
                return $"{start}{blocker.Description} depends on it. " +
                       (comesBack ? $"Make the change there by hand: drop the {part}, change the {what}, then add the {part} again." : $"Drop the {part} there to let it go.");
            }

            if (blocker.Part == SyncTablePart.Column)
            {
                return $"{start}{blocker.Description} depends on it. Give the column another type there first.";
            }

            var user = request.OtherRecords.Any(blocker.Object.Matches)
                ? $"{blocker.Description}, made for another sync group,"
                : $"the destination's own {blocker.Description}";
            return $"{start}{user} depends on it. Drop that there to let the {what} be {(comesBack ? "changed" : "dropped")}.";
        }

        /// <summary>What stops <paramref name="target"/> being changed or dropped at the destination, and what stops that in turn.</summary>
        private List<Blocker> Blockers(SyncObjectRecord target)
        {
            var result = new List<Blocker>();
            var seen = new HashSet<string> { Key(target) };
            var queue = new Queue<SyncObjectRecord>([target]);
            while (queue.TryDequeue(out var used))
            {
                var isType = used.Kind == SyncObjectKind.Type;
                foreach (var dependency in _destination.Dependencies.Where(d => d.Uses(used.Schema, used.Name) && d.UsesType == isType))
                {
                    if (dependency.Part != SyncTablePart.None)
                    {
                        var part = OnTable(dependency);
                        if (seen.Add($"{part.Part}\u0001{Key(part.Object)}"))
                        {
                            result.Add(part);
                        }
                    }
                    else if (_destinationModules.TryGetValue(Key(dependency.Schema, dependency.Name), out var module) && (isType || module.IsSchemaBound))
                    {
                        var record = new SyncObjectRecord(module.Kind, module.Schema, module.Name);
                        if (seen.Add(Key(record)))
                        {
                            result.Add(new Blocker(record, Describe(module), RankModule));
                            queue.Enqueue(record);
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>The constraint, default or column of a table that uses something.</summary>
        private static Blocker OnTable(SyncDependency dependency)
        {
            var (schema, table, name) = (dependency.Schema, dependency.Name, dependency.PartName);
            var isCheck = dependency.Part == SyncTablePart.CheckConstraint;
            var record = new SyncObjectRecord(isCheck ? SyncObjectKind.CheckConstraint : SyncObjectKind.Default, schema, name, Parent(schema, table));
            var description = dependency.Part switch
            {
                SyncTablePart.CheckConstraint => DescribeOn("check constraint", name, schema, table),
                SyncTablePart.Default => DescribeOn("default", name, schema, table),
                SyncTablePart.ComputedColumn => DescribeOn("computed column", name, schema, table),
                _ => DescribeOn("column", name, schema, table),
            };
            return new Blocker(record, description, isCheck ? RankCheck : RankDefault, dependency.Part);
        }
    }
}
