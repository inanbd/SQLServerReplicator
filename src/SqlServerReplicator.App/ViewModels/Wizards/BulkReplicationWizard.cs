using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// The quickest way to replicate: pick a source server, tick the databases, pick the destination
/// servers. One publication per database and one subscription per destination are created.
/// </summary>
public sealed class BulkReplicationWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly BulkSourceStep _source;
    private readonly BulkDestinationStep _destinations;
    private readonly BulkOptionsStep _options;
    private readonly ReviewStep _review;

    public BulkReplicationWizard(WizardContext context, ServerRegistration? source)
        : base("Replicate databases", "Copy one or many databases to other servers and keep them in sync.")
    {
        _context = context;
        _source = new BulkSourceStep(context, source);
        _destinations = new BulkDestinationStep(context, _source);
        _options = new BulkOptionsStep(_source, _destinations);
        _review = new ReviewStep("Start replication", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Replication is set up",
            "Snapshots are being created and delivered. The copies will be ready in a few minutes, depending on data size. Follow the progress on the dashboard.");
        Initialize(_source, _destinations, _options, _review, execution);
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var server = _source.SelectedServer!;
        var info = await _context.Catalog.InspectAsync(server);
        var target = ScriptTarget.For(server);
        var type = _source.Mode;
        var checks = PrerequisiteChecker.CheckPublisher(info, target, null, type, server.Address).ToList();
        var preparation = new ReplicationScript("Preparation");

        if (!info.Distributor.IsInstalled)
        {
            preparation.AddRange(WizardHelpers.DefaultDistribution(server, info).Steps);
        }

        var items = new List<BulkDatabaseItem>();
        foreach (var database in _source.SelectedDatabases)
        {
            var db = info.FindDatabase(database.Name) ?? throw new InvalidOperationException($"Database '{database.Name}' no longer exists.");
            var dbChecks = PrerequisiteChecker.CheckPublisher(info, target, db.Name, type, server.Address)
                .Where(c => c.Title.Contains($"'{db.Name}'", StringComparison.Ordinal))
                .ToList();
            foreach (var check in dbChecks)
            {
                if (check is { IsBlocking: true, Fix: { } fix })
                {
                    preparation.Add(fix);
                    checks.Add(check with { Severity = CheckSeverity.Info, Title = check.Title + " — this will be fixed automatically" });
                }
                else
                {
                    checks.Add(check);
                }
            }

            var state = db.IsPublished
                ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublishingStateAsync(server, db.Name))
                : PublishingState.Empty;
            var name = NameRules.SuggestPublicationName(db.Name, _options.PublicationNamePattern);
            for (var n = 2; state.HasPublication(name); n++)
            {
                name = NameRules.SuggestPublicationName(db.Name, _options.PublicationNamePattern) + "_" + n;
            }

            items.Add(new BulkDatabaseItem
            {
                Database = db.Name,
                Articles = database.EligibleTables(type).Select(ArticleSelection.From).ToList(),
                PublicationName = name,
                EnableDatabaseForPublishing = !db.IsPublished,
                CreateLogReaderAgent = !state.LogReaderAgentExists,
            });
        }

        var subscribers = new List<BulkSubscriber>();
        foreach (var destination in _destinations.Selected)
        {
            var destinationInfo = await _context.Catalog.InspectAsync(destination.Server);
            checks.AddRange(PrerequisiteChecker.CheckSubscriber(destinationInfo, type, SubscriptionKind.Push, destination.Server.Address)
                .Where(c => c.Severity != CheckSeverity.Passed)
                .For(destination.Server.EffectiveName));
            subscribers.Add(new BulkSubscriber
            {
                Server = ScriptTarget.For(destination.Server),
                ReplicationName = destinationInfo.ServerName,
                DatabaseNamePattern = destination.NamePattern.Trim(),
                CreateDatabases = destination.CreateDatabases && !destinationInfo.IsAzureSqlDatabase,
                Connection = _options.SubscriberConnection.ToCredential(),
            });
        }

        var request = new BulkReplicationRequest
        {
            Publisher = target,
            PublisherReplicationName = info.ServerName,
            Type = type,
            Databases = items,
            Subscribers = subscribers,
            AgentSecurity = _options.AgentAccount.ToSecurity(),
            SnapshotSchedule = _options.SnapshotSchedule.ToSchedule(),
            DistributionSchedule = _options.DistributionSchedule.ToSchedule(),
            StartSnapshots = _options.StartNow,
            DistributionSetup = preparation.Steps.Count > 0 ? preparation : null,
        };

        foreach (var problem in BulkReplicationPlanner.Validate(request))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, problem));
        }

        var script = checks.Any(c => c.IsBlocking) ? new ReplicationScript("Not ready") : BulkReplicationPlanner.Build(request);
        var tableCount = items.Sum(i => i.Articles.Count);
        var summary = new List<SummaryItem>
        {
            new("Source", $"{server.EffectiveName} ({info.ServerName})"),
            new("Mode", type == ReplicationType.Transactional ? "Continuous (transactional replication)" : "Scheduled full copies (snapshot replication)"),
            new("Databases", $"{items.Count}: {string.Join(", ", items.Select(i => i.Database))}"),
            new("Tables", $"{tableCount} in total" + (_options.SkippedTableCount > 0 ? $"; {_options.SkippedTableCount} skipped (see Options)" : string.Empty)),
        };

        foreach (var destination in _destinations.Selected)
        {
            summary.Add(new("Destination", $"{destination.Server.EffectiveName}: {string.Join(", ", items.Select(i => NameRules.ApplyPattern(destination.NamePattern.Trim(), i.Database)))}"));
        }

        if (!info.Distributor.IsInstalled)
        {
            summary.Add(new("Distribution", "Will be set up on the source server first (default options)"));
        }

        summary.Add(new("Synchronization", _options.DistributionSchedule.ToSchedule().Describe()));
        summary.Add(new("Snapshots", _options.SnapshotSchedule.ToSchedule().Describe() + (_options.StartNow ? "; first one starts right away" : string.Empty)));
        summary.Add(new("Agents run as", _options.AgentAccount.Mode == AgentAccountMode.WindowsAccount ? _options.AgentAccount.Login! : "SQL Server Agent service account"));
        return new ReviewContent(summary, script, checks);
    }
}

