using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>A table in the Tables step: whether it is chosen, and its row and column filters.</summary>
public sealed partial class TableItem : ObservableObject
{
    private readonly Capability _eligibility;
    private readonly Action _changed;

    public TableItem(TableInfo table, Capability eligibility, ArticleSelection? current, Action changed, bool allowFilters = true)
    {
        Table = table;
        _eligibility = eligibility;
        AllowFilters = allowFilters;
        Current = current;
        _changed = changed;
        if (current is not null)
        {
            _isSelected = true;
            _rowFilter = current.RowFilter;
            _columns = current.Columns;
        }
    }

    public TableInfo Table { get; }

    /// <summary>How the table is replicated today, when changing an existing publication.</summary>
    public ArticleSelection? Current { get; }

    public string Name => Table.QualifiedName;
    public bool IsEligible => _eligibility.IsSupported;
    public string? Reason => _eligibility.Reason;
    public string RowsText => Table.RowCount == 1 ? "1 row" : $"{Table.RowCount:N0} rows";

    /// <summary>A table that is replicated today can always be unticked, even if it no longer qualifies.</summary>
    public bool CanToggle => IsEligible || Current is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText), nameof(ChangeText), nameof(CanFilter))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText), nameof(ChangeText))]
    private string? _rowFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText), nameof(ChangeText))]
    private IReadOnlyList<string>? _columns;

    /// <summary>Peer-to-peer replication copies whole tables, so it offers no filters.</summary>
    public bool AllowFilters { get; }

    public bool CanFilter => IsSelected && IsEligible && AllowFilters;

    public ArticleSelection ToSelection() =>
        ArticleSelection.From(Table) with
        {
            RowFilter = string.IsNullOrWhiteSpace(RowFilter) ? null : RowFilter.Trim(),
            Columns = Columns,
        };

    /// <summary>Short description of the filters, e.g. "rows where [Region] = N'EU' · 3 columns".</summary>
    public string? FilterText => IsSelected ? ToSelection().DescribeFilters() : null;

    /// <summary>What applying the change will do to this table (only when changing a publication).</summary>
    public string? ChangeText =>
        Current is null
            ? (IsSelected ? "Will be added" : null)
            : !IsSelected
                ? "Will stop replicating"
                : !Current.HasSameFilters(ToSelection()) ? "Filters will change" : null;

    partial void OnIsSelectedChanged(bool value) => _changed();

    partial void OnRowFilterChanged(string? value) => _changed();

    partial void OnColumnsChanged(IReadOnlyList<string>? value) => _changed();
}

/// <summary>Which tables qualify, whether they can be filtered, and which column rules filters follow.</summary>
public sealed record TableRules(string Key, Func<TableInfo, Capability> Evaluate, bool AllowFilters, ReplicationType ColumnRules)
{
    public static TableRules For(ReplicationType type) =>
        new(type.ToString(), t => ArticleEligibility.Evaluate(t, type), type != ReplicationType.PeerToPeer, type);

    /// <summary>The Sync Engine: a primary key is needed, and only one-way sync filters.</summary>
    public static TableRules ForSync(SyncDirection direction) =>
        new($"sync-{direction}", t => ArticleEligibility.EvaluateForSync(t), direction == SyncDirection.OneWay, ReplicationType.Transactional);
}

