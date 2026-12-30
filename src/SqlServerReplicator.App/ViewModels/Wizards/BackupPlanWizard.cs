using System.ComponentModel;
using System.Globalization;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Sets up a backup plan, or changes one: which databases, where the files go, and when.</summary>
public sealed class BackupPlanWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly SyncAgentService _agent;
    private readonly BackupReader _reader;
    private readonly BackupPlan? _existing;
    private readonly BackupDatabasesStep _databases;
    private readonly BackupPlaceStep _place;
    private readonly BackupScheduleStep _schedule;
    private BackupPlan? _planned;

    public BackupPlanWizard(WizardContext context, SyncAgentService agent, BackupReader reader, ServerRegistration? server, BackupPlan? existing = null)
        : base(existing is null ? "New backup plan" : $"Edit “{existing.Name}”", existing is null
            ? "Back up databases on one or many servers, on a schedule."
            : "Change what is backed up, where to, and when.")
    {
        _context = context;
        _agent = agent;
        _reader = reader;
        _existing = existing;
        _databases = new BackupDatabasesStep(context, agent, reader, server, existing);
        _place = new BackupPlaceStep(_databases, existing);
        _schedule = new BackupScheduleStep(_databases, _place, agent, existing);
        var review = new ReviewStep(existing is null ? "Create backup plan" : "Save changes", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => review.Script,
            existing is null ? "The backup plan is set up" : "The backup plan is changed",
            "The Sync Agent makes the backups, also when this app is closed. Follow them on the Backups page.",
            Handover);
        Initialize(_databases, _place, _schedule, review, execution);
    }

    public override string? FollowUpText => "Show the Backups page";

    /// <summary>Set by the launcher: opens the Backups page after the wizard closes.</summary>
    public Func<Task>? ShowBackupsPage { get; init; }

    protected override Task OnFollowUpAsync() => ShowBackupsPage?.Invoke() ?? Task.CompletedTask;

    private FinalAction Handover() => new(
        _existing is null ? "Hand the plan to the Sync Agent" : "Hand the change to the Sync Agent",
        _agent.Location,
        async cancellationToken =>
        {
            var plan = _planned ?? throw new InvalidOperationException("The plan is missing. Go back to Review and try again.");
            var servers = plan.Databases.Select(d => d.ServerId).Distinct().Select(id => _context.Catalog.Find(id)).OfType<ServerRegistration>().ToList();
            await _agent.Client.SaveBackupPlanAsync(plan, servers, _schedule.StartNow, cancellationToken);
        },
        "The servers are ready, but the Sync Agent didn't take the plan. Check the Sync Agent in Settings, then run the wizard again: the steps that already ran are safe to repeat.");

    private async Task<ReviewContent> BuildAsync()
    {
        _planned = null;
        var plan = Plan();
        var checks = new List<PrerequisiteCheck>();
        await _agent.RefreshAsync();
        if (BackupWizardHelpers.AgentBlocker(_agent) is { } blocker)
        {
            checks.Add(blocker);
        }

        if (BackupRules.Overlap(plan, _agent.Status?.Backups?.Select(p => p.Plan) ?? []) is { } overlap)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, overlap));
        }

        var servers = await Task.WhenAll(_databases.Chosen.Where(s => s.Server is not null).Select(DescribeAsync));
        var (script, setup) = BackupSetup.Build(plan, _existing, servers, _place.Secret);
        checks.AddRange(setup);

        var size = _databases.SelectedBytes;
        var summary = new List<SummaryItem>
        {
            new("Plan", plan.Name),
            new("Databases", string.Join("\n", _databases.Chosen.Select(s => $"{s.Name}: {WizardHelpers.ListNames(s.Selected.Select(d => d.Name).ToList())}")) +
                (size > 0 ? $"\n{BackupText.Size(size)} of data in total, before compression" : string.Empty)),
            new("Saved to", _place.Summary),
            new("Schedule", $"{plan.Schedule.Describe()}, on this computer's clock"),
            new("At worst you lose", $"Up to {plan.Schedule.LossText} of work, if a database is lost"),
            new("Kept for", plan.KeepDays == 1 ? "1 day" : $"{plan.KeepDays} days"),
            new("Also", string.Join("\n", new[]
            {
                plan.BackUpLog ? "The log is backed up along with the data where it's kept" : "The log isn't backed up",
                plan.Verify ? "Each backup is read back to check it" : "Backups aren't checked",
                _schedule.StartNow ? "The first backups start right away" : null,
            }.OfType<string>())),
        };

        if (plan.IsPaused)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "The plan is paused", "It stays paused. Resume it on the Backups page."));
        }

        _planned = plan;
        return new ReviewContent(summary, script, checks);
    }

    private BackupPlan Plan() => new()
    {
        Id = _existing?.Id ?? Guid.NewGuid(),
        Name = _schedule.Name.Trim(),
        Databases = _databases.Chosen
            .SelectMany(s => s.Selected.Select(d => d.Target ?? new BackupTarget { ServerId = s.ServerId, Database = d.Name }))
            .ToList(),
        Location = _place.Location,
        Schedule = _schedule.Schedule,
        BackUpLog = _schedule.BackUpLog,
        Verify = _schedule.Verify,
        KeepDays = _schedule.KeepDaysValue,
        IsPaused = _existing?.IsPaused ?? false,
        CreatedUtc = _existing?.CreatedUtc ?? DateTimeOffset.UtcNow,
    };

    private async Task<BackupSetupServer> DescribeAsync(BackupServerItem item)
    {
        var server = item.Server!;
        var info = await _context.Catalog.InspectAsync(server);
        var facts = await WizardHelpers.OffUiThread(() => _reader.GetFactsAsync(server));
        var usesWindows = server.Authentication == AuthenticationKind.Windows;
        var account = usesWindows ? ThisComputer.AgentAccountFor(info) : null;
        return new BackupSetupServer
        {
            Target = ScriptTarget.For(server),
            ServerName = facts.ServerName,
            DefaultFolder = facts.DefaultFolder,
            Compresses = facts.Compresses,
            MajorVersion = facts.MajorVersion,
            IsExpress = info.EngineEdition == EngineEdition.Express,
            IsManagedService = facts.IsManagedService,
            IsSysadmin = facts.CanCreateFolders,
            IsOnThisComputer = ThisComputer.Hosts(info),
            AgentAccount = account,
            SignInProblem = SyncWizardHelpers.SignInProblem(server) ??
                (usesWindows && account is null
                    ? $"{server.EffectiveName} runs on another computer, and this computer isn't in a domain, so that server can't accept the agent's Windows sign-in. Edit the server on the Servers page to use a SQL login."
                    : null),
            Databases = item.Selected
                .Select(d => new BackupSetupDatabase(d.Name, d.Target is null, d.Candidate?.KeepsLog ?? false, d.Candidate?.SizeBytes ?? 0,
                    d.Candidate?.LastFullByOthers is not null, d.Candidate?.HasOtherLogBackups ?? false))
                .ToList(),
        };
    }
}

