using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Makes a server its own distributor.</summary>
public sealed class DistributionWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly DistributionServerStep _server;
    private readonly DistributionOptionsStep _options;
    private readonly ReviewStep _review;

    public DistributionWizard(WizardContext context, ServerRegistration? server)
        : base("Set up distribution", "Prepare a server to publish data. The distributor stores changes until subscribers receive them.")
    {
        _context = context;
        _server = new DistributionServerStep(context, server);
        _options = new DistributionOptionsStep(_server);
        _review = new ReviewStep("Set up distribution", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Distribution is ready",
            "This server can now publish data. Next, create a publication to choose what to replicate.");
        Initialize(_server, _options, _review, execution);
    }

    public override string? FollowUpText => "Create a publication";

    protected override Task OnFollowUpAsync() => _context.Launcher.NewPublicationAsync(_server.SelectedServer);

    private async Task<ReviewContent> BuildAsync()
    {
        var server = _server.SelectedServer!;
        var info = await _context.Catalog.InspectAsync(server);
        var script = DistributionScriptBuilder.Build(new DistributionSetupRequest
        {
            Server = ScriptTarget.For(server),
            ReplicationName = info.ServerName,
            DistributionDatabase = _options.DistributionDatabase.Trim(),
            SnapshotFolder = _options.SnapshotFolder.Trim(),
            MaxRetentionHours = _options.MaxRetentionHours,
            HistoryRetentionHours = _options.HistoryRetentionHours,
            CreateMasterKey = _options.CreateMasterKey,
        });

        return new ReviewContent(
        [
            new("Server", $"{server.EffectiveName} ({info.ServerName})"),
            new("Distribution database", _options.DistributionDatabase),
            new("Snapshot folder", _options.SnapshotFolder),
            new("Keep changes for", $"up to {_options.MaxRetentionHours} hours"),
            new("Keep agent history for", $"{_options.HistoryRetentionHours} hours"),
            new("Protect stored passwords", _options.CreateMasterKey ? "Yes, with a database master key" : "No"),
        ], script, DistributionServerStep.Check(info, server));
    }
}

public sealed partial class DistributionServerStep : WizardStep
{
    private readonly WizardContext _context;

    public DistributionServerStep(WizardContext context, ServerRegistration? preselected)
    {
        _context = context;
        _selectedServer = preselected;
    }

    public override string Title => "Server";
    public override string Description => "Choose the server that will publish data. It will also act as its own distributor, which is the simplest setup.";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private ServerInfo? _info;

    public override async Task OnEnterAsync()
    {
        if (SelectedServer is not null && Info is null)
        {
            await LoadInfoAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadInfoAsync();

    private async Task LoadInfoAsync()
    {
        Info = null;
        Checks.Clear();
        var server = SelectedServer;
        if (server is null)
        {
            return;
        }

        await LoadAsync($"Checking {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            if (SelectedServer != server)
            {
                return;
            }

            Info = info;
            foreach (var check in Check(info, server))
            {
                Checks.Add(check);
            }
        });
    }

    internal static IReadOnlyList<PrerequisiteCheck> Check(ServerInfo info, ServerRegistration server)
    {
        var checks = new List<PrerequisiteCheck>
        {
            new(CheckSeverity.Passed, $"Connected: {WizardHelpers.Describe(info)}"),
        };

        var capability = ReplicationCapabilities.CanDistribute(info);
        checks.Add(capability.IsSupported
            ? new PrerequisiteCheck(CheckSeverity.Passed, "This edition can be a distributor")
            : new PrerequisiteCheck(CheckSeverity.Blocker, "This server can't be a distributor", capability.Reason));

        if (info.Distributor.IsInstalled)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Distribution is already set up",
                info.IsOwnDistributor
                    ? "This server is already its own distributor. You can create publications on it right away."
                    : $"This server already uses the distributor on {info.Distributor.DistributorServer}."));
        }

        checks.Add(info.IsSysAdmin
            ? new PrerequisiteCheck(CheckSeverity.Passed, "You are a sysadmin on this server")
            : new PrerequisiteCheck(CheckSeverity.Blocker, "Setting up distribution needs the sysadmin role", "Connect with a login that is a member of the sysadmin server role."));

        checks.AddRange(PrerequisiteChecker.CheckPublisher(info, ScriptTarget.For(server), null, ReplicationType.Transactional, server.Address)
            .Where(c => c.Title.Contains("Agent", StringComparison.Ordinal) || c.Title.Contains("renamed", StringComparison.Ordinal) ||
                        c.Title.Contains("feature", StringComparison.Ordinal) || c.Title.StartsWith("Replication will call", StringComparison.Ordinal)));
        return checks;
    }

    protected override string? GetProblem()
    {
        if (SelectedServer is null)
        {
            return "Choose a server.";
        }

        if (Error is not null)
        {
            return "This server couldn't be reached.";
        }

        return Info is null ? "Checking the server…" : Checks.Any(c => c.IsBlocking) ? "This server isn't ready; see the items marked in red." : null;
    }
}

public sealed partial class DistributionOptionsStep(DistributionServerStep server) : WizardStep
{
    private ServerInfo? _suggestedFor;

    public override string Title => "Options";
    public override string Description => "The defaults work for most setups.";

    [ObservableProperty]
    private string _distributionDatabase = "distribution";

    [ObservableProperty]
    private string _snapshotFolder = string.Empty;

    [ObservableProperty]
    private int _maxRetentionHours = 72;

    [ObservableProperty]
    private int _historyRetentionHours = 48;

    [ObservableProperty]
    private bool _createMasterKey = true;

    public override Task OnEnterAsync()
    {
        if (server.Info is { } info && !ReferenceEquals(info, _suggestedFor))
        {
            _suggestedFor = info;
            SnapshotFolder = DistributionScriptBuilder.SuggestSnapshotFolder(info.DefaultDataPath);
        }

        return Task.CompletedTask;
    }

    protected override string? GetProblem() =>
        NameRules.ValidateDatabaseName(DistributionDatabase) ??
        (string.IsNullOrWhiteSpace(SnapshotFolder) ? "Enter a snapshot folder." : null) ??
        (MaxRetentionHours is < 1 or > 2000 ? "Keep changes for 1 to 2000 hours." : null) ??
        (HistoryRetentionHours is < 1 or > 2000 ? "Keep agent history for 1 to 2000 hours." : null);
}
