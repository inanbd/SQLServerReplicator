using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Security.Principal;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Core.Updates;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.Services;

public enum SyncAgentState
{
    /// <summary>Not checked yet.</summary>
    Unknown,

    /// <summary>The app was installed without the agent's files.</summary>
    NotBundled,
    NotInstalled,
    Stopped,
    Starting,
    Running,

    /// <summary>The service runs but doesn't answer.</summary>
    Unreachable,

    /// <summary>The agent answers, but not to this Windows account.</summary>
    NoAccess,
}

/// <summary>What happened to an install, update, start or removal.</summary>
public sealed record SyncAgentActionResult(bool Succeeded, bool Cancelled, string Message);

/// <summary>
/// The Sync Agent on this computer: its Windows service, whether this app can talk to it, and its
/// latest status. Installing, starting and removing it run the bundled agent elevated, which shows
/// one UAC prompt.
/// </summary>
public sealed partial class SyncAgentService : ObservableObject, ISyncAgentHandle
{
    private const int ErrorCancelled = 1223;
    private const string UndeliveredPrefix = "local|";

    private readonly ServerCatalog _catalog;
    private readonly AppSettings _settings;
    private readonly ScriptExecutionService _execution;

    public SyncAgentService(ServerCatalog catalog, AppSettings settings, ScriptExecutionService execution)
    {
        _catalog = catalog;
        _settings = settings;
        _execution = execution;
        catalog.Saved += async (_, server) => await PushServerAsync(server);
        BundledVersion = ReadBundledVersion();
    }

    public AgentClient Client { get; } = new();

    ISyncAgentClient ISyncAgentHandle.Client => Client;

    public Guid? RemoteId => null;

    public string Name => "This computer";

    public string Location => $"This computer · {Environment.MachineName}";

    /// <summary>Runs and takes changes from this app (an agent managed from another computer doesn't).</summary>
    public bool IsAvailable => IsRunning && Info?.ManagedBy is null;

    /// <summary>The agent that ships with the app, in its Agent folder.</summary>
    public static string BundledAgentPath => Path.Combine(AppContext.BaseDirectory, "Agent", "SqlServerReplicator.Agent.exe");

