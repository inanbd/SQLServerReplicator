using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Abstractions;

namespace SqlServerReplicator.App.ViewModels;

public sealed record AttentionItem(HealthLevel Health, string Title, string Detail, PageKind Page)
{
    /// <summary>What a screen reader says for the item.</summary>
    public override string ToString() => $"{Title}. {Detail}";
}

/// <summary>The home page: overall health, things that need attention, and the main actions.</summary>
public sealed partial class DashboardViewModel : ObservableObject, IPageViewModel
{
    private readonly ServerCatalog _catalog;
    private readonly OverviewState _overview;
    private readonly WizardLauncher _launcher;
    private readonly NavigationService _navigation;
    private readonly IActivityLog _activity;

    public DashboardViewModel(ServerCatalog catalog, OverviewState overview, WizardLauncher launcher, NavigationService navigation, IActivityLog activity)
    {
        _catalog = catalog;
        _overview = overview;
        _launcher = launcher;
        _navigation = navigation;
        _activity = activity;
        overview.Updated += (_, _) => Rebuild();
        catalog.Changed += (_, _) => Rebuild();
    }

    public OverviewState Overview => _overview;

    public ObservableCollection<AttentionItem> Attention { get; } = [];
    public ObservableCollection<SubscriptionRow> Subscriptions { get; } = [];
    public ObservableCollection<ActivityEntry> RecentActivity { get; } = [];

    [ObservableProperty]
    private int _serverCount;

    [ObservableProperty]
    private int _publicationCount;

    [ObservableProperty]
    private int _subscriptionCount;

    /// <summary>Destinations of the Sync Agent's groups.</summary>
    [ObservableProperty]
    private int _syncCount;

    [ObservableProperty]
    private int _healthyCount;

    [ObservableProperty]
    private int _warningCount;

    [ObservableProperty]
    private int _errorCount;

    [ObservableProperty]
    private string _healthHeadline = "No replication yet";

    [ObservableProperty]
    private HealthLevel _overallHealth = HealthLevel.Unknown;

    /// <summary>No servers registered: show the welcome guide.</summary>
    public bool ShowWelcome => ServerCount == 0;

    /// <summary>Servers exist but nothing is replicated: point at the main wizard.</summary>
    public bool ShowGetStarted => ServerCount > 0 && PublicationCount == 0 && SubscriptionCount == 0 && SyncCount == 0 && !_overview.IsRefreshing;

    public bool ShowOverview => ServerCount > 0;

    public async Task OnNavigatedToAsync()
    {
        Rebuild();
        await LoadActivityAsync();
        if (_overview.Current.RetrievedAt == DateTimeOffset.MinValue && _catalog.Servers.Count > 0)
        {
            await _overview.RefreshAsync();
        }
    }

    private async Task LoadActivityAsync()
    {
        try
        {
            var recent = await _activity.GetRecentAsync(5);
            RecentActivity.Clear();
            foreach (var entry in recent)
            {
                RecentActivity.Add(entry);
            }
        }
        catch (Exception)
        {
            // Activity is informational only.
        }
    }

