using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>Every subscription across all distributors, with actions.</summary>
public sealed partial class SubscriptionsViewModel : ObservableObject, IPageViewModel
{
    private readonly OverviewState _overview;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly QuickActions _actions;
    private readonly ReplicationDetailsReader _detailsReader;
    private int _detailsVersion;

    public SubscriptionsViewModel(OverviewState overview, ServerCatalog catalog, WizardLauncher launcher, QuickActions actions,
        ReplicationDetailsReader detailsReader)
    {
        _overview = overview;
        _catalog = catalog;
        _launcher = launcher;
        _actions = actions;
        _detailsReader = detailsReader;
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is SubscriptionRow r && (string.IsNullOrWhiteSpace(SearchText) ||
                                                      r.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                                                      r.Source.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        overview.Updated += (_, _) => Rebuild();
    }

    public OverviewState Overview => _overview;
    public ObservableCollection<SubscriptionRow> Items { get; } = [];
    public ICollectionView View { get; }

    [ObservableProperty]
    private SubscriptionRow? _selected;

    [ObservableProperty]
    private string? _searchText;

    /// <summary>Pending commands, agent history and merge sessions of the selected subscription.</summary>
    [ObservableProperty]
    private SubscriptionDetails? _details;

    [ObservableProperty]
    private bool _isLoadingDetails;

    [ObservableProperty]
    private string? _detailsError;

    /// <summary>The delivery delay over the recent agent history, oldest first; null when there is nothing to draw.</summary>
    [ObservableProperty]
    private PointCollection? _latencyPoints;

    [ObservableProperty]
    private string? _latencySummary;

    public bool IsEmpty => Items.Count == 0;

    private bool _isRebuilding;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    // The overview refresh replaces the rows; the details are reloaded then too, without clearing them first.
    partial void OnSelectedChanged(SubscriptionRow? oldValue, SubscriptionRow? newValue)
    {
        if (!_isRebuilding)
        {
            _ = LoadDetailsAsync(newValue, clear: oldValue?.Status.Key != newValue?.Status.Key);
        }
    }

    private async Task LoadDetailsAsync(SubscriptionRow? row, bool clear)
    {
        var version = ++_detailsVersion;
        if (clear)
        {
            Details = null;
            DetailsError = null;
            ShowLatency(null);
        }

        if (row is null || _catalog.Find(row.Status.DistributorServerId) is not { } distributor)
        {
            IsLoadingDetails = false;
            return;
        }

        IsLoadingDetails = Details is null;
        try
        {
            var details = await Task.Run(() => _detailsReader.GetSubscriptionDetailsAsync(distributor, row.Status));
            if (version == _detailsVersion)
            {
                Details = details;
                DetailsError = null;
                ShowLatency(details);
            }
        }
        catch (Exception ex)
        {
            if (version == _detailsVersion)
            {
                DetailsError = SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }
        finally
        {
            if (version == _detailsVersion)
            {
                IsLoadingDetails = false;
            }
        }
    }

    private void ShowLatency(SubscriptionDetails? details)
    {
        var values = details?.History
            .Where(h => h.LatencyMilliseconds is not null)
            .Reverse()
            .Select(h => h.LatencyMilliseconds!.Value)
            .ToList() ?? [];
        if (values.Count < 2)
        {
            LatencyPoints = null;
            LatencySummary = null;
            return;
        }

        var highest = values.Max();
        LatencySummary = highest == 0
            ? $"No delay in the last {values.Count} agent reports."
            : $"Latest {FormatMilliseconds(values[^1])} · highest {FormatMilliseconds(highest)} over the last {values.Count} agent reports.";

        // A flat line has no height to stretch, so only draw when the delay varies.
        if (values.Distinct().Count() < 2)
        {
            LatencyPoints = null;
            return;
        }

        var points = new PointCollection(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            points.Add(new Point(i, highest - values[i]));
        }

        points.Freeze();
        LatencyPoints = points;
    }

    private static string FormatMilliseconds(int milliseconds) =>
        milliseconds < 1000 ? $"{milliseconds} ms" : MonitorText.FormatLatency(milliseconds / 1000);

    [RelayCommand]
    private Task RefreshDetailsAsync() => LoadDetailsAsync(Selected, clear: false);

    public async Task OnNavigatedToAsync()
    {
        Rebuild();
        if (_overview.Current.RetrievedAt == DateTimeOffset.MinValue && _catalog.Servers.Count > 0)
        {
            await _overview.RefreshAsync();
        }
    }

    /// <summary>Selects a subscription, for another page that is about to open this one.</summary>
    public void Show(string key)
    {
        SearchText = null;
        Rebuild();
        Selected = Items.FirstOrDefault(i => i.Status.Key == key) ?? Selected;
    }

    private void Rebuild()
    {
        var selectedKey = Selected?.Status.Key;
        var wasEmpty = Items.Count == 0;

        // Emptying the list makes it select nothing for a moment, which isn't a choice of the user's.
        _isRebuilding = true;
        Items.Clear();
        foreach (var subscription in _overview.Current.Subscriptions)
        {
            Items.Add(new SubscriptionRow(subscription));
        }

        Selected = ListSelection.Restore<SubscriptionRow>(View, wasEmpty, i => i.Status.Key == selectedKey);
        _isRebuilding = false;
        _ = LoadDetailsAsync(Selected, clear: selectedKey != Selected?.Status.Key);
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private Task NewSubscriptionAsync() => _launcher.NewSubscriptionAsync();

    [RelayCommand]
    private Task StartSyncAsync(SubscriptionRow? row) => ControlAgentAsync(row, start: true);

    [RelayCommand]
    private Task StopSyncAsync(SubscriptionRow? row) => ControlAgentAsync(row, start: false);

    /// <summary>
    /// Push agents are jobs on the distributor, named as the monitor reports them. Pull agents are
    /// jobs on the subscriber, found through the subscription's metadata in the subscriber database.
    /// </summary>
    private async Task ControlAgentAsync(SubscriptionRow? row, bool start)
    {
        if (row is null)
        {
            return;
        }

        var status = row.Status;
        var agent = status.Type.SubscriptionAgentName();
        ReplicationScript script;
        if (status.Kind == SubscriptionKind.Pull)
        {
            if (_actions.RequireServer(status.Subscriber, "control a pull subscription's agent") is not { } subscriber)
            {
                return;
            }

            var target = ScriptTarget.For(subscriber);
            script = start
                ? MaintenanceScriptBuilder.StartPullAgent(target, status.SubscriberDatabase, status.Publisher, status.PublisherDatabase, status.Publication, status.Type)
                : MaintenanceScriptBuilder.StopPullAgent(target, status.SubscriberDatabase, status.Publisher, status.PublisherDatabase, status.Publication, status.Type);
        }
        else
        {
            if (status.AgentName is not { } job || _catalog.Find(status.DistributorServerId) is not { } distributor)
            {
                return;
            }

            script = start
                ? MaintenanceScriptBuilder.StartAgentJob(ScriptTarget.For(distributor), job, $"synchronization for {row.Name}")
                : MaintenanceScriptBuilder.StopAgentJob(ScriptTarget.For(distributor), job, $"synchronization for {row.Name}");
        }

        await _actions.RunAsync(script, start
            ? $"The {agent} started."
            : status.Type == ReplicationType.Merge
                ? $"The {agent} stopped. Changes on both sides are kept and exchanged when it starts again."
                : $"The {agent} stopped. Changes are kept at the distributor until it starts again.");
    }

    [RelayCommand]
    private async Task ReinitializeAsync(SubscriptionRow? row)
    {
        if (row is null || _actions.RequireServer(row.Status.Publisher, "reinitialize this subscription") is not { } publisher)
        {
            return;
        }

        await _actions.RunAsync(
            MaintenanceScriptBuilder.Reinitialize(ScriptTarget.For(publisher), row.Status.PublisherDatabase, row.Status.Publication,
                row.Status.Subscriber, row.Status.SubscriberDatabase, row.Status.Type),
            "A new snapshot is being created. The subscriber will be reloaded when it's ready.",
            $"Reinitialize {row.Name}?",
            row.Status.Type == ReplicationType.Merge
                ? "Changes made at the subscriber are sent to the publisher first; then the subscriber's copy of the published tables is replaced with a fresh snapshot. Use this to recover from errors or data differences."
                : "The subscriber's copy of the published tables will be replaced with a fresh snapshot. Any changes made directly at the subscriber are lost. Use this to recover from errors or data differences.",
            "Reinitialize",
            destructive: true);
    }

    [RelayCommand]
    private async Task DeleteAsync(SubscriptionRow? row)
    {
        if (row is null || _actions.RequireServer(row.Status.Publisher, "remove this subscription") is not { } publisher)
        {
            return;
        }

        var subscriber = _catalog.FindByName(row.Status.Subscriber);
        if (row.Status.Kind == SubscriptionKind.Pull && subscriber is null)
        {
            _actions.RequireServer(row.Status.Subscriber, "remove a pull subscription");
            return;
        }

        await _actions.RunAsync(
            MaintenanceScriptBuilder.DropSubscription(ScriptTarget.For(publisher), row.Status.Publisher, row.Status.PublisherDatabase,
                row.Status.Publication, row.Status.Subscriber, row.Status.SubscriberDatabase, row.Status.Kind,
                subscriber is null ? null : ScriptTarget.For(subscriber), row.Status.Type),
            $"The subscription {row.Name} was removed.",
            $"Remove subscription {row.Name}?",
            "Replication to this database stops. The data already copied stays in the subscriber database but is no longer updated.\n\nThis can't be undone.",
            "Remove subscription",
            destructive: true);
    }
}
