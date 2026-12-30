using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>One database of a backup plan, updated in place at every refresh so the list doesn't jump.</summary>
public sealed class BackupRow : ObservableObject
{
    private DateTimeOffset _now;

    public BackupPlan Plan { get; private set; } = null!;
    public BackupTarget Target { get; private set; } = null!;
    public BackupTargetStatus Status { get; private set; } = null!;

    /// <summary>The server the row is listed under.</summary>
    public BackupServerGroup Server { get; set; } = null!;

    /// <summary>The search and the status filter let the row through.</summary>
    public bool IsShown { get; set; } = true;

    public string ServerName { get; private set; } = string.Empty;
    public string Database => Target.Database;
    public string Name => $"{Database} on {ServerName}";
    public HealthLevel Health => BackupStatusText.Health(Plan, Status);
    public string StateText => BackupStatusText.State(Plan, Status);
    public bool IsPaused => Plan.IsPaused;
    public bool IsRunning => Status.IsRunning;

    /// <summary>What the second line starts with when something needs saying; null when all is well.</summary>
    public string? ProblemText => Health != HealthLevel.Healthy || Status.IsRunning || Status.IsWaiting ? StateText : null;
    public string PlanText => ProblemText is null ? Plan.Name : $" · {Plan.Name}";
    public string Detail => $"{ProblemText}{PlanText}";

    public string LastShort => BackupStatusText.Last(Status.LastSuccessUtc, _now, TimeZoneInfo.Local);
    public string? LastTip => Status.LastSuccessUtc is { } last ? $"{last.LocalDateTime:f}" : null;

    /// <summary>"17:00", or "Sun 01:00" on another day: the column is narrow.</summary>
    public string NextShort
    {
        get
        {
            if (IsPaused || Status.NextRunUtc is not { } next)
            {
                return "–";
            }

            var local = next.ToLocalTime();
            return Status.IsRunning || next <= _now ? "Now"
                : local.Date == _now.ToLocalTime().Date ? $"{local:t}"
                : next - _now < TimeSpan.FromDays(6) ? $"{local:ddd} {local:t}"
                : $"{local:d}";
        }
    }

    public string NextText => IsPaused ? "Paused" : IsRunning ? "Running now"
        : $"{Capitalize(BackupStatusText.When(Status.NextRunUtc, _now, TimeZoneInfo.Local))}{(Status.NextIsFull ? ", a full backup" : string.Empty)}";

    public string PlaceText => Plan.Location.Describe();
    public string ScheduleText => Plan.Schedule.Describe();
    public string KeepText => Plan.KeepDays == 1 ? "1 day" : $"{Plan.KeepDays} days";
    public string FilesText => Status.FileCount switch
    {
        0 => "None yet",
        1 => $"1 file, {BackupText.Size(Status.TotalBytes)}",
        var n => $"{n} files, {BackupText.Size(Status.TotalBytes)}",
    };

    public string? LogText => !Plan.BackUpLog ? "Not backed up by this plan"
        : Status.LastLogUtc is { } log ? AgentStatusText.Ago(log, _now)
        : null;

    public string? ErrorText => Status.LastError is { } error
        ? string.Join("\n\n", new[] { error, BackupStatusText.Retry(Plan, Status, _now) }.OfType<string>())
        : null;

    public string ErrorTitle => Status.ConsecutiveFailures > 1 ? $"The last {Status.ConsecutiveFailures} backups failed" : StateText;
    public string? WarningText => Status.LastError is null ? Status.Warning : null;

    /// <summary>What the row adds to its server's summary.</summary>
    public SyncListEntry Entry => new(Database, Health, FirstCopy: Status.LastSuccessUtc is null);

    /// <summary>What a screen reader says for the row.</summary>
    public override string ToString() => $"{Database}, {StateText}, plan {Plan.Name}";

    public bool Matches(string search) =>
        search.Length == 0 || new[] { Database, ServerName, Plan.Name }.Any(text => text.Contains(search, StringComparison.OrdinalIgnoreCase));

    public void Update(BackupPlan plan, BackupTarget target, BackupTargetStatus status, string serverName, DateTimeOffset now)
    {
        (Plan, Target, Status, ServerName, _now) = (plan, target, status, serverName, now);

        // Every displayed value derives from the fields above.
        OnPropertyChanged(string.Empty);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpper(text[0], System.Globalization.CultureInfo.CurrentCulture) + text[1..];
}

/// <summary>A past backup of one database.</summary>
public sealed class BackupRunRow(BackupRun run)
{
    public DateTimeOffset Time { get; } = run.FinishedUtc;
    public bool Succeeded { get; } = run.Succeeded;
    public string Text { get; } = BackupStatusText.Describe(run);