internal static class BackupWizardHelpers
{
    /// <summary>Why the Sync Agent on this computer can't take a plan now.</summary>
    public static PrerequisiteCheck? AgentBlocker(SyncAgentService agent) =>
        agent.Info?.ManagedBy is { } managedBy
            ? new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent on this computer is managed from another computer",
                $"It takes its settings from {managedBy}. Backup plans need an agent that this app manages directly.")
        : !agent.IsRunning
            ? new PrerequisiteCheck(CheckSeverity.Blocker, "The Sync Agent isn't running on this computer",
                $"{agent.Headline} Install or start it on the Databases step or in Settings, then come back to this page.")
        : agent.Status is { Backups: null }
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent is version {agent.InstalledVersion}",
                $"Backups need version {BackupPlan.MinimumAgentVersion} or later. Finish the update in Settings, under Updates.")
        : null;
}

/// <summary>A database that can be ticked.</summary>
public sealed partial class BackupDatabaseItem(string name, BackupServerItem server) : ObservableObject
{
    public string Name { get; } = name;

    /// <summary>What the server says about it; null when it isn't there (any more).</summary>
    public BackupCandidate? Candidate { get; init; }

    /// <summary>Its place in the plan that's being edited; null for one that isn't in it yet.</summary>
    public BackupTarget? Target { get; init; }

