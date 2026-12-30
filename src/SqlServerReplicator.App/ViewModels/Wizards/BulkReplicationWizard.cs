using System.Globalization;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// The quickest way to replicate: pick a source server, tick the databases, pick the destination
/// servers. With native replication, one publication per database and one subscription per
/// destination are created; with the Sync Engine, one one-way sync group per database.
/// </summary>
public sealed class BulkReplicationWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly AgentPicker _agents;
    private readonly BulkSourceStep _source;
    private readonly BulkDestinationStep _destinations;
    private readonly BulkOptionsStep _options;
    private readonly ReviewStep _review;
    private IReadOnlyList<SyncGroup> _plannedGroups = [];

    /// <summary>With native replication, checked once the publications exist: their first snapshots are written right away.</summary>
    private FinalAction? _snapshotCheck;

    public BulkReplicationWizard(WizardContext context, AgentDirectory agents, ServerRegistration? source)
        : base("Replicate databases", "Copy one or many databases to other servers and keep them in sync.")
    {
        _context = context;
        _agents = new AgentPicker(agents);
        _source = new BulkSourceStep(context, _agents, source);
        _destinations = new BulkDestinationStep(context, _source);
        _options = new BulkOptionsStep(_source, _destinations);
        _review = new ReviewStep("Start replication", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Replication is set up",
            "Snapshots are being created and delivered. The copies will be ready in a few minutes, depending on data size. Follow the progress on the dashboard.",
            () => _source.UsesSyncEngine ? Handover() : _snapshotCheck)
        {
            FailureAdvice = () => _source.UsesSyncEngine
                ? ExecutionStep.RunAgain
                : "Fix the cause, delete the publications this created on the Publications page, then run the wizard again.",
        };
        Initialize(_source, _destinations, _options, _review, execution);
    }

    public override string? FollowUpText => _source.UsesSyncEngine ? "Show the Sync page" : null;

    /// <summary>Set by the launcher: opens the Sync page after the wizard closes.</summary>
    public Func<Task>? ShowSyncPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowSyncPage?.Invoke() ?? Task.CompletedTask;

    private FinalAction Handover()
    {
        var agent = _agents.Selected;
        return new FinalAction(
            _plannedGroups.Count == 1 ? "Hand the sync group to the Sync Agent" : $"Hand the {_plannedGroups.Count} sync groups to the Sync Agent",
            agent.Location,
            async cancellationToken =>
            {
                foreach (var group in _plannedGroups)
                {
                    var servers = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).Distinct()
                        .Select(id => _context.Catalog.Find(id))
                        .OfType<ServerRegistration>()
                        .ToList();
                    await agent.Client.SaveGroupAsync(group, servers, cancellationToken);
                }
            },
            "The databases are ready, but the Sync Agent didn't take every group. Check the Sync Agent in Settings, then run the wizard again: the steps that already ran are safe to repeat.",
            "The Sync Agent now copies the data to each destination and then keeps it up to date. Follow its progress on the Sync page.");
    }

    private Task<ReviewContent> BuildAsync() => _source.UsesSyncEngine ? BuildSyncAsync() : BuildReplicationAsync();

    private async Task<ReviewContent> BuildReplicationAsync()
    {
        var server = _source.SelectedServer!;
        var info = await _context.Catalog.InspectAsync(server);
        var target = ScriptTarget.For(server);
        var type = _source.Type;
        var checks = PrerequisiteChecker.CheckPublisher(info, target, null, type, server.Address).ToList();
        var preparation = new ReplicationScript("Preparation");
        _snapshotCheck = await WizardHelpers.SnapshotFolderCheckAsync(_context, server, info);

        if (info.NeedsDistribution)
        {
            preparation.AddRange(WizardHelpers.DefaultDistribution(server, info).Steps);
        }

        var items = new List<BulkDatabaseItem>();
        foreach (var database in _source.SelectedDatabases)
        {
            var db = info.FindDatabase(database.Name) ?? throw new InvalidOperationException($"Database '{database.Name}' no longer exists.");
            var checkedInfo = await WizardHelpers.OffUiThread(() => _context.Inspector.CheckDatabaseOwnerAsync(server, info, db.Name));
            var dbChecks = PrerequisiteChecker.CheckPublisher(checkedInfo, target, db.Name, type, server.Address)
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
                Articles = database.EligibleTables(_source.Rules).Select(ArticleSelection.From).ToList(),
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
            checks.AddRange(ReplacedTables(destination, destinationInfo, items.Select(i => i.Database)));
            subscribers.Add(new BulkSubscriber
            {
                Server = ScriptTarget.For(destination.Server),
                ReplicationName = ServerAddress.SubscriberName(destination.Server, destinationInfo),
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

        if (info.NeedsDistribution)
        {
            summary.Add(new("Distribution", "Will be set up on the source server first (default options)"));
        }

        summary.Add(new("Synchronization", _options.DistributionSchedule.ToSchedule().Describe()));
        summary.Add(new("Snapshots", _options.SnapshotSchedule.ToSchedule().Describe() + (_options.StartNow ? "; first one starts right away" : string.Empty)));
        summary.Add(new("Agents run as", _options.AgentAccount.Mode == AgentAccountMode.WindowsAccount ? _options.AgentAccount.Login! : "SQL Server Agent service account"));
        return new ReviewContent(summary, script, checks);
    }

    /// <summary>Tables that are at a destination already are replaced, whatever keeps the copies up to date: the person has to know before.</summary>
    private static IEnumerable<PrerequisiteCheck> ReplacedTables(DestinationItem item, ServerInfo info, IEnumerable<string> sourceDatabases)
    {
        var existing = sourceDatabases
            .Select(database => NameRules.ApplyPattern(item.NamePattern.Trim(), database))
            .Where(name => info.FindDatabase(name) is not null)
            .ToList();
        if (existing.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning,
                $"{item.Server.EffectiveName}: tables that already exist in {WizardHelpers.ListNames(existing)} are dropped and created again",
                "Tables with the same names as the source's are replaced by the source's copy. Other tables in those databases are left alone.");
        }
    }

    /// <summary>One one-way sync group per database: Change Tracking at the source, copies at each destination.</summary>
    private async Task<ReviewContent> BuildSyncAsync()
    {
        _plannedGroups = [];
        var server = _source.SelectedServer!;
        var checks = new List<PrerequisiteCheck>();
        var script = new ReplicationScript($"Set up sync groups from {server.EffectiveName}");
        var groups = new List<SyncGroup>();
        var retention = _options.RetentionDaysValue;

        var agent = _agents.Selected;
        await agent.RefreshAsync();
        checks.AddRange(SyncWizardHelpers.AgentChecks(agent));
        checks.AddRange(SyncWizardHelpers.ObjectChecks(agent, _options.CopyObjects ? SyncObjectOptions.Everything : null, SyncDirection.OneWay));

        // Destination servers are inspected once, not once per database.
        var destinations = new List<(DestinationItem Item, ServerInfo Info)>();
        foreach (var destination in _destinations.Selected)
        {
            destinations.Add((destination, await _context.Catalog.InspectAsync(destination.Server)));
        }

        // With Windows sign-in, the agent on this computer needs to be let into each database it uses.
        var sourceInfo = await _context.Catalog.InspectAsync(server);
        var access = new List<ScriptStep>();
        void AddAccess(ServerRegistration target, ServerInfo targetInfo, string targetDatabase)
        {
            var (step, problem) = SyncWizardHelpers.AgentAccess(agent, target, targetInfo, targetDatabase);
            if (problem is not null && !checks.Any(c => c.Title == problem.Title))
            {
                checks.Add(problem);
            }

            if (step is not null)
            {
                script.Add(step);
                access.Add(step);
            }
        }

        var takenNames = new HashSet<string>(agent.Status?.Groups.Select(g => g.Group.Name) ?? [], StringComparer.OrdinalIgnoreCase);
        var tableCount = 0;
        foreach (var database in _source.SelectedDatabases)
        {
            var articles = database.EligibleTables(_source.Rules).Select(ArticleSelection.From).ToList();
            var (schemas, _) = await WizardHelpers.OffUiThread(() =>
                _context.Inspector.GetSyncSchemaAsync(server, database.Name, articles.Select(a => (a.Schema, a.Table)).ToList()));
            var tables = new List<SyncDestinationTable>();
            foreach (var article in articles)
            {
                var schema = schemas.FirstOrDefault(s => article.IsSameTable(s.Schema, s.Name));
                if (schema is null)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{database.Name}: {article.QualifiedName} no longer exists"));
                }
                else if (schema.Problem(SyncDirection.OneWay) is { } problem)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{database.Name}: {schema.DisplayName} can't be synced", problem));
                }
                else
                {
                    tables.Add(new SyncDestinationTable(schema, article));
                }
            }

            var buildable = tables.Count == articles.Count;
            if (buildable)
            {
                script.AddRange(SyncScriptBuilder.PrepareSource(new SyncSourceRequest
                {
                    Server = ScriptTarget.For(server),
                    Database = database.Name,
                    Tables = articles,
                    Direction = SyncDirection.OneWay,
                    RetentionDays = retention,
                }));
                AddAccess(server, sourceInfo, database.Name);
            }

            var members = new List<SyncMember>();
            foreach (var (item, info) in destinations)
            {
                var name = NameRules.ApplyPattern(item.NamePattern.Trim(), database.Name);
                var exists = info.FindDatabase(name) is not null;
                var create = !exists && item.CreateDatabases && !info.IsAzureSqlDatabase;
                if (!exists && !create)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{item.Server.EffectiveName} has no database named {name}",
                        info.IsAzureSqlDatabase
                            ? "Create the database in the Azure portal first; this app can't create Azure SQL databases."
                            : "Turn on “Create missing databases” on the Destinations page, or create the database first."));
                }

                if (buildable)
                {
                    script.AddRange(SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
                    {
                        Server = ScriptTarget.For(item.Server),
                        Database = name,
                        CreateDatabase = create,
                        Tables = tables,
                        Initialization = SyncInitialization.CopyData,
                        ExistingTables = ExistingTableAction.DropAndRecreate,
                        Direction = SyncDirection.OneWay,
                        RetentionDays = retention,
                    }));
                    AddAccess(item.Server, info, name);
                }

                members.Add(new SyncMember { ServerId = item.Server.Id, Database = name, Initialization = SyncInitialization.CopyData, Index = members.Count + 1 });
            }

            var groupName = NameRules.ApplyPattern(_options.GroupNamePattern.Trim(), database.Name);
            var unique = groupName;
            for (var n = 2; !takenNames.Add(unique); n++)
            {
                unique = $"{groupName} {n}";
            }

            tableCount += articles.Count;
            groups.Add(new SyncGroup
            {
                Name = unique,
                Direction = SyncDirection.OneWay,
                ConflictPolicy = SyncConflictPolicy.SourceWins,
                SourceServerId = server.Id,
                SourceDatabase = database.Name,
                Tables = articles,
                Members = members,
                IntervalSeconds = _options.IntervalSeconds,
                RetentionDays = retention,
                Objects = _options.CopyObjects ? SyncObjectOptions.Everything : null,
            });
        }

        foreach (var (item, info) in destinations)
        {
            checks.AddRange(ReplacedTables(item, info, groups.Select(g => g.SourceDatabase)));
        }

        var used = destinations.Select(d => d.Item.Server).Append(server).DistinctBy(s => s.Id).ToList();
        foreach (var registration in used)
        {
            if (SyncWizardHelpers.SignInProblem(registration) is { } problem)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent can't sign in to {registration.EffectiveName}", problem));
            }
        }

        if (SyncWizardHelpers.DescribeAgentAccess(access) is { } granted)
        {
            checks.Add(granted);
        }
        else if (used.Any(SyncWizardHelpers.UsesWindowsSignIn))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info,
                agent.RemoteId is null
                    ? "The Sync Agent signs in to Windows-authenticated servers as this computer's account"
                    : "The Sync Agent signs in to Windows-authenticated servers as its server's account",
                agent.AccountNote));
        }

        var summary = new List<SummaryItem>
        {
            new("Source", $"{server.EffectiveName} ({_source.Info?.ServerName})"),
            new("Mode", "Sync Engine: one-way, with Change Tracking, run by " +
                (agent.RemoteId is null ? "the Sync Agent on this computer" : $"the Sync Agent '{agent.Name}'")),
            new("Databases", $"{groups.Count}: {string.Join(", ", groups.Select(g => g.SourceDatabase))}"),
            new("Tables", $"{tableCount} in total" + (_options.SkippedTableCount > 0 ? $"; {_options.SkippedTableCount} skipped (see Options)" : string.Empty)),
        };

        foreach (var (item, info) in destinations)
        {
            summary.Add(new("Destination", $"{item.Server.EffectiveName}: {string.Join(", ", groups.Select(g => NameRules.ApplyPattern(item.NamePattern.Trim(), g.SourceDatabase)))}"));
        }

        summary.Add(new("Sync groups", string.Join(", ", groups.Select(g => g.Name))));
        summary.Add(new("Runs", SyncOptionsStep.DescribeInterval(_options.IntervalSeconds)));
        summary.Add(new("Objects", SyncWizardHelpers.DescribeObjects(_options.CopyObjects ? SyncObjectOptions.Everything : null)));
        summary.Add(new("Offline limit", $"Changes are kept {retention} day(s); a destination that misses more must be copied again"));

        _plannedGroups = groups;
        return new ReviewContent(summary, checks.Any(c => c.IsBlocking) ? new ReplicationScript("Not ready") : script, checks);
    }
}

