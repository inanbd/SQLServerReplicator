using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Where a publisher's distributor is.</summary>
public enum DistributorLocation
{
    /// <summary>The server is its own distributor.</summary>
    ThisServer,

    /// <summary>The server publishes through a distributor on another server.</summary>
    OtherServer,
}

/// <summary>Prepares a server to publish: makes it its own distributor, or connects it to a distributor on another server.</summary>
public sealed class DistributionWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly DistributionServerStep _server;
    private readonly DistributionOptionsStep _options;
    private readonly ReviewStep _review;

    /// <summary>The distributor's snapshot folder, checked once the script has run (see <see cref="SnapshotFolderService"/>).</summary>
    private FinalAction? _snapshotCheck;

    public DistributionWizard(WizardContext context, ServerRegistration? server)
        : base("Set up distribution", "Prepare a server to publish data. The distributor stores changes until subscribers receive them.")
    {
        _context = context;
        _server = new DistributionServerStep(context, server);
        _options = new DistributionOptionsStep(context, _server);
        _review = new ReviewStep("Set up distribution", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Distribution is ready",
            "This server can now publish data. Next, create a publication to choose what to replicate.",
            () => _snapshotCheck);
        Initialize(_server, _options, _review, execution);
    }

    public override string? FollowUpText => "Create a publication";

    protected override Task OnFollowUpAsync() => _context.Launcher.NewPublicationAsync(_server.SelectedServer);

    private Task<ReviewContent> BuildAsync() => _server.IsRemote ? BuildRemoteAsync() : BuildLocalAsync();

    private async Task<ReviewContent> BuildLocalAsync()
    {
        var server = _server.SelectedServer!;
        var info = await _context.Catalog.InspectAsync(server);
        var request = _options.ToSetupRequest(server, info);
        var script = DistributionScriptBuilder.Build(request);
        _snapshotCheck = _context.SnapshotFolders.Action(server, info, request.SnapshotFolder);

        return new ReviewContent(
        [
            new("Server", $"{server.EffectiveName} ({info.ServerName})"),
            new("Distributor", "This server"),
            .. _options.DescribeNewDistributor(),
        ], script, DistributionServerStep.Check(info, server, remote: false));
    }

    private async Task<ReviewContent> BuildRemoteAsync()
    {
        var publisher = _server.SelectedServer!;
        var distributor = _server.Distributor!;
        var publisherInfo = await _context.Catalog.InspectAsync(publisher);
        var distributorInfo = await _context.Catalog.InspectAsync(distributor);
        var details = distributorInfo.IsOwnDistributor
            ? await Task.Run(() => _context.Inspector.GetDistributorDetailsAsync(distributor))
            : null;
        var checks = new List<PrerequisiteCheck>(DistributionServerStep.Check(publisherInfo, publisher, remote: true));
        checks.AddRange(DistributionServerStep.CheckDistributor(distributorInfo, details, publisherInfo)
            .Select(c => c with { Title = $"{distributor.EffectiveName}: {c.Title}" }));

        // A new distributor gets the password; an existing one keeps it unless no other publisher depends on it.
        var password = _options.AdministratorPassword ?? string.Empty;
        var setPassword = details is null;
        var passwordText = "Set on the new distributor";
        if (details is not null)
        {
            var matches = await Task.Run(() => _context.Inspector.CheckDistributorPasswordAsync(distributor, password));
            var others = details.RemotePublishers
                .Where(p => !string.Equals(p.Name, publisherInfo.ServerName, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Name)
                .ToList();
            if (matches == true)
            {
                passwordText = "Matches the distributor's current password";
            }
            else if (others.Count > 0)
            {
                passwordText = "Doesn't match";
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The administrative password doesn't match",
                    $"{string.Join(", ", others)} already {(others.Count == 1 ? "uses" : "use")} this distributor with its current administrative password. " +
                    "Go back and enter that password. Changing it would disconnect those publishers."));
            }
            else
            {
                setPassword = true;
                passwordText = "Changed to the one you entered";
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "The distributor's administrative password will be changed",
                    $"No other publisher uses {distributor.EffectiveName} yet, so the password you entered becomes its administrative password. Keep it: you'll need it to connect more publishers."));
            }
        }

        bool? trust = _options.SupportsCertificateOption ? _options.TrustDistributorCertificate : null;
        if (trust == true)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "The distributor's certificate will be trusted without validation",
                $"{publisher.EffectiveName} encrypts its connection to the distributor. Skipping the certificate check is needed for the self-signed certificate of a default installation. " +
                "To have it checked, install a certificate from a trusted authority on the distributor and clear this option."));
        }

        var newSetup = details is null ? _options.ToSetupRequest(distributor, distributorInfo) : null;
        var distributionDb = newSetup?.DistributionDatabase ?? _options.SelectedDistributionDatabase ?? string.Empty;
        var snapshotFolder = newSetup?.SnapshotFolder ?? _options.SnapshotFolder.Trim();

        var summary = new List<SummaryItem>
        {
            new("Publisher", $"{publisher.EffectiveName} ({publisherInfo.ServerName})"),
            new("Distributor", $"{distributor.EffectiveName} ({distributorInfo.ServerName}){(details is null ? ", set up as a distributor now" : string.Empty)}"),
        };
        if (newSetup is not null)
        {
            summary.AddRange(_options.DescribeNewDistributor());
        }
        else
        {
            summary.Add(new("Distribution database", distributionDb));
            summary.Add(new("Snapshot folder", snapshotFolder));
        }

        summary.Add(new("Administrative password", passwordText));
        if (trust is { } trusted)
        {
            summary.Add(new("Distributor's certificate", trusted ? "Trusted without validation" : "Validated"));
        }

        // Snapshots are written by the Snapshot Agent at the distributor, into this folder.
        _snapshotCheck = string.IsNullOrWhiteSpace(snapshotFolder) ? null : _context.SnapshotFolders.Action(distributor, distributorInfo, snapshotFolder);

        var title = $"Connect {publisher.EffectiveName} to the distributor on {distributor.EffectiveName}";
        var script = checks.Any(c => c.IsBlocking)
            ? new ReplicationScript(title)
            : RemoteDistributorScriptBuilder.Build(new RemoteDistributorRequest
            {
                Publisher = ScriptTarget.For(publisher),
                PublisherReplicationName = publisherInfo.ServerName,
                Distributor = ScriptTarget.For(distributor),
                DistributorReplicationName = distributorInfo.ServerName,
                DistributorSetup = newSetup,
                DistributionDatabase = distributionDb,
                SnapshotFolder = snapshotFolder,
                AdministratorPassword = password,
                SetAdministratorPassword = setPassword,
                RegisterPublisher = details?.FindPublisher(publisherInfo.ServerName) is null,
                TrustDistributorCertificate = trust,
            });
        return new ReviewContent(summary, script, checks);
    }
}

