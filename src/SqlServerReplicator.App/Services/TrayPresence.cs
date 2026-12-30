using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using SqlServerReplicator.Core.Alerts;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// When the notification-area icon shows and what closing the window does. The icon is there whenever
/// the Sync Agent service runs on this computer, while desktop alerts or "keep watching" are on, and
/// while the window is hidden. Closing the window only hides it while the agent runs or "keep watching"
/// is on; "Exit" on the icon ends the app. "Start with Windows" opens the app hidden, to the icon, at sign-in.
/// </summary>
public sealed class TrayPresence : IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    private readonly TrayService _tray;
    private readonly SyncAgentService _agent;
    private readonly AppSettings _settings;
    private readonly NavigationService _navigation;
    private readonly ToastService _toast;
    private readonly DialogService _dialogs;
    private readonly ScriptExecutionService _execution;
    private readonly DispatcherTimer _timer;
    private Window? _window;
    private DateTime _lastCheckUtc;
    private bool _checking;
    private bool _exiting;

    public TrayPresence(TrayService tray, SyncAgentService agent, AppSettings settings, NavigationService navigation, ToastService toast,
        DialogService dialogs, ScriptExecutionService execution)
    {
        _tray = tray;
        _agent = agent;
        _settings = settings;
        _navigation = navigation;
        _toast = toast;
        _dialogs = dialogs;
        _execution = execution;

        _tray.OpenRequested += (_, _) => ShowWindow();
        _tray.SyncPageRequested += (_, _) =>
        {
            ShowWindow();
            _navigation.NavigateTo(PageKind.Sync);
        };
        _tray.StartAgentRequested += async (_, _) => await StartAgentAsync();
        _tray.StartWithWindowsToggled += async (_, _) => await _settings.SetStartWithWindowsAsync(!_settings.StartWithWindows);
        _tray.ExitRequested += (_, _) => Exit();
        _agent.Refreshed += async (_, _) => await OnAgentCheckedAsync();
        _settings.AlertsChanged += (_, _) => Update();
        _settings.StartWithWindowsChanged += (_, _) => ApplyStartWithWindows();

        // The overview checks the agent on its own schedule, which can be turned off; the icon must still follow the service.
        _timer = new DispatcherTimer { Interval = CheckEvery };
        _timer.Tick += async (_, _) => await CheckAgentAsync();
    }

    /// <summary>Whether closing the window leaves the app running in the notification area.</summary>
    private bool StaysInTray => _settings.Alerts.KeepRunningInBackground || _agent.IsServiceRunning;

    /// <summary>Takes charge of the main window; shows it unless the app was started hidden at sign-in.</summary>
    public void Start(Window window, bool hidden)
    {
        _window = window;
        window.Closing += OnClosing;
        window.IsVisibleChanged += (_, _) => Update();
        if (_settings.StartWithWindowsChosen)
        {
            // Keeps Windows' entry in step with the setting, and pointing at this copy of the app.
            ApplyStartWithWindows(quiet: true);
        }

        if (!hidden)
        {
            window.Show();
        }

        Update();
        _timer.Start();
    }

    /// <summary>Brings the window back: from the icon, a notification, or the app being started again.</summary>
    public void ShowWindow()
    {
        if (_window is not { } window)
        {
            return;
        }

        window.Show();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    /// <summary>
    /// Ends the app, even while the agent runs or "keep watching" is on. Not while it changes a server, though: the
    /// rest of the steps would never run.
    /// </summary>
    public void Exit()
    {
        if (_execution.IsBusy)
        {
            ShowWindow();
            ShowStillWorking();
            return;
        }

        _exiting = true;
        Application.Current.Shutdown();
    }

    /// <summary>Lets the window close for good, for example when Windows signs out or shuts down.</summary>
    public void AllowClose() => _exiting = true;

    private void ShowStillWorking() =>
        _dialogs.ShowMessage("Still working", "The app is making changes on your servers. Wait until it's done, then try again.");

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        if (!StaysInTray)
        {
            if (_execution.IsBusy)
            {
                e.Cancel = true;
                ShowStillWorking();
            }

            return;
        }

        e.Cancel = true;
        _window?.Hide();
        Update();
        if (_settings.TrayHintShown)
        {
            return;
        }

        _tray.Notify(_agent.IsServiceRunning
            ? new AlertNotification(AlertLevel.Recovered, "The Sync Agent is still running",
                "SQL Server Replicator stays here while it runs. Click its icon to open it, or right-click it to exit.")
            : new AlertNotification(AlertLevel.Recovered, "Still watching replication",
                "SQL Server Replicator keeps checking in the background. Click its icon to open it, or right-click it to exit."));
        await _settings.SetTrayHintShownAsync();
    }

    private async Task OnAgentCheckedAsync()
    {
        _lastCheckUtc = DateTime.UtcNow;
        if (!_settings.StartWithWindowsChosen && _agent.IsInstalled)
        {
            // Until the person decides, the icon follows the agent across restarts too.
            await _settings.SetStartWithWindowsAsync(true);
            _toast.Show("Starts with Windows",
                "SQL Server Replicator now opens in the notification area when you sign in, so its icon is there whenever the Sync Agent runs. Turn this off in Settings.",
                ToastKind.Info);
        }

        Update();
    }

    private async Task CheckAgentAsync()
    {
        if (_checking || _agent.IsBusy || DateTime.UtcNow - _lastCheckUtc < CheckEvery - TimeSpan.FromSeconds(5))
        {
            return;
        }

        _checking = true;
        try
        {
            await _agent.RefreshAsync();
        }
        catch (Exception)
        {
            // Reading the service's state can fail now and then; the next tick tries again.
        }
        finally
        {
            _checking = false;
        }
    }

    private async Task StartAgentAsync()
    {
        var result = await _agent.StartAsync();
        if (!result.Succeeded && !result.Cancelled)
        {
            _tray.Notify(new AlertNotification(AlertLevel.Error, _agent.IsServiceRunning ? "The Sync Agent wasn't updated" : "The Sync Agent didn't start", result.Message));
        }

        await CheckAgentNowAsync();
    }

    private async Task CheckAgentNowAsync()
    {
        _lastCheckUtc = DateTime.MinValue;
        await CheckAgentAsync();
    }

    private void ApplyStartWithWindows() => ApplyStartWithWindows(quiet: false);

    private void ApplyStartWithWindows(bool quiet)
    {
        var on = _settings.StartWithWindows;
        if (WindowsStartup.IsOn() != on && !WindowsStartup.Set(on) && !quiet)
        {
            _toast.Show("Start with Windows", "Windows didn't allow the change. Try again, or check with your administrator.", ToastKind.Warning);
        }

        _tray.SetStartWithWindows(on);
    }

    private void Update()
    {
        var hidden = _window is { IsVisible: false };
        if (hidden || _agent.IsServiceRunning || _settings.Alerts.DesktopNotifications || _settings.Alerts.KeepRunningInBackground)
        {
            _tray.Show();
        }
        else
        {
            _tray.Hide();
        }

        _tray.SetAgentStatus(AgentText(), _agent.State == SyncAgentState.Stopped, _agent.IsServiceRunning);
        _tray.SetStartWithWindows(_settings.StartWithWindows);
    }

    private string AgentText() => _agent.State switch
    {
        SyncAgentState.Running when _agent.Status is { Groups.Count: var groups } =>
            $"Sync Agent: running, {groups} sync group{(groups == 1 ? string.Empty : "s")}",
        SyncAgentState.Running => "Sync Agent: running",
        SyncAgentState.Starting => "Sync Agent: starting",
        SyncAgentState.Stopped => "Sync Agent: stopped",
        SyncAgentState.Unreachable => "Sync Agent: not answering",
        SyncAgentState.NoAccess => "Sync Agent: running (this account can't use it)",
        _ => string.Empty,
    };

    public void Dispose()
    {
        _timer.Stop();
        _tray.Hide();
    }
}