public sealed partial class SourceDatabaseItem(DatabaseInfo database, Action changed) : ObservableObject
{
    private IReadOnlyList<TableInfo>? _tables;

    public DatabaseInfo Database { get; } = database;
    public string Name => Database.Name;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _detail = "Reading tables…";

    [ObservableProperty]
    private bool _isLoaded;

    [ObservableProperty]
    private string? _loadError;

    public IReadOnlyList<TableInfo> Tables => _tables ?? [];

    public IEnumerable<TableInfo> EligibleTables(ReplicationType type) =>
        Tables.Where(t => ArticleEligibility.Evaluate(t, type).IsSupported);

    public IEnumerable<TableInfo> SkippedTables(ReplicationType type) =>
        Tables.Where(t => !ArticleEligibility.Evaluate(t, type).IsSupported);

    public void SetTables(IReadOnlyList<TableInfo> tables, ReplicationType type)
    {
        _tables = tables;
        IsLoaded = true;
        UpdateDetail(type);
    }

    public void UpdateDetail(ReplicationType type)
    {
        if (!IsLoaded)
        {
            return;
        }

        var eligible = EligibleTables(type).Count();
        var skipped = Tables.Count - eligible;
        Detail = Tables.Count == 0
            ? "No tables"
            : $"{Tables.Count} table{(Tables.Count == 1 ? string.Empty : "s")}" + (skipped > 0 ? $" · {skipped} can't be replicated" : string.Empty) +
              (Database.IsPublished ? " · already publishing" : string.Empty);
        changed();
    }

    partial void OnIsSelectedChanged(bool value) => changed();
}

public sealed partial class BulkSourceStep : WizardStep
{
    private readonly WizardContext _context;

    public BulkSourceStep(WizardContext context, ServerRegistration? source)
    {
        _context = context;
        _selectedServer = source;
    }