/// <summary>
/// Choose the tables to replicate and, per table, filter rows and columns. Used both when creating
/// a publication and when changing the tables of an existing one.
/// </summary>
public sealed partial class TablesStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly Func<ServerRegistration> _server;
    private readonly Func<string> _database;
    private readonly Func<TableRules> _rules;
    private readonly Func<Task<IReadOnlyList<ArticleSelection>>>? _loadCurrent;
    private readonly string _description;
    private readonly Dictionary<string, IReadOnlyList<ColumnInfo>> _columnCache = new(StringComparer.OrdinalIgnoreCase);
    private (Guid Server, string Database)? _loadedFor;
    private IReadOnlyList<TableInfo> _tables = [];
    private IReadOnlyList<ArticleSelection> _current = [];
    private string? _evaluatedFor;

    /// <param name="loadCurrent">When changing an existing publication: reads the tables it replicates today.</param>
    public TablesStep(
        WizardContext context,
        Func<ServerRegistration> server,
        Func<string> database,
        Func<ReplicationType> type,
        Func<Task<IReadOnlyList<ArticleSelection>>>? loadCurrent = null,
        string? description = null)
        : this(context, server, database, () => TableRules.For(type()), loadCurrent, description)
    {
    }

    public TablesStep(
        WizardContext context,
        Func<ServerRegistration> server,
        Func<string> database,
        Func<TableRules> rules,
        Func<Task<IReadOnlyList<ArticleSelection>>>? loadCurrent = null,
        string? description = null)
    {
        _context = context;
        _server = server;
        _database = database;
        _rules = rules;
        _loadCurrent = loadCurrent;
        _description = description ?? "Choose the tables to replicate. Use Filter to replicate only some rows or columns of a table.";
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is TableItem t && (string.IsNullOrWhiteSpace(SearchText) || t.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public override string Title => "Tables";
    public override string Description => _description;

    public ObservableCollection<TableItem> Items { get; } = [];
    public ICollectionView View { get; }

    /// <summary>True when changing an existing publication: each table shows what will change.</summary>
    public bool IsChangingPublication => _loadCurrent is not null;

    /// <summary>The tables the publication replicates today (only when changing a publication).</summary>
    public IReadOnlyList<ArticleSelection> CurrentArticles => _current;

    [ObservableProperty]
    private string? _searchText;

    /// <summary>The filter panel for one table, or null when no table is being filtered.</summary>
    [ObservableProperty]
    private ArticleFilterEditor? _filterEditor;

    public int SelectedCount => Items.Count(i => i.IsSelected);

    public string CountText => $"{SelectedCount} of {Items.Count(i => i.IsEligible)} tables selected" +
                               (Items.Any(i => !i.IsEligible) ? $" · {Items.Count(i => !i.IsEligible)} can't be replicated" : string.Empty) +
                               (Items.Count(i => i.IsSelected && i.FilterText is not null) is var filtered and > 0 ? $" · {filtered} filtered" : string.Empty);

    public IReadOnlyList<ArticleSelection> SelectedArticles =>
        Items.Where(i => i.IsSelected && i.CanToggle).Select(i => i.ToSelection()).ToList();

    public IReadOnlyList<TableInfo> SelectedTables =>
        Items.Where(i => i.IsSelected && i.CanToggle).Select(i => i.Table).ToList();

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    public override async Task OnEnterAsync()
    {
        var server = _server();
        var database = _database();
        if (_loadedFor != (server.Id, database))
        {
            var loaded = await LoadAsync($"Reading tables in {database}…", async () =>
            {
                _tables = await WizardHelpers.OffUiThread(() => _context.Inspector.GetTablesAsync(server, database));
                _current = _loadCurrent is null ? [] : await _loadCurrent();
            });
            if (!loaded)
            {
                return;
            }

            _loadedFor = (server.Id, database);
            _evaluatedFor = null;
            _columnCache.Clear();
            FilterEditor = null;
        }

        var rules = _rules();
        if (_evaluatedFor != rules.Key)
        {
            // Keep the user's choices and filters when they go back and change the replication type.
            var previous = Items.ToDictionary(i => i.Name, i => (i.IsSelected, i.RowFilter, i.Columns), StringComparer.OrdinalIgnoreCase);
            var firstLoad = _evaluatedFor is null;
            Items.Clear();
            foreach (var table in _tables)
            {
                var current = _current.FirstOrDefault(a => a.IsSameTable(table.Schema, table.Name));
                var item = new TableItem(table, rules.Evaluate(table), current, Changed, allowFilters: rules.AllowFilters);
                if (!firstLoad && previous.TryGetValue(item.Name, out var before))
                {
                    item.IsSelected = before.IsSelected && item.CanToggle;
                    item.RowFilter = item.AllowFilters ? before.RowFilter : null;
                    item.Columns = item.AllowFilters ? before.Columns : null;
                }
                else if (current is null)
                {
                    // A new publication starts with every eligible table; a change starts from today's tables.
                    item.IsSelected = item.IsEligible && !IsChangingPublication;
                }

                Items.Add(item);
            }

            _evaluatedFor = rules.Key;
            Changed();
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in View.Cast<TableItem>().Where(i => i.IsEligible))
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in View.Cast<TableItem>())
        {
            item.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task EditFilterAsync(TableItem? item)
    {
        if (item is null || !item.CanFilter)
        {
            return;
        }

        var server = _server();
        var database = _database();
        if (!_columnCache.TryGetValue(item.Name, out var columns))
        {
            var loaded = await LoadAsync($"Reading the columns of {item.Name}…", async () =>
            {
                columns = await WizardHelpers.OffUiThread(() => _context.Inspector.GetColumnsAsync(server, database, item.Table.Schema, item.Table.Name));
            });
            if (!loaded || columns is null)
            {
                return;
            }

            _columnCache[item.Name] = columns;
        }

        FilterEditor = new ArticleFilterEditor(item, columns, _rules().ColumnRules,
            filter => WizardHelpers.OffUiThread(() => _context.Inspector.ValidateRowFilterAsync(server, database, item.Table.Schema, item.Table.Name, filter)),
            () =>
            {
                FilterEditor = null;
                Changed();
            });
    }

    partial void OnFilterEditorChanged(ArticleFilterEditor? value) => Validate();

    private void Changed()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CountText));
        Validate();
    }

    protected override string? GetProblem()
    {
        if (Error is not null)
        {
            return "The tables couldn't be read.";
        }

        if (Items.Count == 0)
        {
            return "This database has no user tables.";
        }

        if (FilterEditor is not null)
        {
            return $"Apply or cancel the filter for {FilterEditor.TableName}.";
        }

        return Items.Any(i => i.IsSelected)
            ? null
            : IsChangingPublication
                ? "A publication needs at least one table. To stop replicating everything, remove the publication instead."
                : "Select at least one table.";
    }
}

