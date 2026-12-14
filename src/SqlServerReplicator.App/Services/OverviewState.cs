using System.Windows.Threading;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The latest replication health across all servers. One refresh feeds the dashboard,
/// publications and subscriptions pages, and it refreshes itself on a timer.
/// </summary>
public sealed partial class OverviewState : ObservableObject
{
    private readonly ReplicationOverviewService _service;
    private readonly ServerCatalog _catalog;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _refreshCts;

    public OverviewState(ReplicationOverviewService service, ServerCatalog catalog)
    {
        _service = service;
        _catalog = catalog;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += async (_, _) => await RefreshAsync();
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

    public async Task RefreshAsync()
    {
        if (IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var servers = _catalog.Servers.ToList();
            Current = await Task.Run(() => _service.GetOverviewAsync(servers, _refreshCts.Token));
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