    public override string Title => "Source";
    public override string Description => "Choose the server and the databases to replicate.";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<SourceDatabaseItem> Databases { get; } = [];
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    public IReadOnlyList<Choice<ReplicationType>> Modes { get; } =
    [
        new(ReplicationType.Transactional, "Keep the copies continuously up to date",
            "Every change is copied within seconds (transactional replication). Tables need a primary key."),
        new(ReplicationType.Snapshot, "Refresh full copies on a schedule",
            "The whole database is copied again on a schedule (snapshot replication). Good for small or rarely changing data."),
    ];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private ReplicationType _mode = ReplicationType.Transactional;

    public ServerInfo? Info { get; private set; }

    public IReadOnlyList<SourceDatabaseItem> SelectedDatabases => Databases.Where(d => d.IsSelected).ToList();

    public string SelectionText => $"{SelectedDatabases.Count} of {Databases.Count} databases selected";

    public override async Task OnEnterAsync()
    {
        if (SelectedServer is not null && Info is null)
        {
            await LoadServerAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadServerAsync();

    partial void OnModeChanged(ReplicationType value)
    {
        foreach (var db in Databases)
        {
            db.UpdateDetail(value);
        }

        RefreshChecks();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var db in Databases)
        {
            db.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var db in Databases)
        {
            db.IsSelected = false;
        }
    }

    private async Task LoadServerAsync()
    {
        Info = null;
        Databases.Clear();
        Checks.Clear();
        var server = SelectedServer;
        if (server is null)
        {
            return;
        }

        var loaded = await LoadAsync($"Connecting to {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            if (SelectedServer != server)
            {
                return;
            }

            Info = info;
            foreach (var db in info.Databases.Where(d => d.IsUserDatabase && d.IsOnline && !d.IsReadOnly))
            {
                Databases.Add(new SourceDatabaseItem(db, Changed));
            }

            RefreshChecks();
        });

        if (!loaded || Info is null)
        {
            return;
        }

        // Read table lists in the background, a few databases at a time.
        using var gate = new SemaphoreSlim(4);
        var mode = Mode;
        await Task.WhenAll(Databases.ToList().Select(async item =>
        {
            await gate.WaitAsync();
            try
            {
                var tables = await WizardHelpers.OffUiThread(() => _context.Inspector.GetTablesAsync(server, item.Name));
                item.SetTables(tables, Mode);
            }
            catch (Exception ex)
            {
                item.LoadError = SqlErrorTranslator.ToFriendlyMessage(ex);
                item.Detail = "Couldn't read tables";
            }
            finally
            {
                gate.Release();
            }
        }));
        Validate();
    }

    private void RefreshChecks()
    {
        Checks.Clear();
        if (Info is null || SelectedServer is null)
        {
            return;
        }

        foreach (var check in PrerequisiteChecker.CheckPublisher(Info, ScriptTarget.For(SelectedServer), null, Mode, SelectedServer.Address)
                     .Where(c => c.Severity != CheckSeverity.Passed))
        {
            Checks.Add(check);
        }

        Validate();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(SelectionText));
        Validate();
    }

    protected override string? GetProblem()
    {
        if (SelectedServer is null)
        {
            return "Choose the source server.";
        }

        if (Error is not null)
        {
            return "The server couldn't be reached.";
        }

        if (Info is null)
        {
            return "Connecting…";
        }

        if (Checks.Any(c => c.IsBlocking))
        {
            return "This server can't publish yet; see the items marked in red.";
        }

        var selected = SelectedDatabases;
        if (selected.Count == 0)
        {
            return Databases.Count == 0 ? "This server has no user databases." : "Select at least one database.";
        }

        if (selected.FirstOrDefault(d => !d.IsLoaded && d.LoadError is null) is { } loading)
        {
            return $"Reading tables in {loading.Name}…";
        }

        if (selected.FirstOrDefault(d => d.LoadError is not null) is { } failed)
        {
            return $"{failed.Name}: {failed.LoadError}";
        }

        if (selected.FirstOrDefault(d => !d.EligibleTables(Mode).Any()) is { } empty)
        {
            return $"'{empty.Name}' has no tables that can be replicated in this mode.";
        }

        return null;
    }
}

public sealed partial class DestinationItem(ServerRegistration server, Action changed) : ObservableObject
{
    public ServerRegistration Server { get; } = server;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _namePattern = "{Database}";

