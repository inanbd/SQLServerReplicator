using System.Globalization;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Creates a Sync Engine group (source, one-way or two-way, tables, destinations), or adds
/// destinations to an existing one. The wizard prepares the databases with T-SQL; the Sync Agent
/// then copies the data and keeps it in sync.
/// </summary>
public sealed class SyncWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly AgentDirectory _agents;
    private readonly Func<ISyncAgentHandle> _agent;
    private readonly SyncGroup? _existing;
    private readonly ServerRegistration? _existingSource;
    private readonly SyncMember? _moving;
    private readonly string? _movingName;
    private readonly SyncSourceStep? _source;
    private readonly SyncOptionsStep? _options;
    private readonly TablesStep? _tables;
    private readonly SyncObjectsStep? _objects;
    private readonly SyncDestinationsStep _destinations;
    private readonly ReviewStep _review;
    private SyncGroup? _planned;

    /// <summary>The destinations of <see cref="_planned"/> this wizard adds or moves.</summary>
    private HashSet<Guid> _added = [];

    /// <summary>A new group, optionally starting from a source database.</summary>
    public SyncWizard(WizardContext context, AgentDirectory agents, ServerRegistration? server = null, string? database = null)
        : base("New sync group", "Keep tables up to date in other databases with the Sync Engine. It works with every edition, Express and Azure SQL Database included.")
    {
        _context = context;
        _agents = agents;
        var picker = new AgentPicker(agents);
        _agent = () => picker.Selected;
        _source = new SyncSourceStep(context, picker, server, database);
        _options = new SyncOptionsStep(picker, _source);
        _tables = new TablesStep(context, () => _source.SelectedServer!, () => _source.SelectedDatabase!.Name, () => TableRules.ForSync(_options.Direction),
            description: "Choose the tables to sync. Each needs a primary key. One-way groups can also filter rows and columns.");
        _objects = new SyncObjectsStep(context, () => _source.SelectedServer!, () => _source.SelectedDatabase!.Name, () => _tables.SelectedArticles, () => _options.Direction);
        _destinations = new SyncDestinationsStep(context, () => SourceServer, () => SourceDatabase, () => Direction, null);
        _review = new ReviewStep("Create sync group", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Sync group created",
            "The Sync Agent now copies the data to each destination and then keeps it up to date. Follow its progress on the Sync page.",
            Handover);
        Initialize(_source, _options, _tables, _objects, _destinations, _review, execution);
    }

    /// <summary>More destinations for an existing group.</summary>
    public SyncWizard(WizardContext context, AgentDirectory agents, ISyncAgentHandle agent, SyncGroup group, ServerRegistration source)
        : base($"Add destinations to '{group.Name}'", "Choose more databases to receive the group's tables. Existing destinations keep syncing.")
    {
        _context = context;
        _agents = agents;
        _agent = () => agent;
        _existing = group;
        _existingSource = source;
        _destinations = new SyncDestinationsStep(context, () => source, () => group.SourceDatabase, () => group.Direction, group);
        _review = new ReviewStep("Add destinations", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Destinations added",
            "The Sync Agent now copies the data to the new destinations and then keeps them up to date.",
            Handover);
        Initialize(_destinations, _review, execution);
    }

    /// <summary>Moves one destination of an existing group to another database, which gets the data from then on.</summary>
    public SyncWizard(WizardContext context, AgentDirectory agents, ISyncAgentHandle agent, SyncGroup group, ServerRegistration source, SyncMember moving, string movingName)
        : base($"Move {movingName}",
            "Choose the database that takes this destination's place. The Sync Agent gives it the data and keeps it up to date from then on; " +
            "the old database keeps its tables and data, but no longer syncs.")
    {
        _context = context;
        _agents = agents;
        _agent = () => agent;
        _existing = group;
        _existingSource = source;
        _moving = moving;
        _movingName = movingName;
        _destinations = new SyncDestinationsStep(context, () => source, () => group.SourceDatabase, () => group.Direction, group, moving);
        _review = new ReviewStep("Move destination", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Destination moved",
            "The Sync Agent now gives the new database its data and then keeps it up to date.",
            Handover);
        Initialize(_destinations, _review, execution);
    }

    public override string? FollowUpText => "Show the Sync page";

    /// <summary>Set by the launcher: opens the Sync page after the wizard closes.</summary>
    public Func<Task>? ShowSyncPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowSyncPage?.Invoke() ?? Task.CompletedTask;

    private ServerRegistration SourceServer => _existingSource ?? _source!.SelectedServer!;
    private string SourceDatabase => _existing?.SourceDatabase ?? _source!.SelectedDatabase!.Name;
    private SyncDirection Direction => _existing?.Direction ?? _options!.Direction;
    private IReadOnlyList<ArticleSelection> Tables => _moving is not null ? _existing!.TablesFor(_moving) : _existing?.Tables ?? _tables!.SelectedArticles;

    private FinalAction Handover()
    {
        var agent = _agent();
        return new FinalAction(
            agent.RemoteId is null ? "Hand the group to the Sync Agent" : $"Hand the group to the Sync Agent '{agent.Name}'",
            agent.Location,
            async cancellationToken =>
            {
                var group = _planned ?? throw new InvalidOperationException("The plan is missing. Go back to Review and try again.");
                _planned = group = await WithStartVersionsAsync(group, cancellationToken);
                var servers = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).Distinct()
                    .Select(id => _context.Catalog.Find(id))
                    .OfType<ServerRegistration>()
                    .ToList();
                await agent.Client.SaveGroupAsync(group, servers, cancellationToken, editedFrom: _existing);
            },
            "The databases are ready, but the Sync Agent didn't take the group. Check the Sync Agent in Settings.");
    }

    /// <summary>
    /// Notes, for new destinations that have the data already, where the source's changes (and in two-way groups their
    /// own) are now. The agent syncs everything after that, even if its first run is a day later. Another try after the
    /// agent didn't take the group keeps what was noted first.
    /// </summary>
    private async Task<SyncGroup> WithStartVersionsAsync(SyncGroup group, CancellationToken cancellationToken)
    {
        var members = new List<SyncMember>();
        foreach (var member in group.Members)
        {
            var isNew = _added.Contains(member.Id) && member is { Initialization: SyncInitialization.AlreadyInSync, StartVersion: null };
            members.Add(!isNew ? member : member with
            {
                StartVersion = await VersionAsync(group.SourceServerId, group.SourceDatabase),
                OwnStartVersion = group.IsTwoWay ? await VersionAsync(member.ServerId, member.Database) : null,
            });
        }

        return group with { Members = members };

        async Task<long?> VersionAsync(Guid serverId, string database) =>
            _context.Catalog.Find(serverId) is { } server
                ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetChangeTrackingVersionAsync(server, database, cancellationToken))
                : null;
    }

    private async Task<ReviewContent> BuildAsync()
    {
        _planned = null;
        var server = SourceServer;
        var database = SourceDatabase;
        var direction = Direction;
        var articles = Tables;
        var twoWay = direction == SyncDirection.TwoWay;
        var checks = new List<PrerequisiteCheck>();
        var summary = new List<SummaryItem>();

        var agent = _agent();
        await agent.RefreshAsync();
        checks.AddRange(SyncWizardHelpers.AgentChecks(agent));
        var objects = _moving is not null ? _existing!.ObjectsFor(_moving) : _existing?.Objects ?? _objects?.Options;
        checks.AddRange(SyncWizardHelpers.ObjectChecks(agent, objects, direction));

        // The source's table definitions decide what the destinations get.
        var (schemas, dependencies) = await WizardHelpers.OffUiThread(() =>
            _context.Inspector.GetSyncSchemaAsync(server, database, articles.Select(a => (a.Schema, a.Table)).ToList()));
        var tables = new List<SyncDestinationTable>();
        foreach (var article in articles)
        {
            var schema = schemas.FirstOrDefault(s => article.IsSameTable(s.Schema, s.Name));
            if (schema is null)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{article.QualifiedName} no longer exists in {database}"));
            }
            else if (schema.Problem(direction) is { } problem)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{schema.DisplayName} can't be synced", problem));
            }
            else
            {
                tables.Add(new SyncDestinationTable(schema, article));
            }
        }

        if (!twoWay)
        {
            checks.AddRange(await WizardHelpers.CheckFiltersAsync(_context, server, database, articles));
        }

        var script = new ReplicationScript(_existing is null
            ? $"Set up sync group '{GroupName}' from {server.EffectiveName}, database {database}"
            : _moving is not null
                ? $"Move a destination of sync group '{_existing.Name}'"
                : $"Add destinations to sync group '{_existing.Name}'");
        var buildable = tables.Count == articles.Count;
        if (_existing is null && buildable)
        {
            script.AddRange(SyncScriptBuilder.PrepareSource(new SyncSourceRequest
            {
                Server = ScriptTarget.For(server),
                Database = database,
                Tables = articles,
                Direction = direction,
                RetentionDays = RetentionDays,
            }));
        }

        // With Windows sign-in, the agent on this computer needs to be let into each database it uses.
        var access = new List<ScriptStep>();
        void AddAccess(ServerRegistration target, ServerInfo targetInfo, string targetDatabase)
        {
            var (step, problem) = SyncWizardHelpers.AgentAccess(agent, target, targetInfo, targetDatabase);
            if (problem is not null && !checks.Any(c => c.Title == problem.Title))
            {
                checks.Add(problem);
            }

            if (step is not null && buildable)
            {
                script.Add(step);
                access.Add(step);
            }
        }

        AddAccess(server, await _context.Catalog.InspectAsync(server), database);

        summary.Add(new("Source", $"{server.EffectiveName}, database {database}"));
        summary.Add(new("Sync", twoWay
            ? "Two-way: the source and every destination accept changes"
            : "One-way: destinations follow the source"));
        if (twoWay)
        {
            summary.Add(new("When the same row changes on both sides", ConflictPolicy.DisplayName()));
        }

        summary.Add(new("Tables", WizardHelpers.DescribeTables(articles)));
        if (articles.Any(a => a.IsFiltered))
        {
            summary.Add(new("Filters", string.Join("\n", articles.Where(a => a.IsFiltered).Select(a => $"{a.QualifiedName}: {a.DescribeFilters()}"))));
        }

        summary.Add(new("Objects", SyncWizardHelpers.DescribeObjects(objects)));

        var members = new List<SyncMember>();
        var nextIndex = SyncMemberNumbers.Next(
            _existing ?? new SyncGroup { Name = GroupName, Direction = direction, SourceServerId = server.Id, SourceDatabase = database, Tables = articles },
            _destinations.Selected.Select(d => (d.Server.Id, d.Database)),
            _agents.All.SelectMany(a => a.Status?.Groups ?? []).Select(g => g.Group),
            _moving);
        var usesWindowsSignIn = SyncWizardHelpers.UsesWindowsSignIn(server);
        foreach (var item in _destinations.Selected)
        {
            var name = item.Database.Trim();
            var info = await _context.Catalog.InspectAsync(item.Server);
            var exists = info.FindDatabase(name) is not null;
            var serverName = item.Server.EffectiveName;
            usesWindowsSignIn |= SyncWizardHelpers.UsesWindowsSignIn(item.Server);
            if (!exists && (!item.CreateDatabase || info.IsAzureSqlDatabase))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{serverName} has no database named {name}",
                    info.IsAzureSqlDatabase
                        ? "Create the database in the Azure portal first; this app can't create Azure SQL databases."
                        : "Turn on “Create it if it doesn't exist” on the Destinations page, or choose an existing database."));
            }

            if (exists && buildable)
            {
                var present = await WizardHelpers.OffUiThread(() => _context.Inspector.GetTablesAsync(item.Server, name));
                var found = articles.Where(a => present.Any(t => string.Equals(t.Schema, a.EffectiveDestinationSchema, StringComparison.OrdinalIgnoreCase) &&
                                                                 string.Equals(t.Name, a.EffectiveDestinationTable, StringComparison.OrdinalIgnoreCase)))
                    .Select(a => $"{a.EffectiveDestinationSchema}.{a.EffectiveDestinationTable}")
                    .ToList();
                var missing = articles.Count - found.Count;
                if (item.Initialization == SyncInitialization.CopyData && found.Count > 0)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Warning,
                        item.ExistingTables == ExistingTableAction.DropAndRecreate
                            ? $"{serverName}, {name}: {found.Count} existing table(s) will be dropped and created again"
                            : $"{serverName}, {name}: the rows of {found.Count} existing table(s) will be replaced",
                        $"{WizardHelpers.DescribeNames(found)}. Their current rows are replaced by the source's."));
                }
                else if (item.Initialization == SyncInitialization.AlreadyInSync && missing > 0)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{serverName}, {name}: {missing} table(s) don't exist yet",
                        "The Sync Agent creates them and copies their rows on its first run. The tables that are there keep their rows."));
                }
            }

            if (twoWay)
            {
                foreach (var schema in tables.Select(t => t.Source).Where(s => s.IdentityColumn is not null))
                {
                    if (nextIndex > IdentityRanges.MaxMembers(schema.IdentityColumn!))
                    {
                        checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{schema.DisplayName} has no room for another destination's identity range",
                            $"Its {schema.IdentityColumn!.TypeName} identity column is split into ranges, one per destination, and they're all used. Change the column to bigint to add more."));
                    }
                }
            }

            if (buildable)
            {
                script.AddRange(SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
                {
                    Server = ScriptTarget.For(item.Server),
                    Database = name,
                    CreateDatabase = !exists && item.CreateDatabase && !info.IsAzureSqlDatabase,
                    Tables = tables,
                    Initialization = item.Initialization,
                    ExistingTables = item.ExistingTables,
                    Direction = direction,
                    RetentionDays = RetentionDays,
                }));
            }

            AddAccess(item.Server, info, name);
            members.Add(_moving is not null
                ? _moving with
                {
                    ServerId = item.Server.Id, Database = name, Initialization = item.Initialization, State = SyncMemberState.Initializing,
                    Index = nextIndex, StartVersion = null, OwnStartVersion = null,
                }
                : new SyncMember { ServerId = item.Server.Id, Database = name, Initialization = item.Initialization, Index = nextIndex++ });
            summary.Add(new("Destination", $"{serverName}, database {name}{(!exists ? " (created)" : string.Empty)} · " +
                (item.Initialization == SyncInitialization.CopyData ? "all rows copied first" : "already has the data")));
        }

        if (twoWay && tables.Any(t => t.Source.IdentityColumn is not null))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Each destination gets its own range of identity values",
                "Rows inserted in different databases never get the same number: destinations count down from the top of the column's range, the source keeps counting up."));
        }

        if (twoWay && dependencies.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Some tables reference each other",
                "Changes are applied parents first and deletes children first. If a parent row is deleted in one place while a child row is added for it in another, the sync stops with a foreign key error until you fix the rows."));
        }

        if (SyncWizardHelpers.DescribeAgentAccess(access) is { } granted)
        {
            checks.Add(granted);
        }
        else if (usesWindowsSignIn)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info,
                agent.RemoteId is null
                    ? "The Sync Agent signs in to Windows-authenticated servers as this computer's account"
                    : "The Sync Agent signs in to Windows-authenticated servers as its server's account",
                agent.AccountNote));
        }

        foreach (var used in members.Select(m => _context.Catalog.Find(m.ServerId)).Append(server).OfType<ServerRegistration>().DistinctBy(s => s.Id))
        {
            if (SyncWizardHelpers.SignInProblem(used) is { } problem)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent can't sign in to {used.EffectiveName}", problem));
            }
        }

        if (_moving is not null)
        {
            summary.Add(new("Instead of", $"{_movingName} (it keeps its tables and data, but no longer syncs)"));
            if (SyncEditHelpers.OutdatedAgentBlocker(agent, "Moving a destination") is { } outdated)
            {
                checks.Add(outdated);
            }

            if (twoWay)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"Changes made at {_moving.Database} that haven't synced yet don't move",
                    "Sync it now on the Sync page before moving it, so its latest changes reach the source first."));
            }
        }

        if (_existing is null)
        {
            summary.Add(new("Group name", GroupName));
            summary.Add(new("Runs", agent.RemoteId is null
                ? $"{SyncOptionsStep.DescribeInterval(IntervalSeconds)}, by the Sync Agent on this computer"
                : $"{SyncOptionsStep.DescribeInterval(IntervalSeconds)}, by the Sync Agent '{agent.Name}' ({agent.Location})"));
            summary.Add(new("Offline limit", $"Changes are kept {RetentionDays} day(s); a destination that misses more must be copied again"));
        }

        _added = members.Select(m => m.Id).ToHashSet();
        _planned = _existing is null
            ? new SyncGroup
            {
                Name = GroupName,
                Direction = direction,
                ConflictPolicy = ConflictPolicy,
                SourceServerId = server.Id,
                SourceDatabase = database,
                Tables = articles,
                Members = members,
                IntervalSeconds = IntervalSeconds,
                RetentionDays = RetentionDays,
                Objects = objects,
            }
            : _moving is not null
                ? _existing with { Members = _existing.Members.Select(m => m.Id == _moving.Id && members.Count == 1 ? members[0] : m).ToList() }
                : _existing with { Members = [.. _existing.Members, .. members] };
        return new ReviewContent(summary, script, checks);
    }

    private string GroupName => _options?.GroupName.Trim() ?? _existing!.Name;
    private SyncConflictPolicy ConflictPolicy => _options?.ConflictPolicy ?? _existing!.ConflictPolicy;
    private int IntervalSeconds => _options?.IntervalSeconds ?? _existing!.IntervalSeconds;
    private int RetentionDays => _options?.RetentionDaysValue ?? _existing!.RetentionDays;
}

