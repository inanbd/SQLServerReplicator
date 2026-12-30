using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>A procedure, function, view, type, sequence or synonym in the Objects step.</summary>
public sealed partial class SyncObjectItem(SyncObjectName name, string? related, string? problem, Action changed) : ObservableObject
{
    public SyncObjectName Name { get; } = name;
    public string Title => Name.QualifiedName;
    public string KindText => char.ToUpperInvariant(Name.Kind.DisplayName()[0]) + Name.Kind.DisplayName()[1..];

    /// <summary>Why it belongs with the chosen tables, e.g. "Uses dbo.Orders"; null when it doesn't.</summary>
    public string? Related { get; } = related;
    public bool IsRelated => Related is not null;

    /// <summary>Why it can't be copied (encrypted, CLR); null when it can.</summary>
    public string? Problem { get; } = problem;
    public bool CanCopy => Problem is null;

    /// <summary>Whether it was ticked before the user changed anything.</summary>
    public bool IsSelectedByDefault { get; init; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>A part of the tables (indexes, constraints, triggers) that can be copied or not.</summary>
public sealed partial class SyncTablePartChoice(string title, string description, int count, Action changed) : ObservableObject
{
    public string Title { get; } = title;
    public string Description { get; } = description;
    public int Count { get; set; } = count;

    public string CountText => Count == 1 ? "1 on the chosen tables" : $"{Count} on the chosen tables";

    /// <summary>What screen readers hear for the choice in its list.</summary>
    public override string ToString() => $"{Title}, {CountText}";

    [ObservableProperty]
    private bool _isSelected = true;

    public void Refresh() => OnPropertyChanged(nameof(CountText));

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>Where one destination's choice of objects comes from.</summary>
public enum SyncDestinationObjects
{
    /// <summary>It gets what the group chooses, also when that changes later.</summary>
    Group,
    Own,

    /// <summary>Only the tables and their rows, whatever the group copies.</summary>
    None,
}

/// <summary>
/// Choose the procedures, functions, views, triggers and other objects that the destinations get
/// besides the rows. Objects that belong with the chosen tables are ticked to start with. When it's
/// about one destination, that can follow the group or have a choice of its own.
/// </summary>
public sealed partial class SyncObjectsStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly Func<ServerRegistration> _server;
    private readonly Func<string> _database;
    private readonly Func<IReadOnlyList<ArticleSelection>> _tables;
    private readonly Func<SyncDirection> _direction;
    private readonly SyncObjectOptions? _current;
    private readonly SyncGroup? _group;
    private readonly SyncMember? _member;
    private readonly SyncDestinationObjects _choiceNow = SyncDestinationObjects.Own;
    private string? _loadedFor;
    private string? _loadedChoice;
    private bool _loading;

    /// <param name="current">The group's choice today, when changing an existing group.</param>
    public SyncObjectsStep(
        WizardContext context, Func<ServerRegistration> server, Func<string> database, Func<IReadOnlyList<ArticleSelection>> tables,
        Func<SyncDirection> direction, SyncObjectOptions? current = null, bool isExistingGroup = false)
    {
        _context = context;
        _server = server;
        _database = database;
        _tables = tables;
        _direction = direction;
        _current = current;
        IsExistingGroup = isExistingGroup;
        _copyObjects = !isExistingGroup || current is { IsEmpty: false };
        _includeNew = current?.IncludeNew ?? false;
        Indexes = new SyncTablePartChoice("Indexes", "Indexes and unique constraints, except the primary key, which every copy has.", 0, Changed);
        CheckConstraints = new SyncTablePartChoice("Check constraints", "Rules on the values of a row.", 0, Changed);
        ForeignKeys = new SyncTablePartChoice("Foreign keys", "Only between the chosen tables, and not to a table whose rows are filtered.", 0, Changed);
        Triggers = new SyncTablePartChoice("Triggers", string.Empty, 0, Changed);
        if (current is not null)
        {
            Indexes.IsSelected = current.Indexes;
            CheckConstraints.IsSelected = current.CheckConstraints;
            ForeignKeys.IsSelected = current.ForeignKeys;
            Triggers.IsSelected = current.Triggers;
        }

        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is SyncObjectItem item &&
                           (!ShowRelatedOnly || item.IsRelated || item.IsSelected) &&
                           (string.IsNullOrWhiteSpace(SearchText) || item.Title.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What one destination of a group gets: the same as the group, or a choice of its own that starts as the group's.</summary>
    public SyncObjectsStep(WizardContext context, ServerRegistration source, SyncGroup group, SyncMember member)
        : this(context, () => source, () => group.SourceDatabase, () => group.Tables, () => group.Direction,
            group.CopiesObjectsTo(member) ? group.ObjectsFor(member) : null, isExistingGroup: true)
    {
        _group = group;
        _member = member;
        _choice = _choiceNow = member.Objects switch
        {
            null => SyncDestinationObjects.Group,
            { IsEmpty: true } => SyncDestinationObjects.None,
            _ => SyncDestinationObjects.Own,
        };
        _copyObjects = true;
    }

    public override string Title => "Objects";

    public override string Description => IsForDestination
        ? "Choose the procedures, functions, views, triggers and other objects this destination gets besides the rows. The group's other destinations aren't affected."
        : "Copy procedures, functions, views, triggers and the tables' indexes and constraints too. The Sync Agent creates them after the first copy and keeps them up to date with the source.";

    public bool IsExistingGroup { get; }

    /// <summary>It's about one destination, which may simply follow the group.</summary>
    public bool IsForDestination => _member is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ChoiceText))]
    private SyncDestinationObjects _choice = SyncDestinationObjects.Own;

    /// <summary>The objects to tick. A destination needs them only for a choice of its own.</summary>
    public bool ShowList => Choice == SyncDestinationObjects.Own;

    public string ChoiceText => Choice switch
    {
        SyncDestinationObjects.Group => _group?.Objects is { IsEmpty: false } objects
            ? $"The group copies {objects.Describe()}. This destination follows it, also when that changes."
            : "The group copies only the tables and their rows. This destination follows it, also when that changes.",
        SyncDestinationObjects.None => "The tables with their columns, primary keys and rows. Objects the Sync Agent made at this destination are dropped.",
        _ => "What's ticked here, whatever the group copies. Objects the Sync Agent made at this destination and that aren't ticked are dropped.",
    };

    public ObservableCollection<SyncObjectItem> Items { get; } = [];
    public ICollectionView View { get; }
    public bool HasItems => Items.Count > 0;
    public SyncTablePartChoice Indexes { get; }
    public SyncTablePartChoice CheckConstraints { get; }
    public SyncTablePartChoice ForeignKeys { get; }
    public SyncTablePartChoice Triggers { get; }
    public IReadOnlyList<SyncTablePartChoice> Parts => [Indexes, CheckConstraints, ForeignKeys, Triggers];

    /// <summary>Copy objects at all; off means the destinations get only the tables and their rows.</summary>
    [ObservableProperty]
    private bool _copyObjects;

    /// <summary>Also take objects created at the source later (everything not unticked here).</summary>
    [ObservableProperty]
    private bool _includeNew;

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private bool _showRelatedOnly;

    public bool IsTwoWay => _direction() == SyncDirection.TwoWay;

    public string TriggerNote => IsTwoWay
        ? "Two-way destinations get them switched on, so they run for changes made there. They skip the changes the Sync Engine brings from other databases, whose triggers already ran."
        : "One-way copies get them switched off: what they do at the source arrives with the synced rows.";

    public string CountText
    {
        get
        {
            var selected = Items.Count(i => i.IsSelected && i.CanCopy);
            var related = Items.Count(i => i.IsRelated);
            var text = $"{selected} of {Items.Count(i => i.CanCopy)} selected · {related} belong with the chosen tables";
            var blocked = Items.Count(i => !i.CanCopy);
            return blocked > 0 ? $"{text} · {blocked} can't be copied" : text;
        }
    }

    /// <summary>Shown when tables are renamed at the destinations: code that names them still uses the source's names.</summary>
    public string? RenamedNote
    {
        get
        {
            var renamed = _tables().Where(t => !string.Equals(t.EffectiveDestinationSchema, t.Schema, StringComparison.OrdinalIgnoreCase) ||
                                               !string.Equals(t.EffectiveDestinationTable, t.Table, StringComparison.OrdinalIgnoreCase)).ToList();
            return renamed.Count == 0
                ? null
                : $"{WizardHelpers.DescribeNames(renamed.Select(r => $"{r.QualifiedName} → {r.EffectiveDestinationSchema}.{r.EffectiveDestinationTable}").ToList())}: " +
                  "procedures, functions and views are copied as written, so where they name a renamed table they still use its source name. Triggers are moved to the renamed tables.";
        }
    }

    /// <summary>The choice, or null when no objects are copied.</summary>
    public SyncObjectOptions? Options
    {
        get
        {
            if (!CopyObjects)
            {
                return null;
            }

            var copyable = Items.Where(i => i.CanCopy).ToList();
            return new SyncObjectOptions
            {
                IncludeNew = IncludeNew,
                Included = IncludeNew ? [] : copyable.Where(i => i.IsSelected).Select(i => i.Name).ToList(),
                Excluded = IncludeNew ? copyable.Where(i => !i.IsSelected).Select(i => i.Name).ToList() : [],
                Indexes = Indexes.IsSelected,
                CheckConstraints = CheckConstraints.IsSelected,
                ForeignKeys = ForeignKeys.IsSelected,
                Triggers = Triggers.IsSelected,
            };
        }
    }

    /// <summary>A destination's choice: null follows the group, empty options mean only the tables and their rows.</summary>
    public SyncObjectOptions? OwnOptions => Choice switch
    {
        SyncDestinationObjects.Group => null,
        SyncDestinationObjects.None => new SyncObjectOptions(),
        _ => Options,
    };

    /// <summary>Whether a destination's choice differs from what it has now.</summary>
    public bool IsChanged => IsForDestination && (Choice != _choiceNow || (Choice == SyncDestinationObjects.Own && Options!.Key() != _loadedChoice));

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    partial void OnShowRelatedOnlyChanged(bool value) => View.Refresh();

    partial void OnCopyObjectsChanged(bool value) => Changed();

    partial void OnIncludeNewChanged(bool value) => Changed();

    partial void OnChoiceChanged(SyncDestinationObjects value)
    {
        if (ShowList)
        {
            _ = LoadObjectsAsync();
        }
        else
        {
            Error = null;
        }
    }

    /// <summary>A destination that follows the group needs no list; it's read when the person asks for a choice of its own.</summary>
    public override Task OnEnterAsync() => ShowList ? LoadObjectsAsync() : Task.CompletedTask;

    private async Task LoadObjectsAsync()
    {
        OnPropertyChanged(nameof(TriggerNote));
        OnPropertyChanged(nameof(RenamedNote));
        var server = _server();
        var database = _database();
        var tables = _tables();
        var key = $"{server.Id}|{database}|{string.Join(",", tables.Select(t => t.QualifiedName))}";
        if (_loadedFor == key)
        {
            return;
        }

        SyncObjectCatalog? catalog = null;
        var loaded = await LoadAsync($"Reading procedures, views and other objects in {database}…", async () =>
        {
            catalog = await WizardHelpers.OffUiThread(() =>
                _context.Inspector.GetSyncObjectsAsync(server, database, tables.Select(t => (t.Schema, t.Table)).ToList()));
        });
        if (!loaded || catalog is null)
        {
            return;
        }

        var firstLoad = _loadedFor is null;

        // With other tables, other objects belong with them. Only what the user ticked or unticked stays as it was.
        var previous = Items.Where(i => i.IsSelected != i.IsSelectedByDefault).ToDictionary(i => i.Name, i => i.IsSelected);
        _loadedFor = key;
        _loading = true;
        try
        {
            Items.Clear();
            var related = SyncObjectRelations.Find(catalog, tables.Select(t => (t.Schema, t.Table)).ToList());
            var entries = catalog.Modules.Where(m => m.Kind != SyncObjectKind.Trigger).Select(m => (m.ObjectName, m.Problem))
                .Concat(catalog.Types.Select(t => (t.ObjectName, t.Problem)))
                .Concat(catalog.Sequences.Select(s => (s.ObjectName, (string?)null)))
                .Concat(catalog.Synonyms.Select(s => (s.ObjectName, (string?)null)));
            foreach (var (name, problem) in entries.OrderBy(e => related.ContainsKey(e.ObjectName) ? 0 : 1).ThenBy(e => e.ObjectName.Schema).ThenBy(e => e.ObjectName.Name))
            {
                var byDefault = problem is null && (_current is not null ? _current.Takes(name) : related.ContainsKey(name));
                var item = new SyncObjectItem(name, related.GetValueOrDefault(name), problem, Changed) { IsSelectedByDefault = byDefault };
                item.IsSelected = item.CanCopy && !firstLoad && previous.FirstOrDefault(p => p.Key.Matches(name)) is { Key: not null } before
                    ? before.Value
                    : byDefault;
                Items.Add(item);
            }

            var tableNames = tables.Select(t => (t.Schema, t.Table)).ToList();
            bool OnTables(string schema, string table) => tableNames.Any(t => string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                                                                              string.Equals(t.Table, table, StringComparison.OrdinalIgnoreCase));
            Indexes.Count = catalog.Indexes.Count(i => OnTables(i.TableSchema, i.TableName));
            CheckConstraints.Count = catalog.CheckConstraints.Count(c => OnTables(c.TableSchema, c.TableName));
            ForeignKeys.Count = catalog.ForeignKeys.Count(f => OnTables(f.TableSchema, f.TableName) && OnTables(f.ReferencedSchema, f.ReferencedTable));
            Triggers.Count = catalog.Modules.Count(m => m.Kind == SyncObjectKind.Trigger && m.ParentSchema is not null && OnTables(m.ParentSchema, m.ParentName!));
            foreach (var part in Parts)
            {
                part.Refresh();
            }
        }
        finally
        {
            _loading = false;
        }

        // What the source no longer has isn't a change the person made.
        if (firstLoad && _member?.Objects is { IsEmpty: false } own)
        {
            _loadedChoice = LoadedKey(own);
        }

        Changed();
    }

    /// <summary>A choice as this list shows it when nobody has changed anything.</summary>
    private string LoadedKey(SyncObjectOptions choice)
    {
        var copyable = Items.Where(i => i.CanCopy).ToList();
        return (choice with
        {
            Included = choice.IncludeNew ? [] : copyable.Where(i => i.IsSelectedByDefault).Select(i => i.Name).ToList(),
            Excluded = choice.IncludeNew ? copyable.Where(i => !i.IsSelectedByDefault).Select(i => i.Name).ToList() : [],
        }).Key();
    }

    [RelayCommand]
    private void SelectRelated()
    {
        foreach (var item in Items.Where(i => i.CanCopy))
        {
            item.IsSelected = item.IsRelated;
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in View.Cast<SyncObjectItem>().Where(i => i.CanCopy))
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in View.Cast<SyncObjectItem>())
        {
            item.IsSelected = false;
        }
    }

    private void Changed()
    {
        if (_loading)
        {
            return;
        }

        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasItems));
        Validate();
    }

    protected override string? GetProblem() =>
        Error is null || !CopyObjects || !ShowList ? null
        : IsForDestination ? "The objects couldn't be read. Choose “Same as the group” or “Only the tables” to go on."
        : "The objects couldn't be read. Turn off copying objects to go on without them.";
}