public sealed partial class SourceDatabaseItem(DatabaseInfo database, Action changed) : ObservableObject
{
    private IReadOnlyList<TableInfo>? _tables;

    public DatabaseInfo Database { get; } = database;
    public string Name => Database.Name;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Name;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _detail = "Reading tables…";

    [ObservableProperty]
    private bool _isLoaded;

    [ObservableProperty]
    private string? _loadError;

    public IReadOnlyList<TableInfo> Tables => _tables ?? [];

    public IEnumerable<TableInfo> EligibleTables(TableRules rules) =>
        Tables.Where(t => rules.Evaluate(t).IsSupported);

    public IEnumerable<TableInfo> SkippedTables(TableRules rules) =>
        Tables.Where(t => !rules.Evaluate(t).IsSupported);

    public void SetTables(IReadOnlyList<TableInfo> tables, TableRules rules)
    {
        _tables = tables;
        IsLoaded = true;
        UpdateDetail(rules);
    }

    public void UpdateDetail(TableRules rules)
    {
        if (!IsLoaded)
        {
            return;
        }

        var eligible = EligibleTables(rules).Count();
        var skipped = Tables.Count - eligible;
        Detail = Tables.Count == 0
            ? "No tables"
            : $"{Tables.Count} table{(Tables.Count == 1 ? string.Empty : "s")}" + (skipped > 0 ? $" · {skipped} can't be replicated" : string.Empty) +
              (Database.IsPublished ? " · already publishing" : string.Empty);
        changed();
    }

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>How the bulk wizard keeps the copies up to date.</summary>
public enum BulkMode
{
    /// <summary>Transactional replication.</summary>
    Continuous,

