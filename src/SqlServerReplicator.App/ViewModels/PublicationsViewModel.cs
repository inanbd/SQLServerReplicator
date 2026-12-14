using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>Every publication across all distributors, with actions.</summary>
public sealed partial class PublicationsViewModel : ObservableObject, IPageViewModel
{
    private readonly OverviewState _overview;
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly QuickActions _actions;

    public PublicationsViewModel(OverviewState overview, ServerCatalog catalog, WizardLauncher launcher, QuickActions actions)
    {
        _overview = overview;
        _catalog = catalog;
        _launcher = launcher;
        _actions = actions;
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

    public bool IsEmpty => Items.Count == 0;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    partial void OnSelectedChanged(PublicationRow? value)
    {
        SelectedSubscriptions.Clear();
        if (value is null)
        {
            return;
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
        Items.Clear();
        foreach (var publication in _overview.Current.Publications)
        {
            Items.Add(new PublicationRow(publication));
        }

        Selected = Items.FirstOrDefault(i => i.Status.Key == selectedKey) ?? Items.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private Task NewPublicationAsync() => _launcher.NewPublicationAsync();

    [RelayCommand]
    private Task AddSubscribersAsync(PublicationRow? row) =>
        row is null ? Task.CompletedTask : _launcher.NewSubscriptionAsync(_catalog.FindByName(row.Status.Publisher), row.Status.PublisherDatabase, row.Name);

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

        await _actions.RunAsync(MaintenanceScriptBuilder.StartAgentJob(ScriptTarget.For(distributor), job, "the Log Reader Agent"),
            "The Log Reader Agent started.");
    }

    [RelayCommand]
    private async Task StopLogReaderAsync(PublicationRow? row)
    {
        if (row?.Status.LogReaderAgentName is not { } job || _catalog.Find(row.Status.DistributorServerId) is not { } distributor)
        {
            return;
        }

        await _actions.RunAsync(MaintenanceScriptBuilder.StopAgentJob(ScriptTarget.For(distributor), job, "the Log Reader Agent"),
            "The Log Reader Agent stopped. Changes will queue up in the publication database's log until it starts again.",
            "Stop the Log Reader Agent?",
            "While it's stopped, no changes reach the distributor and the transaction log of the publication database can't be truncated.",
            "Stop agent");
    }

    [RelayCommand]
    private async Task DeleteAsync(PublicationRow? row)
    {
        if (row is null || _actions.RequireServer(row.Status.Publisher, "remove this publication") is not { } publisher)
        {
            return;
        }

        await _actions.RunAsync(
            MaintenanceScriptBuilder.DropPublication(ScriptTarget.For(publisher), row.Status.PublisherDatabase, row.Name, row.Status.Type),
            $"Publication '{row.Name}' and its subscriptions were removed.",
            $"Remove publication '{row.Name}'?",
            $"This stops replication of {row.Location} to all {row.SubscriptionText}. The copied data stays in the subscriber databases, but it will no longer be updated.\n\nThis can't be undone.",
            "Remove publication",
            destructive: true);
    }
}
