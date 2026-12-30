using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Subscribes one or more servers to a publication.</summary>
public sealed class SubscriptionWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly ChoosePublicationStep _publication;
    private readonly ChooseSubscribersStep _subscribers;
    private readonly SubscriptionOptionsStep _options;
    private readonly ReviewStep _review;

    public SubscriptionWizard(WizardContext context, ServerRegistration? publisher, string? database, string? publication)
        : base("New subscription", "Send a publication's data to one or more servers.")
    {
        _context = context;
        _publication = new ChoosePublicationStep(context, publisher, database, publication);
        _subscribers = new ChooseSubscribersStep(context, _publication);
        _options = new SubscriptionOptionsStep(_publication, _subscribers);
        _review = new ReviewStep("Create subscriptions", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Subscriptions created",
            "The subscribers will receive the snapshot first, then ongoing changes. Watch their progress on the dashboard.")
        {
            FailureAdvice = () => "Fix the cause, remove the subscriptions this created on the Subscriptions page, then run the wizard again.",
        };
        Initialize(_publication, _subscribers, _options, _review, execution);
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var publisher = _publication.SelectedServer!;
        var publication = _publication.SelectedPublication!;
        var publisherInfo = await _context.Catalog.InspectAsync(publisher);
        var kind = _options.Kind;
        var publisherTarget = ScriptTarget.For(publisher);
        var checks = new List<PrerequisiteCheck>();
        var script = new ReplicationScript($"Subscribe {_subscribers.Selected.Count} server(s) to '{publication.Name}'");
        var summary = new List<SummaryItem>
        {
            new("Publication", $"{publication.Name} ({publication.Type.DisplayName()}) on {publisher.EffectiveName}, database {publication.PublisherDatabase}"),
        };

        string? distributor = null;
        if (kind == SubscriptionKind.Pull)
        {
            distributor = publisherInfo.Distributor.DistributorServer;
            if (string.IsNullOrEmpty(distributor))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The publisher has no distributor configured"));
            }
        }

        foreach (var item in _subscribers.Selected)
        {
            var info = await _context.Catalog.InspectAsync(item.Server);
            checks.AddRange(PrerequisiteChecker.CheckSubscriber(info, publication.Type, kind, item.Server.Address).For(item.Server.EffectiveName));
            if (_options.Initialization == InitializationMode.Snapshot && info.FindDatabase(item.DestinationDatabase.Trim()) is { } existing)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{item.Server.EffectiveName}: the database {existing.Name} already exists",
                    "Tables there with the same names as the publication's are replaced by the snapshot, unless the publication is set to keep them. Other tables are left alone."));
            }

            script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
            {
                Publisher = publisherTarget,
                PublisherReplicationName = publisherInfo.ServerName,
                PublisherDatabase = publication.PublisherDatabase,
                Publication = publication.Name,
                PublicationType = publication.Type,
                Subscriber = ScriptTarget.For(item.Server),
                SubscriberReplicationName = ServerAddress.SubscriberName(item.Server, info),
                SubscriberDatabase = item.DestinationDatabase.Trim(),
                CreateSubscriberDatabase = item.CreateDatabase && !info.IsAzureSqlDatabase,
                Kind = kind,
                Initialization = _options.Initialization,
                AgentSecurity = _options.AgentAccount.ToSecurity(),
                Schedule = _options.Schedule.ToSchedule(),
                SubscriberConnection = _options.SubscriberConnection.ToCredential(),
                DistributorReplicationName = distributor,
                DistributorConnection = _options.DistributorConnection.ToCredential(),
                PublisherConnection = kind == SubscriptionKind.Pull && _options.AgentAccount.ShowPublisherConnection
                    ? _options.AgentAccount.PublisherConnection.ToCredential()
                    : null,
                PublicationImmediateSync = publication.ImmediateSync,
            }));
            summary.Add(new("Subscriber", $"{item.Server.EffectiveName} → database {item.DestinationDatabase.Trim()}{(item.CreateDatabase && !info.IsAzureSqlDatabase ? " (created if missing)" : string.Empty)}"));
        }

        if (_options.GenerateSnapshot && _options.Initialization == InitializationMode.Snapshot)
        {
            script.Add(PublicationScriptBuilder.StartSnapshot(publisherTarget, publication.PublisherDatabase, publication.Name));
        }

        summary.Add(new("Subscription type", kind == SubscriptionKind.Push ? "Push (agents run on the distributor)" : "Pull (agents run on each subscriber)"));
        summary.Add(new("Synchronization", _options.Schedule.ToSchedule().Describe()));
        summary.Add(new("Initial data", _options.Initialization == InitializationMode.Snapshot
            ? (_options.GenerateSnapshot ? "Copied from a new snapshot created now" : "Copied from the next snapshot")
            : "Already at the subscriber; only replication objects are added"));
        summary.Add(new("Agents run as", _options.AgentAccount.Mode == AgentAccountMode.WindowsAccount ? _options.AgentAccount.Login! : "SQL Server Agent service account"));
        return new ReviewContent(summary, script, checks);
    }
}