    /// <summary>Snapshot replication.</summary>
    Scheduled,

    /// <summary>One-way sync groups run by the Sync Agent.</summary>
    SyncEngine,
}

public sealed partial class BulkModeOption(BulkMode value, string title, string description) : ObservableObject
{
    public BulkMode Value { get; } = value;
    public string Title { get; } = title;
    public string Description { get; } = description;

    /// <summary>Whether the chosen server can be the source of it.</summary>
    [ObservableProperty]
    private bool _isAvailable = true;
}

public sealed partial class BulkSourceStep : WizardStep
{
    private readonly WizardContext _context;

    public BulkSourceStep(WizardContext context, AgentPicker agents, ServerRegistration? source)
    {
        _context = context;
        Agents = agents;
        agents.Changed += (_, _) => Validate();
        _selectedServer = source;
    }

    public AgentPicker Agents { get; }

    public override string Title => "Source";
    public override string Description => "Choose the server and the databases to replicate.";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<SourceDatabaseItem> Databases { get; } = [];
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    public IReadOnlyList<BulkModeOption> Modes { get; } =
    [
        new(BulkMode.Continuous, "Keep the copies continuously up to date",
            "Every change is copied within seconds (transactional replication). Tables need a primary key."),
        new(BulkMode.Scheduled, "Refresh full copies on a schedule",
            "The whole database is copied again on a schedule (snapshot replication). Good for small or rarely changing data."),
        new(BulkMode.SyncEngine, "Sync with the Sync Engine",
            "Changes are copied every few seconds with Change Tracking, without a distributor or SQL Server Agent. Works with Express and Azure SQL Database. Tables need a primary key."),
    ];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Type), nameof(UsesSyncEngine), nameof(Rules))]
    private BulkMode _mode = BulkMode.Continuous;

    /// <summary>The replication type of the native modes.</summary>
    public ReplicationType Type => Mode == BulkMode.Scheduled ? ReplicationType.Snapshot : ReplicationType.Transactional;

    public bool UsesSyncEngine => Mode == BulkMode.SyncEngine;

    /// <summary>Which tables the chosen mode can copy.</summary>
    public TableRules Rules => UsesSyncEngine ? TableRules.ForSync(SyncDirection.OneWay) : TableRules.For(Type);

    /// <summary>
    /// The native modes need a server that can publish; the Sync Engine works with any. A server that
    /// can't publish (Express, Azure SQL Database) gets the Sync Engine chosen for it.
    /// </summary>
    private void UpdateModes(ServerInfo info)
    {
        // The options themselves stay in the list: replacing the chosen one would leave none chosen on the page.
        foreach (var mode in Modes)
        {
            mode.IsAvailable = mode.Value switch
            {
                BulkMode.Continuous => ReplicationCapabilities.CanPublish(info, ReplicationType.Transactional).IsSupported,
                BulkMode.Scheduled => ReplicationCapabilities.CanPublish(info, ReplicationType.Snapshot).IsSupported,
                _ => true,
            };
        }

        if (Modes.FirstOrDefault(m => m.Value == Mode) is { IsAvailable: false })
        {
            Mode = BulkMode.SyncEngine;
        }
    }

    public ServerInfo? Info { get; private set; }

    public IReadOnlyList<SourceDatabaseItem> SelectedDatabases => Databases.Where(d => d.IsSelected).ToList();

    public string SelectionText => $"{SelectedDatabases.Count} of {Databases.Count} databases selected";

    public override async Task OnEnterAsync()
    {
        await Agents.RefreshAsync();
        if (SelectedServer is not null && Info is null)
        {
            await LoadServerAsync();
        }

        Validate();
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadServerAsync();

    partial void OnModeChanged(BulkMode value)
    {
        foreach (var db in Databases)
        {
            db.UpdateDetail(Rules);
        }

        RefreshChecks();
    }

    [RelayCommand]
    private async Task InstallAgentAsync()
    {
        await Agents.Local.InstallAsync();
        Validate();
    }

    [RelayCommand]
    private async Task StartAgentAsync()
    {
        await Agents.Local.StartAsync();
        Validate();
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
            UpdateModes(info);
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
        await Task.WhenAll(Databases.ToList().Select(async item =>
        {
            await gate.WaitAsync();
            try
            {
                var tables = await WizardHelpers.OffUiThread(() => _context.Inspector.GetTablesAsync(server, item.Name));
                item.SetTables(tables, Rules);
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

        if (UsesSyncEngine)
        {
            if (SyncWizardHelpers.SignInProblem(SelectedServer) is { } signIn)
            {
                Checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent can't sign in to this server", signIn));
            }

            if (!Info.IsSysAdmin && !Info.IsAzureSqlDatabase)
            {
                Checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "You may not be allowed to turn on Change Tracking",
                    "Your sign-in isn't a sysadmin. Turning on Change Tracking needs ALTER permission on each database, for example as its owner (db_owner)."));
            }
        }
        else
        {
            foreach (var check in PrerequisiteChecker.CheckPublisher(Info, ScriptTarget.For(SelectedServer), null, Type, SelectedServer.Address)
                         .Where(c => c.Severity != CheckSeverity.Passed))
            {
                Checks.Add(check);
            }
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

        if (UsesSyncEngine && Agents.Problem is { } agent)
        {
            return agent;
        }

        if (Checks.Any(c => c.IsBlocking))
        {
            return UsesSyncEngine ? "This server isn't ready; see the items marked in red." : "This server can't publish yet; see the items marked in red.";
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

        if (selected.FirstOrDefault(d => !d.EligibleTables(Rules).Any()) is { } empty)
        {
            return $"'{empty.Name}' has no tables that can be replicated in this mode.";
        }

        return null;
    }
}

public sealed partial class DestinationItem(ServerRegistration server, Action changed) : ObservableObject
{
    public ServerRegistration Server { get; } = server;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Server.EffectiveName;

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
    // The end of the check matters too: until then the step says "Checking…" and Next stays off.
    partial void OnIsCheckingChanged(bool value) => changed();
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

        foreach (var item in Items.Where(i => i.Info is not null))
        {
            item.Problem = ProblemFor(item.Server, item.Info!);
        }

        Changed();
        return Task.CompletedTask;
    }

    /// <summary>Why a destination can't receive copies in the chosen mode; null when it can.</summary>
    private string? ProblemFor(ServerRegistration server, ServerInfo info)
    {
        if (source.UsesSyncEngine)
        {
            return SyncWizardHelpers.SignInProblem(server);
        }

        var capability = ReplicationCapabilities.CanSubscribe(info, source.Type, SubscriptionKind.Push);
        return capability.IsSupported ? null : capability.Reason;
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
            item.Problem = ProblemFor(item.Server, info);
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
    private BulkMode? _schedulesFor;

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
    [NotifyPropertyChangedFor(nameof(SkippedTablesText))]
    private int _skippedTableCount;

    public string SkippedTablesText => SkippedTableCount == 1 ? "Show the skipped table" : $"Show the {SkippedTableCount} skipped tables";

    /// <summary>Sync Engine mode: the options of the sync groups instead of publications.</summary>
    public bool UsesSyncEngine => _source.UsesSyncEngine;

    public IReadOnlyList<Choice<int>> Intervals => SyncOptionsStep.IntervalChoices;

    [ObservableProperty]
    private int _intervalSeconds = SyncGroup.DefaultIntervalSeconds;

    [ObservableProperty]
    private string _retentionDays = SyncGroup.DefaultRetentionDays.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _groupNamePattern = "{Database} sync";

    /// <summary>Sync Engine mode: copy every procedure, view, trigger and other object too.</summary>
    [ObservableProperty]
    private bool _copyObjects = true;

    public int RetentionDaysValue => ParseRetentionDays() ?? SyncGroup.DefaultRetentionDays;

    private int? ParseRetentionDays() =>
        int.TryParse(RetentionDays?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is >= 1 and <= SyncScriptBuilder.MaxRetentionDays
            ? days
            : null;

    public ObservableCollection<string> SkippedTables { get; } = [];

    public AgentAccountEditor AgentAccount { get; }
    public ConnectionCredentialEditor SubscriberConnection { get; }

    public override Task OnEnterAsync()
    {
        AgentAccount.RemoteDistributor = WizardHelpers.RemoteDistributorOf(_source.Info);
        var mode = _source.Mode;
        OnPropertyChanged(nameof(UsesSyncEngine));
        if (_schedulesFor != mode)
        {
            _schedulesFor = mode;
            if (mode == BulkMode.Scheduled)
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
        var rules = _source.Rules;
        foreach (var db in _source.SelectedDatabases)
        {
            foreach (var table in db.SkippedTables(rules))
            {
                SkippedTables.Add($"{db.Name}: {table.QualifiedName} — {rules.Evaluate(table).Reason}");
            }
        }

        SkippedTableCount = SkippedTables.Count;
        SubscriberConnection.RequiredReason = _destinations.Selected.Any(d => d.Info?.IsAzureSqlDatabase == true)
            ? "Azure SQL Database destinations need a SQL Server login."
            : null;
        return Task.CompletedTask;
    }

    protected override string? GetProblem() => UsesSyncEngine ? GetSyncProblem() :
        (string.IsNullOrWhiteSpace(PublicationNamePattern) || !PublicationNamePattern.Contains("{Database}", StringComparison.OrdinalIgnoreCase)
            ? "The publication name must include {Database}."
            : NameRules.ValidatePublicationName(NameRules.ApplyPattern(PublicationNamePattern, "x"))) ??
        DistributionSchedule?.Problem ?? SnapshotSchedule?.Problem ?? AgentAccount?.Problem ?? SubscriberConnection?.Problem;

    private string? GetSyncProblem()
    {
        if (string.IsNullOrWhiteSpace(GroupNamePattern) ||
            (_source.SelectedDatabases.Count > 1 && !GroupNamePattern.Contains("{Database}", StringComparison.OrdinalIgnoreCase)))
        {
            return "The group name must include {Database} so each database gets its own group.";
        }

        return ParseRetentionDays() is null
            ? $"Enter how many days the source keeps changes: a whole number from 1 to {SyncScriptBuilder.MaxRetentionDays}."
            : null;
    }
}