    [ObservableProperty]
    private bool _createDatabases = true;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    private ServerInfo? _info;

    [ObservableProperty]
    private string? _problem;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _preview = string.Empty;

    public bool CanCreateDatabases => Info is null || !Info.IsAzureSqlDatabase;

    partial void OnIsSelectedChanged(bool value) => changed();
    partial void OnNamePatternChanged(string value) => changed();
    partial void OnCreateDatabasesChanged(bool value) => changed();
    partial void OnProblemChanged(string? value) => changed();

    partial void OnInfoChanged(ServerInfo? value)
    {
        OnPropertyChanged(nameof(CanCreateDatabases));
        if (value?.IsAzureSqlDatabase == true)
        {
            CreateDatabases = false;
        }

        changed();
    }
}

public sealed partial class BulkDestinationStep(WizardContext context, BulkSourceStep source) : WizardStep
{
    private Guid? _builtForSource;

    public override string Title => "Destinations";
    public override string Description => "Choose the servers that will receive the copies and how the copied databases are named.";

    public ObservableCollection<DestinationItem> Items { get; } = [];

    public IReadOnlyList<DestinationItem> Selected => Items.Where(i => i.IsSelected).ToList();

    public override Task OnEnterAsync()
    {
        var sourceId = source.SelectedServer!.Id;
        if (_builtForSource != sourceId || Items.Count != context.Catalog.Servers.Count)
        {
            _builtForSource = sourceId;
            Items.Clear();
            foreach (var server in context.Catalog.Servers)
            {
                var item = new DestinationItem(server, Changed)
                {
                    NamePattern = server.Id == sourceId ? "{Database}_Copy" : "{Database}",
                };
                item.PropertyChanged += async (_, e) =>
                {
                    if (e.PropertyName == nameof(DestinationItem.IsSelected) && item.IsSelected && item.Info is null && !item.IsChecking)
                    {
                        await CheckAsync(item);
                    }
                };
                Items.Add(item);
            }
        }

        Changed();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (await context.Launcher.AddServerAsync() is { } server)
        {
            _builtForSource = null;
            await OnEnterAsync();
            var item = Items.FirstOrDefault(i => i.Server.Id == server.Id);
            if (item is not null)
            {
                item.IsSelected = true;
            }
        }
    }

    private async Task CheckAsync(DestinationItem item)
    {
        item.IsChecking = true;
        item.StatusText = "Checking…";
        try
        {
            var info = await context.Catalog.InspectAsync(item.Server);
            var capability = ReplicationCapabilities.CanSubscribe(info, source.Mode, SubscriptionKind.Push);
            item.Problem = capability.IsSupported ? null : capability.Reason;
            item.StatusText = WizardHelpers.Describe(info);
            item.Info = info;
        }
        catch (Exception ex)
        {
            item.Problem = SqlErrorTranslator.ToFriendlyMessage(ex);
            item.StatusText = "Couldn't connect";
        }
        finally
        {
            item.IsChecking = false;
        }
    }

    private void Changed()
    {
        var databases = source.SelectedDatabases.Select(d => d.Name).ToList();
        foreach (var item in Items)
        {
            var names = databases.Take(4).Select(d => NameRules.ApplyPattern(item.NamePattern ?? string.Empty, d)).ToList();
            item.Preview = names.Count == 0 ? string.Empty : "Creates: " + string.Join(", ", names) + (databases.Count > 4 ? $" and {databases.Count - 4} more" : string.Empty);
        }

        Validate();
    }