    /// <summary>The other plan it's in, which rules it out for this one.</summary>
    public string? OtherPlan { get; init; }

    public bool IsAvailable => OtherPlan is null && (Target is not null || Candidate is { IsOnline: true });

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isShown = true;

    public string Detail =>
        OtherPlan is not null ? $"In the backup plan “{OtherPlan}”"
        : Candidate is not { } candidate ? server.Problem is null ? "Not found on the server" : "In this plan"
        : !candidate.IsOnline ? $"{candidate.State.Replace('_', ' ').ToLowerInvariant()} now"
        : $"{BackupText.Size(candidate.SizeBytes)} · " + (candidate.LastFull is { } last
            ? $"last full backup {AgentStatusText.Ago(last, DateTimeOffset.UtcNow)}{(candidate.LastFullByOthers == last ? ", by another tool" : string.Empty)}"
            : "no full backup yet");

    public override string ToString() => $"{Name}, {Detail}";

    partial void OnIsSelectedChanged(bool value) => server.OnSelectionChanged();
}

/// <summary>A server with its databases, read in the background so that one that doesn't answer holds nobody up.</summary>
public sealed partial class BackupServerItem : ObservableObject
{
    private readonly BackupDatabasesStep _step;
    private bool _isTicking;

    public BackupServerItem(BackupDatabasesStep step, Guid serverId, ServerRegistration? server, string name)
    {
        _step = step;
        ServerId = serverId;
        Server = server;
        Name = name;
    }

    public Guid ServerId { get; }

    /// <summary>Null for a server that isn't in the app's list any more.</summary>
    public ServerRegistration? Server { get; }
    public string Name { get; }
    public ObservableCollection<BackupDatabaseItem> Databases { get; } = [];
    public IEnumerable<BackupDatabaseItem> Selected => Databases.Where(d => d.IsSelected);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private bool _isLoading;

    /// <summary>Why the databases can't be listed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private string? _problem;

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>The search leaves something of it.</summary>
    [ObservableProperty]
    private bool _isShown = true;

    public bool CanTick => Databases.Any(d => d.IsAvailable);

    /// <summary>All ticked, none, or some.</summary>
    public bool? IsAllSelected
    {
        get
        {
            var available = Databases.Where(d => d.IsAvailable).ToList();
            var ticked = available.Count(d => d.IsSelected);
            return ticked == 0 ? false : ticked == available.Count ? true : null;
        }
        set
        {
            // From "some" a click gives "all", where the check box itself would go to "none".
            Tick(value == true || IsAllSelected is null);
        }
    }

    public string CountText =>
        IsLoading ? "Reading its databases…"
        : Problem is not null ? "Can't list its databases"
        : Databases.Count == 0 ? "No databases"
        : Selected.Count() is var n && n > 0 ? $"{n} of {Databases.Count} chosen"
        : Databases.Count == 1 ? "1 database" : $"{Databases.Count} databases";

    public override string ToString() => $"{Name}, {CountText}";

    public void Tick(bool selected)
    {
        _isTicking = true;
        foreach (var database in Databases.Where(d => d.IsAvailable && d.IsShown))
        {
            database.IsSelected = selected;
        }

        _isTicking = false;
        OnSelectionChanged();
    }

    public void OnSelectionChanged()
    {
        if (_isTicking)
        {
            return;
        }

        OnPropertyChanged(nameof(IsAllSelected));
        OnPropertyChanged(nameof(CountText));
        _step.OnSelectionChanged();
    }

    public void NotifyDatabases()
    {
        OnPropertyChanged(nameof(CanTick));
        OnSelectionChanged();
    }

    [RelayCommand]
    private Task RetryAsync() => _step.LoadServerAsync(this);
}

