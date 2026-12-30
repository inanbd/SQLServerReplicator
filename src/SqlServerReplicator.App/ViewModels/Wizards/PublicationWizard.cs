using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Creates a publication: choose a database, the kind of replication, the tables and the options.</summary>
public sealed class PublicationWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly PublicationSourceStep _source;
    private readonly PublicationTypeStep _type;
    private readonly TablesStep _tables;
    private readonly PublicationSettingsStep _settings;
    private readonly ReviewStep _review;

    /// <summary>Checked once the publication exists: its first snapshot is written right away.</summary>
    private FinalAction? _snapshotCheck;

    public PublicationWizard(WizardContext context, ServerRegistration? server, string? database)
        : base("New publication", "Choose the data you want to share with other servers.")
    {
        _context = context;
        _source = new PublicationSourceStep(context, server, database);
        _type = new PublicationTypeStep(_source,
            () => CloseAndThenAsync(() => context.Launcher.NewPeerToPeerAsync(_source.SelectedServer, _source.SelectedDatabase?.Name)),
            () => CloseAndThenAsync(() => context.Launcher.NewSyncGroupAsync(_source.SelectedServer, _source.SelectedDatabase?.Name)));
        _tables = new TablesStep(context, () => _source.SelectedServer!, () => _source.SelectedDatabase!.Name, () => _type.SelectedType);
        _settings = new PublicationSettingsStep(_source, _type);
        _review = new ReviewStep("Create publication", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Publication created",
            "The publication is ready. Add subscribers to start copying the data to other servers.",
            () => _snapshotCheck)
        {
            FailureAdvice = () => "Fix the cause, delete the partly created publication on the Publications page, then run the wizard again.",
        };
        Initialize(_source, _type, _tables, _settings, _review, execution);
    }

    public override string? FollowUpText => "Add subscribers now";

    protected override Task OnFollowUpAsync() =>
        _context.Launcher.NewSubscriptionAsync(_source.SelectedServer, _source.SelectedDatabase?.Name, _settings.PublicationName.Trim());

    private async Task<ReviewContent> BuildAsync()
    {
        var server = _source.SelectedServer!;
        var database = _source.SelectedDatabase!.Name;
        var type = _type.SelectedType;
        var target = ScriptTarget.For(server);
        var info = await _context.Catalog.InspectAsync(server);
        info = await WizardHelpers.OffUiThread(() => _context.Inspector.CheckDatabaseOwnerAsync(server, info, database));
        _snapshotCheck = await WizardHelpers.SnapshotFolderCheckAsync(_context, server, info);
        var db = info.FindDatabase(database) ?? throw new InvalidOperationException($"Database '{database}' no longer exists.");
        var state = db.HasAnyPublication
            ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublishingStateAsync(server, database))
            : PublishingState.Empty;
        var merge = type == ReplicationType.Merge;

        var checks = PrerequisiteChecker.CheckPublisher(info, target, database, type, server.Address).ToList();
        var script = new ReplicationScript($"Create publication '{_settings.PublicationName.Trim()}' on {server.EffectiveName}");
        var summary = new List<SummaryItem>
        {
            new("Publisher", $"{server.EffectiveName} ({info.ServerName})"),
            new("Database", database),
            new("Replication type", type.DisplayName()),
        };

        if (info.NeedsDistribution)
        {
            script.AddRange(WizardHelpers.DefaultDistribution(server, info).Steps);
            summary.Add(new("Distribution", "Will be set up on this server first (default options)"));
        }

        for (var i = 0; i < checks.Count; i++)
        {
            if (checks[i] is { IsBlocking: true, Fix: { } fix })
            {
                script.Add(fix);
                checks[i] = checks[i] with { Severity = CheckSeverity.Info, Title = checks[i].Title + " — this will be fixed automatically" };
            }
        }

        var name = _settings.PublicationName.Trim();
        if (state.HasPublication(name))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"A publication named '{name}' already exists in '{database}'", "Go back and choose another name."));
        }

        var articles = _tables.SelectedArticles;
        checks.AddRange(await WizardHelpers.CheckFiltersAsync(_context, server, database, articles));
        script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
        {
            Publisher = target,
            Database = database,
            PublicationName = name,
            Description = string.IsNullOrWhiteSpace(_settings.PublicationDescription) ? null : _settings.PublicationDescription.Trim(),
            Type = type,
            Articles = articles,
            EnableDatabaseForPublishing = merge ? !db.IsMergePublished : !db.IsPublished,
            CreateLogReaderAgent = !state.LogReaderAgentExists,
            AgentSecurity = _settings.AgentAccount.ToSecurity(),
            SnapshotSchedule = _settings.SnapshotSchedule.ToSchedule(),
            ReplicateSchemaChanges = _settings.ReplicateSchemaChanges,
            ExistingTableAction = _settings.ExistingTableAction,
            StartSnapshotNow = false,
            Merge = _settings.ToMergeOptions(),
        }));

        if (merge)
        {
            checks.AddRange(MergeChecks(_tables.SelectedTables));
        }

        if (_settings.StartSnapshotNow)
        {
            script.Add(PublicationScriptBuilder.StartSnapshot(target, database, name));
        }

        summary.Add(new("Publication name", name));
        summary.Add(new("Tables", WizardHelpers.DescribeTables(articles)));
        if (articles.Any(a => a.IsFiltered))
        {
            summary.Add(new("Filters", string.Join("\n", articles.Where(a => a.IsFiltered).Select(a => $"{a.QualifiedName}: {a.DescribeFilters()}"))));
        }

        if (merge)
        {
            var options = _settings.ToMergeOptions();
            summary.Add(new("Conflicts", options.DescribePolicy() +
                (options.ColumnLevelTracking ? "; changes to different columns of the same row don't conflict" : string.Empty)));
            summary.Add(new("Offline limit", $"Subscribers that don't synchronize for {options.RetentionDays} days must be reinitialized"));
        }

        summary.Add(new("Snapshot agent", _settings.SnapshotSchedule.ToSchedule().Describe()));
        summary.Add(new("First snapshot", _settings.StartSnapshotNow ? "Created right away" : "Created when you start it"));
        summary.Add(new("Existing tables at subscribers", ExistingTableText(_settings.ExistingTableAction)));
        summary.Add(new("Agents run as", _settings.AgentAccount.ToSecurity().Mode == AgentAccountMode.WindowsAccount ? _settings.AgentAccount.Login! : "SQL Server Agent service account"));
        return new ReviewContent(summary, script, checks);
    }

    /// <summary>What merge replication will change in the published tables.</summary>
    internal static IEnumerable<PrerequisiteCheck> MergeChecks(IReadOnlyList<TableInfo> tables)
    {
        var withoutRowGuid = tables.Where(t => !t.HasRowGuidColumn).Select(t => t.QualifiedName).ToList();
        if (withoutRowGuid.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning,
                withoutRowGuid.Count == 1 ? $"A rowguid column will be added to {withoutRowGuid[0]}" : $"A rowguid column will be added to {withoutRowGuid.Count} tables",
                "Merge replication identifies rows by a uniqueidentifier column and adds one named rowguid when the first snapshot is created" +
                (withoutRowGuid.Count == 1 ? "." : $" ({WizardHelpers.DescribeNames(withoutRowGuid)}).") +
                " INSERT statements that don't list their columns will fail on these tables, so check your applications first.");
        }

        var withIdentity = tables.Where(t => t.HasIdentity).Select(t => t.QualifiedName).ToList();
        if (withIdentity.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, "Identity values are split into ranges",
                $"Each server gets its own range of identity values, so new rows added in different places never get the same number ({WizardHelpers.DescribeNames(withIdentity)}).");
        }

        yield return new PrerequisiteCheck(CheckSeverity.Info, "Merge replication adds triggers to the published tables",
            "They record every change so it can be sent in both directions. Writes to these tables become slightly slower.");
    }

    internal static string ExistingTableText(ExistingTableAction action) => action switch
    {
        ExistingTableAction.Truncate => "Keep the table, replace its rows",
        ExistingTableAction.Keep => "Keep the table and its rows",
        _ => "Drop and recreate",
    };
}

