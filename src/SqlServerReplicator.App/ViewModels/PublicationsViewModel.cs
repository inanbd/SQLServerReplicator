using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>Every publication across all distributors, with actions.</summary>
public sealed partial class PublicationsViewModel : ObservableObject, IPageViewModel
{
    private readonly OverviewState _overview;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly QuickActions _actions;
    private readonly ServerInspector _inspector;
    private readonly DialogService _dialogs;
    private readonly ReplicationDetailsReader _details;
    private CancellationTokenSource? _measurement;
    private int _historyVersion;

    /// <summary>How long "Measure delay" waits for the token before reporting where it got stuck.</summary>
    private static readonly TimeSpan MeasureTimeout = TimeSpan.FromSeconds(90);

    public PublicationsViewModel(OverviewState overview, ServerCatalog catalog, WizardLauncher launcher, QuickActions actions,
        ServerInspector inspector, DialogService dialogs, ReplicationDetailsReader details)
    {
        _overview = overview;
        _catalog = catalog;
        _launcher = launcher;
        _actions = actions;
        _inspector = inspector;
        _dialogs = dialogs;
        _details = details;
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is PublicationRow r && (string.IsNullOrWhiteSpace(SearchText) ||
                                                     r.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                                                     r.Location.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        overview.Updated += (_, _) => Rebuild();
    }

    public OverviewState Overview => _overview;
    public ObservableCollection<PublicationRow> Items { get; } = [];
    public ObservableCollection<SubscriptionRow> SelectedSubscriptions { get; } = [];
    public ICollectionView View { get; }

    [ObservableProperty]
    private PublicationRow? _selected;

    [ObservableProperty]
    private string? _searchText;

    /// <summary>The selected peer-to-peer publication as its node sees it; null for other publications.</summary>
    [ObservableProperty]
    private PeerTopology? _topology;

    [ObservableProperty]
    private string? _topologyError;

    [ObservableProperty]
    private bool _isLoadingTopology;

    /// <summary>The legs of the last tracer token's trip.</summary>
    public ObservableCollection<TracerTokenStep> DelaySteps { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MeasureDelayCommand))]
    private bool _isMeasuringDelay;

    [ObservableProperty]
    private string? _delaySummary;

    [ObservableProperty]
    private string? _delayError;

    /// <summary>Recent history of the Log Reader Agent (transactional) or the Snapshot Agent (the others).</summary>
    [ObservableProperty]
    private IReadOnlyList<AgentHistoryEntry> _history = [];

    [ObservableProperty]
    private string? _historyTitle;

    [ObservableProperty]
    private string? _historyError;

    [ObservableProperty]
    private bool _isLoadingHistory;

    public bool IsEmpty => Items.Count == 0;

    private bool _isRebuilding;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    partial void OnSelectedChanged(PublicationRow? oldValue, PublicationRow? newValue)
    {
        if (!_isRebuilding)
        {
            ShowSelected(oldValue?.Status.Key, newValue);
        }
    }

    private void ShowSelected(string? previousKey, PublicationRow? value)
    {
        SelectedSubscriptions.Clear();
        Topology = null;
        TopologyError = null;
        if (previousKey != value?.Status.Key)
        {
            // A refresh replaces the row with an equal one; only a different publication ends the measurement.
            StopMeasuring();
            History = [];
            HistoryError = null;
        }

        if (value is null)
        {
            HistoryTitle = null;
            return;
        }

        HistoryTitle = value.IsTransactional ? "Log Reader Agent history" : "Snapshot Agent history";
        _ = LoadHistoryAsync(value);

        if (value.IsPeerToPeer)
        {
            _ = LoadTopologyAsync(value);
        }

        foreach (var sub in _overview.Current.Subscriptions.Where(s =>
                     string.Equals(s.Publisher, value.Status.Publisher, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(s.PublisherDatabase, value.Status.PublisherDatabase, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(s.Publication, value.Status.Publication, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedSubscriptions.Add(new SubscriptionRow(sub));
        }
    }

    public async Task OnNavigatedToAsync()
    {
        Rebuild();
        if (_overview.Current.RetrievedAt == DateTimeOffset.MinValue && _catalog.Servers.Count > 0)
        {
            await _overview.RefreshAsync();
        }
    }

    private void Rebuild()
    {
        var selectedKey = Selected?.Status.Key;
        var wasEmpty = Items.Count == 0;

        // Emptying the list makes it select nothing for a moment, which isn't a choice of the user's.
        _isRebuilding = true;
        Items.Clear();
        foreach (var publication in _overview.Current.Publications)
        {
            Items.Add(new PublicationRow(publication));
        }

        Selected = ListSelection.Restore<PublicationRow>(View, wasEmpty, i => i.Status.Key == selectedKey);
        _isRebuilding = false;
        ShowSelected(selectedKey, Selected);
        OnPropertyChanged(nameof(IsEmpty));
    }

    private async Task LoadTopologyAsync(PublicationRow row)
    {
        if (_catalog.FindByName(row.Status.Publisher) is not { } server)
        {
            TopologyError = $"Register {row.Status.Publisher} on the Servers page to see this node's topology.";
            return;
        }

        IsLoadingTopology = true;
        try
        {
            var topology = await Task.Run(() => _inspector.GetPeerTopologyAsync(server, row.Status.PublisherDatabase, row.Name));
            if (Selected == row)
            {
                Topology = topology;
            }
        }
        catch (Exception ex)
        {
            if (Selected == row)
            {
                TopologyError = SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }
        finally
        {
            IsLoadingTopology = false;
        }
    }

    private async Task LoadHistoryAsync(PublicationRow row)
    {
        var version = ++_historyVersion;
        var agent = row.IsTransactional ? row.Status.LogReaderAgentName : row.Status.SnapshotAgentName;
        if (agent is null)
        {
            History = [];
            return;
        }

        if (_catalog.Find(row.Status.DistributorServerId) is not { } distributor)
        {
            return;
        }

        IsLoadingHistory = true;
        try
        {
            var kind = row.IsTransactional ? AgentKind.LogReader : AgentKind.Snapshot;
            var history = await Task.Run(() => _details.GetAgentHistoryAsync(distributor, row.Status.DistributionDatabase, kind, agent));
            if (version == _historyVersion)
            {
                History = history;
                HistoryError = null;
            }
        }
        catch (Exception ex)
        {
            if (version == _historyVersion)
            {
                HistoryError = SqlErrorTranslator.ToFriendlyMessage(ex);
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

    private void StopMeasuring()
    {
        _measurement?.Cancel();
        _measurement = null;
        IsMeasuringDelay = false;
        DelaySteps.Clear();
        DelaySummary = null;
        DelayError = null;
    }

    private bool CanMeasureDelay(PublicationRow? row) => !IsMeasuringDelay;

    /// <summary>
    /// Writes a tracer token into the publication and follows it to the distributor and each subscriber,
    /// which measures the real delay instead of the agents' estimate.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMeasureDelay))]
    private async Task MeasureDelayAsync(PublicationRow? row)
    {
        if (row is not { IsTransactional: true } || _actions.RequireServer(row.Status.Publisher, "measure the delay") is not { } publisher)
        {
            return;
        }

        StopMeasuring();
        var cts = _measurement = new CancellationTokenSource();
        var database = row.Status.PublisherDatabase;
        var publication = row.Name;
        var expected = row.SubscriptionCount;
        IsMeasuringDelay = true;
        DelaySummary = "Sending a tracer token…";
        try
        {
            var id = await Task.Run(() => _details.PostTracerTokenAsync(publisher, database, publication, cts.Token));
            var clock = Stopwatch.StartNew();
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
                var result = await Task.Run(() => _details.GetTracerTokenAsync(publisher, database, publication, id, cts.Token));
                var gaveUp = clock.Elapsed >= MeasureTimeout;
                cts.Token.ThrowIfCancellationRequested();
                DelaySteps.Clear();
                foreach (var step in result.Describe(row.Status.Publisher, gaveUp))
                {
                    DelaySteps.Add(step);
                }

                DelaySummary = result.Summarize(expected, clock.Elapsed, gaveUp);
                if (gaveUp || result.IsComplete(expected))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_measurement == cts)
            {
                DelaySummary = null;
                DelayError = SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }
        finally
        {
            if (_measurement == cts)
            {
                _measurement = null;
                IsMeasuringDelay = false;
            }

            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task RefreshHistoryAsync()
    {
        if (Selected is { } row)
        {
            await LoadHistoryAsync(row);
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private Task NewPeerToPeerAsync() => _launcher.NewPeerToPeerAsync();

    [RelayCommand]
    private Task NewPublicationAsync() => _launcher.NewPublicationAsync();

    [RelayCommand]
    private Task AddSubscribersAsync(PublicationRow? row) =>
        row is not { CanAddSubscribers: true } ? Task.CompletedTask : _launcher.NewSubscriptionAsync(_catalog.FindByName(row.Status.Publisher), row.Status.PublisherDatabase, row.Name);

    [RelayCommand]
    private Task AddNodesAsync(PublicationRow? row)
    {
        if (row is not { IsPeerToPeer: true } || _actions.RequireServer(row.Status.Publisher, "add nodes to this topology") is not { } publisher)
        {
            return Task.CompletedTask;
        }

        return _launcher.AddPeerNodesAsync(publisher, row.Status.PublisherDatabase, row.Name);
    }

    [RelayCommand]
    private Task ChangeTablesAsync(PublicationRow? row)
    {
        if (row is not { CanChangeTables: true } || _actions.RequireServer(row.Status.Publisher, "change this publication") is not { } publisher)
        {
            return Task.CompletedTask;
        }

        return _launcher.EditPublicationAsync(publisher, row.Status.PublisherDatabase, row.Name, row.Status.Type);
    }

    [RelayCommand]
    private void ViewConflicts(PublicationRow? row)
    {
        if (row is not { IsMerge: true } || _actions.RequireServer(row.Status.Publisher, "read the conflicts of this publication") is not { } publisher)
        {
            return;
        }

        _launcher.ShowConflicts(publisher, row.Status.PublisherDatabase, row.Name);
    }

    [RelayCommand]
    private async Task GenerateSnapshotAsync(PublicationRow? row)
    {
        if (row is null || _actions.RequireServer(row.Status.Publisher, "create a snapshot") is not { } publisher)
        {
            return;
        }

        await _actions.RunAsync(
            MaintenanceScriptBuilder.GenerateSnapshot(ScriptTarget.For(publisher), row.Status.PublisherDatabase, row.Name),
            "The Snapshot Agent started. Subscribers waiting for initialization will receive it automatically.");
    }

    [RelayCommand]
    private async Task StartLogReaderAsync(PublicationRow? row)
    {
        if (row?.Status.LogReaderAgentName is not { } job || _catalog.Find(row.Status.DistributorServerId) is not { } distributor)
        {
            return;
        }

        await _actions.RunAsync(MaintenanceScriptBuilder.StartAgentJob(ScriptTarget.For(distributor), job, $"the Log Reader Agent of {row.Status.PublisherDatabase}"),
            "The Log Reader Agent started.");
    }

    [RelayCommand]
    private async Task StopLogReaderAsync(PublicationRow? row)
    {
        if (row?.Status.LogReaderAgentName is not { } job || _catalog.Find(row.Status.DistributorServerId) is not { } distributor)
        {
            return;
        }

        await _actions.RunAsync(MaintenanceScriptBuilder.StopAgentJob(ScriptTarget.For(distributor), job, $"the Log Reader Agent of {row.Status.PublisherDatabase}"),
            "The Log Reader Agent stopped. Changes will queue up in the publication database's log until it starts again.",
            $"Stop the Log Reader Agent of {row.Status.PublisherDatabase}?",
            $"It reads the changes for every publication of {row.Location}. While it's stopped, none of their subscribers get new changes, and the database's transaction log can't be truncated, so it keeps growing.",
            "Stop agent");
    }

    [RelayCommand]
    private async Task DeleteAsync(PublicationRow? row)
    {
        if (row is null || _actions.RequireServer(row.Status.Publisher, "remove this publication") is not { } publisher)
        {
            return;
        }

        if (row.IsPeerToPeer)
        {
            await RemoveNodeAsync(row, publisher);
            return;
        }

        await _actions.RunAsync(
            MaintenanceScriptBuilder.DropPublication(ScriptTarget.For(publisher), row.Status.PublisherDatabase, row.Name, row.Status.Type),
            $"Publication '{row.Name}' and its subscriptions were removed.",
            $"Remove publication '{row.Name}'?",
            (row.Status.SubscriptionCount == 0
                ? $"This stops {row.Location} from being published. It has no subscribers."
                : $"This stops replication of {row.Location} to {(row.Status.SubscriptionCount == 1 ? "its subscriber" : $"all {row.SubscriptionText}")}. The copied data stays in the subscriber databases, but it will no longer be updated.") +
            "\n\nThis can't be undone.",
            "Remove publication",
            destructive: true);
    }

    /// <summary>
    /// Takes a peer-to-peer node out of its topology. The other nodes are changed too when they are
    /// registered; the confirmation names the ones that aren't.
    /// </summary>
    private async Task RemoveNodeAsync(PublicationRow row, ServerRegistration publisher)
    {
        PeerTopology? topology;
        try
        {
            topology = await Task.Run(() => _inspector.GetPeerTopologyAsync(publisher, row.Status.PublisherDatabase, row.Name));
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Couldn't read the topology", SqlErrorTranslator.ToFriendlyMessage(ex));
            return;
        }

        var peers = (topology?.Peers ?? [])
            .Select(p => (Peer: p, Server: _catalog.FindByName(p.Server) is { } s ? ScriptTarget.For(s) : null))
            .ToList();
        var unknown = peers.Where(p => p.Server is null).Select(p => p.Peer.DisplayName).ToList();
        var node = $"{row.Status.Publisher}.{row.Status.PublisherDatabase}";
        var message =
            $"{node} stops sending its changes to the other nodes, and they stop sending theirs to it. The data in {row.Status.PublisherDatabase} stays as it is." +
            (unknown.Count > 0
                ? $"\n\nThese nodes aren't registered in this app, so their link to {node} must be removed there: {string.Join(", ", unknown)}."
                : string.Empty) +
            "\n\nThis can't be undone.";
        await _actions.RunAsync(
            PeerToPeerScriptBuilder.RemoveNode(ScriptTarget.For(publisher), row.Status.Publisher, row.Status.PublisherDatabase, row.Name, peers),
            $"{node} was removed from '{row.Name}'.",
            $"Remove {node} from '{row.Name}'?",
            message,
            "Remove node",
            destructive: true);
    }
}
