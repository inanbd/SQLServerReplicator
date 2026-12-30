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
public sealed partial class SyncDestinationRow : ObservableObject
{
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

    public (Guid GroupId, Guid MemberId) Key => (Group.Id, Member.Id);

    public string GroupTitle => Group.IsPaused ? $"{Group.Name} (paused)" : Group.Name;
    public string GroupDetail { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public string Source { get; private set; } = string.Empty;
    public HealthLevel Health => AgentStatusText.Health(Group, Report);
    public string StateText => AgentStatusText.State(Group, Report);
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
    public DateTimeOffset? LastSuccess => Report.LastSuccessUtc;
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

    /// <summary>What the group copies besides the rows, and where this destination's copies stand.</summary>
    public string ObjectsText =>
        !Group.CopiesObjects ? "Tables and rows only"
        : Report.Objects is { } objects ? objects.Headline
        : Report.State == SyncMemberState.Ready ? "Checked on the next run"
        : "Copied after the first copy of the data";

    public string? ObjectsDetail => Group.Objects is { IsEmpty: false } options
        ? $"Copies {options.Describe()}." + (Report.Objects is { } objects ? $" Last checked {objects.CheckedUtc.ToLocalTime():g}." : string.Empty)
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
        var source = AgentStatusText.ServerName(status, Group.SourceServerId);
        Source = $"{source} · {Group.SourceDatabase}";
        Name = $"{AgentStatusText.ServerName(status, member.ServerId)} · {member.Database}";
        GroupDetail = $"{DirectionText} from {Source} · {IntervalText.ToLower(CultureInfo.CurrentCulture)}";
        if (showAgent)
        {
            GroupDetail = $"On {(agent.RemoteId is null ? "this computer" : agent.Name)} · {GroupDetail}";
        }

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

/// <summary>The Sync Engine's groups and destinations, as the Sync Agents report them, with actions.</summary>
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
    private readonly DispatcherTimer _timer;
    private int _historyVersion;
    private DateTimeOffset? _historyFor;

    public SyncViewModel(
        AgentDirectory agents,
        ServerCatalog catalog,
        WizardLauncher launcher,
        DialogService dialogs,
        ToastService toast,
        QuickActions actions,
        NavigationService navigation,
        SyncConflictReader conflicts)
    {
        _agents = agents;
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
        agents.Refreshed += (_, _) => Rebuild();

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

    /// <summary>No agent runs (and none on other servers is set up), so the page explains that instead of listing groups.</summary>
    public bool ShowAgentPanel => !_agents.HasRemote && Agent.State is not (SyncAgentState.Running or SyncAgentState.Unknown);

    /// <summary>An agent runs but has no groups yet.</summary>
    public bool IsEmpty => (Agent.IsRunning || _agents.HasRemote) && Items.Count == 0;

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
        await _agents.RefreshAsync();
        _timer.Start();
    }

    private void Rebuild()
    {
        var now = DateTimeOffset.UtcNow;
        var showAgent = _agents.HasRemote;
        var wanted = _agents.All
            .Where(a => a.Status is not null)
            .SelectMany(a => a.Status!.Groups.SelectMany(g => g.Group.Members.Select(m => (Agent: a, Status: a.Status!, Group: g, Member: m))))
            .ToList();

        // Same destinations as before: update the rows in place. Otherwise rebuild the list.
        if (wanted.Count == Items.Count && wanted.Select(w => (w.Group.Group.Id, w.Member.Id)).SequenceEqual(Items.Select(i => i.Key)))
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                Items[i].Update(wanted[i].Agent, wanted[i].Status, wanted[i].Group, wanted[i].Member, now, showAgent);
            }
        }
        else
        {
            var selectedKey = Selected?.Key;
            var wasEmpty = Items.Count == 0;
            Items.Clear();
            foreach (var (agent, status, group, member) in wanted)
            {
                Items.Add(SyncDestinationRow.Create(agent, status, group, member, now, showAgent));
            }

            Selected = ListSelection.Restore<SyncDestinationRow>(View, wasEmpty, i => i.Key == selectedKey);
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

    [RelayCommand]
    private Task RefreshAsync() => _agents.RefreshAsync();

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
        if (paused && SyncEditHelpers.OutdatedVersion(row.Agent) is { } version)
        {
            _dialogs.ShowMessage($"{SyncEditHelpers.AgentName(row.Agent)} is version {version}",
                $"Pausing a single destination needs version {SyncGroupRules.MinimumEditAgentVersion} or later. Update it in Settings, or pause the whole group.");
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

        _dialogs.ShowSyncConflicts(new SyncConflictsViewModel(_dialogs, _conflicts, source, row.Group, Items.Where(i => i.Group.Id == row.Group.Id).ToList()));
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