public sealed partial class DistributionServerStep : WizardStep
{
    private readonly WizardContext _context;

    public DistributionServerStep(WizardContext context, ServerRegistration? preselected)
    {
        _context = context;
        _selectedServer = preselected;
        RefreshOtherServers();
    }

    public override string Title => "Server";
    public override string Description => "Choose the server that will publish data, and where its distributor is.";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    public IReadOnlyList<Choice<DistributorLocation>> LocationOptions { get; } =
    [
        new(DistributorLocation.ThisServer, "This server is its own distributor",
            "The simplest setup. The replication agents run on this server, next to the data."),
        new(DistributorLocation.OtherServer, "Use a distributor on another server",
            "Recommended for busy publishers: the agents run on the distributor instead, and several publishers can share one distributor."),
    ];

    /// <summary>The registered servers that can be the distributor: every server except the publisher.</summary>
    public ObservableCollection<ServerRegistration> OtherServers { get; } = [];
    public ObservableCollection<PrerequisiteCheck> DistributorChecks { get; } = [];

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private ServerInfo? _info;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemote))]
    private DistributorLocation _location = DistributorLocation.ThisServer;

    [ObservableProperty]
    private ServerRegistration? _distributor;

    [ObservableProperty]
    private ServerInfo? _distributorInfo;

    [ObservableProperty]
    private DistributorDetails? _distributorDetails;

    [ObservableProperty]
    private bool _isCheckingDistributor;

    public bool IsRemote => Location == DistributorLocation.OtherServer;

    public override async Task OnEnterAsync()
    {
        RefreshOtherServers();
        if (SelectedServer is not null && Info is null)
        {
            await LoadInfoAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value)
    {
        RefreshOtherServers();
        await LoadInfoAsync();
    }

    partial void OnLocationChanged(DistributorLocation value) => RefreshPublisherChecks();

    async partial void OnDistributorChanged(ServerRegistration? value) => await LoadDistributorAsync();

    private void RefreshOtherServers()
    {
        var keep = Distributor;
        OtherServers.Clear();
        foreach (var server in Servers.Where(s => s.Id != SelectedServer?.Id))
        {
            OtherServers.Add(server);
        }

        if (keep is not null && !OtherServers.Contains(keep))
        {
            Distributor = null;
        }
    }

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
            RefreshPublisherChecks();
        });

        // The distributor checks compare its version with the publisher's.
        if (Distributor is not null)
        {
            await LoadDistributorAsync();
        }
    }

    private void RefreshPublisherChecks()
    {
        Checks.Clear();
        if (Info is not null && SelectedServer is not null)
        {
            foreach (var check in Check(Info, SelectedServer, IsRemote))
            {
                Checks.Add(check);
            }
        }

        Validate();
    }

    private async Task LoadDistributorAsync()
    {
        DistributorInfo = null;
        DistributorDetails = null;
        DistributorChecks.Clear();
        var server = Distributor;
        if (server is null)
        {
            return;
        }

        IsCheckingDistributor = true;
        try
        {
            var info = await _context.Catalog.InspectAsync(server);
            var details = info.IsOwnDistributor ? await Task.Run(() => _context.Inspector.GetDistributorDetailsAsync(server)) : null;
            if (Distributor != server)
            {
                return;
            }

            DistributorInfo = info;
            DistributorDetails = details;
            foreach (var check in CheckDistributor(info, details, Info))
            {
                DistributorChecks.Add(check);
            }
        }
        catch (Exception ex)
        {
            DistributorChecks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Couldn't connect to {server.EffectiveName}",
                SqlErrorTranslator.ToFriendlyMessage(ex)));
        }
        finally
        {
            IsCheckingDistributor = false;
        }
    }

    internal static IReadOnlyList<PrerequisiteCheck> Check(ServerInfo info, ServerRegistration server, bool remote)
    {
        var checks = new List<PrerequisiteCheck>
        {
            new(CheckSeverity.Passed, $"Connected: {WizardHelpers.Describe(info)}"),
        };

        var capability = remote
            ? ReplicationCapabilities.CanPublish(info, ReplicationType.Transactional)
            : ReplicationCapabilities.CanDistribute(info);
        checks.Add(capability.IsSupported
            ? new PrerequisiteCheck(CheckSeverity.Passed, remote ? "This edition can publish" : "This edition can be a distributor")
            : new PrerequisiteCheck(CheckSeverity.Blocker, remote ? "This server can't publish" : "This server can't be a distributor", capability.Reason));

        if (!remote && info.Distributor.IsInstalled && info.NeedsDistribution)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Distribution isn't completely set up yet",
                "This server is its own distributor, but it can't publish yet, for example because an earlier setup stopped halfway. The wizard does what's missing."));
        }
        else if (info.Distributor.IsInstalled)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Distribution is already set up",
                info.IsOwnDistributor
                    ? "This server is already its own distributor. You can create publications on it right away."
                    : $"This server already uses the distributor on {info.Distributor.DistributorServer}. To move it to another distributor, use \"Stop using the remote distributor\" on the Servers page first."));
        }

        checks.Add(info.IsSysAdmin
            ? new PrerequisiteCheck(CheckSeverity.Passed, "You are a sysadmin on this server")
            : new PrerequisiteCheck(CheckSeverity.Blocker, "Setting up distribution needs the sysadmin role", "Connect with a login that is a member of the sysadmin server role."));

        // With a remote distributor the agents run there, so this server's SQL Server Agent doesn't matter.
        checks.AddRange(PrerequisiteChecker.CheckPublisher(info, ScriptTarget.For(server), null, ReplicationType.Transactional, server.Address)
            .Where(c => (!remote && c.Title.Contains("Agent", StringComparison.Ordinal)) || c.Title.Contains("renamed", StringComparison.Ordinal) ||
                        c.Title.Contains("feature", StringComparison.Ordinal) || c.Title.StartsWith("Replication will call", StringComparison.Ordinal)));
        return checks;
    }

    /// <summary>Checks a server that is to be the remote distributor of <paramref name="publisher"/>.</summary>
    internal static IReadOnlyList<PrerequisiteCheck> CheckDistributor(ServerInfo info, DistributorDetails? details, ServerInfo? publisher)
    {
        var checks = new List<PrerequisiteCheck>
        {
            new(CheckSeverity.Passed, $"Connected: {WizardHelpers.Describe(info)}"),
        };

        var capability = ReplicationCapabilities.CanDistribute(info);
        if (!capability.IsSupported)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "This server can't be a distributor", capability.Reason));
        }

        if (!info.IsSysAdmin)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Connecting a publisher needs the sysadmin role on the distributor",
                "Connect to it with a login that is a member of the sysadmin server role."));
        }

        if (publisher is not null)
        {
            if (string.Equals(info.ServerName, publisher.ServerName, StringComparison.OrdinalIgnoreCase))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "This is the publisher itself",
                    "Choose \"This server is its own distributor\" instead, or another server."));
            }
            else if (!RemoteDistributorScriptBuilder.IsVersionCompatible(info.MajorVersion, publisher.MajorVersion))
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The distributor runs an older version than the publisher",
                    $"A distributor must run the same or a later version of SQL Server than its publishers. The publisher runs {publisher.VersionName}, this server {info.VersionName}."));
            }
        }

        if (info.UsesRemoteDistributor)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"This server uses the distributor on {info.Distributor.DistributorServer}",
                "A server that publishes through another distributor can't be a distributor itself. Choose that distributor instead."));
        }
        else if (details is null)
        {
            if (capability.IsSupported)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "This server will be set up as a distributor first",
                    "It isn't a distributor yet. Its settings are on the next page."));
            }
        }
        else
        {
            var others = details.RemotePublishers.Count(p =>
                publisher is null || !string.Equals(p.Name, publisher.ServerName, StringComparison.OrdinalIgnoreCase));
            checks.Add(new PrerequisiteCheck(CheckSeverity.Passed, "This server is a distributor",
                others == 0 ? "No other server publishes through it yet." : $"{others} other {(others == 1 ? "server publishes" : "servers publish")} through it."));
            if (publisher is not null && details.FindPublisher(publisher.ServerName) is not null)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Info, $"{publisher.ServerName} is already in its list of publishers",
                    "That entry and its snapshot folder are kept."));
            }
        }

        if (info.AgentState == AgentServiceState.Stopped)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "SQL Server Agent is stopped on this server",
                "The replication agents run on the distributor. Start SQL Server Agent there before you create publications."));
        }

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

        if (Info is null)
        {
            return "Checking the server…";
        }

        if (Checks.Any(c => c.IsBlocking))
        {
            return "This server isn't ready; see the items marked in red.";
        }

        if (!IsRemote)
        {
            return null;
        }

        return Distributor is null ? "Choose the distributor." :
            IsCheckingDistributor ? "Checking the distributor…" :
            DistributorChecks.Any(c => c.IsBlocking) ? "The distributor isn't ready; see the items marked in red." :
            null;
    }
}

