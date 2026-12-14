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

    public PublicationWizard(WizardContext context, ServerRegistration? server, string? database)
        : base("New publication", "Choose the data you want to share with other servers.")
    {
        _context = context;
        _source = new PublicationSourceStep(context, server, database);
        _type = new PublicationTypeStep(_source);
        _tables = new TablesStep(context, () => _source.SelectedServer!, () => _source.SelectedDatabase!.Name, () => _type.SelectedType);
        _settings = new PublicationSettingsStep(_source, _type);
        _review = new ReviewStep("Create publication", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Publication created",
            "The publication is ready. Add subscribers to start copying the data to other servers.");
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
        var db = info.FindDatabase(database) ?? throw new InvalidOperationException($"Database '{database}' no longer exists.");
        var state = db.IsPublished
            ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublishingStateAsync(server, database))
            : PublishingState.Empty;

        var checks = PrerequisiteChecker.CheckPublisher(info, target, database, type, server.Address).ToList();
        var script = new ReplicationScript($"Create publication '{_settings.PublicationName.Trim()}' on {server.EffectiveName}");
        var summary = new List<SummaryItem>
        {
            new("Publisher", $"{server.EffectiveName} ({info.ServerName})"),
            new("Database", database),
            new("Replication type", type.DisplayName()),
        };

        if (!info.Distributor.IsInstalled)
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
            EnableDatabaseForPublishing = !db.IsPublished,
            CreateLogReaderAgent = !state.LogReaderAgentExists,
            AgentSecurity = _settings.AgentAccount.ToSecurity(),
            SnapshotSchedule = _settings.SnapshotSchedule.ToSchedule(),
            ReplicateSchemaChanges = _settings.ReplicateSchemaChanges,
            ExistingTableAction = _settings.ExistingTableAction,
            StartSnapshotNow = false,
        }));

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

        summary.Add(new("Snapshot agent", _settings.SnapshotSchedule.ToSchedule().Describe()));
        summary.Add(new("First snapshot", _settings.StartSnapshotNow ? "Created right away" : "Created when you start it"));
        summary.Add(new("Existing tables at subscribers", ExistingTableText(_settings.ExistingTableAction)));
        summary.Add(new("Agents run as", _settings.AgentAccount.ToSecurity().Mode == AgentAccountMode.WindowsAccount ? _settings.AgentAccount.Login! : "SQL Server Agent service account"));
        return new ReviewContent(summary, script, checks);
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
    public bool IsComingSoon => !Type.IsSetupSupported();
}

public sealed partial class PublicationTypeStep(PublicationSourceStep source) : WizardStep
{
    public override string Title => "Replication type";
    public override string Description => "How should the copies be kept up to date?";

    public ObservableCollection<ReplicationTypeOption> Options { get; } = [];

    [ObservableProperty]
    private ReplicationType _selectedType = ReplicationType.Transactional;

    public override Task OnEnterAsync()
    {
        Options.Clear();
        foreach (var type in Enum.GetValues<ReplicationType>())
        {
            var capability = source.Info is null ? Capability.Yes : ReplicationCapabilities.CanPublish(source.Info, type);
            var available = type.IsSetupSupported() && capability.IsSupported;
            var reason = !type.IsSetupSupported()
                ? "Coming in a later version of this app."
                : capability.Reason;
            Options.Add(new ReplicationTypeOption(type, type.DisplayName(), type.Summary(), available, reason));
        }

        if (Options.FirstOrDefault(o => o.Type == SelectedType) is { IsAvailable: false })
        {
            SelectedType = Options.FirstOrDefault(o => o.IsAvailable)?.Type ?? SelectedType;
        }

        Validate();
        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        Options.FirstOrDefault(o => o.Type == SelectedType) is { IsAvailable: false } option
            ? option.UnavailableReason ?? "This type isn't available."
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

    public override Task OnEnterAsync()
    {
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
        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        NameRules.ValidatePublicationName(PublicationName) ?? SnapshotSchedule?.Problem ?? AgentAccount?.Problem;
}