public sealed partial class ChoosePublicationStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly string? _preselectedDatabase;
    private readonly string? _preselectedPublication;

    public ChoosePublicationStep(WizardContext context, ServerRegistration? publisher, string? database, string? publication)
    {
        _context = context;
        _preselectedDatabase = database;
        _preselectedPublication = publication;
        _selectedServer = publisher;
    }

    public override string Title => "Publication";
    public override string Description => "Which publication should the new subscribers receive?";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<PublicationInfo> Publications { get; } = [];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private PublicationInfo? _selectedPublication;

    [ObservableProperty]
    private bool _isLoaded;

    public ServerInfo? Info { get; private set; }

    public override async Task OnEnterAsync()
    {
        if (SelectedServer is not null && !IsLoaded)
        {
            await LoadPublicationsAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadPublicationsAsync();

    private async Task LoadPublicationsAsync()
    {
        Publications.Clear();
        IsLoaded = false;
        Info = null;
        var server = SelectedServer;
        if (server is null)
        {
            return;
        }

        await LoadAsync($"Reading publications on {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            var publications = await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublicationsAsync(server, info));
            if (SelectedServer != server)
            {
                return;
            }

            Info = info;
            foreach (var publication in publications)
            {
                Publications.Add(publication);
            }

            SelectedPublication =
                Publications.FirstOrDefault(p => string.Equals(p.Name, _preselectedPublication, StringComparison.OrdinalIgnoreCase) &&
                                                 (_preselectedDatabase is null || string.Equals(p.PublisherDatabase, _preselectedDatabase, StringComparison.OrdinalIgnoreCase)))
                ?? (Publications.Count == 1 ? Publications[0] : null);
            IsLoaded = true;
        });
    }

    protected override string? GetProblem()
    {
        if (SelectedServer is null)
        {
            return "Choose the publishing server.";
        }

        if (Error is not null)
        {
            return "The server couldn't be reached.";
        }

        if (IsLoaded && Publications.Count == 0)
        {
            return "This server has no publications yet. Create one first.";
        }

        return SelectedPublication is null ? "Choose a publication." : null;
    }
}

public sealed partial class SubscriberItem(ServerRegistration server, Action changed) : ObservableObject
{
    public ServerRegistration Server { get; } = server;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Server.EffectiveName;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _destinationDatabase = string.Empty;

    [ObservableProperty]
    private bool _createDatabase = true;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    private ServerInfo? _info;

    /// <summary>Why this server can't be used, or null.</summary>
    [ObservableProperty]
    private string? _problem;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public bool CanCreateDatabase => Info is null || !Info.IsAzureSqlDatabase;

    partial void OnIsSelectedChanged(bool value) => changed();
    // The end of the check matters too: until then the step says "Checking…" and Next stays off.
    partial void OnIsCheckingChanged(bool value) => changed();
    partial void OnDestinationDatabaseChanged(string value) => changed();
    partial void OnCreateDatabaseChanged(bool value) => changed();
    partial void OnProblemChanged(string? value) => changed();

    partial void OnInfoChanged(ServerInfo? value)
    {
        OnPropertyChanged(nameof(CanCreateDatabase));
        if (value?.IsAzureSqlDatabase == true)
        {
            CreateDatabase = false;
        }

        changed();
    }
}

public sealed partial class ChooseSubscribersStep(WizardContext context, ChoosePublicationStep publication) : WizardStep
{
    private PublicationInfo? _builtFor;

    public override string Title => "Subscribers";
    public override string Description => "Choose the servers that will receive the data, and the database on each one.";

    public ObservableCollection<SubscriberItem> Items { get; } = [];

    public IReadOnlyList<SubscriberItem> Selected => Items.Where(i => i.IsSelected).ToList();