public sealed partial class DistributionOptionsStep(WizardContext context, DistributionServerStep server) : WizardStep
{
    private ServerInfo? _suggestedFor;
    private DistributorDetails? _detailsFor;
    private ServerRegistration? _checkedPublisher;

    public override string Title => "Options";
    public override string Description => IsRemote ? "Where the publisher's changes and snapshots go, and how it signs in to the distributor." : "The defaults work for most setups.";

    public bool IsRemote => server.IsRemote;

    /// <summary>A distributor is being set up: this server, or a remote server that isn't a distributor yet.</summary>
    public bool ShowNewDistributorOptions => !IsRemote || server.DistributorDetails is null;

    /// <summary>The remote server is a distributor already: choose its distribution database and the snapshot folder.</summary>
    public bool ShowExistingDistributorOptions => IsRemote && server.DistributorDetails is not null;

    public string? NewDistributorTitle => IsRemote ? $"Settings for the new distributor on {server.Distributor?.EffectiveName}" : null;

    public IReadOnlyList<string> DistributionDatabases => server.DistributorDetails?.DistributionDatabases ?? [];

    public string PasswordHint =>
        server.DistributorDetails is null
            ? "Choose a password for the new distributor's administrative login (distributor_admin). Publishers use it to connect to the distributor. Keep it: you'll need it to connect more publishers."
            : server.DistributorDetails.RemotePublishers.Any(p => !string.Equals(p.Name, server.Info?.ServerName, StringComparison.OrdinalIgnoreCase))
                ? "Enter the distributor's administrative password: the password of its distributor_admin login, which its other publishers already use."
                : "Enter the distributor's administrative password. No other server uses this distributor yet, so if you don't know it, choose a new one: it is set on the distributor.";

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