/// <summary>Which databases, on which servers.</summary>
public sealed partial class BackupDatabasesStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly SyncAgentService _agent;
    private readonly BackupReader _reader;
    private readonly BackupPlan? _existing;
    private readonly SemaphoreSlim _slots = new(8);
    private readonly Guid? _first;
    private bool _started;

    public BackupDatabasesStep(WizardContext context, SyncAgentService agent, BackupReader reader, ServerRegistration? server, BackupPlan? existing)
    {
        _context = context;
        _agent = agent;
        _reader = reader;
        _existing = existing;
        _first = server?.Id;
        // Weak: the agent service outlives every wizard.
        PropertyChangedEventManager.AddHandler(agent, OnAgentChanged, string.Empty);
    }

    public override string Title => "Databases";
    public override string Description => "Tick the databases to back up. They can be on different servers.";

    public SyncAgentService Agent => _agent;

    /// <summary>The agent has to be there before a plan can be handed over; better to say so now than at the end.</summary>
    public string? AgentNote => BackupWizardHelpers.AgentBlocker(_agent)?.Title;
    public string? AgentDetail => BackupWizardHelpers.AgentBlocker(_agent) is null ? null : _agent.Headline;

    public ObservableCollection<BackupServerItem> Servers { get; } = [];

    /// <summary>The servers with something ticked.</summary>
    public IReadOnlyList<BackupServerItem> Chosen => Servers.Where(s => s.Selected.Any()).ToList();
    public long SelectedBytes => Servers.SelectMany(s => s.Selected).Sum(d => d.Candidate?.SizeBytes ?? 0);

    [ObservableProperty]
    private string? _searchText;

    public string SelectionText
    {
        get
        {
            var count = Servers.Sum(s => s.Selected.Count());
            var servers = Chosen.Count;
            return count == 0 ? "Nothing chosen yet"
                : $"{(count == 1 ? "1 database" : $"{count} databases")} on {(servers == 1 ? "1 server" : $"{servers} servers")}{(SelectedBytes is var size and > 0 ? $", {BackupText.Size(size)}" : string.Empty)}";
        }
    }

    public override async Task OnEnterAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        await _agent.RefreshAsync();
        foreach (var server in _context.Catalog.Servers.OrderBy(s => s.Id != _first).ThenBy(s => s.EffectiveName, SyncList.Names))
        {
            Servers.Add(new BackupServerItem(this, server.Id, server, server.EffectiveName));
        }

        // Databases of the plan on servers that were taken off the list stay in it until someone unticks them.
        foreach (var gone in (_existing?.Databases ?? []).GroupBy(d => d.ServerId).Where(g => Servers.All(s => s.ServerId != g.Key)))
        {
            var item = new BackupServerItem(this, gone.Key, null, _agent.Status is { } status ? AgentStatusText.ServerName(status, gone.Key) : "A server that isn't in the list")
            {
                Problem = "This server isn't on the Servers page any more. The Sync Agent still backs these up with the sign-in it has.",
                IsExpanded = true,
            };
            foreach (var target in gone)
            {
                item.Databases.Add(new BackupDatabaseItem(target.Database, item) { Target = target, IsSelected = true });
            }

            Servers.Add(item);
            item.NotifyDatabases();
        }

        // Not awaited: each server fills in when it answers, and one that doesn't keeps nobody from going on.
        foreach (var server in Servers.Where(s => s.Server is not null).ToList())
        {
            _ = LoadServerAsync(server);
        }
    }

    internal async Task LoadServerAsync(BackupServerItem item)
    {
        if (item.Server is not { } server || item.IsLoading)
        {
            return;
        }

        item.IsLoading = true;
        item.Problem = null;
        await _slots.WaitAsync();
        IReadOnlyList<BackupCandidate> candidates = [];
        try
        {
            candidates = await Task.Run(async () =>
            {
                var facts = await _reader.GetFactsAsync(server);
                return facts.IsManagedService
                    ? throw new InvalidOperationException("This is a cloud service that makes its own backups, so it isn't part of backup plans.")
                    : await _reader.GetDatabasesAsync(server);
            });
        }
        catch (Exception ex)
        {
            item.Problem = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
        finally
        {
            _slots.Release();
            item.IsLoading = false;
        }

        Fill(item, candidates);
    }

    private void Fill(BackupServerItem item, IReadOnlyList<BackupCandidate> candidates)
    {
        var own = (_existing?.Databases ?? []).Where(d => d.ServerId == item.ServerId).ToList();
        var others = (_agent.Status?.Backups ?? []).Where(p => p.Plan.Id != _existing?.Id)
            .SelectMany(p => p.Plan.Databases.Where(d => d.ServerId == item.ServerId).Select(d => (d.Database, p.Plan.Name))).ToList();
        item.Databases.Clear();
        foreach (var (candidate, target) in candidates
                     .Select(c => (Candidate: c, Target: own.FirstOrDefault(d => string.Equals(d.Database, c.Database, StringComparison.OrdinalIgnoreCase))))
                     .OrderBy(c => c.Target is null)) // The plan's own come first; the rest stay in the server's order.
        {
            item.Databases.Add(new BackupDatabaseItem(candidate.Database, item)
            {
                Candidate = candidate,
                Target = target,
                OtherPlan = others.FirstOrDefault(o => string.Equals(o.Database, candidate.Database, StringComparison.OrdinalIgnoreCase)).Name,
                IsSelected = target is not null,
            });
        }

        // Of a server that can't be reached now, the plan's own databases are still known.
        foreach (var missing in own.Where(d => item.Databases.All(i => i.Target != d)))
        {
            item.Databases.Add(new BackupDatabaseItem(missing.Database, item) { Target = missing, IsSelected = true });
        }

        if (own.Count > 0 || item.ServerId == _first || Servers.Count == 1)
        {
            item.IsExpanded = true;
        }

        Search();
        item.NotifyDatabases();
    }

    internal void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        Validate();
    }

    partial void OnSearchTextChanged(string? value) => Search();

    private void Search()
    {
        var search = SearchText?.Trim() ?? string.Empty;
        foreach (var server in Servers)
        {
            var whole = search.Length == 0 || server.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
            foreach (var database in server.Databases)
            {
                database.IsShown = whole || database.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
            }

            server.IsShown = whole || server.Databases.Any(d => d.IsShown);
            if (search.Length > 0 && !whole && server.IsShown)
            {
                server.IsExpanded = true;
            }
        }
    }

    [RelayCommand]
    private Task InstallAgentAsync() => _agent.InstallAsync();

    [RelayCommand]
    private Task StartAgentAsync() => _agent.StartAsync();

    /// <summary>A step checks itself again when one of its properties changes, so this can't be part of that check.</summary>
    private void OnAgentChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(AgentNote));
        OnPropertyChanged(nameof(AgentDetail));
    }

    protected override string? GetProblem() =>
        Chosen.Count > 0 ? null
        : Servers.Any(s => s.IsLoading) ? "Reading the databases…"
        : "Choose at least one database.";
}

