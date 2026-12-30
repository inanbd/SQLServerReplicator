using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>The name, schedule, offline limit and conflict rule of a group that already runs.</summary>
public sealed partial class SyncGroupSettingsStep : WizardStep
{
    private readonly ISyncAgentHandle _agent;
    private readonly SyncGroup _group;

    public SyncGroupSettingsStep(ISyncAgentHandle agent, SyncGroup group)
    {
        _agent = agent;
        _group = group;
        _groupName = group.Name;
        _intervalSeconds = group.IntervalSeconds;
        _retentionDays = group.RetentionDays.ToString(CultureInfo.InvariantCulture);
        _conflictPolicy = group.ConflictPolicy;
        Intervals = SyncEditHelpers.IntervalsWith(group.IntervalSeconds);
    }

    public override string Title => "Settings";

    public override string Description => _group.IsTwoWay
        ? "Rename the group, change how often it syncs, how long the source keeps changes, and which change wins when a row changes in two places."
        : "Rename the group, change how often it syncs, and how long the source keeps changes.";

    public IReadOnlyList<Choice<int>> Intervals { get; }

    public IReadOnlyList<Choice<SyncConflictPolicy>> ConflictPolicies => SyncOptionsStep.ConflictPolicyChoices;

    public bool IsTwoWay => _group.IsTwoWay;

    public string DirectionText => _group.IsTwoWay
        ? "Two-way sync. A group can't switch between one-way and two-way; create a new group for that."
        : "One-way sync. A group can't switch between one-way and two-way; create a new group for that.";

    [ObservableProperty]
    private string _groupName;

    [ObservableProperty]
    private int _intervalSeconds;

    [ObservableProperty]
    private string _retentionDays;

    [ObservableProperty]
    private SyncConflictPolicy _conflictPolicy;