    [ObservableProperty]
    private string? _selectedDistributionDatabase;

    [ObservableProperty]
    private string? _administratorPassword;

    /// <summary>The publisher's SQL Server can be told whether to trust the distributor's certificate (SQL Server 2025 and later).</summary>
    [ObservableProperty]
    private bool _supportsCertificateOption;

    [ObservableProperty]
    private bool _trustDistributorCertificate = true;

    public override async Task OnEnterAsync()
    {
        OnPropertyChanged(nameof(IsRemote));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(ShowNewDistributorOptions));
        OnPropertyChanged(nameof(ShowExistingDistributorOptions));
        OnPropertyChanged(nameof(NewDistributorTitle));
        OnPropertyChanged(nameof(DistributionDatabases));
        OnPropertyChanged(nameof(PasswordHint));

        // Suggestions follow the server whose distributor is set up or used.
        var target = IsRemote ? server.DistributorInfo : server.Info;
        if (ShowNewDistributorOptions && target is not null && !ReferenceEquals(target, _suggestedFor))
        {
            _suggestedFor = target;
            _detailsFor = null;
            SnapshotFolder = DistributionScriptBuilder.SuggestSnapshotFolder(target.DefaultDataPath);
            DistributionDatabase = WizardHelpers.ExistingDistributionDatabase(target) ?? DistributionSetupRequest.DefaultDatabase;
        }
        else if (ShowExistingDistributorOptions && !ReferenceEquals(server.DistributorDetails, _detailsFor))
        {
            var details = server.DistributorDetails!;
            _detailsFor = details;
            _suggestedFor = null;
            var existing = server.Info is { } publisher ? details.FindPublisher(publisher.ServerName) : null;
            SelectedDistributionDatabase = existing?.DistributionDatabase ?? details.DistributionDatabases.FirstOrDefault();
            SnapshotFolder = existing?.SnapshotFolder ?? details.DefaultSnapshotFolder ?? string.Empty;
        }