internal static class SyncWizardHelpers
{
    /// <summary>Why the Sync Agent, a Windows service, can't sign in to a server; null when it can.</summary>
    public static string? SignInProblem(ServerRegistration server) =>
        server.Authentication == AuthenticationKind.EntraInteractive
            ? "It signs in with an interactive Microsoft Entra sign-in, which a Windows service can't show. Edit the server on the Servers page to use a SQL login, a Microsoft Entra password, or Windows sign-in."
            : null;

    public static bool UsesWindowsSignIn(ServerRegistration server) =>
        server.Authentication is AuthenticationKind.Windows or AuthenticationKind.EntraIntegrated;

    /// <summary>What a group copies besides the rows, for the Review summary.</summary>
    public static string DescribeObjects(SyncObjectOptions? objects) =>
        objects is not { IsEmpty: false }
            ? "Tables and rows only"
            : $"{char.ToUpperInvariant(objects.Describe()[0])}{objects.Describe()[1..]}. The Sync Agent creates them after the first copy and keeps them up to date.";

    /// <summary>What Review says about copying objects: an agent too old to do it, and what the destinations' sign-ins need.</summary>
    public static IEnumerable<PrerequisiteCheck> ObjectChecks(ISyncAgentHandle agent, SyncObjectOptions? objects, SyncDirection direction)
    {
        if (objects is not { IsEmpty: false })
        {
            yield break;
        }

        if (agent.Status?.Agent.Version is { } version && SyncAgentService.IsNewer(SyncObjectOptions.MinimumAgentVersion, version))
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The Sync Agent{(agent.RemoteId is null ? string.Empty : $" '{agent.Name}'")} is version {version}",
                $"It syncs the rows, but copies procedures, views and other objects only from version {SyncObjectOptions.MinimumAgentVersion}. {SyncEditHelpers.HowToUpdate(agent)}");
        }

        yield return new PrerequisiteCheck(CheckSeverity.Info, "The Sync Agent creates the objects at each destination",
            "Its sign-in needs to be allowed to create and change them there (db_owner, or the CREATE and ALTER permissions for each kind), and to see their T-SQL at the source (VIEW DEFINITION). " +
            "Objects that fail are listed on the Sync page; the rows sync regardless." +
            (objects.Triggers
                ? direction == SyncDirection.TwoWay
                    ? " Triggers stay switched on at the destinations and skip the changes the Sync Engine applies."
                    : " Triggers are copied switched off."
                : string.Empty));
    }

    /// <summary>
    /// For the Sync Agent on this computer and a database it reaches with Windows sign-in: the step that lets it in
    /// (SQL Server doesn't let NT AUTHORITY\SYSTEM or a computer account into databases by default), or why it can't
    /// sign in at all. Agents on other servers sign in as their own computer's account, which the app can't name.
    /// </summary>
    public static (ScriptStep? Step, PrerequisiteCheck? Problem) AgentAccess(ISyncAgentHandle agent, ServerRegistration server, ServerInfo info, string database)
    {
        if (agent.RemoteId is not null || server.Authentication != AuthenticationKind.Windows || info.IsAzureSqlDatabase)
        {
            return (null, null);
        }

        return ThisComputer.AgentAccountFor(info) is { } account
            ? (SyncScriptBuilder.GrantAgentAccess(ScriptTarget.For(server), database, account), null)
            : (null, new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent can't sign in to {server.EffectiveName} with Windows sign-in",
                $"{server.EffectiveName} runs on another computer, and this computer isn't in a domain, so that server can't accept the agent's Windows sign-in. " +
                "Edit the server on the Servers page to use a SQL login."));
    }

    /// <summary>What the Review page says about the agent's access steps, if any were added.</summary>
    public static PrerequisiteCheck? DescribeAgentAccess(IReadOnlyList<ScriptStep> steps) =>
        steps.Count == 0
            ? null
            : new PrerequisiteCheck(CheckSeverity.Info, "The Sync Agent is let into the databases it syncs",
                "It signs in with Windows sign-in, as an account SQL Server doesn't let into databases by default. " +
                $"The script adds that account to db_owner in {string.Join(", ", steps.Select(s => s.Database).Distinct())}, which it needs to read changes, create tables and write rows.");

    /// <summary>Whether the agent that will run a group can take it, as Review checks.</summary>
    public static IEnumerable<PrerequisiteCheck> AgentChecks(ISyncAgentHandle agent)
    {
        switch (agent)
        {
            case SyncAgentService local when local.Info?.ManagedBy is { } managedBy:
                yield return new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent on this computer is managed from another computer",
                    $"It takes its sync groups from {managedBy}. Choose another agent, or set up the group in the app that manages it.");
                break;
            case SyncAgentService { IsRunning: false } local:
                yield return new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent isn't running on this computer",
                    $"{local.Headline} Install or start it in Settings, under Sync Engine, then come back to this page.");
                break;
            case RemoteAgentHandle { IsAvailable: false } remote:
                yield return new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent '{remote.Name}' can't take changes now", remote.Headline);
                break;
            case RemoteAgentHandle { HasReported: false } remote:
                yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The Sync Agent '{remote.Name}' isn't installed yet",
                    "The group waits in its control database and starts when the agent is installed on its server. Save its package in Settings.");
                break;
            case RemoteAgentHandle { IsLate: true } remote:
                yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The Sync Agent '{remote.Name}' hasn't reported for a while",
                    $"{remote.Headline} The group waits in the control database until the agent picks it up.");
                break;
        }
    }
}