    private void Rebuild()
    {
        var overview = _overview.Current;
        ServerCount = _catalog.Servers.Count;
        PublicationCount = overview.Publications.Count;
        SubscriptionCount = overview.Subscriptions.Count;
        SyncCount = overview.Syncs.Count;

        var healths = overview.Publications.Select(p => p.Health)
            .Concat(overview.Subscriptions.Select(s => s.Health))
            .Concat(overview.Syncs.Select(s => s.Health))
            .ToList();
        var agentHealths = overview.RemoteAgents.Select(a => a.Health).Append(overview.SyncAgent?.Health ?? HealthLevel.Unknown).ToList();
        HealthyCount = healths.Count(h => h == HealthLevel.Healthy);
        WarningCount = healths.Count(h => h == HealthLevel.Warning) + agentHealths.Count(h => h == HealthLevel.Warning);
        ErrorCount = healths.Count(h => h == HealthLevel.Error) + overview.Problems.Count + agentHealths.Count(h => h == HealthLevel.Error);

        OverallHealth = ErrorCount > 0 ? HealthLevel.Error : WarningCount > 0 ? HealthLevel.Warning : healths.Count > 0 ? HealthLevel.Healthy : HealthLevel.Unknown;
        HealthHeadline = OverallHealth switch
        {
            HealthLevel.Error => ErrorCount == 1 ? "1 problem needs your attention" : $"{ErrorCount} problems need your attention",
            HealthLevel.Warning => WarningCount == 1 ? "Running, with 1 warning" : $"Running, with {WarningCount} warnings",
            HealthLevel.Healthy => "Everything is running smoothly",
            _ => "No replication yet",
        };

        Attention.Clear();
        foreach (var problem in overview.Problems)
        {
            Attention.Add(new AttentionItem(HealthLevel.Error, $"Can't reach {problem.ServerName}", problem.Message, PageKind.Servers));
        }

        foreach (var row in overview.Publications.Select(p => new PublicationRow(p)).Where(r => r.Health is HealthLevel.Error or HealthLevel.Warning))
        {
            Attention.Add(new AttentionItem(row.Health, $"Publication {row.Name} ({row.Location})",
                row.ErrorText ?? row.WarningText ?? row.StateText, PageKind.Publications));
        }

        foreach (var row in overview.Subscriptions.Select(s => new SubscriptionRow(s)).Where(r => r.Health is HealthLevel.Error or HealthLevel.Warning))
        {
            Attention.Add(new AttentionItem(row.Health, $"Subscription {row.Name}",
                row.ErrorText ?? row.WarningText ?? row.StateText, PageKind.Subscriptions));
        }

        if (overview.SyncAgent is { Health: HealthLevel.Error or HealthLevel.Warning } agent)
        {
            Attention.Add(new AttentionItem(agent.Health, "Sync Agent", agent.Message, PageKind.Sync));
        }

        foreach (var remote in overview.RemoteAgents.Where(a => a.Health is HealthLevel.Error or HealthLevel.Warning))
        {
            Attention.Add(new AttentionItem(remote.Health, $"Sync Agent '{remote.Name}'", remote.Message, PageKind.Settings));
        }

        foreach (var sync in overview.Syncs.Where(s => s.Health is HealthLevel.Error or HealthLevel.Warning))
        {
            var on = sync.AgentName is null ? string.Empty : $" (on {sync.AgentName})";
            Attention.Add(new AttentionItem(sync.Health, $"Sync '{sync.GroupName}' to {sync.Destination}{on}", sync.Error ?? sync.StateText, PageKind.Sync));
        }

        Subscriptions.Clear();
        foreach (var row in overview.Subscriptions
                     .Select(s => new SubscriptionRow(s))
                     .OrderByDescending(r => r.Health == HealthLevel.Error)
                     .ThenByDescending(r => r.Health == HealthLevel.Warning)
                     .Take(8))
        {
            Subscriptions.Add(row);
        }

        OnPropertyChanged(nameof(ShowWelcome));
        OnPropertyChanged(nameof(ShowGetStarted));
        OnPropertyChanged(nameof(ShowOverview));
    }

    [RelayCommand]
    private Task RefreshAsync() => _overview.RefreshAsync();

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (await _launcher.AddServerAsync() is not null)
        {
            _navigation.NavigateTo(PageKind.Servers);
        }
    }

    [RelayCommand]
    private Task ReplicateDatabasesAsync() => _launcher.ReplicateDatabasesAsync();

    [RelayCommand]
    private Task NewPublicationAsync() => _launcher.NewPublicationAsync();

    [RelayCommand]
    private Task NewSubscriptionAsync() => _launcher.NewSubscriptionAsync();

    [RelayCommand]
    private Task NewSyncGroupAsync() => _launcher.NewSyncGroupAsync();

    [RelayCommand]
    private void Open(AttentionItem? item) => _navigation.NavigateTo(item?.Page ?? PageKind.Subscriptions);

    [RelayCommand]
    private void OpenSubscriptions() => _navigation.NavigateTo(PageKind.Subscriptions);

    [RelayCommand]
    private void OpenActivity() => _navigation.NavigateTo(PageKind.Activity);
}
