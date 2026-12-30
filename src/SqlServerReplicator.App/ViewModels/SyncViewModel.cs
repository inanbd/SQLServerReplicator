using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Threading;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>One destination of a sync group, updated in place at every refresh so the list doesn't jump.</summary>
public sealed class SyncDestinationRow : SyncListRow
{
    private string _name = string.Empty;
    private string _sourceServer = string.Empty;
    private string? _place;
    private string _schedule = string.Empty;
    private string _groupDetail = string.Empty;

    private SyncDestinationRow(ISyncAgentHandle agent, SyncGroup group, SyncMember member)
    {
        Agent = agent;
        Group = group;
        Member = member;
    }

    /// <summary>The Sync Agent that runs the group.</summary>
    public ISyncAgentHandle Agent { get; private set; }

    /// <summary>"the Sync Agent on this computer" or "the Sync Agent 'Branch 1'".</summary>
    public string AgentText => Agent.RemoteId is null ? "Run by the Sync Agent on this computer" : $"Run by the Sync Agent '{Agent.Name}' · {Agent.Location}";

    public SyncGroup Group { get; private set; }
    public SyncMember Member { get; private set; }
    public AgentMemberStatus Report { get; private set; } = null!;

    public override object Key => KeyOf(Agent, Group, Member);

    public static object KeyOf(ISyncAgentHandle agent, SyncGroup group, SyncMember member) => (agent.RemoteId, group.Id, member.Id);

    public override string ServerKey => Group.SourceServerId.ToString();
    public override string SourceServer => _sourceServer;
    public override string SourceDatabase => Group.SourceDatabase;
    public override string GroupKey => $"{Group.Id}|{Agent.RemoteId}";
    public override string GroupTitle => Group.IsPaused ? $"{Group.Name} (paused)" : Group.Name;
    public override string Name => _name;
    public string Source => $"{SourceServer} · {Group.SourceDatabase}";
    public override bool IsOnlyDestination => Group.Members.Count == 1;
    public override string EngineText => "Sync Engine";
    public override string EngineNote => IsTwoWay ? "Two-way" : "One-way";
    public override string EngineDetail => "Sync Engine (this app\u2019s own)";
    public override SyncListEntry Entry => SyncListEntry.Of(Group, Report);

    /// <summary>The group's own name, unless it's just the one the wizard suggests from the database's name.</summary>
    public override string? GroupNote =>
        string.Equals(Group.Name, $"{Group.SourceDatabase} sync", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Group.Name, Group.SourceDatabase, StringComparison.OrdinalIgnoreCase)
            ? null
            : Group.Name;

    public override string? ProblemText =>
        Health != HealthLevel.Healthy || Report.State == SyncMemberState.Initializing ? StateText : null;

    public override string? Place => _place;
    public override string? Schedule => _schedule;
    public override string GroupDetail => _groupDetail;
    public override HealthLevel Health => AgentStatusText.Health(Group, Report);
    public override string StateText => AgentStatusText.State(Group, Report);
    public bool IsTwoWay => Group.IsTwoWay;
    public bool IsPaused => Group.IsPaused;

    /// <summary>This destination is paused on its own (the group may still run).</summary>
    public bool IsMemberPaused => Member.IsPaused;
    public bool IsRunning => Report.IsRunning;
    public string DirectionText => Group.Direction.DisplayName();
    public string PolicyText => Group.ConflictPolicy.DisplayName();
    public string IntervalText => Wizards.SyncOptionsStep.DescribeInterval(Group.IntervalSeconds);

    /// <summary>How often this destination runs: the group's schedule, or its own.</summary>
    public string RunsText => Member.IntervalSeconds is { } own
        ? $"{Wizards.SyncOptionsStep.DescribeInterval(own)} (its own schedule)"
        : IntervalText;

    /// <summary>This destination's own row filters, one per line; null when it has none.</summary>
    public string? OwnFiltersText => Member.RowFilters.Count == 0
        ? null
        : string.Join("\n", Member.RowFilters.Select(f => $"{f.Schema}.{f.Table}: {f.Filter}"));
    public string TablesText => Wizards.WizardHelpers.DescribeTables(Group.Tables);
    public override DateTimeOffset? LastSuccess => Report.LastSuccessUtc;
    public DateTimeOffset? LastRun => Report.LastRunUtc;
    public string NextRunText { get; private set; } = string.Empty;
    public string? ErrorText => Report.LastError;
    public bool NeedsCopy => Report.State == SyncMemberState.NeedsReinitialization;