public sealed record DatabaseChoice(DatabaseInfo Info)
{
    public string Name => Info.Name;
    public string Detail => Info.IsPublished ? "Already publishing" : Info.RecoveryModel.Length > 0 ? $"{Info.RecoveryModel.ToLowerInvariant()} recovery" : string.Empty;
}

public sealed partial class PublicationSourceStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly string? _preselectedDatabase;

    public PublicationSourceStep(WizardContext context, ServerRegistration? server, string? database)
    {
        _context = context;
        _preselectedDatabase = database;
        _selectedServer = server;
    }

    public override string Title => "Source";
    public override string Description => "Which server and database hold the data you want to replicate?";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<DatabaseChoice> Databases { get; } = [];
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private DatabaseChoice? _selectedDatabase;

    public ServerInfo? Info { get; private set; }

    public override async Task OnEnterAsync()
    {
        if (SelectedServer is not null && Info is null)
        {
            await LoadServerAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadServerAsync();

    partial void OnSelectedDatabaseChanged(DatabaseChoice? value) => RefreshChecks();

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

        await LoadAsync($"Connecting to {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            if (SelectedServer != server)
            {
                return;
            }

            Info = info;
            foreach (var db in info.Databases.Where(d => d.IsUserDatabase && d.IsOnline))
            {
                Databases.Add(new DatabaseChoice(db));
            }

            SelectedDatabase = Databases.FirstOrDefault(d => string.Equals(d.Name, _preselectedDatabase, StringComparison.OrdinalIgnoreCase));
            RefreshChecks();
        });
    }

    private void RefreshChecks()
    {
        Checks.Clear();
        if (Info is null || SelectedServer is null)
        {
            return;
        }

        foreach (var check in PrerequisiteChecker.CheckPublisher(Info, ScriptTarget.For(SelectedServer), SelectedDatabase?.Name, ReplicationType.Snapshot, SelectedServer.Address))
        {
            // Capability per type is checked on the next page; fixable problems are fixed automatically.
            if (check.Title.Contains("can publish", StringComparison.Ordinal) || check.Title.Contains("can't publish", StringComparison.Ordinal))
            {
                continue;
            }

            Checks.Add(check.Fix is not null ? check with { Severity = CheckSeverity.Warning, Detail = check.Detail + " The app will fix this for you during setup." } : check);
        }

        Validate();
    }

    protected override string? GetProblem()
    {
        if (SelectedServer is null)
        {
            return "Choose a server.";
        }

        if (Error is not null)
        {
            return "The server couldn't be reached.";
        }

        if (Info is null)
        {
            return "Connecting…";
        }

        if (Databases.Count == 0)
        {
            return "This server has no user databases that can be published.";
        }

        if (SelectedDatabase is null)
        {
            return "Choose a database.";
        }

        return Checks.Any(c => c.IsBlocking) ? "This server or database isn't ready; see the items marked in red." : null;
    }
}