/// <summary>The source database, and the Sync Agent that will run the group.</summary>
public sealed partial class SyncSourceStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly string? _preselectedDatabase;

    public SyncSourceStep(WizardContext context, AgentPicker agents, ServerRegistration? server, string? database)
    {
        _context = context;
        _preselectedDatabase = database;
        _selectedServer = server;
        Agents = agents;
        agents.Changed += (_, _) => Validate();
    }

    public override string Title => "Source";
    public override string Description => "Which database holds the tables to sync? Changes are read from it with SQL Server Change Tracking.";

    public AgentPicker Agents { get; }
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
        await Agents.RefreshAsync();
        if (SelectedServer is not null && Info is null)
        {
            await LoadServerAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadServerAsync();

    partial void OnSelectedDatabaseChanged(DatabaseChoice? value) => RefreshChecks();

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

        if (SyncWizardHelpers.SignInProblem(SelectedServer) is { } signIn)
        {
            Checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent can't sign in to this server", signIn));
        }

        if (SelectedDatabase?.Info is { IsReadOnly: true })
        {
            Checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{SelectedDatabase.Name} is read-only", "Change Tracking can only be turned on in a database that can be changed."));
        }

        if (!Info.IsSysAdmin && !Info.IsAzureSqlDatabase)
        {
            Checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "You may not be allowed to turn on Change Tracking",
                "Your sign-in isn't a sysadmin. Turning on Change Tracking needs ALTER permission on the database, for example as its owner (db_owner)."));
        }

        Validate();
    }

    protected override string? GetProblem()
    {
        if (Agents.Problem is { } agent)
        {
            return agent;
        }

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
            return "This server has no user databases.";
        }

        if (SelectedDatabase is null)
        {
            return "Choose a database.";
        }

        return Checks.Any(c => c.IsBlocking) ? "This server or database isn't ready; see the items marked in red." : null;
    }
}