    public int? RetentionDaysValue =>
        int.TryParse(RetentionDays?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is >= 1 and <= SyncScriptBuilder.MaxRetentionDays
            ? days
            : null;

    protected override string? GetProblem()
    {
        var name = GroupName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return "Give the group a name.";
        }

        if (name.Length > 128)
        {
            return "Use a name of at most 128 characters.";
        }

        if (_agent.Status?.Groups.Any(g => g.Group.Id != _group.Id && string.Equals(g.Group.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return "This Sync Agent already has another sync group with this name. Choose another name.";
        }

        return RetentionDaysValue is null
            ? $"Enter how many days the source keeps changes: a whole number from 1 to {SyncScriptBuilder.MaxRetentionDays}."
            : null;
    }
}

/// <summary>
/// Changes a group that already runs: its settings, tables and filters. The destinations keep their
/// data; each one's next run copies only the tables that need it (added ones, or ones with a new
/// row filter) and follows column filter changes with column changes.
/// </summary>
public sealed class EditSyncGroupWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly ISyncAgentHandle _agent;
    private readonly SyncGroup _group;
    private readonly ServerRegistration _source;
    private readonly SyncGroupSettingsStep _settings;
    private readonly TablesStep _tables;
    private readonly ReviewStep _review;
    private SyncGroup? _planned;

    public EditSyncGroupWizard(WizardContext context, ISyncAgentHandle agent, SyncGroup group, ServerRegistration source)
        : base($"Edit '{group.Name}'", "Change the group's settings, tables and filters. The destinations keep their data: only what changed is copied.")
    {
        _context = context;
        _agent = agent;
        _group = group;
        _source = source;
        _settings = new SyncGroupSettingsStep(agent, group);
        _tables = new TablesStep(context, () => source, () => group.SourceDatabase, () => TableRules.ForSync(group.Direction),
            () => Task.FromResult(group.Tables),
            group.IsTwoWay
                ? "Tick tables to add them to the group, untick tables to take them out. Each needs a primary key."
                : "Tick tables to add them to the group, untick tables to take them out. Use Filter to change which rows or columns the destinations get.");
        _review = new ReviewStep("Save changes", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Sync group changed",
            "Each destination picks up the changes on its next run, which starts now. Follow it on the Sync page.",
            Handover);
        Initialize(_settings, _tables, _review, execution);
    }

    public override string? FollowUpText => "Show the Sync page";

    public Func<Task>? ShowSyncPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowSyncPage?.Invoke() ?? Task.CompletedTask;

    private FinalAction Handover() => SyncEditHelpers.Handover(_agent, _group, () => _planned);

    private async Task<ReviewContent> BuildAsync()
    {
        _planned = null;
        await _agent.RefreshAsync();
        var group = _group;
        var database = group.SourceDatabase;
        var checks = SyncWizardHelpers.AgentChecks(_agent).ToList();
        var summary = new List<SummaryItem> { new("Group", group.Name) };

        // The tables step doesn't know where each table goes; keep the destination names the group had.
        var tables = _tables.SelectedArticles
            .Select(t => group.Tables.FirstOrDefault(o => o.IsSameTable(t.Schema, t.Table)) is { } old
                ? t with { DestinationSchema = old.DestinationSchema, DestinationTable = old.DestinationTable }
                : t)
            .ToList();
        var added = tables.Where(t => !group.Tables.Any(o => o.IsSameTable(t.Schema, t.Table))).ToList();
        var removed = group.Tables.Where(o => !tables.Any(t => t.IsSameTable(o.Schema, o.Table))).ToList();
        var changed = tables.Where(t => group.Tables.FirstOrDefault(o => o.IsSameTable(t.Schema, t.Table)) is { } o && !o.HasSameFilters(t)).ToList();
        var newRows = changed.Where(t => SyncTableRefresh.Normalize(Old(t).RowFilter) != SyncTableRefresh.Normalize(t.RowFilter)).ToList();
        var newColumns = changed.Where(t => !SameColumns(Old(t).Columns, t.Columns)).ToList();

        var name = _settings.GroupName.Trim();
        var interval = _settings.IntervalSeconds;
        var retention = _settings.RetentionDaysValue ?? group.RetentionDays;
        var policy = group.IsTwoWay ? _settings.ConflictPolicy : group.ConflictPolicy;

        if (name != group.Name)
        {
            summary.Add(new("Name", $"{group.Name} → {name}"));
        }

        if (interval != group.IntervalSeconds)
        {
            summary.Add(new("Runs", $"{SyncOptionsStep.DescribeInterval(group.IntervalSeconds)} → {SyncOptionsStep.DescribeInterval(interval).ToLower(CultureInfo.CurrentCulture)}"));
        }

        if (retention != group.RetentionDays)
        {
            summary.Add(new("Keep changes", $"{group.RetentionDays} day(s) → {retention} day(s)"));
        }

        if (policy != group.ConflictPolicy)
        {
            summary.Add(new("When the same row changes on both sides", $"{group.ConflictPolicy.DisplayName()} → {policy.DisplayName()}"));
        }

        if (added.Count > 0)
        {
            summary.Add(new("Tables added", string.Join("\n", added.Select(Describe))));
        }

        if (removed.Count > 0)
        {
            summary.Add(new("Tables taken out", string.Join("\n", removed.Select(t => t.QualifiedName))));
        }

        if (changed.Count > 0)
        {
            summary.Add(new("New filters", string.Join("\n", changed.Select(t => $"{t.QualifiedName}: {t.DescribeFilters() ?? "no filter (every row and column)"}"))));
        }

        if (summary.Count == 1)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Nothing has changed yet",
                "Go back to change the group's settings, or to add, remove or filter tables."));
            return new ReviewContent(summary, new ReplicationScript($"Change sync group '{group.Name}'"), checks);
        }

        summary.Add(new("Tables after the change", WizardHelpers.DescribeTables(tables)));
        summary.Add(new("Destinations", group.Members.Count == 1 ? "1 destination" : $"{group.Members.Count} destinations"));

        // Added tables must be ones the Sync Engine can sync.
        if (added.Count > 0)
        {
            var (schemas, _) = await WizardHelpers.OffUiThread(() =>
                _context.Inspector.GetSyncSchemaAsync(_source, database, added.Select(a => (a.Schema, a.Table)).ToList()));
            foreach (var table in added)
            {
                var schema = schemas.FirstOrDefault(s => table.IsSameTable(s.Schema, s.Name));
                if (schema is null)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{table.QualifiedName} no longer exists in {database}"));
                }
                else if (schema.Problem(group.Direction) is { } problem)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{schema.DisplayName} can't be synced", problem));
                }
            }
        }

        if (!group.IsTwoWay)
        {
            checks.AddRange(await WizardHelpers.CheckFiltersAsync(_context, _source, database, added.Concat(changed)));
        }

        // The source tracks the added tables' changes, and keeps changes long enough.
        var script = new ReplicationScript($"Change sync group '{group.Name}'");
        if (added.Count > 0 || retention > group.RetentionDays)
        {
            script.AddRange(SyncScriptBuilder.PrepareSource(new SyncSourceRequest
            {
                Server = ScriptTarget.For(_source),
                Database = database,
                Tables = tables,
                Direction = group.Direction,
                RetentionDays = retention,
            }));
        }

        if (group.IsTwoWay && retention > group.RetentionDays)
        {
            // Two-way destinations keep their own changes for the source to collect.
            foreach (var member in group.Members)
            {
                if (_context.Catalog.Find(member.ServerId) is { } server)
                {
                    script.Add(SyncScriptBuilder.KeepChanges(ScriptTarget.For(server), member.Database, retention, continueOnError: true));
                }
            }
        }

        if ((added.Count > 0 || removed.Count > 0 || changed.Count > 0) && SyncEditHelpers.OutdatedVersion(_agent, SyncGroupRules.MinimumEditAgentVersion) is { } version)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{SyncEditHelpers.AgentName(_agent)} is version {version}",
                $"After a change to the tables or filters it copies the whole group to every destination again. From version {SyncGroupRules.MinimumEditAgentVersion} it copies only the tables that need it. To avoid that, update it first. {SyncEditHelpers.HowToUpdate(_agent)}"));
        }

        if (added.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Added tables are copied to each destination on its next run",
                "Only those tables are copied; the others go on syncing their changes. A destination that already has a table of that name gets the source's rows in it."));
        }

        if (removed.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Tables taken out of the group stay at the destinations",
                "They keep their data but no longer sync. Delete them there yourself if they aren't needed."));
        }

        if (newRows.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Tables with a new row filter are copied again to each destination",
                $"{WizardHelpers.DescribeNames(newRows.Select(t => t.QualifiedName).ToList())}: rows that no longer match are deleted there, and rows that now match are added. The other tables aren't copied."));
            if (group.Members.Any(m => group.ObjectsFor(m) is { ForeignKeys: true }) && newRows.Where(t => t.HasRowFilter).Select(t => t.QualifiedName).ToList() is { Count: > 0 } filtered)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Foreign keys to filtered tables are dropped at the destinations",
                    $"Rows a foreign key to {WizardHelpers.ListNames(filtered)} needs may no longer be there, so the Sync Agent drops the foreign keys it copied that point at them, as for tables filtered from the start."));
            }
        }

        if (newColumns.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Column filter changes are made at each destination",
                "Columns taken out of the filter are dropped from the destinations' tables; columns put in are added and filled in from the source."));
        }

        if (retention < group.RetentionDays)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Change Tracking keeps its current retention",
                $"The source database keeps changes {group.RetentionDays} day(s), as other groups may need. A destination that can't sync for more than {retention} day(s) may still have to be copied again."));
        }

        // Destinations' own filters on tables that left the group go with them.
        var members = group.Members
            .Select(m => m.RowFilters.Any(f => !tables.Any(t => t.IsSameTable(f.Schema, f.Table)))
                ? m with { RowFilters = m.RowFilters.Where(f => tables.Any(t => t.IsSameTable(f.Schema, f.Table))).ToList() }
                : m)
            .ToList();
        if (!members.SequenceEqual(group.Members))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Destinations' own filters on the tables taken out are removed"));
        }

        var planned = group with
        {
            Name = name,
            IntervalSeconds = interval,
            RetentionDays = retention,
            ConflictPolicy = policy,
            Tables = tables,
            Members = members,
        };
        try
        {
            SyncGroupRules.Validate(planned);
            _planned = planned;
        }
        catch (AgentRequestException ex)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The group can't be saved like this", ex.Message));
        }

        return new ReviewContent(summary, script, checks);

        ArticleSelection Old(ArticleSelection table) => group.Tables.First(o => o.IsSameTable(table.Schema, table.Table));
        static string Describe(ArticleSelection table) => table.DescribeFilters() is { } filters ? $"{table.QualifiedName} ({filters})" : table.QualifiedName;
    }

    private static bool SameColumns(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null || b is null ? a is null && b is null : a.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(b.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Whether one destination is paused, and how often it syncs.</summary>
public sealed partial class SyncDestinationSettingsStep : WizardStep
{
    private readonly SyncGroup _group;

    public SyncDestinationSettingsStep(SyncGroup group, SyncMember member)
    {
        _group = group;
        _isPaused = member.IsPaused;
        _ownSchedule = member.IntervalSeconds is not null;
        _intervalSeconds = member.IntervalSeconds ?? group.IntervalSeconds;
        Intervals = SyncEditHelpers.IntervalsWith(_intervalSeconds);
    }

    public override string Title => "Settings";
    public override string Description => "Pause this destination on its own, or let it sync on a schedule of its own. The group's other destinations aren't affected.";

    public IReadOnlyList<Choice<int>> Intervals { get; }

    public string GroupScheduleText => $"Follow the group's schedule ({SyncOptionsStep.DescribeInterval(_group.IntervalSeconds).ToLower(CultureInfo.CurrentCulture)})";

    public string PauseHint => $"While it's paused the source keeps its changes {_group.RetentionDays} day(s). A destination paused for longer must be copied again.";

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _ownSchedule;

    [ObservableProperty]
    private int _intervalSeconds;

    public int? Interval => OwnSchedule ? IntervalSeconds : null;
}

/// <summary>One table's row filter for one destination.</summary>
public sealed partial class SyncMemberFilterItem : ObservableObject
{
    private readonly Action _changed;

    public SyncMemberFilterItem(ArticleSelection table, string? filter, Action changed)
    {
        Table = table;
        Original = filter?.Trim() ?? string.Empty;
        _filter = Original;
        _changed = changed;
    }

    public ArticleSelection Table { get; }
    public string Name => Table.QualifiedName;

    /// <summary>What screen readers hear for the table in the list of row filters.</summary>
    public override string ToString() => $"{Name}, {RowsText}";
    public string Original { get; }

    /// <summary>The group's own filter for the table; null when it sends every row.</summary>
    public string? GroupFilterText => Table.HasRowFilter ? $"The group sends rows where {Table.RowFilter!.Trim()}" : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangeText), nameof(HasFilter), nameof(RowsText), nameof(EditText))]
    private string _filter;

    /// <summary>The text box is open under the table; one table at a time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditText))]
    private bool _isEditing;

    public string Trimmed => Filter?.Trim() ?? string.Empty;

    public bool HasFilter => Trimmed.Length > 0;

    /// <summary>Which rows the destination gets, on the table's line in the list.</summary>
    public string RowsText => HasFilter ? $"Only rows where {Trimmed.ReplaceLineEndings(" ")}"
        : Table.HasRowFilter ? "Every row the group sends"
        : "Every row";

    public string EditText => IsEditing ? "Done" : HasFilter ? "Edit filter" : "Add filter";

    public bool IsChanged => Trimmed != Original;

    public string? ChangeText => !IsChanged ? null : "Copied again to this destination on its next run";

    partial void OnFilterChanged(string value) => _changed();
}

