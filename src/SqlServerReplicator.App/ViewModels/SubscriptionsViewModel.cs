using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>Every subscription across all distributors, with actions.</summary>
public sealed partial class SubscriptionsViewModel : ObservableObject, IPageViewModel
{
    private readonly OverviewState _overview;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly QuickActions _actions;

    public SubscriptionsViewModel(OverviewState overview, ServerCatalog catalog, WizardLauncher launcher, QuickActions actions)
    {
        _overview = overview;
        _catalog = catalog;
        _launcher = launcher;
        _actions = actions;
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

    public bool IsEmpty => Items.Count == 0;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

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
        Items.Clear();
        foreach (var subscription in _overview.Current.Subscriptions)
        {
            Items.Add(new SubscriptionRow(subscription));
        }

        Selected = Items.FirstOrDefault(i => i.Status.Key == selectedKey) ?? Items.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Push agents run on the distributor; pull agents run on the subscriber.</summary>
    private ServerRegistration? AgentServer(SubscriptionRow row) =>
        row.Status.Kind == SubscriptionKind.Pull
            ? _actions.RequireServer(row.Status.Subscriber, "control a pull subscription's agent")
            : _catalog.Find(row.Status.DistributorServerId);

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private Task NewSubscriptionAsync() => _launcher.NewSubscriptionAsync();

    [RelayCommand]
    private async Task StartSyncAsync(SubscriptionRow? row)
    {
        if (row?.Status.AgentName is not { } job || AgentServer(row) is not { } server)
        {
            return;
        }

        await _actions.RunAsync(MaintenanceScriptBuilder.StartAgentJob(ScriptTarget.For(server), job, $"synchronization for {row.Name}"),
            "The Distribution Agent started.");
    }

    [RelayCommand]
    private async Task StopSyncAsync(SubscriptionRow? row)
    {
        if (row?.Status.AgentName is not { } job || AgentServer(row) is not { } server)
        {
            return;
        }

        await _actions.RunAsync(MaintenanceScriptBuilder.StopAgentJob(ScriptTarget.For(server), job, $"synchronization for {row.Name}"),
            "The Distribution Agent stopped. Changes are kept at the distributor until it starts again.");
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
                row.Status.Subscriber, row.Status.SubscriberDatabase),
            "A new snapshot is being created. The subscriber will be reloaded when it's ready.",
            $"Reinitialize {row.Name}?",
            "The subscriber's copy of the published tables will be replaced with a fresh snapshot. Any changes made directly at the subscriber are lost. Use this to recover from errors or data differences.",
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
                subscriber is null ? null : ScriptTarget.For(subscriber)),
            $"The subscription {row.Name} was removed.",
            $"Remove subscription {row.Name}?",
            "Replication to this database stops. The data already copied stays in the subscriber database but is no longer updated.\n\nThis can't be undone.",
            "Remove subscription",
            destructive: true);
    }
}