    /// <summary>The bundled agent's version, or null when the app was installed without it.</summary>
    public string? BundledVersion { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalled), nameof(CanInstall), nameof(CanStart), nameof(NeedsUpdate), nameof(CanUpdate), nameof(CanReinstall), nameof(CanRemove), nameof(IsRunning),
        nameof(IsAvailable), nameof(Headline), nameof(InstalledVersion))]
    private SyncAgentState _state;

    /// <summary>The installed agent's details; null unless it answered the last check.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsUpdate), nameof(CanUpdate), nameof(CanReinstall), nameof(Headline), nameof(AccountNote), nameof(InstalledVersion), nameof(IsAvailable))]
    private AgentInfo? _info;

    /// <summary>The groups and destinations from the last check; null unless the agent answered.</summary>
    [ObservableProperty]
    private AgentStatus? _status;

    /// <summary>Why the last check couldn't reach the agent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private string? _problem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall), nameof(CanStart), nameof(CanUpdate), nameof(CanReinstall), nameof(CanRemove))]
    private bool _isBusy;

    /// <summary>The outcome of the last install, start, update or removal.</summary>
    [ObservableProperty]
    private string? _actionMessage;

    /// <summary>The databases it backs up and how that goes, for the dashboard and alerts.</summary>
    public IReadOnlyList<DatabaseBackupStatus> Backups => Status is { } status ? BackupStatusText.Databases(status) : [];

    /// <summary>Raised after each check, on the UI thread.</summary>
    public event EventHandler? Refreshed;

    public bool IsInstalled => State is SyncAgentState.Stopped or SyncAgentState.Starting or SyncAgentState.Running or SyncAgentState.Unreachable or SyncAgentState.NoAccess;

    public bool IsRunning => State == SyncAgentState.Running;

    /// <summary>Whether the Windows service is up, whether or not it answers this app.</summary>
    public bool IsServiceRunning => State is SyncAgentState.Starting or SyncAgentState.Running or SyncAgentState.Unreachable or SyncAgentState.NoAccess;

    public bool CanInstall => !IsBusy && State == SyncAgentState.NotInstalled;

    public bool CanStart => !IsBusy && State == SyncAgentState.Stopped;

    public bool CanRemove => !IsBusy && IsInstalled;

    /// <summary>The installed agent's version, from the agent or, while it's stopped, from its files.</summary>
    public string? InstalledVersion => Info?.Version ?? (IsInstalled ? ReadVersion(InstalledAgentDll) : null);

    /// <summary>The agent that came with the app should take the installed one's place (see <see cref="AgentUpdateService"/>).</summary>
    public bool NeedsUpdate => IsInstalled &&
        AgentUpdate.IsNeeded(BundledVersion, InstalledVersion, speaksAnotherProtocol: Info is { } info && info.ProtocolVersion != AgentProtocol.Version);

    /// <summary>The update can be made now. A stopped agent gets it when it's started.</summary>
    public bool CanUpdate => !IsBusy && NeedsUpdate && State is SyncAgentState.Running or SyncAgentState.Unreachable or SyncAgentState.NoAccess;

    /// <summary>
    /// The agent is this app's version and runs, but doesn't answer: installing it again repairs it. Not one that another
    /// copy of the app brought in a newer version: that would go back.
    /// </summary>
    public bool CanReinstall => !IsBusy && BundledVersion is not null && State == SyncAgentState.Unreachable && !NeedsUpdate && !AgentUpdate.IsNewer(InstalledVersion, BundledVersion);

    public string Headline => State switch
    {
        SyncAgentState.NotBundled => "Not included in this copy of the app. Reinstall the app to get it.",
        SyncAgentState.NotInstalled => "Not installed. Install it to keep sync groups and backups running, even when this app is closed.",
        SyncAgentState.Stopped => "Installed, but stopped. Sync groups and backups don't run until it starts.",
        SyncAgentState.Starting => "Starting…",
        SyncAgentState.Running when Info is { ManagedBy: { } managedBy } =>
            $"Running · version {Info.Version} · managed through {managedBy}, so its sync groups are changed in the app that manages it",
        SyncAgentState.Running when Info is not null => $"Running · version {Info.Version}",
        SyncAgentState.Running => "Running",
        SyncAgentState.Unreachable => Problem ?? "Installed, but it doesn't answer.",
        SyncAgentState.NoAccess => Problem ?? "Running, but this Windows account isn't allowed to use it.",
        _ => "Checking…",
    };

    /// <summary>
    /// The account the agent reports, as SQL Server on this computer names it. Agents up to 0.4.0 reported the system
    /// account as WORKGROUP\COMPUTER$ (or DOMAIN\COMPUTER$), which no server on this computer knows it as.
    /// </summary>
    private string Account =>
        Info?.Account is { Length: > 0 } account && !account.EndsWith($@"\{Environment.MachineName}$", StringComparison.OrdinalIgnoreCase)
            ? account
            : SyncScriptBuilder.LocalSystemAccount;

    /// <summary>Which Windows account signs in to SQL Server when a server uses Windows sign-in.</summary>
    public string AccountNote =>
        $"The agent runs as {Account}. Servers that use Windows sign-in see it as that account on this computer, " +
        (ComputerDomain.Name is { } domain
            ? $"and as {domain}\\{Environment.MachineName}$ on other computers in the domain. Give that account access, or use SQL Server sign-ins."
            : "but this computer isn't in a domain, so servers on other computers can't accept the agent's Windows sign-in. Use SQL Server sign-ins for them.");

    /// <summary>Checks the service and, when it runs, reads the agent's status.</summary>
    public async Task<AgentStatus?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (BundledVersion is null && !OperatingSystem.IsWindows())
            {
                Set(SyncAgentState.NotBundled, null, null, null);
                return null;
            }

            var service = await Task.Run(QueryService, cancellationToken);
            switch (service)
            {
                case null:
                    Set(BundledVersion is null ? SyncAgentState.NotBundled : SyncAgentState.NotInstalled, null, null, null);
                    return null;
                case ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending or ServiceControllerStatus.Paused or ServiceControllerStatus.PausePending:
                    Set(SyncAgentState.Stopped, null, null, null);
                    return null;
                case ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending:
                    Set(SyncAgentState.Starting, null, null, null);
                    return null;
            }

            try
            {
                var status = await Client.GetStatusAsync(cancellationToken);
                Set(SyncAgentState.Running, status.Agent, status, null);
                await DeliverServersAsync(status);
                return status;
            }
            catch (AgentUnavailableException ex) when (ex.InnerException is UnauthorizedAccessException)
            {
                Set(SyncAgentState.NoAccess, null, null, ex.Message);
            }
            catch (AgentUnavailableException ex)
            {
                Set(SyncAgentState.Unreachable, null, null, ex.Message);
            }
            catch (AgentRequestException ex)
            {
                Set(SyncAgentState.Unreachable, null, null, $"The Sync Agent couldn't report its status: {ex.Message}");
            }

            return null;
        }
        finally
        {
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>How the agent and its destinations are doing, for the overview behind the dashboard and alerts.</summary>
    public (IReadOnlyList<SyncDestinationStatus> Syncs, SyncAgentHealth? Agent) Health()
    {
        var syncs = Status is { } status ? AgentStatusText.Destinations(status) : [];
        SyncAgentHealth? agent = State switch
        {
            SyncAgentState.Running when Info is { } info && info.ProtocolVersion != AgentProtocol.Version =>
                new(HealthLevel.Warning, NeedsUpdate
                    ? "The Sync Agent is older than this app. Finish the update in Settings."
                    : "The Sync Agent is newer than this app. Update the app in Settings."),
            SyncAgentState.Running => new(HealthLevel.Healthy, "The Sync Agent is running."),
            SyncAgentState.Stopped => new(HealthLevel.Error, "The Sync Agent service is stopped, so sync groups and backups don't run. Start it in Settings."),
            SyncAgentState.Unreachable => new(HealthLevel.Error, Problem ?? "The Sync Agent doesn't answer."),
            SyncAgentState.NoAccess => new(HealthLevel.Warning, Problem ?? "This Windows account can't use the Sync Agent."),
            _ => null,
        };
        return (syncs, agent);
    }

    /// <summary>Installs the service, or updates it to the bundled version, and lets this Windows account use it.</summary>
    public Task<SyncAgentActionResult> InstallAsync() => InstallAsync(start: false);

    /// <param name="start">Have it running afterwards even if the update fails and the installed version was stopped.</param>
    private Task<SyncAgentActionResult> InstallAsync(bool start)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        return sid is null
            ? Task.FromResult(new SyncAgentActionResult(false, false, "Couldn't identify your Windows account."))
            : RunElevatedAsync(start ? ["install", "--allow-user", sid, "--start"] : ["install", "--allow-user", sid]);
    }

    /// <summary>Starts the service. One from before the app's last update is updated on the way, with the same question from Windows.</summary>
    public Task<SyncAgentActionResult> StartAsync() => NeedsUpdate ? InstallAsync(start: true) : RunElevatedAsync(["start"]);

    /// <summary>Removes the service and its files. With <paramref name="removeData"/> its groups and saved sign-ins go too.</summary>
    public Task<SyncAgentActionResult> RemoveAsync(bool removeData) =>
        RunElevatedAsync(removeData ? ["uninstall", "--remove-data"] : ["uninstall"]);

    /// <summary>
    /// The agent keeps its own copy of the servers its groups use. When the user changes one in the app,
    /// the agent gets the new sign-in too.
    /// </summary>
    private async Task PushServerAsync(ServerRegistration server)
    {
        if (State == SyncAgentState.Running && Status is { } status)
        {
            if (status.Servers.Any(s => s.Id == server.Id))
            {
                await DeliverServerAsync(server);
            }

            return;
        }

        // Whether the agent uses the server isn't known while it's stopped or doesn't answer: see when it runs again.
        await _settings.SetUndeliveredAsync(UndeliveredPrefix + server.Id, true);
        if (IsInstalled)
        {
            ActionMessage = $"The Sync Agent can't be reached now. If it uses {server.EffectiveName}, it gets the change when it runs again.";
        }
    }

    /// <summary>Sends the servers that were changed while the agent couldn't be reached.</summary>
    private async Task DeliverServersAsync(AgentStatus status)
    {
        foreach (var change in _settings.UndeliveredAgentChanges.Where(c => c.StartsWith(UndeliveredPrefix, StringComparison.Ordinal)).ToList())
        {
            if (Guid.TryParse(change[UndeliveredPrefix.Length..], out var id) && _catalog.Find(id) is { } server && status.Servers.Any(s => s.Id == id))
            {
                await DeliverServerAsync(server);
            }
            else
            {
                await _settings.SetUndeliveredAsync(change, false);
            }
        }
    }

    private async Task DeliverServerAsync(ServerRegistration server)
    {
        var change = UndeliveredPrefix + server.Id;
        try
        {
            await Client.UpdateServerAsync(server);
            if (_settings.UndeliveredAgentChanges.Contains(change))
            {
                await _settings.SetUndeliveredAsync(change, false);
                ActionMessage = $"The Sync Agent now uses the changed details of {server.EffectiveName}.";
            }
        }
        catch (AgentUnavailableException ex)
        {
            await _settings.SetUndeliveredAsync(change, true);
            ActionMessage = $"The Sync Agent still uses the old sign-in for {server.EffectiveName}, and gets the new one when it can be reached: {ex.Message}";
        }
        catch (AgentRequestException ex)
        {
            await _settings.SetUndeliveredAsync(change, false);
            ActionMessage = $"The Sync Agent still uses the old sign-in for {server.EffectiveName}: {ex.Message}";
        }
    }

    private async Task<SyncAgentActionResult> RunElevatedAsync(string[] arguments)
    {
        if (!File.Exists(BundledAgentPath))
        {
            return Finish(new SyncAgentActionResult(false, false, "The Sync Agent's files aren't next to the app. Reinstall the app to get them."));
        }

        // The installer runs from the app's folder: updating or closing the app must wait for it.
        using var work = _execution.Begin();
        IsBusy = true;
        ActionMessage = arguments[0] switch
        {
            "install" => $"{(IsInstalled ? "Updating" : "Installing")}… Windows asks for permission first.",
            "start" => "Starting… Windows asks for permission first.",
            _ => "Removing… Windows asks for permission first.",
        };
        var resultFile = Path.Combine(Path.GetTempPath(), $"SqlServerReplicator-agent-{Guid.NewGuid():N}.txt");
        try
        {
            // Arguments are a verb, a SID and a temp path: none contain quotes, so quoting each is enough.
            var start = new ProcessStartInfo(BundledAgentPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = string.Join(' ', arguments.Append("--result").Append(resultFile).Select(a => $"\"{a}\"")),
                WorkingDirectory = Path.GetDirectoryName(BundledAgentPath)!,
            };

            int exitCode;
            try
            {
                // Not on the window's thread: it would stand still, without a word, for as long as Windows waits for the answer.
                using var process = (await Task.Run(() => Process.Start(start)))!;
                await process.WaitForExitAsync();
                exitCode = process.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return Finish(new SyncAgentActionResult(false, true, "Nothing was changed: Windows didn't get permission."));
            }

            var message = File.Exists(resultFile) ? (await File.ReadAllTextAsync(resultFile)).Trim() : string.Empty;
            if (message.Length == 0)
            {
                message = exitCode == 0 ? "Done." : $"It didn't work (exit code {exitCode}).";
            }

            return Finish(new SyncAgentActionResult(exitCode == 0, false, message));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return Finish(new SyncAgentActionResult(false, false, ex.Message));
        }
        finally
        {
            try
            {
                File.Delete(resultFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temp file is harmless.
            }

            IsBusy = false;
            await RefreshAsync();
        }
    }

    private SyncAgentActionResult Finish(SyncAgentActionResult result)
    {
        ActionMessage = result.Message;
        return result;
    }

    private void Set(SyncAgentState state, AgentInfo? info, AgentStatus? status, string? problem)
    {
        Problem = problem;
        Info = info;
        Status = status;
        State = state;
        OnPropertyChanged(nameof(Headline));
    }

    private static ServiceControllerStatus? QueryService()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var services = ServiceController.GetServices();
            try
            {
                var service = services.FirstOrDefault(s => string.Equals(s.ServiceName, AgentProtocol.ServiceName, StringComparison.OrdinalIgnoreCase));
                return service?.Status;
            }
            finally
            {
                foreach (var s in services)
                {
                    s.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static string InstalledAgentDll =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SQL Server Replicator", "Agent", "SqlServerReplicator.Agent.dll");

    private static string? ReadBundledVersion() => ReadVersion(Path.ChangeExtension(BundledAgentPath, ".dll"));

    private static string? ReadVersion(string dll)
    {
        try
        {
            return File.Exists(dll) ? FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Split('+')[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool IsNewer(string candidate, string installed) => AgentUpdate.IsNewer(candidate, installed);
}