    /// <summary>Where the files are, one per line.</summary>
    public string FilesText { get; } = string.Join(Environment.NewLine, run.Files.Select(f => f.Path));
    public bool HasFiles => FilesText.Length > 0;

    public string Duration { get; } = (run.FinishedUtc - run.StartedUtc) switch
    {
        { TotalSeconds: < 1 } => "< 1 s",
        { TotalSeconds: < 100 } d => $"{d.TotalSeconds:0} s",
        { TotalMinutes: < 100 } d => $"{d.TotalMinutes:0} min",
        var d => $"{d.TotalHours:0.#} h",
    };

    public override string ToString() => $"{Time.LocalDateTime:g}, {(Succeeded ? "succeeded" : "failed")}: {Text}";
}

/// <summary>The databases the Sync Agent backs up, by server, with their plans' actions.</summary>
public sealed partial class BackupsViewModel : ObservableObject, IPageViewModel
{
    private readonly SyncAgentService _agent;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private readonly ToastService _toast;
    private readonly NavigationService _navigation;
    private readonly OverviewState _overview;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<Guid, BackupServerGroup> _servers = [];
    private int _historyVersion;
    private (Guid Target, DateTimeOffset? Run) _historyFor;
    private bool _isRefilling;
    private bool _selectProblem = true;

    public BackupsViewModel(
        SyncAgentService agent, WizardLauncher launcher, DialogService dialogs, ToastService toast, NavigationService navigation, OverviewState overview)
    {
        _agent = agent;
        _launcher = launcher;
        _dialogs = dialogs;
        _toast = toast;
        _navigation = navigation;
        _overview = overview;
        View = CollectionViewSource.GetDefaultView(Items);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(BackupRow.Server)));
        View.Filter = o => o is BackupRow { IsShown: true };
        agent.Refreshed += (_, _) => Rebuild();