    /// <summary>The latest request for this destination that its agent on another server refused, or never got.</summary>
    private SentRequest? Refused => (Agent as RemoteAgentHandle)?.Snapshot?.FindRefused(Group.Id, Member.Id);

    public string? RefusedTitle => Refused?.Kind switch
    {
        null => null,
        AgentCommandKind.Reinitialize => "The data wasn't copied again",
        _ => "\u201CSync now\u201D wasn't carried out",
    };

    public string? RefusedText => Refused is { } refused ? $"You or someone else asked at {refused.SentUtc.ToLocalTime():t}. {refused.Refusal}" : null;

    public string? FailureText => Report.ConsecutiveFailures switch
    {
        0 => null,
        1 => "The last run failed.",
        var n => $"The last {n} runs failed. The Sync Agent keeps trying, waiting longer each time.",
    };

    public string RowsText => Group.IsTwoWay
        ? $"{Report.RowsToMember.ToString("N0", CultureInfo.CurrentCulture)} to this destination · {Report.RowsToSource.ToString("N0", CultureInfo.CurrentCulture)} to the source"
        : $"{Report.RowsToMember.ToString("N0", CultureInfo.CurrentCulture)} rows";

    public string ConflictsText => Report.Conflicts == 1 ? "1 conflict" : $"{Report.Conflicts.ToString("N0", CultureInfo.CurrentCulture)} conflicts";

    /// <summary>What this destination gets besides the rows, and where its copies stand.</summary>
    public string ObjectsText =>
        !Group.CopiesObjectsTo(Member) ? "Tables and rows only"
        : Report.Objects is { } objects ? objects.Headline
        : Report.State == SyncMemberState.Ready ? "Checked on the next run"
        : "Copied after the first copy of the data";

    public string? ObjectsDetail => Group.ObjectsFor(Member) is { IsEmpty: false } options
        ? $"Copies {options.Describe()}{(Member.Objects is null ? string.Empty : " (its own choice)")}." + (Report.Objects is { } objects ? $" Last checked {objects.CheckedUtc.ToLocalTime():g}." : string.Empty)
        : null;

    public string? ObjectProblemsTitle => Report.Objects is { Failed.Count: > 0 } objects
        ? objects.Failed.Count == 1 ? "An object couldn't be copied" : $"{objects.Failed.Count} objects couldn't be copied"
        : null;

    public string? ObjectProblemsText => Report.Objects is { Failed.Count: > 0 } objects
        ? string.Join("\n", objects.Failed.Take(5).Select(f => f.ToString())) +
          (objects.Failed.Count > 5 ? $"\n…and {objects.Failed.Count - 5} more." : string.Empty) +
          "\nThe rows still sync. The Sync Agent tries again when something changes, and every 15 minutes."
        : null;

    public string? SkippedHeader => Report.Objects is { Skipped.Count: > 0 } objects
        ? objects.Skipped.Count == 1 ? "1 object isn't copied" : $"{objects.Skipped.Count} objects aren't copied"
        : null;

    public string? SkippedText => Report.Objects is { Skipped.Count: > 0 } objects
        ? string.Join("\n", objects.Skipped.Take(50).Select(f => f.ToString())) + (objects.Skipped.Count > 50 ? $"\n…and {objects.Skipped.Count - 50} more." : string.Empty)
        : null;

    public static SyncDestinationRow Create(ISyncAgentHandle agent, AgentStatus status, AgentGroupStatus group, SyncMember member, DateTimeOffset now, bool showAgent)
    {
        var row = new SyncDestinationRow(agent, group.Group, member);
        row.Update(agent, status, group, member, now, showAgent);
        return row;
    }