/// <summary>Where the files go.</summary>
public sealed partial class BackupPlaceStep : WizardStep
{
    private readonly BackupDatabasesStep _databases;
    private readonly BackupPlan? _existing;

    public BackupPlaceStep(BackupDatabasesStep databases, BackupPlan? existing)
    {
        _databases = databases;
        _existing = existing;
        if (existing is not { Location: var location })
        {
            return;
        }

        _storage = location.Storage;
        switch (location.Storage)
        {
            case BackupStorage.ServerFolder:
                _folder = location.Path;
                break;
            case BackupStorage.SharedFolder:
                _share = location.Path;
                break;
            case BackupStorage.AzureBlob:
                _container = location.Path;
                break;
            default:
                _bucket = location.Path;
                _region = location.Region;
                break;
        }
    }

    public override string Title => "Where to";
    public override string Description => "SQL Server writes the files itself, so this is a place the servers can reach, not this app.";

    public IReadOnlyList<Choice<BackupStorage>> Storages { get; } =
    [
        new(BackupStorage.ServerFolder, "A folder on each server", "Quick and simple. If the server's disk or the whole machine is lost, its backups are lost with it."),
        new(BackupStorage.SharedFolder, "A shared network folder", "One place for all servers, on another machine, such as a NAS. Backups survive the loss of a server."),
        new(BackupStorage.AzureBlob, "Azure Blob Storage", "A container in Azure. SQL Server 2016 and later."),
        new(BackupStorage.S3, "Amazon S3", "A bucket at Amazon, or storage that works like it. SQL Server 2022 and later, not the Express edition."),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerFolder), nameof(IsShare), nameof(IsAzure), nameof(IsS3))]
    private BackupStorage _storage = BackupStorage.ServerFolder;

    [ObservableProperty]
    private string? _folder;

    [ObservableProperty]
    private string? _share;

    [ObservableProperty]
    private string? _container;

    [ObservableProperty]
    private string? _token;

    [ObservableProperty]
    private string? _bucket;

    [ObservableProperty]
    private string? _region;

    [ObservableProperty]
    private string? _keyId;

    [ObservableProperty]
    private string? _secretKey;

    public bool IsServerFolder => Storage == BackupStorage.ServerFolder;
    public bool IsShare => Storage == BackupStorage.SharedFolder;
    public bool IsAzure => Storage == BackupStorage.AzureBlob;
    public bool IsS3 => Storage == BackupStorage.S3;

    /// <summary>The servers have the key when the plan being edited stays where it is.</summary>
    public string KeyHint => _existing?.Location.IsCloud == true
        ? "Leave it empty to go on with the key the servers have."
        : "Leave it empty if each server already has a credential for this address.";

    public BackupLocation Location => new()
    {
        Storage = Storage,
        Path = Clean(Storage switch
        {
            BackupStorage.ServerFolder => Folder,
            BackupStorage.SharedFolder => Share,
            BackupStorage.AzureBlob => Container?.Trim().TrimEnd('/'),
            _ => Bucket?.Trim().TrimEnd('/'),
        }),
        Region = IsS3 ? Clean(Region) : null,
    };

    /// <summary>The key to save at the servers; null when none was entered.</summary>
    public string? Secret => Storage switch
    {
        BackupStorage.AzureBlob => Clean(Token),
        BackupStorage.S3 when Clean(KeyId) is { } id && Clean(SecretKey) is { } key => $"{id}:{key}",
        _ => null,
    };

    public string Summary => IsServerFolder && Location.Path is null ? "Each server's own backup folder" : Location.Describe();

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    protected override string? GetProblem()
    {
        if (BackupPaths.Problem(Location) is { } problem)
        {
            return problem;
        }

        if (IsAzure && Clean(Token) is { } token && !token.Contains("sig=", StringComparison.OrdinalIgnoreCase))
        {
            return "That isn't a shared access signature. It's a long text with “sig=” in it; an account key doesn't work here.";
        }

        if (IsS3 && Clean(KeyId) is null != Clean(SecretKey) is null)
        {
            return "Enter both the access key ID and the secret access key.";
        }

        return IsS3 && (KeyId?.Contains(':') == true || SecretKey?.Contains(':') == true) ? "SQL Server can't use a key with a colon in it." : null;
    }
}