/// <summary>One-way or two-way, the conflict rule, the group's name and how often it runs.</summary>
public sealed partial class SyncOptionsStep : WizardStep
{
    private readonly AgentPicker _agents;
    private readonly SyncSourceStep _source;
    private string? _suggestedName;

    public SyncOptionsStep(AgentPicker agents, SyncSourceStep source)
    {
        _agents = agents;
        _source = source;
    }

    public override string Title => "How to sync";
    public override string Description => "Choose whether only the source changes the data, or every database can.";

    public IReadOnlyList<Choice<SyncDirection>> Directions { get; } =
    [
        new(SyncDirection.OneWay, "One-way: copies that follow the source",
            "Destinations get every change made at the source, a few seconds later. For reporting copies, read scale-out or a standby copy. Rows and columns can be filtered."),
        new(SyncDirection.TwoWay, "Two-way: every database can change the data",
            "The source and every destination accept changes, and the source passes each one on to the others. For branch offices or apps that write in several places."),
    ];

    public IReadOnlyList<Choice<SyncConflictPolicy>> ConflictPolicies => ConflictPolicyChoices;

    public static IReadOnlyList<Choice<SyncConflictPolicy>> ConflictPolicyChoices { get; } =
    [
        new(SyncConflictPolicy.SourceWins, SyncConflictPolicy.SourceWins.DisplayName(),
            "Recommended. Every losing change is kept in the conflict list, where you can review it."),
        new(SyncConflictPolicy.LatestChangeWins, SyncConflictPolicy.LatestChangeWins.DisplayName(),
            "Compares when each change was made, wherever that was. The servers' clocks should be accurate."),
        new(SyncConflictPolicy.DestinationWins, SyncConflictPolicy.DestinationWins.DisplayName(),
            "For data that is owned at the destinations, such as records edited in branch offices."),
    ];