/// <summary>A one-way destination's own row filters: a list of the tables, with the filter of one of them open at a time.</summary>
public sealed partial class SyncDestinationFiltersStep : WizardStep
{
    public SyncDestinationFiltersStep(SyncGroup group, SyncMember member)
    {
        Items = group.Tables.Select(t => new SyncMemberFilterItem(t, member.FindRowFilter(t.Schema, t.Table), () => OnPropertyChanged(nameof(CountText))))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is SyncMemberFilterItem item &&
                           (!ShowFilteredOnly || item.HasFilter || item.IsChanged || item.IsEditing) &&
                           (string.IsNullOrWhiteSpace(SearchText) || item.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public override string Title => "Row filters";

    public override string Description =>
        "Give this destination only some of the rows. It gets the rows that match both the group's filter and its own. Tables without a filter give it every row the group sends.";

    public IReadOnlyList<SyncMemberFilterItem> Items { get; }
    public ICollectionView View { get; }

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private bool _showFilteredOnly;

    public string CountText => Items.Count(i => i.HasFilter) is var filtered && Items.Count == 1
        ? filtered == 0 ? "1 table, without a filter of its own" : "1 table, with a filter of its own"
        : $"{filtered} of {Items.Count} tables have a filter of their own";

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    partial void OnShowFilteredOnlyChanged(bool value) => View.Refresh();

    /// <summary>Opens the filter of one table, or closes it again. What's typed counts either way.</summary>
    [RelayCommand]
    private void Edit(SyncMemberFilterItem item)
    {
        var open = !item.IsEditing;
        foreach (var other in Items)
        {
            other.IsEditing = open && other == item;
        }
    }

    [RelayCommand]
    private static void Clear(SyncMemberFilterItem item)
    {
        item.Filter = string.Empty;
        item.IsEditing = false;
    }

    public IReadOnlyList<SyncRowFilter> Filters =>
        Items.Where(i => i.Trimmed.Length > 0).Select(i => new SyncRowFilter(i.Table.Schema, i.Table.Table, i.Trimmed)).ToList();

    protected override string? GetProblem() =>
        Items.FirstOrDefault(i => i.Trimmed.Length > SyncGroupRules.MaxRowFilterLength) is { } item
            ? $"The filter for {item.Name} is too long: use at most {SyncGroupRules.MaxRowFilterLength:N0} characters."
            : null;
}

/// <summary>Settings of one destination only: paused, its own schedule, its own objects and (one-way) its own row filters.</summary>
public sealed class EditSyncDestinationWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly ISyncAgentHandle _agent;
    private readonly SyncGroup _group;
    private readonly SyncMember _member;
    private readonly ServerRegistration _source;
    private readonly string _memberName;
    private readonly SyncDestinationSettingsStep _settings;
    private readonly SyncDestinationFiltersStep? _filters;
    private readonly SyncObjectsStep _objects;
    private readonly ReviewStep _review;
    private SyncGroup? _planned;

    public EditSyncDestinationWizard(WizardContext context, ISyncAgentHandle agent, SyncGroup group, SyncMember member, ServerRegistration source, string memberName)
        : base($"Edit {memberName}", "Settings for this destination only: pause it, give it a schedule of its own, " +
            (group.IsTwoWay ? string.Empty : "filter the rows it gets, ") + "or choose its procedures, functions, triggers and other objects.")
    {
        _context = context;
        _agent = agent;
        _group = group;
        _member = member;
        _source = source;
        _memberName = memberName;
        _settings = new SyncDestinationSettingsStep(group, member);
        _filters = group.IsTwoWay ? null : new SyncDestinationFiltersStep(group, member);
        _objects = new SyncObjectsStep(context, source, group, member);
        _review = new ReviewStep("Save changes", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Destination changed",
            "The Sync Agent uses the new settings from now on.",
            Handover);
        if (_filters is null)
        {
            Initialize(_settings, _objects, _review, execution);
        }
        else
        {
            Initialize(_settings, _filters, _objects, _review, execution);
        }
    }

    public override string? FollowUpText => "Show the Sync page";

    public Func<Task>? ShowSyncPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowSyncPage?.Invoke() ?? Task.CompletedTask;

    private FinalAction Handover() => SyncEditHelpers.Handover(_agent, _group, () => _planned);

    private async Task<ReviewContent> BuildAsync()
    {
        _planned = null;
        await _agent.RefreshAsync();
        var checks = SyncWizardHelpers.AgentChecks(_agent).ToList();
        if (SyncEditHelpers.OutdatedAgentBlocker(_agent, "A destination's own pause, schedule and row filters") is { } outdated)
        {
            checks.Add(outdated);
        }

        var member = _member with
        {
            IsPaused = _settings.IsPaused,
            IntervalSeconds = _settings.Interval,
            RowFilters = _filters?.Filters ?? _member.RowFilters,
            Objects = _objects.IsChanged ? _objects.OwnOptions : _member.Objects,
        };
        var summary = new List<SummaryItem>
        {
            new("Destination", _memberName),
            new("Group", _group.Name),
        };

        if (member.IsPaused != _member.IsPaused)
        {
            summary.Add(new("Syncing", member.IsPaused ? "Paused until you resume it" : "Resumed"));
        }

        if (member.IntervalSeconds != _member.IntervalSeconds)
        {
            summary.Add(new("Runs", member.IntervalSeconds is { } own
                ? $"{SyncOptionsStep.DescribeInterval(own)} (its own schedule)"
                : $"{SyncOptionsStep.DescribeInterval(_group.IntervalSeconds)} (the group's schedule)"));
        }

        var changed = _filters?.Items.Where(i => i.IsChanged).ToList() ?? [];
        if (changed.Count > 0)
        {
            summary.Add(new("Row filters", string.Join("\n", changed.Select(i => $"{i.Name}: {(i.Trimmed.Length == 0 ? "no filter of its own" : i.Trimmed)}"))));
            var tables = _group.TablesFor(member).Where(t => changed.Any(c => t.IsSameTable(c.Table.Schema, c.Table.Table))).ToList();
            checks.AddRange(await WizardHelpers.CheckFiltersAsync(_context, _source, _group.SourceDatabase, tables));
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Tables with a new row filter are copied again to this destination on its next run",
                "Rows that no longer match are deleted there, and rows that now match are added. The other tables and destinations aren't affected."));
            if (_group.ObjectsFor(member) is { ForeignKeys: true } && changed.Where(i => i.Trimmed.Length > 0).Select(i => i.Name).ToList() is { Count: > 0 } filtered)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Foreign keys to filtered tables are dropped at this destination",
                    $"Rows a foreign key to {WizardHelpers.ListNames(filtered)} needs may not be there, so the Sync Agent drops the foreign keys it copied there that point at them. The group's other destinations keep theirs."));
            }
        }

        if (_objects.IsChanged)
        {
            var objects = _group.ObjectsFor(member);
            summary.Add(new("Objects", $"{(member.Objects is null ? "Same as the group" : "Its own choice")}: {SyncWizardHelpers.DescribeObjects(objects)}"));
            checks.AddRange(SyncWizardHelpers.ObjectChecks(_agent, objects, _group.Direction));
            if (member.Objects is not null &&
                SyncEditHelpers.OutdatedAgentBlocker(_agent, "A destination's own choice of objects", SyncObjectOptions.MinimumDestinationAgentVersion) is { } tooOld)
            {
                checks.Add(tooOld);
            }

            if (_group.CopiesObjectsTo(_member))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Objects that are no longer chosen are dropped at this destination",
                    "Only those the Sync Agent made. Objects it didn't make are left alone, and so are the group's other destinations."));
            }
        }

        if (summary.Count == 2)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Nothing has changed yet", "Go back to change this destination's settings."));
        }

        if (member.IsPaused && !_member.IsPaused)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Changes are kept while it's paused",
                $"The source keeps them {_group.RetentionDays} day(s). If it stays paused longer, it must be copied again."));
        }

        var planned = _group with { Members = _group.Members.Select(m => m.Id == member.Id ? member : m).ToList() };
        if (!checks.Any(c => c.IsBlocking))
        {
            try
            {
                SyncGroupRules.ValidateMember(planned, member);
                _planned = planned;
            }
            catch (AgentRequestException ex)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The destination can't be saved like this", ex.Message));
            }
        }

        return new ReviewContent(summary, new ReplicationScript($"Change destination {_memberName}"), checks);
    }
}

