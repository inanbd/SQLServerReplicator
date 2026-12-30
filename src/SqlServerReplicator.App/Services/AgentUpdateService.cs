using System.Windows;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Updates;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Updates the Sync Agent on this computer along with the app, so there's one update for both. Once the app runs in its
/// new version, it puts the agent that came with it in place, which shows Windows' question for permission. That waits
/// until the window is open: a question out of nowhere at sign-in would only be refused. After a refusal or a failure,
/// Settings offers to finish the update.
/// </summary>
public sealed partial class AgentUpdateService : ObservableObject
{
    private readonly SyncAgentService _agent;
    private readonly UpdateService _updates;
    private readonly AppSettings _settings;
    private readonly ToastService _toasts;
    private readonly TrayService _tray;
    private Window? _window;
    private bool _told;

    public AgentUpdateService(SyncAgentService agent, UpdateService updates, AppSettings settings, ToastService toasts, TrayService tray)
    {
        _agent = agent;
        _updates = updates;
        _settings = settings;
        _toasts = toasts;
        _tray = tray;
        agent.PropertyChanged += (_, _) => OnChanged();
        updates.PropertyChanged += (_, _) => OnChanged();
    }

    /// <summary>The agent is being updated right now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(CanFinish))]
    private bool _isUpdating;

    /// <summary>Why the last try didn't work; null when it did, or was refused.</summary>
    [ObservableProperty]
    private string? _problem;

    /// <summary>The app is up to date and the agent isn't.</summary>
    public bool CanFinish => !IsUpdating && !_updates.IsReady && _agent.CanUpdate;

    /// <summary>How the agent stands in the update, under the app's own line in Settings; null without an agent on this computer.</summary>
    public string? Text =>
        !_agent.IsInstalled ? null
        : IsUpdating ? $"Updating the Sync Agent on this computer to {_agent.BundledVersion}… Windows asks for permission first."
        : _agent.NeedsUpdate && !_updates.IsReady
            ? _agent.State == SyncAgentState.Stopped
                ? $"The Sync Agent on this computer is stopped, at version {_agent.InstalledVersion}. It's updated to {_agent.BundledVersion} when you start it."
                : $"The Sync Agent on this computer still runs version {_agent.InstalledVersion}. Finish the update to bring it to {_agent.BundledVersion}. Windows asks for administrator permission."
        : _updates.IsInstalled ? "The Sync Agent on this computer is updated together with the app. Windows asks for administrator permission then."
        : null;

    /// <summary>Starts looking after the agent's update: it begins as soon as the window is open and the agent has answered.</summary>
    public void Start(Window window)
    {
        _window = window;
        window.IsVisibleChanged += async (_, _) => await UpdateByItselfAsync();
        _agent.Refreshed += async (_, _) => await UpdateByItselfAsync();
    }

    /// <summary>Puts the agent that came with the app in place of the installed one, and says how it went.</summary>
    public async Task FinishAsync()
    {
        if (IsUpdating || _agent.IsBusy || !_agent.NeedsUpdate)
        {
            return;
        }

        IsUpdating = true;
        Problem = null;
        try
        {
            _toasts.Show("Updating the Sync Agent", "Windows asks for permission first.", ToastKind.Info);
            var before = _agent.InstalledVersion;
            var result = await _agent.InstallAsync();
            if (result.Succeeded)
            {
                _toasts.Show("Updated", $"SQL Server Replicator and its Sync Agent are now version {_agent.BundledVersion}.");
            }
            else if (result.Cancelled)
            {
                _toasts.Show("The Sync Agent wasn't updated", $"It still runs version {before}. Choose \u201cFinish update\u201d in Settings when you're ready.", ToastKind.Warning);
            }
            else
            {
                Problem = result.Message;
                _toasts.Show("The Sync Agent wasn't updated", result.Message, ToastKind.Error);
            }
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private async Task UpdateByItselfAsync()
    {
        if (IsUpdating || _agent.IsBusy ||
            !AgentUpdate.StartsByItself(_agent.BundledVersion, _agent.InstalledVersion, _updates.IsInstalled,
                agentRuns: _agent.State is SyncAgentState.Running or SyncAgentState.Unreachable, newerAppReady: _updates.IsReady, _settings.AgentUpdateAskedFor))
        {
            return;
        }

        if (_window is not { IsVisible: true })
        {
            // Opened hidden at sign-in, where a waiting update of the app is applied too.
            if (!_told)
            {
                _told = true;
                _tray.Notify(new AlertNotification(AlertLevel.Recovered, "Finish updating SQL Server Replicator",
                    $"The Sync Agent still runs version {_agent.InstalledVersion}. Click here to open the app and update it to {_agent.BundledVersion}."));
            }

            return;
        }

        // Noted first: the app may be closed while Windows asks.
        await _settings.SetAgentUpdateAskedForAsync(_agent.BundledVersion!);
        await FinishAsync();
    }

    private void OnChanged()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(CanFinish));
    }
}
