using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>The node new nodes are copied from: chosen in the wizard, or the node an existing topology was opened from.</summary>
public sealed class PeerSource(Func<ServerRegistration?> server, Func<string?> database, Func<ServerInfo?> info)
{
    public ServerRegistration? Server => server();
    public string? Database => database();
    public ServerInfo? Info => info();
}

/// <summary>A node that is already in the topology, besides the one the wizard was opened from.</summary>
public sealed record ExistingPeer(ServerRegistration Server, ServerInfo Info, string Database, int NodeId)
{
    public string DisplayName => $"{Server.EffectiveName}.{Database}";
}

/// <summary>An existing topology, as read from the node the wizard was opened from.</summary>
public sealed record ExistingTopology(
    string Publication,
    ServerInfo SourceInfo,
    PeerTopology Topology,
    IReadOnlyList<ExistingPeer> Peers,
    IReadOnlyList<ArticleSelection> Articles)
{
    public PeerConflictPolicy ConflictPolicy =>
        Topology.LastWriterWins ? PeerConflictPolicy.LastWriterWins
        : Topology.ContinueOnConflict ? PeerConflictPolicy.HighestNodeWins
        : PeerConflictPolicy.StopAndAlert;
}

/// <summary>
/// Creates a peer-to-peer topology (the same tables on several servers, with changes allowed on
/// every node), or adds nodes to an existing one. New nodes are copied from the source node with
/// a backup, or already hold the same data.
/// </summary>
public sealed class PeerToPeerWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly PeerSource _source;
    private readonly TablesStep? _tables;
    private readonly PeerNodesStep _nodes;
    private readonly PeerSettingsStep _settings;
    private readonly ReviewStep _review;

    /// <summary>Creates a new topology.</summary>
    public PeerToPeerWizard(WizardContext context, ServerRegistration? server, string? database)
        : base("New peer-to-peer topology", "Keep the same tables in sync on several servers, with changes allowed on every one.")
    {
        _context = context;
        var sourceStep = new PublicationSourceStep(context, server, database);
        _source = new PeerSource(() => sourceStep.SelectedServer, () => sourceStep.SelectedDatabase?.Name, () => sourceStep.Info);
        _tables = new TablesStep(context, () => sourceStep.SelectedServer!, () => sourceStep.SelectedDatabase!.Name, () => ReplicationType.PeerToPeer,
            description: "Choose the tables to keep in sync. Every node gets the same tables, with all their rows and columns.");
        _nodes = new PeerNodesStep(context, _source, loadExisting: null);
        _settings = new PeerSettingsStep(_source, _nodes);
        _review = new ReviewStep("Create topology", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Peer-to-peer topology created",
            "Every node now sends its changes to the others. A change made on any node reaches all of them within seconds.")
        {
            FailureAdvice = () => "Fix the cause, delete the publications this created on the Publications page, then run the wizard again.",
        };
        Initialize(sourceStep, _tables, _nodes, _settings, _review, execution);
    }

    /// <summary>Adds nodes to the topology that <paramref name="publication"/> on this node belongs to.</summary>
    public PeerToPeerWizard(WizardContext context, ServerRegistration publisher, string database, string publication)
        : base($"Add nodes to '{publication}'", "New nodes get a copy of the data and then send and receive changes like the others.")
    {
        _context = context;
        ServerInfo? info = null;
        _source = new PeerSource(() => publisher, () => database, () => info);
        _nodes = new PeerNodesStep(context, _source, async () =>
        {
            info = await context.Catalog.InspectAsync(publisher);
            return await LoadExistingAsync(publisher, info, database, publication);
        });
        _settings = new PeerSettingsStep(_source, _nodes);
        _review = new ReviewStep("Add nodes", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Nodes added",
            "The new nodes now send and receive changes like the rest of the topology.")
        {
            FailureAdvice = () => "Fix the cause, delete the new nodes' publications on the Publications page, then run the wizard again.",
        };
        Initialize(_nodes, _settings, _review, execution);
    }

    /// <summary>Reads the topology from the node it was opened on; every other node must be a registered server.</summary>
    private async Task<ExistingTopology> LoadExistingAsync(ServerRegistration publisher, ServerInfo info, string database, string publication)
    {
        var topology = await WizardHelpers.OffUiThread(() => _context.Inspector.GetPeerTopologyAsync(publisher, database, publication))
                       ?? throw new InvalidOperationException($"'{publication}' in {database} isn't a peer-to-peer publication.");
        var peers = new List<ExistingPeer>();
        foreach (var link in topology.Peers)
        {
            var server = _context.Catalog.FindByName(link.Server)
                         ?? throw new InvalidOperationException(
                             $"The topology includes {link.DisplayName}, which isn't registered in this app. Add {link.Server} on the Servers page first: every node must be changed to add a node.");
            var peerInfo = await _context.Catalog.InspectAsync(server);
            var peerTopology = await WizardHelpers.OffUiThread(() => _context.Inspector.GetPeerTopologyAsync(server, link.Database, publication));
            peers.Add(new ExistingPeer(server, peerInfo, link.Database, peerTopology?.NodeId ?? 0));
        }

        var articles = await WizardHelpers.OffUiThread(() => _context.Inspector.GetArticlesAsync(publisher, database, publication));
        return new ExistingTopology(publication, info, topology, peers, articles.Select(a => a.ToSelection()).ToList());
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var existing = _nodes.Existing;
        var server = _source.Server!;
        var database = _source.Database!;
        var name = existing?.Publication ?? _settings.PublicationName.Trim();
        var fromBackup = _nodes.Initialization == PeerInitialization.BackupAndRestore;
        var checks = new List<PrerequisiteCheck>();
        var script = new ReplicationScript(existing is null ? $"Create peer-to-peer topology '{name}'" : $"Add nodes to '{name}'");
        var summary = new List<SummaryItem>();

        // Every server that gets a new publication needs a distributor; set up a local one where it is missing.
        var info = await _context.Catalog.InspectAsync(server);
        var nodeInfos = new List<ServerInfo>();
        foreach (var node in _nodes.Nodes)
        {
            nodeInfos.Add(await _context.Catalog.InspectAsync(node.Server));
        }

        var publishers = _nodes.Nodes.Select((n, i) => (Server: n.Server, Info: nodeInfos[i], Database: fromBackup ? null : n.Database)).ToList();
        if (existing is null)
        {
            publishers.Insert(0, (server, info, database));
        }

        foreach (var group in publishers.GroupBy(s => s.Server.Id))
        {
            var (groupServer, groupInfo, _) = group.First();
            foreach (var entry in group)
            {
                var checkedInfo = entry.Database is not { } published ? groupInfo
                    : await WizardHelpers.OffUiThread(() => _context.Inspector.CheckDatabaseOwnerAsync(groupServer, groupInfo, published));
                var found = PrerequisiteChecker.CheckPublisher(checkedInfo, ScriptTarget.For(groupServer), entry.Database, ReplicationType.PeerToPeer, groupServer.Address).ToList();
                for (var i = 0; i < found.Count; i++)
                {
                    if (found[i] is { IsBlocking: true, Fix: { } fix })
                    {
                        script.Add(fix);
                        found[i] = found[i] with { Severity = CheckSeverity.Info, Title = found[i].Title + " — this will be fixed automatically" };
                    }
                }

                checks.AddRange(publishers.Count > 1 ? found.For(groupServer.EffectiveName) : found);
            }

            if (groupInfo.NeedsDistribution)
            {
                script.AddRange(WizardHelpers.DefaultDistribution(groupServer, groupInfo).Steps);
                summary.Add(new("Distribution", $"Will be set up on {groupServer.EffectiveName} first (default options)"));
            }
        }

        checks = checks.DistinctBy(c => (c.Severity, c.Title)).ToList();

        // The source node.
        var sourceDb = info.FindDatabase(database) ?? throw new InvalidOperationException($"Database '{database}' no longer exists.");
        var sourceState = sourceDb.HasAnyPublication
            ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublishingStateAsync(server, database))
            : PublishingState.Empty;
        if (existing is null && sourceState.HasPublication(name))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"A publication named '{name}' already exists in '{database}'", "Go back and choose another name."));
        }

        var connection = _settings.NodeConnection.ToCredential();
        var sourceNode = new PeerNode
        {
            Server = ScriptTarget.For(server),
            ReplicationName = info.ServerName,
            Database = database,
            NodeId = existing?.Topology.NodeId ?? 1,
            Connection = connection,
            EnableDatabaseForPublishing = !sourceDb.IsPublished,
            CreateLogReaderAgent = !sourceState.LogReaderAgentExists,
        };

        var articles = existing?.Articles ?? _tables!.SelectedArticles;
        var newNodes = new List<PeerNode>();
        foreach (var (item, index) in _nodes.Nodes.Select((n, i) => (n, i)))
        {
            var nodeInfo = nodeInfos[index];
            var db = nodeInfo.FindDatabase(item.Database);
            var enable = true;
            var createLogReader = true;
            if (fromBackup)
            {
                if (db is not null)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{item.DisplayName} already exists",
                        "The backup is restored as a new database. Choose another database name for this node, or remove the existing database first."));
                }
            }
            else if (db is null)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{item.DisplayName} doesn't exist",
                    "With \"The databases already have the same data\" every node must already have the database. Copy it there first, or let the app copy it with a backup."));
            }
            else
            {
                var tables = await WizardHelpers.OffUiThread(() => _context.Inspector.GetTablesAsync(item.Server, item.Database));
                var missing = articles.Where(a => !tables.Any(t => a.IsSameTable(t.Schema, t.Name))).Select(a => a.QualifiedName).ToList();
                if (missing.Count > 0)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{item.DisplayName} is missing tables",
                        $"Every node needs the same tables. Missing: {WizardHelpers.DescribeNames(missing)}."));
                }

                var state = db.HasAnyPublication
                    ? await WizardHelpers.OffUiThread(() => _context.Inspector.GetPublishingStateAsync(item.Server, item.Database))
                    : PublishingState.Empty;
                if (state.HasPublication(name))
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{item.DisplayName} already has a publication named '{name}'",
                        existing is null ? "Go back and choose another name." : "Remove that publication first, or choose another database."));
                }

                enable = !db.IsPublished;
                createLogReader = !state.LogReaderAgentExists;
            }

            newNodes.Add(new PeerNode
            {
                Server = ScriptTarget.For(item.Server),
                ReplicationName = nodeInfo.ServerName,
                Database = item.Database,
                NodeId = item.NodeId,
                Connection = connection,
                EnableDatabaseForPublishing = enable,
                CreateLogReaderAgent = createLogReader,
            });
        }

        IReadOnlyList<DatabaseFile> files = [];
        if (fromBackup)
        {
            files = await WizardHelpers.OffUiThread(() => _context.Inspector.GetDatabaseFilesAsync(server, database));
            if (files.Any(f => f.Kind == DatabaseFileKind.Other))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The source database can't be copied with a backup by this app", PeerToPeerScriptBuilder.UnsupportedFilesMessage));
            }

            var backupFile = _nodes.BackupFile.Trim();
            var otherMachines = _nodes.Nodes.Any(n => n.Server.Id != server.Id);
            if (otherMachines && !backupFile.StartsWith(@"\\", StringComparison.Ordinal) && !string.Equals(info.HostPlatform, "Linux", StringComparison.OrdinalIgnoreCase))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "The other servers must be able to read the backup file",
                    @"A local path such as C:\Backups only works when every node runs on the same machine. Use a network share, for example \\fileserver\replication\Sales.bak."));
            }

            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Accounts need access to the backup file",
                $"The SQL Server service account of {server.EffectiveName} writes the file, and the service accounts of the new nodes read it."));
        }
        else
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "Nobody may change these tables until setup has finished",
                "The nodes must start with exactly the same data. Stop applications from writing to these tables on every node while the nodes are connected."));
        }

        if (existing is { Peers.Count: > 0 } && fromBackup)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"Pause changes on the other nodes until the new {(newNodes.Count == 1 ? "node is" : "nodes are")} added",
                $"The new nodes are copied from {server.EffectiveName}.{database}. Changes made meanwhile on {string.Join(", ", existing.Peers.Select(p => p.DisplayName))} might not reach them."));
        }

        var identityTables = existing is null
            ? _tables!.SelectedTables.Where(t => t.HasIdentity).Select(t => t.QualifiedName).ToList()
            : [];
        if (identityTables.Count > 0)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "Identity columns need a separate range on each node",
                $"Peer-to-peer replication doesn't hand out identity values. Reseed each node to its own range (DBCC CHECKIDENT) so rows added on different nodes never get the same number ({WizardHelpers.DescribeNames(identityTables)})."));
        }

        var versions = new[] { info.MajorVersion }.Concat(nodeInfos.Select(i => i.MajorVersion)).Concat(existing?.Peers.Select(p => p.Info.MajorVersion) ?? []);
        if (versions.Distinct().Count() > 1)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "The nodes run different SQL Server versions",
                "That is supported. Upgrade the nodes one at a time and keep schema changes to features every version has."));
        }

        var policy = existing?.ConflictPolicy ?? _settings.ConflictPolicy;
        var request = new PeerToPeerRequest
        {
            PublicationName = name,
            Description = string.IsNullOrWhiteSpace(_settings.PublicationDescription) ? null : _settings.PublicationDescription.Trim(),
            Articles = articles,
            Source = sourceNode,
            CreateSourcePublication = existing is null,
            NewNodes = newNodes,
            ExistingNodes = existing?.Peers.Select(p => new PeerNode
            {
                Server = ScriptTarget.For(p.Server),
                ReplicationName = p.Info.ServerName,
                Database = p.Database,
                NodeId = p.NodeId,
                Connection = connection,
            }).ToList() ?? [],
            Initialization = _nodes.Initialization,
            BackupFile = fromBackup ? _nodes.BackupFile.Trim() : null,
            SourceFiles = files,
            ConflictPolicy = policy,
            AgentSecurity = _settings.AgentAccount.ToSecurity(),
        };

        if (!checks.Any(c => c.IsBlocking))
        {
            script.AddRange(PeerToPeerScriptBuilder.BuildSteps(request));
        }

        var nodeLines = new List<string> { $"{sourceNode.NodeId} · {server.EffectiveName}.{database}{(existing is null ? " (source)" : " (copied from)")}" };
        nodeLines.AddRange(existing?.Peers.Select(p => $"{p.NodeId} · {p.DisplayName}") ?? []);
        nodeLines.AddRange(_nodes.Nodes.Select(n => $"{n.NodeId} · {n.DisplayName}{(existing is null ? string.Empty : " (new)")}"));
        summary.InsertRange(0,
        [
            new("Topology", name),
            new("Nodes", string.Join("\n", nodeLines)),
            new("Tables", WizardHelpers.DescribeTables(articles)),
            new("First copy", fromBackup ? $"Back up {database} to {_nodes.BackupFile.Trim()} and restore it on every new node" : "The nodes already have the same data"),
            new("Conflicts", policy.Describe()),
            new("Agents run as", _settings.AgentAccount.ToSecurity().Mode == AgentAccountMode.WindowsAccount ? _settings.AgentAccount.Login! : "SQL Server Agent service account"),
        ]);
        return new ReviewContent(summary, script, checks);
    }
}