public sealed partial class BackupDayChoice(DayOfWeek day, bool isSelected, Action changed) : ObservableObject
{
    public DayOfWeek Day { get; } = day;
    public string DayName { get; } = CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(day);

    [ObservableProperty]
    private bool _isSelected = isSelected;

    public override string ToString() => DayName;

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>When, how long the files are kept, and the plan's name.</summary>
public sealed partial class BackupScheduleStep : WizardStep
{
    private readonly BackupDatabasesStep _databases;
    private readonly BackupPlaceStep _place;
    private readonly SyncAgentService _agent;
    private readonly BackupPlan? _existing;
    private string? _suggested;

    public BackupScheduleStep(BackupDatabasesStep databases, BackupPlaceStep place, SyncAgentService agent, BackupPlan? existing)
    {
        _databases = databases;
        _place = place;
        _agent = agent;
        _existing = existing;
        var schedule = existing?.Schedule ?? new BackupSchedule();
        Days = Enum.GetValues<DayOfWeek>().OrderBy(BackupSchedule.WeekOrder)
            .Select(d => new BackupDayChoice(d, schedule.FullDays.Contains(d), OnScheduleChanged)).ToList();
        _time = schedule.Time.ToString("HH:mm", CultureInfo.InvariantCulture);
        _hours = schedule.DifferentialHours ?? 0;
        _keepDays = (existing?.KeepDays ?? 14).ToString(CultureInfo.InvariantCulture);
        _backUpLog = existing?.BackUpLog ?? true;
        _verify = existing?.Verify ?? true;
        _startNow = existing is null;
        _name = existing?.Name ?? string.Empty;
    }