public sealed record ReplicationTypeOption(ReplicationType Type, string Title, string Summary, bool IsAvailable, string? UnavailableReason)
{
    /// <summary>Peer-to-peer sets up several servers at once, so it has a wizard of its own.</summary>
    public bool HasOwnWizard => Type == ReplicationType.PeerToPeer;
}

public sealed partial class PublicationTypeStep(PublicationSourceStep source, Func<Task>? openPeerToPeer = null, Func<Task>? openSyncEngine = null) : WizardStep
{
    public override string Title => "Replication type";
    public override string Description => "How should the copies be kept up to date?";

    public ObservableCollection<ReplicationTypeOption> Options { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeerToPeer))]
    private ReplicationType _selectedType = ReplicationType.Transactional;

    public bool IsPeerToPeer => SelectedType == ReplicationType.PeerToPeer;

    /// <summary>The Sync Engine is offered for every source, and is the way forward when replication isn't available.</summary>
    public bool OffersSyncEngine => openSyncEngine is not null;

    /// <summary>No kind of SQL Server replication can publish from this server (e.g. Express or Azure SQL Database).</summary>
    public bool NoTypeAvailable => Options.Count > 0 && Options.All(o => !o.IsAvailable);

    public string SyncEngineText => NoTypeAvailable
        ? "This server can't publish with SQL Server replication. The Sync Engine can sync its tables instead, one-way or two-way, without a distributor or SQL Server Agent."
        : "Or use the Sync Engine: it syncs tables with Change Tracking, one-way or two-way, without a distributor or SQL Server Agent. It works with every edition, Express and Azure SQL Database included.";

    public override Task OnEnterAsync()
    {
        Options.Clear();
        foreach (var type in Enum.GetValues<ReplicationType>())
        {
            var capability = source.Info is null ? Capability.Yes : ReplicationCapabilities.CanPublish(source.Info, type);
            var ownWizard = type == ReplicationType.PeerToPeer && openPeerToPeer is not null;
            var available = (type.IsSetupSupported() || ownWizard) && capability.IsSupported;
            var reason = !type.IsSetupSupported() && !ownWizard
                ? "Coming in a later version of this app."
                : capability.Reason;
            Options.Add(new ReplicationTypeOption(type, type.DisplayName(), type.Summary(), available, reason));
        }

        if (Options.FirstOrDefault(o => o.Type == SelectedType) is { IsAvailable: false })
        {
            SelectedType = Options.FirstOrDefault(o => o.IsAvailable)?.Type ?? SelectedType;
        }

        OnPropertyChanged(nameof(NoTypeAvailable));
        OnPropertyChanged(nameof(SyncEngineText));
        Validate();
        return Task.CompletedTask;
    }

    partial void OnSelectedTypeChanged(ReplicationType value) => Validate();

    [RelayCommand]
    private async Task OpenSyncEngineAsync()
    {
        if (openSyncEngine is not null)
        {
            await openSyncEngine();
        }
    }

    [RelayCommand]
    private async Task OpenPeerToPeerAsync()
    {
        if (openPeerToPeer is not null)
        {
            await openPeerToPeer();
        }
    }

    protected override string? GetProblem() =>
        NoTypeAvailable && OffersSyncEngine
            ? "Use the Sync Engine for this server; see below."
            : Options.FirstOrDefault(o => o.Type == SelectedType) is { IsAvailable: false } option
            ? option.UnavailableReason ?? "This type isn't available."
            : IsPeerToPeer
                ? "Peer-to-peer topologies are set up with their own wizard."
                : null;
}