    public IReadOnlyList<Choice<int>> Intervals => IntervalChoices;

    public static IReadOnlyList<Choice<int>> IntervalChoices { get; } =
    [
        new(10, DescribeInterval(10), string.Empty),
        new(30, DescribeInterval(30) + " (recommended)", string.Empty),
        new(60, DescribeInterval(60), string.Empty),
        new(300, DescribeInterval(300), string.Empty),
        new(900, DescribeInterval(900), string.Empty),
        new(3600, DescribeInterval(3600), string.Empty),
        new(86400, DescribeInterval(86400), string.Empty),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTwoWay))]
    private SyncDirection _direction = SyncDirection.OneWay;

    [ObservableProperty]
    private SyncConflictPolicy _conflictPolicy = SyncConflictPolicy.SourceWins;

    [ObservableProperty]
    private string _groupName = string.Empty;

    [ObservableProperty]
    private int _intervalSeconds = SyncGroup.DefaultIntervalSeconds;

    [ObservableProperty]
    private string _retentionDays = SyncGroup.DefaultRetentionDays.ToString(CultureInfo.InvariantCulture);

    public bool IsTwoWay => Direction == SyncDirection.TwoWay;

    public int RetentionDaysValue => ParseRetentionDays() ?? SyncGroup.DefaultRetentionDays;

    public static string DescribeInterval(int seconds) => seconds switch
    {
        < 60 => $"Every {seconds} seconds",
        60 => "Every minute",
        < 3600 => $"Every {seconds / 60} minutes",
        3600 => "Every hour",
        86400 => "Once a day",
        _ => $"Every {seconds / 3600} hours",
    };

    public override Task OnEnterAsync()
    {
        var suggestion = $"{_source.SelectedDatabase?.Name} sync";
        if (string.IsNullOrWhiteSpace(GroupName) || GroupName == _suggestedName)
        {
            GroupName = suggestion;
        }

        _suggestedName = suggestion;
        return Task.CompletedTask;
    }

    private int? ParseRetentionDays() =>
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

        if (_agents.Selected.Status?.Groups.Any(g => string.Equals(g.Group.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return "This Sync Agent already has a sync group with this name. Choose another name.";
        }

        return ParseRetentionDays() is null
            ? $"Enter how many days the source keeps changes: a whole number from 1 to {SyncScriptBuilder.MaxRetentionDays}."
            : null;
    }
}