    public override string Title => "Schedule";
    public override string Description => "Full backups hold everything. Differential ones in between hold what changed since, so they are small and quick.";

    public IReadOnlyList<BackupDayChoice> Days { get; }

    /// <summary>0 stands for none.</summary>
    public IReadOnlyList<Choice<int>> HourChoices { get; } =
    [
        new(1, "Every hour", string.Empty),
        .. BackupSchedule.AllowedHours.Where(h => h is > 1 and < 24).Select(h => new Choice<int>(h, $"Every {h} hours", string.Empty)),
        new(24, "Once a day", string.Empty),
        new(0, "None, only full backups", string.Empty),
    ];

    [ObservableProperty]
    private string _time;

    [ObservableProperty]
    private int _hours;

    [ObservableProperty]
    private string _keepDays;

    [ObservableProperty]
    private bool _backUpLog;

    [ObservableProperty]
    private bool _verify;

    [ObservableProperty]
    private bool _startNow;

    [ObservableProperty]
    private string _name;

    public bool CanStartNow => _existing is not { IsPaused: true };
    public int KeepDaysValue => int.TryParse(KeepDays, NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : 0;

    public BackupSchedule Schedule => new()
    {
        FullDays = Days.Where(d => d.IsSelected).Select(d => d.Day).ToList(),
        Time = TryParseTime(out var time) ? time : default,
        DifferentialHours = Hours == 0 ? null : Hours,
    };

    /// <summary>What the choices come to, in one sentence.</summary>
    public string? ScheduleText => Schedule.Problem is null && TryParseTime(out _)
        ? $"{Schedule.Describe()}. If a database is lost, you lose up to {Schedule.LossText} of work."
        : null;

    public string KeepHint => _place.Location.IsCloud && Schedule.Problem is null && KeepDaysValue > 0
        ? $"In the cloud a rule of the storage itself deletes old files. Give it one that deletes them after {BackupRules.CloudDays(Schedule, KeepDaysValue)} days."
        : "How far back you can restore. Older files are deleted, but never ones that a newer backup still needs, and never the last ones.";

    public override Task OnEnterAsync()
    {
        // A name the person typed stays; a suggested one follows the databases.
        if (string.IsNullOrWhiteSpace(Name) || Name == _suggested)
        {
            Name = _suggested = SuggestName();
        }

        OnPropertyChanged(nameof(KeepHint));
        return Task.CompletedTask;
    }

    private string SuggestName()
    {
        var chosen = _databases.Chosen;
        var databases = chosen.SelectMany(s => s.Selected).ToList();
        var name = databases.Count == 1 ? $"{databases[0].Name} backup" : chosen.Count == 1 ? $"{chosen[0].Name} backups" : "Backups";
        name = name.Length > 120 ? name[..120] : name;
        var unique = name;
        for (var n = 2; IsTaken(unique); n++)
        {
            unique = $"{name} {n}";
        }

        return unique;
    }

    private bool IsTaken(string name) =>
        _agent.Status?.Backups?.Any(p => p.Plan.Id != _existing?.Id && string.Equals(p.Plan.Name, name, StringComparison.OrdinalIgnoreCase)) == true;

    private bool TryParseTime(out TimeOnly time) =>
        TimeOnly.TryParseExact(Time?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private void OnScheduleChanged()
    {
        OnPropertyChanged(nameof(ScheduleText));
        OnPropertyChanged(nameof(KeepHint));
        Validate();
    }

    partial void OnTimeChanged(string value) => OnScheduleChanged();
    partial void OnHoursChanged(int value) => OnScheduleChanged();
    partial void OnKeepDaysChanged(string value) => OnPropertyChanged(nameof(KeepHint));

    protected override string? GetProblem() =>
        Schedule.Problem
        ?? (!TryParseTime(out _) ? "Enter the time as HH:mm, for example 01:00."
        : KeepDaysValue is < 1 or > BackupRules.MaxKeepDays ? $"Keep backups for 1 to {BackupRules.MaxKeepDays} days."
        : string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 128 ? "Give the plan a name of up to 128 characters."
        : IsTaken(Name.Trim()) ? "Another backup plan has that name."
        : null);
}