public sealed partial class PublicationSettingsStep : WizardStep
{
    private readonly PublicationSourceStep _source;
    private readonly PublicationTypeStep _type;
    private string? _suggestedName;
    private ReplicationType? _scheduleFor;

    public PublicationSettingsStep(PublicationSourceStep source, PublicationTypeStep type)
    {
        _source = source;
        _type = type;
        SnapshotSchedule = new ScheduleEditor("Snapshot schedule", ScheduleKind.OnDemand, allowContinuous: false, Validate);
        AgentAccount = new AgentAccountEditor(Validate);
    }

    public override string Title => "Settings";
    public override string Description => "Name the publication and decide how snapshots are made.";

    [ObservableProperty]
    private string _publicationName = string.Empty;

    [ObservableProperty]
    private string? _publicationDescription;

    [ObservableProperty]
    private bool _startSnapshotNow = true;

    [ObservableProperty]
    private bool _replicateSchemaChanges = true;

    [ObservableProperty]
    private ExistingTableAction _existingTableAction = ExistingTableAction.DropAndRecreate;

    [ObservableProperty]
    private ScheduleEditor _snapshotSchedule;

    public AgentAccountEditor AgentAccount { get; }

    public IReadOnlyList<Choice<ExistingTableAction>> ExistingTableOptions { get; } =
    [
        new(ExistingTableAction.DropAndRecreate, "Drop and recreate it", "Simplest and safest for new copies."),
        new(ExistingTableAction.Truncate, "Keep it, but replace its rows", "Keeps permissions and indexes you added at the subscriber."),
        new(ExistingTableAction.Keep, "Keep it and its rows", "Only for advanced setups where the subscriber already has the data."),
    ];

    public bool IsTransactional => _type.SelectedType == ReplicationType.Transactional;
    public bool IsMerge => _type.SelectedType == ReplicationType.Merge;

    [ObservableProperty]
    private MergeConflictPolicy _conflictPolicy = MergeConflictPolicy.PublisherWins;

    [ObservableProperty]
    private bool _columnLevelTracking;

    [ObservableProperty]
    private string _retentionDays = MergeOptions.Default.RetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public IReadOnlyList<Choice<MergeConflictPolicy>> ConflictPolicyOptions { get; } =
    [
        new(MergeConflictPolicy.PublisherWins, "The publisher's change wins",
            "Recommended. The losing change is kept in the conflict list, where you can review it and apply it after all."),
        new(MergeConflictPolicy.SubscriberWins, "The subscriber's change wins",
            "For data that is owned at the subscribers, such as records field staff edit while offline."),
    ];

    public MergeOptions ToMergeOptions() => new()
    {
        ConflictPolicy = ConflictPolicy,
        ColumnLevelTracking = ColumnLevelTracking,
        RetentionDays = ParseRetentionDays() ?? MergeOptions.Default.RetentionDays,
    };

    private int? ParseRetentionDays() =>
        int.TryParse(RetentionDays?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var days) &&
        days is >= MergeOptions.MinRetentionDays and <= MergeOptions.MaxRetentionDays
            ? days
            : null;

    public override Task OnEnterAsync()
    {
        AgentAccount.RemoteDistributor = WizardHelpers.RemoteDistributorOf(_source.Info);
        var suggestion = NameRules.SuggestPublicationName(_source.SelectedDatabase!.Name);
        if (string.IsNullOrWhiteSpace(PublicationName) || PublicationName == _suggestedName)
        {
            PublicationName = suggestion;
        }

        _suggestedName = suggestion;
        if (_scheduleFor != _type.SelectedType)
        {
            _scheduleFor = _type.SelectedType;
            SnapshotSchedule = _type.SelectedType == ReplicationType.Snapshot
                ? new ScheduleEditor("Snapshot schedule", ScheduleKind.Daily, allowContinuous: false, Validate, dailyAt: "01:00")
                : new ScheduleEditor("Snapshot schedule", ScheduleKind.OnDemand, allowContinuous: false, Validate);
        }

        OnPropertyChanged(nameof(IsTransactional));
        OnPropertyChanged(nameof(IsMerge));
        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        NameRules.ValidatePublicationName(PublicationName) ?? SnapshotSchedule?.Problem ?? AgentAccount?.Problem ??
        (IsMerge && ParseRetentionDays() is null
            ? $"Enter how many days subscribers may stay offline: a whole number from {MergeOptions.MinRetentionDays} to {MergeOptions.MaxRetentionDays}."
            : null);
}