/// <summary>A server that can receive the group's tables, and how.</summary>
public sealed partial class SyncDestinationItem(ServerRegistration server, Action changed) : ObservableObject
{
    public ServerRegistration Server { get; } = server;

    /// <summary>What screen readers hear for the server in the list of destinations.</summary>
    public override string ToString() => Server.EffectiveName;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _database = string.Empty;

    [ObservableProperty]
    private bool _createDatabase = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCopying))]
    private SyncInitialization _initialization = SyncInitialization.CopyData;

    [ObservableProperty]
    private ExistingTableAction _existingTables = ExistingTableAction.DropAndRecreate;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreateDatabase))]
    private ServerInfo? _info;

    [ObservableProperty]
    private string? _problem;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public bool CanCreateDatabase => Info is null || !Info.IsAzureSqlDatabase;

    public bool IsCopying => Initialization == SyncInitialization.CopyData;

    partial void OnIsSelectedChanged(bool value) => changed();
    // The end of the check matters too: until then the step says "Checking…" and Next stays off.
    partial void OnIsCheckingChanged(bool value) => changed();
    partial void OnDatabaseChanged(string value) => changed();
    partial void OnCreateDatabaseChanged(bool value) => changed();
    partial void OnProblemChanged(string? value) => changed();
    partial void OnInitializationChanged(SyncInitialization value) => changed();
    partial void OnExistingTablesChanged(ExistingTableAction value) => changed();

    partial void OnInfoChanged(ServerInfo? value)
    {
        if (value?.IsAzureSqlDatabase == true)
        {
            CreateDatabase = false;
        }

        changed();
    }
}