        // While the page is shown, check every few seconds so backups can be followed.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) =>
        {
            if (_navigation.Current != PageKind.Backups)
            {
                _timer.Stop();
                return;
            }

            await _agent.RefreshAsync();
        };
    }

    public SyncAgentService Agent => _agent;
    public ObservableCollection<BackupRow> Items { get; } = [];
    public ICollectionView View { get; }
    public ObservableCollection<BackupRunRow> History { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private BackupRow? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingText))]
    private string? _searchText;

    /// <summary>All databases, only those with a problem, or only the paused ones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingText))]
    private SyncListFilter _filter;

    [ObservableProperty]
    private string? _historyError;

    [ObservableProperty]
    private bool _isLoadingHistory;

    public bool HasSelection => Selected is not null;
    public bool HasItems => Items.Count > 0;

    /// <summary>The agent doesn't run, so there is nothing to show but that.</summary>
    public bool ShowAgentPanel => Agent.State is not (SyncAgentState.Running or SyncAgentState.Unknown);

    /// <summary>The installed agent is from before backups, or takes its settings from another computer.</summary>
    public string? CannotText =>
        !Agent.IsRunning ? null
        : Agent.Info?.ManagedBy is { } managedBy
            ? $"The Sync Agent on this computer is managed through {managedBy}. Backup plans are set up only for an agent that this app manages directly."
        : Agent.Status is { Backups: null }
            ? $"The installed Sync Agent is version {Agent.InstalledVersion}. Backups need version {BackupPlan.MinimumAgentVersion} or later: finish the update in Settings, under Updates."
        : null;

    /// <summary>The agent can make backups but has no plan yet.</summary>
    public bool IsEmpty => Agent.IsRunning && CannotText is null && Items.Count == 0;

    public int AttentionCount => Items.Count(i => SyncListFilter.NeedsAttention.Shows(i.Health));
    public int PausedCount => Items.Count(i => SyncListFilter.Paused.Shows(i.Health));

    private bool IsNarrowed => Filter != SyncListFilter.All || !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>Why the list is empty although there are plans; null when it isn't.</summary>
    public string? NothingText =>
        Items.Count == 0 || Items.Any(i => i.IsShown) ? null
        : !string.IsNullOrWhiteSpace(SearchText) ? "Nothing matches the search."
        : Filter == SyncListFilter.NeedsAttention ? "Nothing needs attention."
        : "Nothing is paused.";

    private IEnumerable<BackupServerGroup> ShownServers => Items.Where(i => i.IsShown).Select(i => i.Server).Distinct();

    /// <summary>With one server there's nothing to fold away.</summary>
    public bool CanToggleAll => ShownServers.Skip(1).Any();
    public bool IsAllExpanded => ShownServers.All(s => s.IsExpanded);

    /// <summary>The databases of the selected one's plan.</summary>
    public string PlanDatabasesText => Selected is not { } row ? string.Empty
        : row.Plan.Databases.Count == 1 ? "Only this database"
        : $"{row.Plan.Databases.Count} databases on {(row.Plan.Databases.Select(d => d.ServerId).Distinct().Count() is var n && n == 1 ? "1 server" : $"{n} servers")}";

    partial void OnSearchTextChanged(string? value) => Narrow();

    partial void OnFilterChanged(SyncListFilter value) => Narrow();

    /// <summary>The search or the filter changed. Servers open to show what was found, and fold again as they were afterwards.</summary>
    private void Narrow()
    {
        foreach (var server in _servers.Values)
        {
            server.SetNarrowed(IsNarrowed);
        }

        if (Pick(Items, keepSelected: false))
        {
            KeepSelection(View.Refresh);
        }

        NotifyList();
    }

    /// <summary>Decides which rows are listed. True when that changed.</summary>
    /// <param name="keepSelected">The selected row stays while its status changes, so it doesn't vanish from under the person working on it.</param>
    private bool Pick(IEnumerable<BackupRow> rows, bool keepSelected)
    {
        var search = SearchText?.Trim() ?? string.Empty;
        var changed = false;
        foreach (var row in rows)
        {
            var show = (Filter.Shows(row.Health) && row.Matches(search)) || (keepSelected && row == Selected && row.IsShown);
            changed |= show != row.IsShown;
            row.IsShown = show;
        }

        return changed;
    }

    /// <summary>
    /// Fills or filters the list, which drops its selection meanwhile. The same row is selected again if it's still
    /// listed, and otherwise none: the buttons next to the list act on it.
    /// </summary>
    private void KeepSelection(Action change)
    {
        var before = Selected;
        _isRefilling = true;
        try
        {
            change();
            Selected = before is not null && View.Contains(before) ? before : null;
        }
        finally
        {
            _isRefilling = false;
        }

        if (Selected != before)
        {
            OnSelectedChanged(Selected);
        }
    }

    private void NotifyList()
    {
        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(PausedCount));
        OnPropertyChanged(nameof(NothingText));
        NotifyExpanded();
    }

    /// <summary>A server was opened or folded.</summary>
    internal void NotifyExpanded()
    {
        OnPropertyChanged(nameof(CanToggleAll));
        OnPropertyChanged(nameof(IsAllExpanded));
    }

    [RelayCommand]
    private void ToggleAll()
    {
        var expand = !IsAllExpanded;
        foreach (var server in ShownServers.ToList())
        {
            server.IsExpanded = expand;
        }
    }

    [RelayCommand]
    private void ShowAll()
    {
        SearchText = null;
        Filter = SyncListFilter.All;
    }

    partial void OnSelectedChanged(BackupRow? value)
    {
        if (_isRefilling)
        {
            return;
        }

        _historyFor = default;
        History.Clear();
        OnPropertyChanged(nameof(PlanDatabasesText));
        _ = LoadHistoryAsync(value);
    }

    public async Task OnNavigatedToAsync()
    {
        _selectProblem = true;
        Rebuild();

        // Only servers with something to look at start open, and the one with the row whose details are shown.
        foreach (var server in _servers.Values)
        {
            server.IsOpen = StartsOpen(server);
        }

        NotifyExpanded();
        await _agent.RefreshAsync();
        _timer.Start();
    }

    private bool StartsOpen(BackupServerGroup server) => server.Summary.StartsOpen || _servers.Count == 1 || Selected?.Server == server;

    private void Rebuild()
    {
        var now = DateTimeOffset.UtcNow;
        var known = Items.ToDictionary(i => i.Target.Id);
        var rows = new List<BackupRow>();
        if (Agent.Status is { Backups: { } plans } status)
        {
            foreach (var plan in plans)
            {
                foreach (var target in plan.Plan.Databases)
                {
                    var row = known.GetValueOrDefault(target.Id) ?? new BackupRow();
                    row.Update(plan.Plan, target,
                        plan.Databases.FirstOrDefault(d => d.TargetId == target.Id) ?? new BackupTargetStatus { TargetId = target.Id },
                        AgentStatusText.ServerName(status, target.ServerId), now);
                    rows.Add(row);
                }
            }
        }

        UpdateServers(rows);
        var picked = Pick(rows, keepSelected: true);

        // Servers with problems first.
        var ordered = rows
            .OrderBy(r => r.Server.Summary.Rank)
            .ThenBy(r => r.Server.Name, SyncList.Names)
            .ThenBy(r => r.Server.ServerId)
            .ThenBy(r => r.Database, SyncList.Names)
            .ToList();
        if (!ordered.SequenceEqual(Items))
        {
            KeepSelection(() =>
            {
                Items.Clear();
                foreach (var row in ordered)
                {
                    Items.Add(row);
                }
            });
        }
        else if (picked)
        {
            KeepSelection(View.Refresh);
        }

        if (_selectProblem && Items.Count > 0)
        {
            // Opening the page shows the details of the first problem right away, unless a row is selected already.
            _selectProblem = false;
            Selected ??= Items.FirstOrDefault(i => i.IsShown && i.Health == HealthLevel.Error)
                         ?? Items.FirstOrDefault(i => i.IsShown && i.Health == HealthLevel.Warning);
        }

        NotifyList();
        OnPropertyChanged(nameof(ShowAgentPanel));
        OnPropertyChanged(nameof(CannotText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(PlanDatabasesText));

        // A finished backup adds to the history.
        if (Selected is { } selected && _historyFor != (selected.Target.Id, selected.Status.LastRunUtc))
        {
            _ = LoadHistoryAsync(selected);
        }
    }

    private void UpdateServers(IReadOnlyList<BackupRow> rows)
    {
        var isNew = new List<BackupServerGroup>();
        var servers = rows.GroupBy(r => r.Target.ServerId).ToList();
        foreach (var gone in _servers.Keys.Except(servers.Select(s => s.Key)).ToList())
        {
            _servers.Remove(gone);
        }

        foreach (var own in servers)
        {
            if (!_servers.TryGetValue(own.Key, out var server))
            {
                server = new BackupServerGroup(own.Key, this);
                server.SetNarrowed(IsNarrowed);
                _servers.Add(own.Key, server);
                isNew.Add(server);
            }

            server.Update(own.ToList());
            foreach (var row in own)
            {
                row.Server = server;
            }
        }

        foreach (var server in isNew)
        {
            server.IsOpen = StartsOpen(server);
        }
    }

    private async Task LoadHistoryAsync(BackupRow? row)
    {
        var version = ++_historyVersion;
        if (row is null || !Agent.IsAvailable)
        {
            IsLoadingHistory = false;
            return;
        }

        _historyFor = (row.Target.Id, row.Status.LastRunUtc);
        IsLoadingHistory = History.Count == 0;
        try
        {
            var details = await Agent.Client.GetBackupDetailsAsync(row.Plan.Id, row.Target.Id, 20);
            if (version != _historyVersion)
            {
                return;
            }

            History.Clear();
            foreach (var run in details.Runs)
            {
                History.Add(new BackupRunRow(run));
            }

            HistoryError = null;
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            if (version == _historyVersion)
            {
                HistoryError = ex.Message;
            }
        }
        finally
        {
            if (version == _historyVersion)
            {
                IsLoadingHistory = false;
            }
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private Task NewPlanAsync() => _launcher.NewBackupPlanAsync();

    [RelayCommand]
    private Task RestoreFileAsync() => _launcher.RestoreBackupFileAsync();

    [RelayCommand]
    private Task InstallAgentAsync() => Agent.InstallAsync();

    [RelayCommand]
    private Task StartAgentAsync() => Agent.StartAsync();

    [RelayCommand]
    private void OpenSettings() => _navigation.NavigateTo(PageKind.Settings);

    [RelayCommand]
    private Task BackUpNowAsync(BackupRow? row) => BackUpAsync(row, full: false);

    [RelayCommand]
    private Task BackUpFullAsync(BackupRow? row) => BackUpAsync(row, full: true);

    private async Task BackUpAsync(BackupRow? row, bool full)
    {
        if (row is not null && await CallAsync(c => c.BackUpNowAsync(row.Plan.Id, row.Target.Id, full), $"{row.Database} couldn't be backed up"))
        {
            _toast.Show("Backing up now", $"{row.Name} is next in line{(full ? " for a full backup" : string.Empty)}.");
        }
    }

    [RelayCommand]
    private async Task BackUpPlanAsync(BackupRow? row)
    {
        if (row is not null && await CallAsync(c => c.BackUpNowAsync(row.Plan.Id), $"“{row.Plan.Name}” couldn't be started"))
        {
            _toast.Show("Backing up now", $"Every database of “{row.Plan.Name}” is backed up, a few at a time.");
        }
    }

    /// <summary>Backs up all of one server's databases now, except those of a paused plan.</summary>
    internal async Task BackUpServerAsync(BackupServerGroup server)
    {
        var rows = server.Rows.Where(r => !r.IsPaused).ToList();
        if (rows.Count == 0 || !await CallAsync(async client =>
            {
                foreach (var row in rows)
                {
                    await client.BackUpNowAsync(row.Plan.Id, row.Target.Id);
                }
            }, $"The databases of {server.Name} couldn't be backed up"))
        {
            return;
        }

        var paused = server.Rows.Count - rows.Count;
        _toast.Show("Backing up now",
            $"{(rows.Count == 1 ? rows[0].Database : $"{rows.Count} databases")} on {server.Name}, one after the other.{(paused > 0 ? $" {paused} paused {(paused == 1 ? "one is" : "ones are")} left out." : string.Empty)}");
    }

    [RelayCommand]
    private async Task PauseAsync(BackupRow? row)
    {
        if (row is null)
        {
            return;
        }

        var paused = !row.IsPaused;
        if (await CallAsync(c => c.SetBackupPausedAsync(row.Plan.Id, paused), $"“{row.Plan.Name}” couldn't be {(paused ? "paused" : "resumed")}"))
        {
            _toast.Show(paused ? "Backups paused" : "Backups resumed",
                paused ? $"“{row.Plan.Name}” makes no backups until you resume it. The files there are stay." : $"“{row.Plan.Name}” follows its schedule again.");
        }
    }

    [RelayCommand]
    private Task EditPlanAsync(BackupRow? row) => row is null ? Task.CompletedTask : _launcher.EditBackupPlanAsync(row.Plan);

    [RelayCommand]
    private async Task DeletePlanAsync(BackupRow? row)
    {
        if (row is null || !_dialogs.Confirm($"Delete the backup plan “{row.Plan.Name}”?",
                $"{(row.Plan.Databases.Count == 1 ? row.Database : $"Its {row.Plan.Databases.Count} databases")} won't be backed up any more. " +
                "The backup files that are there stay, but this app forgets them: nothing deletes them when they get old, and you restore from them with “Restore from a file”.",
                "Delete plan", destructive: true))
        {
            return;
        }

        if (await CallAsync(c => c.DeleteBackupPlanAsync(row.Plan.Id), $"“{row.Plan.Name}” couldn't be deleted"))
        {
            _toast.Show("Backup plan deleted", $"“{row.Plan.Name}” is gone. Its backup files are still where they were.");
        }
    }

    /// <summary>Takes one database out of its plan.</summary>
    [RelayCommand]
    private async Task RemoveDatabaseAsync(BackupRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.Plan.Databases.Count == 1)
        {
            await DeletePlanAsync(row);
            return;
        }

        if (!_dialogs.Confirm($"Stop backing up {row.Database}?",
                $"It's taken out of “{row.Plan.Name}”. Its backup files stay, but this app forgets them: nothing deletes them when they get old, and you restore from them with “Restore from a file”.",
                "Stop backing it up", destructive: true))
        {
            return;
        }

        var plan = row.Plan with { Databases = row.Plan.Databases.Where(d => d.Id != row.Target.Id).ToList() };
        if (await CallAsync(c => c.SaveBackupPlanAsync(plan, [], startNow: false), $"{row.Database} couldn't be taken out of the plan"))
        {
            _toast.Show("Database removed", $"{row.Name} isn't backed up any more.");
        }
    }

    [RelayCommand]
    private Task RestoreAsync(BackupRow? row) => row is null ? Task.CompletedTask : _launcher.RestoreBackupAsync(row.Plan, row.Target);

    [RelayCommand]
    private void CopyPaths(BackupRunRow? run)
    {
        if (run is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(run.FilesText);
            _toast.Show("Copied", run.FilesText);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another program holds the clipboard.
        }
    }

    private async Task<bool> CallAsync(Func<IBackupClient, Task> call, string failed)
    {
        try
        {
            await call(Agent.Client);
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            _dialogs.ShowError(failed, ex.Message);
            await _agent.RefreshAsync();
            return false;
        }

        await _agent.RefreshAsync();
        return true;
    }
}