/// <summary>A column in the filter panel.</summary>
public sealed partial class ColumnChoice : ObservableObject
{
    private readonly Action _changed;

    public ColumnChoice(ColumnInfo column, bool selected, ReplicationType type, Action changed)
    {
        Column = column;
        IsRequired = column.IsRequiredFor(type);
        _isSelected = selected || IsRequired;
        _changed = changed;
    }

    /// <summary>The column can't be left out (see <see cref="ColumnInfo.IsRequiredFor"/>).</summary>
    public bool IsRequired { get; }

    public ColumnInfo Column { get; }
    public string Name => Column.Name;

    /// <summary>What screen readers hear for the column in its list.</summary>
    public override string ToString() => Name;

    public string Detail => string.Join(" · ", new[]
    {
        Column.TypeName,
        Column.IsPrimaryKey ? "key, always replicated" : IsRequired && Column.IsRowVersion ? "always replicated" : IsRequired ? "NOT NULL without a default, always replicated" : null,
        Column.IsIdentity ? "identity" : null,
        Column.IsComputed ? "computed" : null,
        Column.IsNullable || IsRequired ? null : "not null",
    }.Where(p => p is not null));

    public bool IsEnabled => !IsRequired;

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _changed();
}

/// <summary>
/// Edits one table's filters: a row condition (checked by SQL Server without running it) and the
/// columns to replicate. Nothing changes on the table until Apply.
/// </summary>
public sealed partial class ArticleFilterEditor : ObservableObject
{
    private readonly TableItem _item;
    private readonly IReadOnlyList<ColumnInfo> _tableColumns;
    private readonly ReplicationType _type;
    private readonly Func<string, Task<string?>> _check;
    private readonly Action _close;

    public ArticleFilterEditor(TableItem item, IReadOnlyList<ColumnInfo> tableColumns, ReplicationType type, Func<string, Task<string?>> check, Action close)
    {
        _item = item;
        _tableColumns = tableColumns;
        _type = type;
        _check = check;
        _close = close;
        _rowFilter = item.RowFilter;
        foreach (var column in tableColumns)
        {
            var selected = item.Columns is null || item.Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase);
            Columns.Add(new ColumnChoice(column, selected, type, ColumnsChanged));
        }
    }

    public string TableName => _item.Name;
    public ObservableCollection<ColumnChoice> Columns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private string? _rowFilter;

    [ObservableProperty]
    private string? _checkMessage;

    /// <summary>Null until checked; then whether SQL Server accepted the filter.</summary>
    [ObservableProperty]
    private bool? _checkSucceeded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    private bool _isChecking;

    public string ColumnsText => $"{Columns.Count(c => c.IsSelected)} of {Columns.Count} columns";

    /// <summary>The chosen columns, or null when all of them are chosen.</summary>
    public IReadOnlyList<string>? SelectedColumns =>
        Columns.All(c => c.IsSelected) ? null : Columns.Where(c => c.IsSelected).Select(c => c.Name).ToList();

    public string? Problem => FilterRules.ValidateRowFilter(RowFilter) ?? FilterRules.ValidateColumns(_tableColumns, SelectedColumns, _type);

    partial void OnRowFilterChanged(string? value)
    {
        CheckMessage = null;
        CheckSucceeded = null;
    }

    private void ColumnsChanged()
    {
        OnPropertyChanged(nameof(ColumnsText));
        OnPropertyChanged(nameof(Problem));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private bool CanCheck() => !IsChecking;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        if (string.IsNullOrWhiteSpace(RowFilter))
        {
            CheckSucceeded = true;
            CheckMessage = "No row filter: every row is replicated.";
            return;
        }

        IsChecking = true;
        try
        {
            var error = await _check(RowFilter);
            CheckSucceeded = error is null;
            CheckMessage = error ?? "SQL Server accepts this filter.";
        }
        catch (Exception ex)
        {
            CheckSucceeded = false;
            CheckMessage = SqlServerReplicator.SqlServer.SqlErrorTranslator.ToFriendlyMessage(ex);
        }
        finally
        {
            IsChecking = false;
        }
    }

    private bool CanApply() => Problem is null;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply()
    {
        _item.RowFilter = string.IsNullOrWhiteSpace(RowFilter) ? null : RowFilter.Trim();
        _item.Columns = SelectedColumns;
        _close();
    }

    [RelayCommand]
    private void SelectAllColumns()
    {
        foreach (var column in Columns)
        {
            column.IsSelected = true;
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        RowFilter = null;
        SelectAllColumns();
    }

    [RelayCommand]
    private void Cancel() => _close();
}
