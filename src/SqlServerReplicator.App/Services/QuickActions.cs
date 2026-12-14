using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.Services;

/// <summary>Runs one-click maintenance actions (start an agent, reinitialize, remove) with confirmation and feedback.</summary>
public sealed class QuickActions(
    ScriptExecutionService execution,
    ServerCatalog catalog,
    DialogService dialogs,
    ToastService toast,
    OverviewState overview)
{
    public async Task<bool> RunAsync(
        ReplicationScript script,
        string successMessage,
        string? confirmTitle = null,
        string? confirmMessage = null,
        string? confirmButton = null,
        bool destructive = false)
    {
        if (confirmTitle is not null && !dialogs.Confirm(confirmTitle, confirmMessage ?? string.Empty, confirmButton ?? "OK", destructive))
        {
            return false;
        }

        var result = await execution.RunAsync(script);
        if (result.Succeeded)
        {
            toast.Show(script.Title, successMessage);
        }
        else
        {
            dialogs.ShowError(script.Title, result.ErrorMessage ?? "The action failed. See the Activity page for details.");
        }

        await overview.RefreshAsync();
        return result.Succeeded;
    }

    /// <summary>Finds a registered server by its replication name, or explains how to register it.</summary>
    public ServerRegistration? RequireServer(string name, string purpose)
    {
        var server = catalog.FindByName(name);
        if (server is null)
        {
            dialogs.ShowMessage("Server not registered",
                $"To {purpose}, the app needs to connect to '{name}'. Add it on the Servers page (use the name '{name}' or an address that reaches it), then try again.",
                MessageKind.Warning);
        }

        return server;
    }
}