/// <summary>The databases that receive the tables.</summary>
/// <param name="moving">When moving a destination: the one that moves. Then exactly one new database is chosen.</param>
public sealed partial class SyncDestinationsStep(
    WizardContext context,
    Func<ServerRegistration> source,
    Func<string> sourceDatabase,
    Func<SyncDirection> direction,
    SyncGroup? existing,
    SyncMember? moving = null) : WizardStep
{
    private (Guid, string)? _builtFor;

    public override string Title => moving is null ? "Destinations" : "New database";

    public override string Description => moving is null
        ? "Choose the servers that receive the tables, and the database on each one."
        : "Choose the server and the database this destination moves to.";

    public ObservableCollection<SyncDestinationItem> Items { get; } = [];

    public IReadOnlyList<SyncDestinationItem> Selected => Items.Where(i => i.IsSelected).ToList();

    public IReadOnlyList<Choice<SyncInitialization>> InitializationOptions { get; } =
    [
        new(SyncInitialization.CopyData, "Copy all the rows", "Recommended. The Sync Agent copies every row first, then keeps the copy up to date."),
        new(SyncInitialization.AlreadyInSync, "It already has the same data", "For example a restored backup. Only changes made from now on are synced."),
    ];

    public IReadOnlyList<Choice<ExistingTableAction>> ExistingTableOptions { get; } =
    [
        new(ExistingTableAction.DropAndRecreate, "Drop and recreate tables that exist", string.Empty),
        new(ExistingTableAction.Truncate, "Keep tables that exist, replace their rows", string.Empty),
    ];

    /// <summary>Two-way destinations change data too, so they need Change Tracking of their own.</summary>
    public bool IsTwoWay => direction() == SyncDirection.TwoWay;

    public override Task OnEnterAsync()
    {
        var key = (source().Id, sourceDatabase());
        OnPropertyChanged(nameof(IsTwoWay));
        if (_builtFor == key && Items.Count == context.Catalog.Servers.Count)
        {
            return Task.CompletedTask;
        }

        _builtFor = key;
        Items.Clear();
        foreach (var server in context.Catalog.Servers)
        {
            var sameServer = server.Id == key.Item1;
            var item = new SyncDestinationItem(server, Validate)
            {
                Database = sameServer ? $"{key.Item2}_Copy" : key.Item2,
            };
            item.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName != nameof(SyncDestinationItem.IsSelected) || !item.IsSelected)
                {
                    return;
                }

                if (moving is not null)
                {
                    // A destination moves to one place.
                    foreach (var other in Items.Where(i => i != item && i.IsSelected))
                    {
                        other.IsSelected = false;
                    }
                }

                if (item.Info is null && !item.IsChecking)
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
            if (Items.FirstOrDefault(i => i.Server.Id == server.Id) is { } item)
            {
                item.IsSelected = true;
            }
        }
    }

    private async Task CheckAsync(SyncDestinationItem item)
    {
        item.IsChecking = true;
        item.StatusText = "Checking…";
        try
        {
            var info = await context.Catalog.InspectAsync(item.Server);
            item.Problem = SyncWizardHelpers.SignInProblem(item.Server);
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
            return moving is not null ? "Select the server this destination moves to."
                : existing is null ? "Select at least one destination." : "Select at least one new destination.";
        }

        foreach (var item in selected)
        {
            var name = item.Server.EffectiveName;
            if (item.IsChecking || item.Info is null && item.Problem is null)
            {
                return $"Checking {name}…";
            }

            if (item.Problem is not null)
            {
                return $"{name}: {item.Problem}";
            }

            if (NameRules.ValidateDatabaseName(item.Database) is { } nameError)
            {
                return $"{name}: {nameError}";
            }

            var database = item.Database.Trim();
            if (item.Server.Id == source().Id && string.Equals(database, sourceDatabase(), StringComparison.OrdinalIgnoreCase))
            {
                return $"{name}: the source database can't also be a destination. Choose a different database name.";
            }

            if (existing?.Members.FirstOrDefault(m => m.ServerId == item.Server.Id && string.Equals(m.Database, database, StringComparison.OrdinalIgnoreCase)) is { } taken)
            {
                return taken.Id == moving?.Id
                    ? $"{name}: this destination is in {database} now. Choose another database."
                    : $"{name}: {database} is already a destination of this group.";
            }
        }

        return null;
    }
}