/// <summary>A node the user added in the Nodes step.</summary>
public sealed partial class PeerNodeItem(ServerRegistration server, ServerInfo info, string database) : ObservableObject
{
    public ServerRegistration Server { get; } = server;
    public ServerInfo Info { get; } = info;
    public string Database { get; } = database;

    [ObservableProperty]
    private int _nodeId;

    public string DisplayName => $"{Server.EffectiveName}.{Database}";
    public string Detail => $"{WizardHelpers.Describe(Info)} · node ID {NodeId}";

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => DisplayName;

    partial void OnNodeIdChanged(int value) => OnPropertyChanged(nameof(Detail));
}

/// <summary>Choose the new nodes and how they get their first copy of the data.</summary>
public sealed partial class PeerNodesStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly PeerSource _source;
    private readonly Func<Task<ExistingTopology>>? _loadExisting;
    private string? _suggestedBackupFile;

    /// <param name="loadExisting">When adding nodes to an existing topology: reads it.</param>
    public PeerNodesStep(WizardContext context, PeerSource source, Func<Task<ExistingTopology>>? loadExisting)
    {
        _context = context;
        _source = source;
        _loadExisting = loadExisting;
        Nodes.CollectionChanged += (_, _) =>
        {
            Renumber();
            OnPropertyChanged(nameof(HasNodes));
            Validate();
        };
    }

    public override string Title => "Nodes";
    public override string Description => Existing is null
        ? "Which other servers take part, and how do they get the data first?"
        : "Which servers join the topology, and how do they get the data first?";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<PeerNodeItem> Nodes { get; } = [];
    public bool HasNodes => Nodes.Count > 0;

    /// <summary>The topology being extended, once read; null when creating a new one.</summary>
    public ExistingTopology? Existing { get; private set; }

    /// <summary>The nodes that are already in the topology (or the source of a new one), one per line.</summary>
    public string SourceText
    {
        get
        {
            if (_source.Server is null || _source.Database is null)
            {
                return string.Empty;
            }

            if (Existing is null)
            {
                return $"{_source.Server.EffectiveName}.{_source.Database} · node ID 1 (source)";
            }

            var lines = new List<string> { $"{_source.Server.EffectiveName}.{_source.Database} · node ID {Existing.Topology.NodeId} (new nodes are copied from here)" };
            lines.AddRange(Existing.Peers.Select(p => $"{p.DisplayName} · node ID {p.NodeId}"));
            return string.Join("\n", lines);
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddNodeCommand))]
    private ServerRegistration? _newServer;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddNodeCommand))]
    private string _newDatabase = string.Empty;

    [ObservableProperty]
    private string? _addError;

    public IReadOnlyList<Choice<PeerInitialization>> InitializationOptions { get; } =
    [
        new(PeerInitialization.BackupAndRestore, "Copy the database with a backup (recommended)",
            "The app backs up the source database and restores it on every new node. Changes made during setup are not lost."),
        new(PeerInitialization.AlreadyInSync, "The databases already have the same data",
            "Use when you copied the database yourself. Nobody may change the tables on any node until setup has finished."),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBackupFile))]
    private PeerInitialization _initialization = PeerInitialization.BackupAndRestore;

    [ObservableProperty]
    private string _backupFile = string.Empty;

    public bool ShowBackupFile => Initialization == PeerInitialization.BackupAndRestore;

    public override async Task OnEnterAsync()
    {
        if (_loadExisting is not null && Existing is null)
        {
            var loaded = await LoadAsync("Reading the topology…", async () => Existing = await _loadExisting());
            if (!loaded)
            {
                return;
            }

            Renumber();
            OnPropertyChanged(nameof(Description));
        }

        OnPropertyChanged(nameof(SourceText));
        if (string.IsNullOrWhiteSpace(NewDatabase) && _source.Database is not null)
        {
            NewDatabase = _source.Database;
        }

        if (_source.Server is { } server && _source.Database is { } db &&
            (string.IsNullOrWhiteSpace(BackupFile) || BackupFile == _suggestedBackupFile))
        {
            var folder = await WizardHelpers.OffUiThread(async () =>
            {
                try
                {
                    return await _context.Inspector.GetDefaultBackupFolderAsync(server);
                }
                catch (Exception)
                {
                    return null;
                }
            });
            var linux = string.Equals(_source.Info?.HostPlatform, "Linux", StringComparison.OrdinalIgnoreCase);
            var separator = linux ? "/" : "\\";
            folder = string.IsNullOrWhiteSpace(folder) ? (linux ? "/var/opt/mssql/data" : @"C:\Backups") : folder.TrimEnd('/', '\\');
            _suggestedBackupFile = $"{folder}{separator}{PeerToPeerScriptBuilder.SafeFileName(db)}_peer.bak";
            BackupFile = _suggestedBackupFile;
        }

        Validate();
    }

    /// <summary>New nodes get IDs above every ID the topology has used.</summary>
    private void Renumber()
    {
        var first = Existing is null ? 2 : Math.Max(Existing.Topology.HighestNodeIdUsed, Existing.Peers.Select(p => p.NodeId).DefaultIfEmpty(0).Max()) + 1;
        for (var i = 0; i < Nodes.Count; i++)
        {
            Nodes[i].NodeId = first + i;
        }
    }

    private bool CanAddNode() => NewServer is not null && !string.IsNullOrWhiteSpace(NewDatabase);

    [RelayCommand(CanExecute = nameof(CanAddNode))]
    private async Task AddNodeAsync()
    {
        AddError = null;
        var server = NewServer!;
        var database = NewDatabase.Trim();
        if (NameRules.ValidateDatabaseName(database) is { } nameError)
        {
            AddError = nameError;
            return;
        }

        bool Same(ServerRegistration s, string db) => s.Id == server.Id && string.Equals(db, database, StringComparison.OrdinalIgnoreCase);
        if (_source.Server is { } sourceServer && _source.Database is { } sourceDb && Same(sourceServer, sourceDb))
        {
            AddError = $"That is the source database. On the same server, choose another database name, such as {database}_Copy.";
            return;
        }

        if (Existing?.Peers.Any(p => Same(p.Server, p.Database)) == true)
        {
            AddError = "That node is already in the topology.";
            return;
        }

        if (Nodes.Any(n => Same(n.Server, n.Database)))
        {
            AddError = "That node is already in the list.";
            return;
        }

        await LoadAsync($"Connecting to {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            var publish = ReplicationCapabilities.CanPublish(info, ReplicationType.PeerToPeer);
            if (!publish.IsSupported)
            {
                AddError = $"{server.EffectiveName}: {publish.Reason}";
                return;
            }

            Nodes.Add(new PeerNodeItem(server, info, database));
        });
    }

    [RelayCommand]
    private void RemoveNode(PeerNodeItem? node)
    {
        if (node is not null)
        {
            Nodes.Remove(node);
        }
    }

    partial void OnInitializationChanged(PeerInitialization value) => Validate();

    partial void OnBackupFileChanged(string value) => Validate();

    protected override string? GetProblem()
    {
        if (_loadExisting is not null && Existing is null)
        {
            return Error is null ? "Reading the topology…" : "The topology couldn't be read.";
        }

        if (Nodes.Count == 0)
        {
            return Existing is null ? "Add at least one other node." : "Add at least one node.";
        }

        if (Initialization == PeerInitialization.BackupAndRestore && string.IsNullOrWhiteSpace(BackupFile))
        {
            return "Enter where to write the backup.";
        }

        return null;
    }
}

