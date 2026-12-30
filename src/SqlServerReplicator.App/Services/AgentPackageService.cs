using System.IO;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Saves the setup package of a Sync Agent on another server: the agent's program, its join file
/// (where its control database is, how it signs in, its key) and Install.cmd. Anyone with the
/// package can act as the agent, so the app says to keep it safe and delete it once installed.
/// </summary>
public sealed class AgentPackageService(ServerCatalog catalog, DialogService dialogs, ToastService toast)
{
    /// <summary>Asks where to save the package and writes it. Returns the path, or null when nothing was saved.</summary>
    public async Task<string?> SaveAsync(RemoteAgentHandle agent)
    {
        var folder = Path.GetDirectoryName(SyncAgentService.BundledAgentPath)!;
        if (!File.Exists(SyncAgentService.BundledAgentPath))
        {
            dialogs.ShowError("The agent's files are missing",
                $"The Sync Agent should be in {folder}, next to the app. Install the app again to repair it.");
            return null;
        }

        AgentJoin join;
        try
        {
            var server = catalog.Find(agent.Registration.ControlServerId) ?? throw new InvalidOperationException(
                "The server that holds the agent's control database isn't in your server list any more. Add it again on the Servers page.");
            join = AgentPackage.CreateJoin(agent.Registration, server);
        }
        catch (Exception ex) when (ex is InvalidOperationException or AgentUnavailableException)
        {
            dialogs.ShowError("The package can't be made", ex.Message);
            return null;
        }

        var path = dialogs.AskSaveFile($"Sync Agent {SafeFileName(agent.Name)}.zip", "Zip files (*.zip)|*.zip");
        if (path is null)
        {
            return null;
        }

        try
        {
            await Task.Run(() => AgentPackage.Write(path, folder, join));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowError("The package couldn't be saved", ex.Message);
            return null;
        }

        dialogs.ShowMessage("Package saved",
            $"Copy {Path.GetFileName(path)} to the server '{agent.Name}' should run on, unzip it there and run Install.cmd as an administrator.\n\n" +
            "The package holds the agent's password and key: anyone with it can act as the agent. Keep it somewhere safe and delete it once the agent is installed.",
            MessageKind.Warning);
        toast.Show("Package saved", path);
        return path;
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "agent" : cleaned;
    }
}