    public void Update(ISyncAgentHandle agent, AgentStatus status, AgentGroupStatus group, SyncMember member, DateTimeOffset now, bool showAgent)
    {
        Agent = agent;
        Group = group.Group;
        Member = member;
        Report = group.Members.FirstOrDefault(m => m.MemberId == member.Id) ?? new AgentMemberStatus { MemberId = member.Id, State = member.State };
        _sourceServer = AgentStatusText.ServerName(status, Group.SourceServerId);
        _name = $"{AgentStatusText.ServerName(status, member.ServerId)} · {member.Database}";
        _schedule = Wizards.SyncOptionsStep.DescribeInterval(Group.IntervalFor(member)).ToLower(CultureInfo.CurrentCulture);
        var runBy = showAgent ? $"run on {(agent.RemoteId is null ? "this computer" : agent.Name)}" : null;
        _place = Join(
            IsOnlyDestination ? $"to {Name}" : null,
            IsOnlyDestination ? runBy : null,
            Report.IsRunning && ProblemText is null ? StateText : null) is { Length: > 0 } place ? place : null;
        _groupDetail = Join($"{Group.Members.Count} destinations", runBy);

        NextRunText = Group.IsPaused || Member.IsPaused ? "Paused" : Report.IsRunning ? "Running now" : AgentStatusText.Until(Report.NextRunUtc, now);

        // Every displayed value derives from the fields above.
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>A past run of one destination.</summary>
public sealed class SyncRunRow(SyncRunResult run)
{
    public DateTimeOffset Time { get; } = run.FinishedUtc;
    public string KindText { get; } = run.Kind == SyncRunKind.Initialize ? "Copy" : "Sync";
    public bool Succeeded { get; } = run.Succeeded;

    public string Text { get; } = !run.Succeeded
        ? run.Error ?? "Failed"
        : run.Kind == SyncRunKind.Initialize
            ? $"Copied {run.RowsToMember.ToString("N0", CultureInfo.CurrentCulture)} rows"
            : $"{run.RowsToMember.ToString("N0", CultureInfo.CurrentCulture)} to the destination" +
              (run.RowsToSource > 0 ? $", {run.RowsToSource.ToString("N0", CultureInfo.CurrentCulture)} to the source" : string.Empty) +
              (run.Conflicts > 0 ? $", {run.Conflicts} conflict(s)" : string.Empty)
          + (run.ObjectsChanged > 0 ? $", {run.ObjectsChanged} object(s) updated" : string.Empty);

    /// <summary>The table changes that followed the source's column changes, one per line.</summary>
    public string TableChangesText { get; } = string.Join(Environment.NewLine, run.TableChanges ?? []);

    public string Duration { get; } = $"{run.Duration.TotalSeconds:0.0} s";

    /// <summary>What a screen reader says for the run in the history.</summary>
    public override string ToString() => $"{KindText} {(Succeeded ? "succeeded" : "failed")}, {Time.LocalDateTime:g}: {Text}";
}

/// <summary>
/// Every database that is kept up to date somewhere else, by source server: the Sync Engine's groups and destinations, as
/// the Sync Agents report them, with actions, and next to them what SQL Server's own replication does.
/// </summary>
public sealed partial class SyncViewModel : ObservableObject, IPageViewModel
{
    private readonly AgentDirectory _agents;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private readonly ToastService _toast;
    private readonly QuickActions _actions;
    private readonly NavigationService _navigation;
    private readonly SyncConflictReader _conflicts;
    private readonly OverviewState _overview;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, SyncServerGroup> _servers = [];
    private Dictionary<string, SyncGroupHeading> _headings = [];
    private int _historyVersion;
    private DateTimeOffset? _historyFor;
    private bool _isRefilling;
    private bool _selectProblem = true;

    public SyncViewModel(
        AgentDirectory agents,
        ServerCatalog catalog,
        WizardLauncher launcher,
        DialogService dialogs,
        ToastService toast,
        QuickActions actions,
        NavigationService navigation,
        SyncConflictReader conflicts,
        OverviewState overview,
        SubscriptionsViewModel subscriptions)
    {
        _agents = agents;
        _catalog = catalog;
        _launcher = launcher;
        _dialogs = dialogs;
        _toast = toast;
        _actions = actions;
        _navigation = navigation;
        _conflicts = conflicts;
        _overview = overview;
        Subscriptions = subscriptions;
        View = CollectionViewSource.GetDefaultView(Items);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SyncListRow.Server)));
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SyncListRow.Heading)));
        View.Filter = o => o is SyncListRow { IsShown: true };
        agents.Refreshed += (_, _) => Rebuild();
        overview.Updated += (_, _) => Rebuild();

        // While the page is shown, check every few seconds so copies and syncs can be followed.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) =>
        {
            if (_navigation.Current != PageKind.Sync)
            {
                _timer.Stop();
                return;
            }

            await _agents.RefreshAsync();
        };
    }

    /// <summary>The agent on this computer, for the panel shown when no agent runs yet.</summary>
    public SyncAgentService Agent => _agents.Local;

    /// <summary>Starts, stops and shows the databases that SQL Server's own replication takes care of.</summary>
    public SubscriptionsViewModel Subscriptions { get; }
    public ObservableCollection<SyncListRow> Items { get; } = [];
    public ICollectionView View { get; }
    public ObservableCollection<SyncRunRow> History { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedEngine), nameof(SelectedNative))]
    private SyncListRow? _selected;

    /// <summary>The selected row when the Sync Engine takes care of it.</summary>
    public SyncDestinationRow? SelectedEngine => Selected as SyncDestinationRow;

    /// <summary>The selected row when SQL Server's own replication does.</summary>
    public NativeSyncRow? SelectedNative => Selected as NativeSyncRow;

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

    /// <summary>No agent runs (and none on other servers is set up) and there's nothing else to list, so the page explains that.</summary>
    public bool ShowAgentPanel => Items.Count == 0 && !_agents.HasRemote && Agent.State is not (SyncAgentState.Running or SyncAgentState.Unknown);

    /// <summary>An agent runs but has no groups yet.</summary>
    public bool IsEmpty => (Agent.IsRunning || _agents.HasRemote) && Items.Count == 0;

    public bool HasItems => Items.Count > 0;

    /// <summary>The agent on this computer is stopped, so its sync groups are missing from the list: say so above the rest.</summary>
    public bool ShowAgentNote => Items.Count > 0 && Agent.CanStart;

    public int AttentionCount => Items.Count(i => SyncListFilter.NeedsAttention.Shows(i.Health));
    public int PausedCount => Items.Count(i => SyncListFilter.Paused.Shows(i.Health));

    /// <summary>The search or the status filter leaves rows out.</summary>
    private bool IsNarrowed => Filter != SyncListFilter.All || !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>Why the list is empty although there are sync groups; null when it isn't.</summary>
    public string? NothingText =>
        Items.Count == 0 || Items.Any(i => i.IsShown) ? null
        : !string.IsNullOrWhiteSpace(SearchText) ? "Nothing matches the search."
        : Filter == SyncListFilter.NeedsAttention ? "Nothing needs attention."
        : "Nothing is paused.";

    /// <summary>The servers with a heading in the list right now.</summary>
    private IEnumerable<SyncServerGroup> ShownServers => Items.Where(i => i.IsShown).Select(i => i.Server).Distinct();

    /// <summary>With one server there's nothing to fold away.</summary>
    public bool CanToggleAll => ShownServers.Skip(1).Any();
    public bool IsAllExpanded => ShownServers.All(s => s.IsExpanded);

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
    private bool Pick(IEnumerable<SyncListRow> rows, bool keepSelected)
    {
        var search = SearchText?.Trim() ?? string.Empty;
        var changed = false;
        foreach (var row in rows)
        {
            var show = Matches(row) || keepSelected && row == Selected && row.IsShown;
            changed |= show != row.IsShown;
            row.IsShown = show;
        }

        return changed;

        bool Matches(SyncListRow row) => Filter.Shows(row.Health) && row.Matches(search);
    }

    /// <summary>
    /// Fills or filters the list. The list drops its selection meanwhile; the same row is selected again afterwards if
    /// it's still listed, and otherwise none: the buttons next to the list act on it, so another one never takes its place unasked.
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

    partial void OnSelectedChanged(SyncListRow? value)
    {
        if (_isRefilling)
        {
            return;
        }

        _historyFor = null;
        History.Clear();
        _ = LoadHistoryAsync(value as SyncDestinationRow);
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
        await _agents.RefreshAsync();
        _timer.Start();
    }

    private bool StartsOpen(SyncServerGroup server) => server.Summary.StartsOpen || _servers.Count == 1 || Selected?.Server == server;

    private void Rebuild()
    {
        var now = DateTimeOffset.UtcNow;
        var showAgent = _agents.HasRemote;
        var wanted = _agents.All
            .Where(a => a.Status is not null)
            .SelectMany(a => a.Status!.Groups.SelectMany(g => g.Group.Members.Select(m => (Agent: a, Status: a.Status!, Group: g, Member: m))))
            .ToList();

        // The rows stay the same objects for as long as their destination exists, so what's open and selected does too.
        var known = Items.ToDictionary(i => i.Key);
        var rows = new List<SyncListRow>(wanted.Count);
        foreach (var (agent, status, group, member) in wanted)
        {
            if (known.GetValueOrDefault(SyncDestinationRow.KeyOf(agent, group.Group, member)) is SyncDestinationRow row)
            {
                row.Update(agent, status, group, member, now, showAgent);
            }
            else
            {
                row = SyncDestinationRow.Create(agent, status, group, member, now, showAgent);
            }

            rows.Add(row);
        }

        var engineRows = rows.OfType<SyncDestinationRow>().ToList();
        foreach (var publication in _overview.Current.Subscriptions.GroupBy(s => s.PublicationKey))
        {
            var count = publication.Count();
            foreach (var subscription in publication)
            {
                var row = known.GetValueOrDefault(NativeSyncRow.KeyOf(subscription)) as NativeSyncRow ?? new NativeSyncRow();
                row.Update(subscription, _catalog, count, engineRows);
                rows.Add(row);
            }
        }

        UpdateServers(rows);
        UpdateHeadings(rows);
        var picked = Pick(rows, keepSelected: true);

        // Servers with problems first. The sort keeps the order of a group's destinations.
        var ordered = rows
            .OrderBy(r => r.Server.Summary.Rank)
            .ThenBy(r => r.Server.Name, SyncList.Names)
            .ThenBy(r => r.Server.Key, StringComparer.Ordinal)
            .ThenBy(r => r.SourceDatabase, SyncList.Names)
            .ThenBy(r => r.GroupTitle, SyncList.Names)
            .ThenBy(r => r.GroupKey, StringComparer.Ordinal)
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
            // Opening the page shows the details of the first error, or else warning, right away, unless a row is selected already.
            _selectProblem = false;
            Selected ??= Items.FirstOrDefault(i => i.IsShown && i.Health == HealthLevel.Error)
                         ?? Items.FirstOrDefault(i => i.IsShown && i.Health == HealthLevel.Warning);
        }

        NotifyList();
        OnPropertyChanged(nameof(ShowAgentPanel));
        OnPropertyChanged(nameof(ShowAgentNote));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));

        // A finished run adds to the history.
        if (SelectedEngine is { } selected && selected.LastRun != _historyFor)
        {
            _ = LoadHistoryAsync(selected);
        }
    }

    private void UpdateHeadings(IReadOnlyList<SyncListRow> rows)
    {
        var headings = new Dictionary<string, SyncGroupHeading>();
        foreach (var own in rows.GroupBy(r => r.GroupKey))
        {
            var heading = _headings.GetValueOrDefault(own.Key) ?? new SyncGroupHeading(own.First());
            heading.First = own.First();
            headings.Add(own.Key, heading);
            foreach (var row in own)
            {
                row.Heading = heading;
            }
        }

        _headings = headings;
    }

    private void UpdateServers(IReadOnlyList<SyncListRow> rows)
    {
        var isNew = new List<SyncServerGroup>();
        var servers = rows.GroupBy(r => r.ServerKey).ToList();
        foreach (var gone in _servers.Keys.Except(servers.Select(s => s.Key)).ToList())
        {
            _servers.Remove(gone);
        }

        foreach (var own in servers)
        {
            if (!_servers.TryGetValue(own.Key, out var server))
            {
                server = new SyncServerGroup(own.Key, this);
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

    private async Task LoadHistoryAsync(SyncDestinationRow? row)
    {
        var version = ++_historyVersion;
        if (row is null || !row.Agent.IsAvailable && row.Agent.RemoteId is null)
        {
            return;
        }

        _historyFor = row.LastRun;
        IsLoadingHistory = History.Count == 0;
        try
        {
            var runs = await row.Agent.Client.GetHistoryAsync(row.Group.Id, row.Member.Id, 20);
            if (version != _historyVersion)
            {
                return;
            }

            History.Clear();
            foreach (var run in runs)
            {
                History.Add(new SyncRunRow(run));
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

    /// <summary>Asks the agents again, and the distributors about SQL Server's own replication.</summary>
    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private void OpenSubscription(NativeSyncRow? row)
    {
        if (row is not null)
        {
            Subscriptions.Show(row.Subscription.Status.Key);
            _navigation.NavigateTo(PageKind.Subscriptions);
        }
    }

    [RelayCommand]
    private Task NewSyncGroupAsync() => _launcher.NewSyncGroupAsync();

    [RelayCommand]
    private Task InstallAgentAsync() => Agent.InstallAsync();

    [RelayCommand]
    private Task StartAgentAsync() => Agent.StartAsync();

    [RelayCommand]
    private void OpenSettings() => _navigation.NavigateTo(PageKind.Settings);

    [RelayCommand]
    private Task SyncNowAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(row, c => c.SyncNowAsync(row.Group.Id, row.Member.Id), "Syncing now", SoonText(row, $"{row.Name} syncs now."));

    [RelayCommand]
    private Task SyncGroupNowAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(row, c => c.SyncNowAsync(row.Group.Id), "Syncing now",
            SoonText(row, $"Every destination of '{row.Group.Name}' syncs now."));

    /// <summary>Syncs everything the Sync Engine takes from one source server now. What's paused, or has to be copied again first, is left out.</summary>
    internal async Task SyncServerAsync(SyncServerGroup server)
    {
        var rows = server.EngineRows.Where(r => !r.IsPaused && !r.IsMemberPaused).ToList();
        if (await CallForGroupsAsync(server, Groups(rows), (row, client) => client.SyncNowAsync(row.Group.Id), "couldn't be started"))
        {
            var paused = server.EngineRows.Count - rows.Count;
            var toCopy = rows.Count(r => r.NeedsCopy);
            _toast.Show("Syncing now",
                SoonText(rows.FirstOrDefault(r => r.Agent.RemoteId is not null) ?? rows[0], $"{Everything(server)} syncs now.") +
                (paused > 0 ? $" {paused} paused {(paused == 1 ? "destination is" : "destinations are")} left out." : string.Empty) +
                (toCopy > 0 ? $" {toCopy} must be copied again first: select {(toCopy == 1 ? "it" : "each one")} and choose \u201CCopy the data again\u201D." : string.Empty));
        }
    }

    /// <summary>Pauses every sync group of one source server.</summary>
    internal async Task PauseServerAsync(SyncServerGroup server)
    {
        var groups = Groups(server.EngineRows.Where(r => !r.IsPaused));
        if (await CallForGroupsAsync(server, groups, (row, client) => client.SetPausedAsync(row.Group.Id, true), "couldn't be paused"))
        {
            _toast.Show("Sync paused",
                $"{Everything(server)} stops syncing until you resume it. Changes are kept {groups.Min(r => r.Group.RetentionDays)} day(s) at the source.");
        }
    }

    /// <summary>Resumes every sync group of one source server, and the destinations that were paused on their own.</summary>
    internal async Task ResumeServerAsync(SyncServerGroup server)
    {
        var groups = Groups(server.EngineRows.Where(r => r.IsPaused || r.IsMemberPaused));
        if (await CallForGroupsAsync(server, groups, Resume, "couldn't be resumed"))
        {
            _toast.Show("Sync resumed", $"{Everything(server)} syncs again.");
        }

        static Task Resume(SyncDestinationRow row, ISyncAgentClient client)
        {
            var group = row.Group;
            return group.Members.Any(m => m.IsPaused)
                ? client.SaveGroupAsync(group with { IsPaused = false, Members = group.Members.Select(m => m with { IsPaused = false }).ToList() }, [], editedFrom: group)
                : client.SetPausedAsync(group.Id, false);
        }
    }

    /// <summary>What a server's menu acted on, for the notification.</summary>
    private static string Everything(SyncServerGroup server) => server.HasBoth
        ? $"Everything the Sync Engine takes from {server.Name}"
        : $"Everything from {server.Name}";

    /// <summary>One row for each sync group.</summary>
    private static List<SyncDestinationRow> Groups(IEnumerable<SyncDestinationRow> rows) => rows.DistinctBy(r => r.GroupKey).ToList();

    /// <summary>Sends a request for each of a server's sync groups. One that fails doesn't stop the others; they're listed afterwards.</summary>
    private async Task<bool> CallForGroupsAsync(
        SyncServerGroup server, IReadOnlyList<SyncDestinationRow> groups, Func<SyncDestinationRow, ISyncAgentClient, Task> call, string failed)
    {
        var problems = new List<string>();
        var unreachable = new HashSet<Guid?>();
        var count = 0;
        foreach (var row in groups)
        {
            // An agent that doesn't answer won't for the next group either.
            if (unreachable.Contains(row.Agent.RemoteId))
            {
                count++;
                continue;
            }

            try
            {
                await call(row, row.Agent.Client);
            }
            catch (AgentUnavailableException ex)
            {
                unreachable.Add(row.Agent.RemoteId);
                count++;
                problems.Add(ex.Message);
            }
            catch (AgentRequestException ex)
            {
                count++;
                problems.Add($"{row.Group.Name}: {ex.Message}");
            }
        }

        await _agents.RefreshAsync();
        if (count == 0)
        {
            return groups.Count > 0;
        }

        _dialogs.ShowError($"{(count == groups.Count ? "The" : $"{count} of the {groups.Count}")} sync groups from {server.Name} {failed}", string.Join("\n", problems));
        return false;
    }

    [RelayCommand]
    private Task PauseAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(row, c => c.SetPausedAsync(row.Group.Id, !row.IsPaused),
            row.IsPaused ? "Sync resumed" : "Sync paused",
            row.IsPaused
                ? $"'{row.Group.Name}' syncs again."
                : $"'{row.Group.Name}' stops syncing until you resume it. Changes are kept {row.Group.RetentionDays} day(s) at the source.");

    [RelayCommand]
    private Task PauseDestinationAsync(SyncDestinationRow? row)
    {
        if (row is null)
        {
            return Task.CompletedTask;
        }

        var paused = !row.IsMemberPaused;
        if (paused && SyncEditHelpers.OutdatedVersion(row.Agent, SyncGroupRules.MinimumEditAgentVersion) is { } version)
        {
            _dialogs.ShowMessage($"{SyncEditHelpers.AgentName(row.Agent)} is version {version}",
                $"Pausing a single destination needs version {SyncGroupRules.MinimumEditAgentVersion} or later. {SyncEditHelpers.HowToUpdate(row.Agent)} Or pause the whole group.");
            return Task.CompletedTask;
        }

        var before = row.Group;
        var group = before with { Members = before.Members.Select(m => m.Id == row.Member.Id ? m with { IsPaused = paused } : m).ToList() };
        return CallAgentAsync(row, c => c.SaveGroupAsync(group, [], editedFrom: before),
            paused ? "Destination paused" : "Destination resumed",
            paused
                ? $"{row.Name} stops syncing until you resume it; the group's other destinations go on. Changes are kept {row.Group.RetentionDays} day(s) at the source."
                : $"{row.Name} syncs again.");
    }

    [RelayCommand]
    private Task EditDestinationAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.EditSyncDestinationAsync(row.Group, row.Member, row.Agent, row.Name);

    [RelayCommand]
    private Task MoveDestinationAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.MoveSyncDestinationAsync(row.Group, row.Member, row.Agent, row.Name);

    [RelayCommand]
    private Task EditGroupAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.EditSyncGroupAsync(row.Group, row.Agent);

    [RelayCommand]
    private Task CopyAgainAsync(SyncDestinationRow? row) => ReinitializeAsync(row, recreateTables: false);

    [RelayCommand]
    private Task RecreateAsync(SyncDestinationRow? row) => ReinitializeAsync(row, recreateTables: true);

    private async Task ReinitializeAsync(SyncDestinationRow? row, bool recreateTables)
    {
        if (row is null)
        {
            return;
        }

        var message = recreateTables
            ? $"The tables in {row.Member.Database} are dropped, created again from the source's current definitions, and all rows are copied. Column changes at the source are normally followed without this; use it when a run says the tables must be recreated (for example after the primary key changed)."
            : $"All rows in the synced tables of {row.Member.Database} are replaced with the source's. Use this to recover from errors or data differences.";
        if (row.IsTwoWay)
        {
            message += " Changes made at this destination that haven't synced yet are lost.";
        }

        if (!_dialogs.Confirm(recreateTables ? $"Recreate the tables in {row.Name}?" : $"Copy all the data to {row.Name} again?", message,
                recreateTables ? "Recreate and copy" : "Copy again", destructive: true))
        {
            return;
        }

        await CallAgentAsync(row, c => c.ReinitializeAsync(row.Group.Id, row.Member.Id, recreateTables), "Copying the data again",
            SoonText(row, $"The Sync Agent copies all the data to {row.Name} now."));
    }

    [RelayCommand]
    private Task AddDestinationsAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.AddSyncDestinationsAsync(row.Group, row.Agent);

    [RelayCommand]
    private Task ChangeObjectsAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.ChangeSyncObjectsAsync(row.Group, row.Agent);

    [RelayCommand]
    private void ShowConflicts(SyncDestinationRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (_catalog.Find(row.Group.SourceServerId) is not { } source)
        {
            _dialogs.ShowMessage("The source server isn't in your server list",
                "The conflict list is kept in the source database. Add the source server on the Servers page to see it.", MessageKind.Warning);
            return;
        }

        _dialogs.ShowSyncConflicts(new SyncConflictsViewModel(_dialogs, _conflicts, source, row.Group, Items.OfType<SyncDestinationRow>().Where(i => i.Group.Id == row.Group.Id).ToList()));
    }

    [RelayCommand]
    private async Task RemoveDestinationAsync(SyncDestinationRow? row)
    {
        if (row is null)
        {
            return;
        }

        var group = row.Group;
        if (group.Members.Count == 1)
        {
            await DeleteGroupAsync(row);
            return;
        }

        if (!_dialogs.Confirm($"Remove {row.Name} from '{group.Name}'?",
                $"It stops syncing. The tables and their data stay in {row.Member.Database}; only the Sync Engine's record of its progress is removed.",
                "Remove destination", destructive: true))
        {
            return;
        }

        if (!await CallAgentAsync(row, c => c.SaveGroupAsync(group with { Members = group.Members.Where(m => m.Id != row.Member.Id).ToList() }, [], editedFrom: group),
                null, null))
        {
            return;
        }

        await ForgetAsync(group, [row.Member], $"{row.Name} no longer syncs. Its data stays where it is.");
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(SyncDestinationRow? row)
    {
        if (row is null)
        {
            return;
        }

        var group = row.Group;
        if (!_dialogs.Confirm($"Delete sync group '{group.Name}'?",
                $"Its {(group.Members.Count == 1 ? "destination stops" : $"{group.Members.Count} destinations stop")} syncing. " +
                "The tables and their data stay in every database, and Change Tracking stays on in the source database.",
                "Delete group", destructive: true))
        {
            return;
        }

        if (!await CallAgentAsync(row, c => c.DeleteGroupAsync(group.Id), null, null))
        {
            return;
        }

        await ForgetAsync(group, group.Members, $"'{group.Name}' was deleted. The data stays where it is.");
    }

    /// <summary>Removes the Sync Engine's progress records for destinations that no longer sync.</summary>
    private async Task ForgetAsync(SyncGroup group, IEnumerable<SyncMember> members, string successMessage)
    {
        var source = _catalog.Find(group.SourceServerId);
        var script = new ReplicationScript($"Remove sync progress for '{group.Name}'");
        foreach (var member in members)
        {
            if (source is not null && _catalog.Find(member.ServerId) is { } server)
            {
                script.AddRange(SyncScriptBuilder.RemoveMember(group.Id, member, ScriptTarget.For(server), ScriptTarget.For(source), group.SourceDatabase, group.Direction));
            }
        }

        if (script.Steps.Count == 0)
        {
            _toast.Show(script.Title, successMessage);
            await _agents.RefreshAsync();
            return;
        }

        await _actions.RunAsync(script, successMessage);
    }

    /// <summary>An agent on another server picks requests up from its control database within seconds, if it runs.</summary>
    private static string SoonText(SyncDestinationRow row, string message) => row.Agent switch
    {
        RemoteAgentHandle { IsLate: true } => message.Replace(" now.",
            $" if its agent picks up the request within {AgentCommand.Lifetime.TotalMinutes:0} minutes. The agent hasn't been heard from lately.", StringComparison.Ordinal),
        RemoteAgentHandle => message.Replace(" now.", " within a few seconds, when its agent picks up the request.", StringComparison.Ordinal),
        _ => message,
    };

    /// <summary>Sends a request to the agent that runs the row's group; failures are shown, successes optionally toasted.</summary>
    private async Task<bool> CallAgentAsync(SyncDestinationRow row, Func<ISyncAgentClient, Task> call, string? title, string? message)
    {
        try
        {
            await call(row.Agent.Client);
            if (title is not null)
            {
                _toast.Show(title, message ?? string.Empty);
            }

            return true;
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            _dialogs.ShowError("The Sync Agent couldn't do that", ex.Message);
            return false;
        }
        finally
        {
            await _agents.RefreshAsync();
        }
    }
}