/// <summary>Name the topology and choose how conflicts are handled and how agents sign in.</summary>
public sealed partial class PeerSettingsStep : WizardStep
{
    private readonly PeerSource _source;
    private readonly PeerNodesStep _nodes;
    private string? _suggestedName;
    private bool _firstVisit = true;

    public PeerSettingsStep(PeerSource source, PeerNodesStep nodes)
    {
        _source = source;
        _nodes = nodes;
        AgentAccount = new AgentAccountEditor(Validate);
        NodeConnection = new ConnectionCredentialEditor("Connecting to the other nodes",
            "Use when the agent's Windows account can't sign in to the other servers. The login must exist on every node.", Validate);
    }

    public override string Title => "Settings";
    public override string Description => IsExtending
        ? "The new nodes use the topology's name and conflict rule. Choose how their agents sign in."
        : "Name the topology and decide what happens when two nodes change the same row.";

    /// <summary>True when adding nodes: the name and conflict rule are those of the topology.</summary>
    public bool IsExtending => _nodes.Existing is not null;

    [ObservableProperty]
    private string _publicationName = string.Empty;

    [ObservableProperty]
    private string? _publicationDescription;

    [ObservableProperty]
    private IReadOnlyList<Choice<PeerConflictPolicy>> _conflictOptions = [];

