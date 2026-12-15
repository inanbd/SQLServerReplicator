using SqlServerReplicator.App.Services;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Which Sync Agent runs a new sync group: the one on this computer or one on another server. Without
/// agents on other servers there is no choice to make, and only this computer's agent is shown.
/// </summary>
public sealed partial class AgentPicker : ObservableObject
{
    private readonly AgentDirectory _directory;

    public AgentPicker(AgentDirectory directory)
    {
        _directory = directory;
        _selected = directory.Local.IsInstalled || !directory.HasRemote ? directory.Local : directory.Remote[0];
        Local.PropertyChanged += (_, _) => OnLocalChanged();
    }

    public SyncAgentService Local => _directory.Local;

    public IReadOnlyList<ISyncAgentHandle> All => _directory.All;

    /// <summary>There are agents on other servers to choose from.</summary>
    public bool ShowChoice => _directory.HasRemote;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocal), nameof(CanInstall), nameof(CanStart), nameof(ShowLocalBusy), nameof(ActionMessage))]
    private ISyncAgentHandle _selected;

    public bool IsLocal => Selected.RemoteId is null;

    public bool CanInstall => IsLocal && Local.CanInstall;

    public bool CanStart => IsLocal && Local.CanStart;

    public bool ShowLocalBusy => IsLocal && Local.IsBusy;

    public string? ActionMessage => IsLocal ? Local.ActionMessage : (Selected as RemoteAgentHandle)?.ActionMessage;

    /// <summary>Raised when the chosen agent, or what it reports, changes.</summary>
    public event EventHandler? Changed;

    partial void OnSelectedChanged(ISyncAgentHandle value)
    {
        Changed?.Invoke(this, EventArgs.Empty);
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        await Selected.RefreshAsync();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Why the chosen agent can't take a new group; null when it can.</summary>
    public string? Problem => Selected switch
    {
        SyncAgentService local when local.State == SyncAgentState.Unknown => "Checking the Sync Agent…",
        SyncAgentService local when local.Info?.ManagedBy is not null =>
            "The Sync Agent on this computer is managed from another computer. Choose another agent, or set up the group in the app that manages it.",
        SyncAgentService { IsRunning: false } => "The Sync Agent must be running on this computer; see above.",
        RemoteAgentHandle { HasChecked: false } => "Checking the Sync Agent…",
        RemoteAgentHandle { IsAvailable: false } remote => $"'{remote.Name}' can't take changes now: {remote.Headline}",
        _ => null,
    };

    private void OnLocalChanged()
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(ShowLocalBusy));
        OnPropertyChanged(nameof(ActionMessage));
        if (IsLocal)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