    public override Task OnEnterAsync()
    {
        var pub = publication.SelectedPublication!;
        if (ReferenceEquals(_builtFor, pub) && Items.Count == context.Catalog.Servers.Count)
        {
            return Task.CompletedTask;
        }

        _builtFor = pub;
        Items.Clear();
        foreach (var server in context.Catalog.Servers)
        {
            var samePublisher = server.Id == publication.SelectedServer!.Id;
            var item = new SubscriberItem(server, Validate)
            {
                DestinationDatabase = samePublisher ? $"{pub.PublisherDatabase}_Copy" : pub.PublisherDatabase,
            };
            item.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(SubscriberItem.IsSelected) && item.IsSelected && item.Info is null && !item.IsChecking)
                {
                    await CheckAsync(item);
                }
            };
            Items.Add(item);
        }

        Validate();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (await context.Launcher.AddServerAsync() is { } server)
        {
            _builtFor = null;
            await OnEnterAsync();
            var item = Items.FirstOrDefault(i => i.Server.Id == server.Id);
            if (item is not null)
            {
                item.IsSelected = true;
            }
        }
    }

    private async Task CheckAsync(SubscriberItem item)
    {
        item.IsChecking = true;
        item.StatusText = "Checking…";
        try
        {
            var info = await context.Catalog.InspectAsync(item.Server);
            var type = publication.SelectedPublication?.Type ?? ReplicationType.Transactional;
            var capability = ReplicationCapabilities.CanSubscribe(info, type, SubscriptionKind.Push);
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

    protected override string? GetProblem()
    {
        var selected = Selected;
        if (selected.Count == 0)
        {
            return "Select at least one subscriber.";
        }

        var pub = publication.SelectedPublication;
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

            if (NameRules.ValidateDatabaseName(item.DestinationDatabase) is { } nameError)
            {
                return $"{item.Server.EffectiveName}: {nameError}";
            }

            if (pub is not null && item.Server.Id == publication.SelectedServer?.Id &&
                string.Equals(item.DestinationDatabase.Trim(), pub.PublisherDatabase, StringComparison.OrdinalIgnoreCase))
            {
                return $"{item.Server.EffectiveName}: a database can't subscribe to itself. Choose a different database name.";
            }
        }

        return null;
    }
}

public sealed partial class SubscriptionOptionsStep : WizardStep
{
    private readonly ChoosePublicationStep _publication;
    private readonly ChooseSubscribersStep _subscribers;
    private ReplicationType? _scheduleFor;

    public SubscriptionOptionsStep(ChoosePublicationStep publication, ChooseSubscribersStep subscribers)
    {
        _publication = publication;
        _subscribers = subscribers;
        AgentAccount = new AgentAccountEditor(Validate);
        SubscriberConnection = new ConnectionCredentialEditor("Connection to subscribers",
            "Needed for Azure SQL Database, or when the agent's Windows account has no access to the subscriber.", Validate);
        DistributorConnection = new ConnectionCredentialEditor("Connection to the distributor",
            "Use when the subscriber's agent account has no Windows access to the distributor.", Validate);
        _schedule = new ScheduleEditor("Synchronization schedule", ScheduleKind.Continuous, allowContinuous: true, Validate);
    }

    public override string Title => "Options";
    public override string Description => "Decide where the agents run and how often data is synchronized.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPull))]
    private SubscriptionKind _kind = SubscriptionKind.Push;

    [ObservableProperty]
    private InitializationMode _initialization = InitializationMode.Snapshot;

    [ObservableProperty]
    private bool _generateSnapshot = true;

    [ObservableProperty]
    private ScheduleEditor _schedule;

    [ObservableProperty]
    private string? _pullUnavailableReason;

    public bool IsPull => Kind == SubscriptionKind.Pull;
    public bool CanPull => PullUnavailableReason is null;

    public AgentAccountEditor AgentAccount { get; }
    public ConnectionCredentialEditor SubscriberConnection { get; }
    public ConnectionCredentialEditor DistributorConnection { get; }

    /// <summary>
    /// The Merge Agent signs in to the publisher: from the distributor (push) or from the subscriber (pull).
    /// With a remote distributor that is a different server than the distributor, so it gets its own sign-in.
    /// </summary>
    private void RefreshPublisherConnection() =>
        AgentAccount.RemoteDistributor = _publication.SelectedPublication?.Type == ReplicationType.Merge
            ? WizardHelpers.RemoteDistributorOf(_publication.Info)
            : null;

    public override Task OnEnterAsync()
    {
        RefreshPublisherConnection();
        var type = _publication.SelectedPublication?.Type ?? ReplicationType.Transactional;
        if (_scheduleFor != type)
        {
            _scheduleFor = type;
            Schedule = type == ReplicationType.Snapshot
                ? new ScheduleEditor("Synchronization schedule", ScheduleKind.EveryMinutes, allowContinuous: false, Validate, minutes: 60)
                : new ScheduleEditor("Synchronization schedule", ScheduleKind.Continuous, allowContinuous: true, Validate);
        }

        var selected = _subscribers.Selected;
        var cannotPull = selected.Select(s => (s.Server, Capability: s.Info is null ? Capability.Yes : ReplicationCapabilities.CanSubscribe(s.Info, type, SubscriptionKind.Pull)))
            .FirstOrDefault(x => !x.Capability.IsSupported);
        PullUnavailableReason = cannotPull.Server is null ? null : $"{cannotPull.Server.EffectiveName}: {cannotPull.Capability.Reason}";
        OnPropertyChanged(nameof(CanPull));
        if (!CanPull)
        {
            Kind = SubscriptionKind.Push;
        }

        SubscriberConnection.RequiredReason = selected.Any(s => s.Info?.IsAzureSqlDatabase == true)
            ? "Azure SQL Database subscribers need a SQL Server login."
            : null;
        Validate();
        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        Schedule?.Problem ?? AgentAccount?.Problem ??
        (Kind == SubscriptionKind.Push ? SubscriberConnection?.Problem : DistributorConnection?.Problem);
}