    [ObservableProperty]
    private PeerConflictPolicy _conflictPolicy = PeerConflictPolicy.HighestNodeWins;

    /// <summary>Why last-writer-wins isn't offered, when it isn't.</summary>
    [ObservableProperty]
    private string? _lastWriterNote;

    public AgentAccountEditor AgentAccount { get; }
    public ConnectionCredentialEditor NodeConnection { get; }

    public override Task OnEnterAsync()
    {
        AgentAccount.RemoteDistributor = WizardHelpers.RemoteDistributorOf(_source.Info);
        OnPropertyChanged(nameof(IsExtending));
        OnPropertyChanged(nameof(Description));
        if (_nodes.Existing is { } existing)
        {
            PublicationName = existing.Publication;
            ConflictOptions = [new(existing.ConflictPolicy, existing.ConflictPolicy.Describe(), "This is the topology's rule; every node uses the same one.")];
            ConflictPolicy = existing.ConflictPolicy;
            LastWriterNote = existing.ConflictPolicy == PeerConflictPolicy.LastWriterWins &&
                             !_nodes.Nodes.All(n => PeerToPeerScriptBuilder.SupportsLastWriterWins(n.Info.ProductVersion))
                ? "This topology lets the most recent change win, which needs SQL Server 2019 CU13 or later. Some new nodes run an older version."
                : null;
            Validate();
            return Task.CompletedTask;
        }

        var db = _source.Database ?? "Data";
        if (string.IsNullOrWhiteSpace(PublicationName) || PublicationName == _suggestedName)
        {
            _suggestedName = NameRules.SuggestPublicationName(db, "{Database}_Peers");
            PublicationName = _suggestedName;
        }

        var versions = new[] { _source.Info?.ProductVersion ?? string.Empty }.Concat(_nodes.Nodes.Select(n => n.Info.ProductVersion));
        var lastWriter = versions.All(PeerToPeerScriptBuilder.SupportsLastWriterWins);
        var options = new List<Choice<PeerConflictPolicy>>();
        if (lastWriter)
        {
            options.Add(new(PeerConflictPolicy.LastWriterWins, "The most recent change wins (recommended)",
                "Every node keeps the version that was changed last. Conflicts are logged so you can review them."));
        }

        options.Add(new(PeerConflictPolicy.HighestNodeWins, "The node with the highest ID wins",
            "Every node keeps the version from the node with the highest node ID. Conflicts are logged so you can review them."));
        options.Add(new(PeerConflictPolicy.StopAndAlert, "Stop syncing and let me decide",
            "Changes stop flowing until someone fixes the row by hand. Safest for data that must never be overwritten silently."));
        ConflictOptions = options;
        LastWriterNote = lastWriter ? null : "\"The most recent change wins\" needs SQL Server 2019 CU13 or later on every node.";
        if (!options.Any(o => o.Value == ConflictPolicy) || (lastWriter && _firstVisit))
        {
            ConflictPolicy = options[0].Value;
        }

        _firstVisit = false;
        Validate();
        return Task.CompletedTask;
    }

    partial void OnPublicationNameChanged(string value) => Validate();

    protected override string? GetProblem() =>
        (IsExtending ? null : NameRules.ValidatePublicationName(PublicationName))
        ?? (IsExtending && LastWriterNote is not null ? LastWriterNote : null)
        ?? AgentAccount.Problem
        ?? NodeConnection.Problem;
}