        if (IsRemote && server.SelectedServer is { } selected && selected != _checkedPublisher)
        {
            _checkedPublisher = selected;
            await LoadAsync("Checking the publisher's connection options…", async () =>
            {
                try
                {
                    SupportsCertificateOption = await Task.Run(() =>
                        context.Inspector.HasProcedureParameterAsync(selected, "sys.sp_adddistributor", "@trust_distributor_certificate"));
                }
                catch (Exception)
                {
                    // Older versions without the option, or no permission to read it: leave it out.
                    SupportsCertificateOption = false;
                }
            });
        }
    }

    internal DistributionSetupRequest ToSetupRequest(ServerRegistration distributor, ServerInfo info) => new()
    {
        Server = ScriptTarget.For(distributor),
        ReplicationName = info.ServerName,
        DistributionDatabase = DistributionDatabase.Trim(),
        SnapshotFolder = SnapshotFolder.Trim(),
        MaxRetentionHours = MaxRetentionHours,
        HistoryRetentionHours = HistoryRetentionHours,
        CreateMasterKey = CreateMasterKey,
    };

    internal IEnumerable<SummaryItem> DescribeNewDistributor() =>
    [
        new("Distribution database", DistributionDatabase.Trim()),
        new("Snapshot folder", SnapshotFolder.Trim()),
        new("Keep changes for", $"up to {MaxRetentionHours} hours"),
        new("Keep agent history for", $"{HistoryRetentionHours} hours"),
        new("Protect stored passwords", CreateMasterKey ? "Yes, with a database master key" : "No"),
    ];

    protected override string? GetProblem()
    {
        if (ShowNewDistributorOptions)
        {
            var problem = NameRules.ValidateDatabaseName(DistributionDatabase) ??
                          (string.IsNullOrWhiteSpace(SnapshotFolder) ? "Enter a snapshot folder." : null) ??
                          (MaxRetentionHours is < 1 or > 2000 ? "Keep changes for 1 to 2000 hours." : null) ??
                          (HistoryRetentionHours is < 1 or > 2000 ? "Keep agent history for 1 to 2000 hours." : null);
            if (problem is not null)
            {
                return problem;
            }
        }
        else if (ShowExistingDistributorOptions)
        {
            if (string.IsNullOrEmpty(SelectedDistributionDatabase))
            {
                return "Choose a distribution database.";
            }

            if (string.IsNullOrWhiteSpace(SnapshotFolder))
            {
                return "Enter a snapshot folder.";
            }
        }

        return IsRemote && string.IsNullOrEmpty(AdministratorPassword) ? "Enter the distributor's administrative password." : null;
    }
}
