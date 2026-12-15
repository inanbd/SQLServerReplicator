using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Threading;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>One destination of a sync group, updated in place at every refresh so the list doesn't jump.</summary>
public sealed partial class SyncDestinationRow : ObservableObject
{
    private SyncDestinationRow(SyncGroup group, SyncMember member)
    {
        Group = group;
        Member = member;
    }

    public SyncGroup Group { get; private set; }
    public SyncMember Member { get; private set; }
    public AgentMemberStatus Report { get; private set; } = null!;

    public (Guid GroupId, Guid MemberId) Key => (Group.Id, Member.Id);

    public string GroupTitle => Group.IsPaused ? $"{Group.Name} (paused)" : Group.Name;
    public string GroupDetail { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public string Source { get; private set; } = string.Empty;
    public HealthLevel Health => AgentStatusText.Health(Group, Report);
    public string StateText => AgentStatusText.State(Group, Report);
    public bool IsTwoWay => Group.IsTwoWay;
    public bool IsPaused => Group.IsPaused;
    public bool IsRunning => Report.IsRunning;
    public string DirectionText => Group.Direction.DisplayName();
    public string PolicyText => Group.ConflictPolicy.DisplayName();
    public string IntervalText => Wizards.SyncOptionsStep.DescribeInterval(Group.IntervalSeconds);
    public string TablesText => Wizards.WizardHelpers.DescribeTables(Group.Tables);
    public DateTimeOffset? LastSuccess => Report.LastSuccessUtc;
    public DateTimeOffset? LastRun => Report.LastRunUtc;
    public string NextRunText { get; private set; } = string.Empty;
    public string? ErrorText => Report.LastError;
    public bool NeedsCopy => Report.State == SyncMemberState.NeedsReinitialization;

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

    public static SyncDestinationRow Create(AgentStatus status, AgentGroupStatus group, SyncMember member, DateTimeOffset now)
    {
        var row = new SyncDestinationRow(group.Group, member);
        row.Update(status, group, member, now);
        return row;
    }

    public void Update(AgentStatus status, AgentGroupStatus group, SyncMember member, DateTimeOffset now)
    {
        Group = group.Group;
        Member = member;
        Report = group.Members.FirstOrDefault(m => m.MemberId == member.Id) ?? new AgentMemberStatus { MemberId = member.Id, State = member.State };
        var source = AgentStatusText.ServerName(status, Group.SourceServerId);
        Source = $"{source} · {Group.SourceDatabase}";
        Name = $"{AgentStatusText.ServerName(status, member.ServerId)} · {member.Database}";
        GroupDetail = $"{DirectionText} from {Source} · {IntervalText.ToLower(CultureInfo.CurrentCulture)}";
        NextRunText = Group.IsPaused ? "Paused" : Report.IsRunning ? "Running now" : AgentStatusText.Until(Report.NextRunUtc, now);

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
              (run.Conflicts > 0 ? $", {run.Conflicts} conflict(s)" : string.Empty);

    public string Duration { get; } = $"{run.Duration.TotalSeconds:0.0} s";
}

/// <summary>The Sync Engine's groups and destinations, as the Sync Agent reports them, with actions.</summary>
public sealed partial class SyncViewModel : ObservableObject, IPageViewModel
{
    private readonly SyncAgentService _agent;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private readonly ToastService _toast;
    private readonly QuickActions _actions;
    private readonly NavigationService _navigation;
    private readonly SyncConflictReader _conflicts;
    private readonly DispatcherTimer _timer;
    private int _historyVersion;
    private DateTimeOffset? _historyFor;

    public SyncViewModel(
        SyncAgentService agent,
        ServerCatalog catalog,
        WizardLauncher launcher,
        DialogService dialogs,
        ToastService toast,
        QuickActions actions,
        NavigationService navigation,
        SyncConflictReader conflicts)
    {
        _agent = agent;
        _catalog = catalog;
        _launcher = launcher;
        _dialogs = dialogs;
        _toast = toast;
        _actions = actions;
        _navigation = navigation;
        _conflicts = conflicts;
        View = CollectionViewSource.GetDefaultView(Items);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SyncDestinationRow.Group) + "." + nameof(SyncGroup.Id)));
        View.Filter = o => o is SyncDestinationRow r && (string.IsNullOrWhiteSpace(SearchText) ||
                                                         r.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                                         r.GroupTitle.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                                         r.Source.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));
        agent.Refreshed += (_, _) => Rebuild();

        // While the page is shown, check every few seconds so copies and syncs can be followed.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) =>
        {
            if (_navigation.Current != PageKind.Sync)
            {
                _timer.Stop();
                return;
            }

            await _agent.RefreshAsync();
        };
    }

    public SyncAgentService Agent => _agent;
    public ObservableCollection<SyncDestinationRow> Items { get; } = [];
    public ICollectionView View { get; }
    public ObservableCollection<SyncRunRow> History { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private SyncDestinationRow? _selected;

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private string? _historyError;

    [ObservableProperty]
    private bool _isLoadingHistory;

    public bool HasSelection => Selected is not null;

    /// <summary>The agent isn't running, so the page explains that instead of listing groups.</summary>
    public bool ShowAgentPanel => _agent.State is not (SyncAgentState.Running or SyncAgentState.Unknown);

    /// <summary>The agent runs but has no groups yet.</summary>
    public bool IsEmpty => _agent.IsRunning && Items.Count == 0;

    public bool HasItems => Items.Count > 0;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    partial void OnSelectedChanged(SyncDestinationRow? value)
    {
        _historyFor = null;
        History.Clear();
        _ = LoadHistoryAsync(value);
    }

    public async Task OnNavigatedToAsync()
    {
        Rebuild();
        await _agent.RefreshAsync();
        _timer.Start();
    }

    private void Rebuild()
    {
        var now = DateTimeOffset.UtcNow;
        var status = _agent.Status;
        var wanted = status is null
            ? []
            : status.Groups.SelectMany(g => g.Group.Members.Select(m => (Group: g, Member: m))).ToList();

        // Same destinations as before: update the rows in place. Otherwise rebuild the list.
        if (status is not null && wanted.Count == Items.Count && wanted.Select(w => (w.Group.Group.Id, w.Member.Id)).SequenceEqual(Items.Select(i => i.Key)))
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                Items[i].Update(status, wanted[i].Group, wanted[i].Member, now);
            }
        }
        else if (status is not null || _agent.State != SyncAgentState.Running)
        {
            var selectedKey = Selected?.Key;
            Items.Clear();
            foreach (var (group, member) in wanted)
            {
                Items.Add(SyncDestinationRow.Create(status!, group, member, now));
            }

            Selected = Items.FirstOrDefault(i => i.Key == selectedKey) ?? Items.FirstOrDefault();
        }

        OnPropertyChanged(nameof(ShowAgentPanel));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));

        // A finished run adds to the history.
        if (Selected is { } selected && selected.LastRun != _historyFor)
        {
            _ = LoadHistoryAsync(selected);
        }
    }

    private async Task LoadHistoryAsync(SyncDestinationRow? row)
    {
        var version = ++_historyVersion;
        if (row is null || !_agent.IsRunning)
        {
            return;
        }

        _historyFor = row.LastRun;
        IsLoadingHistory = History.Count == 0;
        try
        {
            var runs = await _agent.Client.GetHistoryAsync(row.Group.Id, row.Member.Id, 20);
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

    [RelayCommand]
    private Task RefreshAsync() => _agent.RefreshAsync();

    [RelayCommand]
    private Task NewSyncGroupAsync() => _launcher.NewSyncGroupAsync();

    [RelayCommand]
    private Task InstallAgentAsync() => _agent.InstallAsync();

    [RelayCommand]
    private Task StartAgentAsync() => _agent.StartAsync();

    [RelayCommand]
    private void OpenSettings() => _navigation.NavigateTo(PageKind.Settings);

    [RelayCommand]
    private Task SyncNowAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(c => c.SyncNowAsync(row.Group.Id, row.Member.Id), "Syncing now", $"{row.Name} syncs now.");

    [RelayCommand]
    private Task SyncGroupNowAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(c => c.SyncNowAsync(row.Group.Id), "Syncing now", $"Every destination of '{row.Group.Name}' syncs now.");

    [RelayCommand]
    private Task PauseAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : CallAgentAsync(c => c.SetPausedAsync(row.Group.Id, !row.IsPaused),
            row.IsPaused ? "Sync resumed" : "Sync paused",
            row.IsPaused
                ? $"'{row.Group.Name}' syncs again."
                : $"'{row.Group.Name}' stops syncing until you resume it. Changes are kept {row.Group.RetentionDays} day(s) at the source.");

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
            ? $"The tables in {row.Member.Database} are dropped, created again from the source's current definitions, and all rows are copied. Use this after columns changed at the source."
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

        await CallAgentAsync(c => c.ReinitializeAsync(row.Group.Id, row.Member.Id, recreateTables), "Copying the data again",
            $"The Sync Agent copies all the data to {row.Name} now.");
    }

    [RelayCommand]
    private Task AddDestinationsAsync(SyncDestinationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.AddSyncDestinationsAsync(row.Group);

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

        _dialogs.ShowSyncConflicts(new SyncConflictsViewModel(_conflicts, source, row.Group, Items.Where(i => i.Group.Id == row.Group.Id).ToList()));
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

        if (!await CallAgentAsync(c => c.SaveGroupAsync(group with { Members = group.Members.Where(m => m.Id != row.Member.Id).ToList() }, []),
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

        if (!await CallAgentAsync(c => c.DeleteGroupAsync(group.Id), null, null))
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
            await _agent.RefreshAsync();
            return;
        }

        await _actions.RunAsync(script, successMessage);
    }

    /// <summary>Sends a request to the agent; failures are shown, successes optionally toasted.</summary>
    private async Task<bool> CallAgentAsync(Func<AgentClient, Task> call, string? title, string? message)
    {
        try
        {
            await call(_agent.Client);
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
            await _agent.RefreshAsync();
        }
    }
}