    protected override string? GetProblem()
    {
        var selected = Selected;
        if (selected.Count == 0)
        {
            return "Select at least one destination server.";
        }

        var databases = source.SelectedDatabases;
        foreach (var item in selected)
        {
            if (item.IsChecking || item.Info is null && item.Problem is null)
            {
                return $"Checking {item.Server.EffectiveName}…";
            }

            if (item.Problem is not null)
            {
                return $"{item.Server.EffectiveName}: {item.Problem}";
            }

            if (string.IsNullOrWhiteSpace(item.NamePattern))
            {
                return $"{item.Server.EffectiveName}: enter a name for the copies, such as {{Database}}.";
            }

            if (databases.Count > 1 && !item.NamePattern.Contains("{Database}", StringComparison.OrdinalIgnoreCase))
            {
                return $"{item.Server.EffectiveName}: the name must include {{Database}} so each database gets its own copy.";
            }

            if (item.Server.Id == source.SelectedServer?.Id &&
                databases.Any(d => string.Equals(NameRules.ApplyPattern(item.NamePattern.Trim(), d.Name), d.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return $"{item.Server.EffectiveName} is also the source, so the copies need different names (for example {{Database}}_Copy).";
            }
        }

        return null;
    }
}

public sealed partial class BulkOptionsStep : WizardStep
{
    private readonly BulkSourceStep _source;
    private readonly BulkDestinationStep _destinations;
    private ReplicationType? _schedulesFor;

    public BulkOptionsStep(BulkSourceStep source, BulkDestinationStep destinations)
    {
        _source = source;
        _destinations = destinations;
        AgentAccount = new AgentAccountEditor(Validate);
        SubscriberConnection = new ConnectionCredentialEditor("Connection to destinations",
            "Needed for Azure SQL Database, or when the agent's Windows account has no access to the destination servers.", Validate);
        _distributionSchedule = new ScheduleEditor("Synchronization", ScheduleKind.Continuous, allowContinuous: true, Validate);
        _snapshotSchedule = new ScheduleEditor("New snapshots", ScheduleKind.OnDemand, allowContinuous: false, Validate);
    }

    public override string Title => "Options";
    public override string Description => "The defaults suit most setups. Change them if you need to.";

    [ObservableProperty]
    private ScheduleEditor _distributionSchedule;

    [ObservableProperty]
    private ScheduleEditor _snapshotSchedule;

    [ObservableProperty]
    private bool _startNow = true;

    [ObservableProperty]
    private string _publicationNamePattern = "{Database}_Publication";

    [ObservableProperty]
    private int _skippedTableCount;

    public ObservableCollection<string> SkippedTables { get; } = [];

    public AgentAccountEditor AgentAccount { get; }
    public ConnectionCredentialEditor SubscriberConnection { get; }

    public override Task OnEnterAsync()
    {
        AgentAccount.RemoteDistributor = WizardHelpers.RemoteDistributorOf(_source.Info);
        var mode = _source.Mode;
        if (_schedulesFor != mode)
        {
            _schedulesFor = mode;
            if (mode == ReplicationType.Snapshot)
            {
                DistributionSchedule = new ScheduleEditor("Synchronization", ScheduleKind.Daily, allowContinuous: false, Validate, dailyAt: "02:00");
                SnapshotSchedule = new ScheduleEditor("New snapshots", ScheduleKind.Daily, allowContinuous: false, Validate, dailyAt: "01:00");
            }
            else
            {
                DistributionSchedule = new ScheduleEditor("Synchronization", ScheduleKind.Continuous, allowContinuous: true, Validate);
                SnapshotSchedule = new ScheduleEditor("New snapshots", ScheduleKind.OnDemand, allowContinuous: false, Validate);
            }
        }

        SkippedTables.Clear();
        foreach (var db in _source.SelectedDatabases)
        {
            foreach (var table in db.SkippedTables(mode))
            {
                SkippedTables.Add($"{db.Name}: {table.QualifiedName} — {ArticleEligibility.Evaluate(table, mode).Reason}");
            }
        }

        SkippedTableCount = SkippedTables.Count;
        SubscriberConnection.RequiredReason = _destinations.Selected.Any(d => d.Info?.IsAzureSqlDatabase == true)
            ? "Azure SQL Database destinations need a SQL Server login."
            : null;
        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        (string.IsNullOrWhiteSpace(PublicationNamePattern) || !PublicationNamePattern.Contains("{Database}", StringComparison.OrdinalIgnoreCase)
            ? "The publication name must include {Database}."
            : NameRules.ValidatePublicationName(NameRules.ApplyPattern(PublicationNamePattern, "x"))) ??
        DistributionSchedule?.Problem ?? SnapshotSchedule?.Problem ?? AgentAccount?.Problem ?? SubscriberConnection?.Problem;
}