/// <summary>
/// Changes which procedures, functions, views, triggers and other objects an existing group copies.
/// Nothing runs here: the Sync Agent brings each destination in line on its next run.
/// </summary>
public sealed class SyncObjectsWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly ISyncAgentHandle _agent;
    private readonly SyncGroup _group;
    private readonly SyncObjectsStep _objects;
    private readonly ReviewStep _review;
    private SyncGroup? _planned;

    public SyncObjectsWizard(WizardContext context, ISyncAgentHandle agent, SyncGroup group, ServerRegistration source)
        : base($"Objects of '{group.Name}'", "Choose the procedures, functions, views, triggers and other objects the destinations get besides the rows.")
    {
        _context = context;
        _agent = agent;
        _group = group;
        _objects = new SyncObjectsStep(context, () => source, () => group.SourceDatabase, () => group.Tables, () => group.Direction, group.Objects, isExistingGroup: true);
        _review = new ReviewStep("Save", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Objects saved",
            "Each destination's objects are brought in line on its next sync.",
            Handover);
        Initialize(_objects, _review, execution);
    }

    public override string? FollowUpText => "Show the Sync page";

    public Func<Task>? ShowSyncPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowSyncPage?.Invoke() ?? Task.CompletedTask;

    private FinalAction Handover() => new(
        _agent.RemoteId is null ? "Hand the change to the Sync Agent" : $"Hand the change to the Sync Agent '{_agent.Name}'",
        _agent.Location,
        async cancellationToken =>
        {
            var group = _planned ?? throw new InvalidOperationException("The plan is missing. Go back to Review and try again.");
            await _agent.Client.SaveGroupAsync(group, [], cancellationToken, editedFrom: _group);
        },
        "The Sync Agent didn't take the change. Check the Sync Agent in Settings.");

    private async Task<ReviewContent> BuildAsync()
    {
        await _agent.RefreshAsync();
        var objects = _objects.Options;
        var checks = SyncWizardHelpers.AgentChecks(_agent).Concat(SyncWizardHelpers.ObjectChecks(_agent, objects, _group.Direction)).ToList();
        var summary = new List<SummaryItem>
        {
            new("Group", _group.Name),
            new("Before", SyncWizardHelpers.DescribeObjects(_group.Objects)),
            new("After", SyncWizardHelpers.DescribeObjects(objects)),
            new("Destinations", _group.Members.Count == 1 ? "1 destination" : $"{_group.Members.Count} destinations"),
        };
        if (_group.Members.Where(m => m.Objects is not null).Select(m => m.Database).ToList() is { Count: > 0 } own)
        {
            checks.Add(new PrerequisiteCheck(own.Count == _group.Members.Count ? CheckSeverity.Warning : CheckSeverity.Info,
                own.Count == 1 ? $"{own[0]} keeps its own choice of objects" : $"{own.Count} destinations keep their own choice of objects",
                $"{(own.Count == 1 ? string.Empty : $"{WizardHelpers.DescribeNames(own)}. ")}This change isn't for {(own.Count == 1 ? "it" : "them")}. Use Edit this destination on the Sync page to change that."));
        }

        if (_group.Members.Any(m => m.Objects is null && _group.CopiesObjectsTo(m)))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Objects that are no longer chosen are dropped at the destinations",
                "Only those the Sync Agent made. Objects it didn't make are left alone."));
        }

        _planned = _group with { Objects = objects };
        return new ReviewContent(summary, new ReplicationScript($"Change the objects of '{_group.Name}'"), checks);
    }
}