internal static class SyncEditHelpers
{
    /// <summary>The usual intervals, plus <paramref name="current"/> if it's another one (from an imported setup, say).</summary>
    public static IReadOnlyList<Choice<int>> IntervalsWith(int current) =>
        SyncOptionsStep.IntervalChoices.Any(c => c.Value == current)
            ? SyncOptionsStep.IntervalChoices
            : [.. SyncOptionsStep.IntervalChoices, new Choice<int>(current, SyncOptionsStep.DescribeInterval(current), string.Empty)];

    /// <summary>The agent's version when it's older than <paramref name="needed"/>; null otherwise or unknown.</summary>
    public static string? OutdatedVersion(ISyncAgentHandle agent, string needed) =>
        agent.Status?.Agent.Version is { } version && SyncAgentService.IsNewer(needed, version) ? version : null;

    /// <summary>A blocker when the agent is too old to keep a destination's own settings, or to move one.</summary>
    public static PrerequisiteCheck? OutdatedAgentBlocker(ISyncAgentHandle agent, string what, string needed = SyncGroupRules.MinimumEditAgentVersion) =>
        OutdatedVersion(agent, needed) is { } version
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"{AgentName(agent)} is version {version}", $"{what} needs version {needed} or later. {HowToUpdate(agent)}")
            : null;

    /// <summary>The agent on this computer is updated with the app; one on another server gets its package again.</summary>
    public static string HowToUpdate(ISyncAgentHandle agent) => agent.RemoteId is null
        ? "Finish the update in Settings, under Updates."
        : "Save its package again in Settings and run Install.cmd on its server.";

    public static string AgentName(ISyncAgentHandle agent) => agent.RemoteId is null ? "The Sync Agent" : $"The Sync Agent '{agent.Name}'";

    /// <summary>Hands a changed group to the agent that runs it. <paramref name="editedFrom"/>: the group as it was when the wizard opened.</summary>
    public static FinalAction Handover(ISyncAgentHandle agent, SyncGroup editedFrom, Func<SyncGroup?> planned) => new(
        agent.RemoteId is null ? "Hand the change to the Sync Agent" : $"Hand the change to the Sync Agent '{agent.Name}'",
        agent.Location,
        async cancellationToken =>
        {
            var group = planned() ?? throw new InvalidOperationException("The plan is missing. Go back to Review and try again.");
            await agent.Client.SaveGroupAsync(group, [], cancellationToken, editedFrom);
        },
        "The Sync Agent didn't take the change. Check the Sync Agent in Settings.");
}
