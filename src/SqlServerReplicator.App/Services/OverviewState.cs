using System.Windows.Threading;
using SqlServerReplicator.Core.Monitoring;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The latest replication health across all servers, plus the Sync Agents' groups. One refresh
/// feeds the dashboard, publications, subscriptions and sync pages, and it refreshes itself on a timer.
/// </summary>
public sealed partial class OverviewState : ObservableObject
{
    private readonly ReplicationOverviewService _service;
    private readonly ServerCatalog _catalog;
    private readonly AgentDirectory _agents;
    private readonly DispatcherTimer _timer;
    private readonly SharedRefresh _refresh;
    private CancellationTokenSource? _refreshCts;

    public OverviewState(ReplicationOverviewService service, ServerCatalog catalog, AgentDirectory agents)
    {
        _service = service;
        _catalog = catalog;
        _agents = agents;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _refresh = new SharedRefresh(ReadAsync);
        _timer.Tick += async (_, _) =>
        {
            if (!_refresh.IsRunning)
            {
                await RefreshAsync();
            }
        };
    }

    [ObservableProperty]
    private ReplicationOverview _current = ReplicationOverview.Empty;

    [ObservableProperty]
    private bool _isRefreshing;

    public event EventHandler? Updated;

    public void SetAutoRefresh(int seconds)
    {
        _timer.Stop();
        if (seconds > 0)
        {
            _timer.Interval = TimeSpan.FromSeconds(seconds);
            _timer.Start();
        }
    }

    /// <summary>Reads everything again. What changed just before this call is in the result, also when a refresh was already running.</summary>
    public Task RefreshAsync() => _refresh.RunAsync();

    private async Task ReadAsync()
    {
        IsRefreshing = true;
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var servers = _catalog.Servers.ToList();
            var replication = Task.Run(() => _service.GetOverviewAsync(servers, _refreshCts.Token));
            await _agents.RefreshAsync(_refreshCts.Token);
            var (syncs, local, remote) = _agents.Health();
            Current = await replication with { Syncs = syncs, Backups = _agents.Local.Backups, SyncAgent = local, RemoteAgents = remote };
        }
        catch (OperationCanceledException)
        {
            // A timed-out refresh keeps the previous data; the next tick tries again.
        }
        finally
        {
            IsRefreshing = false;
            Updated?.Invoke(this, EventArgs.Empty);
        }
    }
}
