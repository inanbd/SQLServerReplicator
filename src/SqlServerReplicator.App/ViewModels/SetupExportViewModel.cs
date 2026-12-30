using System.IO;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Setup;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>The Settings section that saves this app's setup to a file and imports one.</summary>
public sealed partial class SetupExportViewModel(
    SetupService setup, ServerCatalog catalog, AgentDirectory agents, DialogService dialogs, WizardLauncher launcher) : ObservableObject
{
    [ObservableProperty]
    private bool _includeAgents = true;

    [ObservableProperty]
    private bool _includeGroups;

    [ObservableProperty]
    private bool _includeAlerts = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PassphraseProblem))]
    private bool _includeSecrets = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PassphraseProblem))]
    private string _passphrase = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PassphraseProblem))]
    private string _passphraseAgain = string.Empty;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private bool _isBusy;

    public string ServersText => catalog.Servers.Count == 1
        ? "The server in your list is always included."
        : $"All {catalog.Servers.Count} servers in your list are always included.";

    public string AgentsText => $"Sync Agents on other servers ({agents.Remote.Count})";

    public string GroupsText => $"Sync groups of the Sync Agent on this computer ({setup.LocalGroups.Count})";

    /// <summary>Shown once the user starts typing a passphrase.</summary>
    public string? PassphraseProblem => IncludeSecrets && (Passphrase.Length > 0 || PassphraseAgain.Length > 0)
        ? SetupFile.PassphraseProblem(Passphrase, PassphraseAgain)
        : null;

    /// <summary>Updates the counts after the agents were checked.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(ServersText));
        OnPropertyChanged(nameof(AgentsText));
        OnPropertyChanged(nameof(GroupsText));
    }

    private bool CanExport() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        if (IncludeSecrets && SetupFile.PassphraseProblem(Passphrase, PassphraseAgain) is { } problem)
        {
            Message = problem;
            return;
        }

        if (!IncludeSecrets && IncludeAgents && agents.Remote.Count > 0 &&
            !dialogs.Confirm("Leave out passwords and keys?",
                "A Sync Agent on another server can only be managed with its key, so the agents are left out of a file without passwords and keys. " +
                "The servers come without their passwords too.",
                "Save without them"))
        {
            return;
        }

        var path = dialogs.AskSaveFile($"Replicator setup {DateTime.Now:yyyy-MM-dd}{SetupFile.Extension}", SetupService.FileFilter);
        if (path is null)
        {
            return;
        }

        IsBusy = true;
        Message = "Saving…";
        try
        {
            var content = await setup.GatherAsync(IncludeAgents && IncludeSecrets, IncludeGroups, IncludeAlerts);
            await SetupService.WriteAsync(path, content, IncludeSecrets ? Passphrase : null);
            var parts = new List<string> { content.Servers.Count == 1 ? "1 server" : $"{content.Servers.Count} servers" };
            if (content.RemoteAgents.Count > 0)
            {
                parts.Add(content.RemoteAgents.Count == 1 ? "1 Sync Agent" : $"{content.RemoteAgents.Count} Sync Agents");
            }

            if (content.SyncGroups.Count > 0)
            {
                parts.Add(content.SyncGroups.Count == 1 ? "1 sync group" : $"{content.SyncGroups.Count} sync groups");
            }

            if (content.Alerts is not null)
            {
                parts.Add("the alert settings");
            }

            var saved = parts.Count == 1 ? parts[0] : $"{string.Join(", ", parts.SkipLast(1))} and {parts[^1]}";
            Message = $"Saved {saved} to {Path.GetFileName(path)}. " + (IncludeSecrets
                ? "The passwords and keys in it can only be opened with your passphrase: keep the two apart."
                : "Passwords and keys were left out.");
            Passphrase = string.Empty;
            PassphraseAgain = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"The file couldn't be saved. {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task ImportAsync() => launcher.ImportSetupAsync();
}
