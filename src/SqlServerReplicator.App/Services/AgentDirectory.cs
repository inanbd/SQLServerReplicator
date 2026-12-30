using System.ComponentModel;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Storage;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.App.Services;

/// <summary>A Sync Agent the app can hand sync groups to: the one on this computer, or one on another server.</summary>
public interface ISyncAgentHandle : INotifyPropertyChanged
{
    /// <summary>Null for the agent on this computer.</summary>
    Guid? RemoteId { get; }

    /// <summary>"This computer", or the remote agent's name.</summary>
    string Name { get; }

    /// <summary>Where the agent runs, in a few words, e.g. "This computer · WS042".</summary>
    string Location { get; }

    ISyncAgentClient Client { get; }

    /// <summary>The groups and destinations from the last check; null when the agent couldn't be checked.</summary>
    AgentStatus? Status { get; }

    /// <summary>The agent takes changes now.</summary>
    bool IsAvailable { get; }

    string Headline { get; }

    /// <summary>Which Windows account the agent uses with servers that use Windows sign-in.</summary>
    string AccountNote { get; }

    Task<AgentStatus?> RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A Sync Agent on another server, managed through its control database: its settings, what it
/// last reported and whether it still reports.
/// </summary>
public sealed partial class RemoteAgentHandle : ObservableObject, ISyncAgentHandle
{
    /// <summary>An agent that hasn't reported for this long is taken as not running.</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Name;

    private readonly ServerCatalog _catalog;
    private readonly ISqlConnectionFactory _connections;
    private ControlAgentClient? _client;
    private ServerRegistration? _clientServer;

    public RemoteAgentHandle(RemoteAgentRegistration registration, ServerCatalog catalog, ISqlConnectionFactory connections)
    {
        _registration = registration;
        _catalog = catalog;
        _connections = connections;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(ControlText), nameof(Fingerprint), nameof(EmailAlerts))]
    private RemoteAgentRegistration _registration;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(IsAvailable), nameof(Headline), nameof(Health), nameof(MachineText), nameof(LastReportText), nameof(HasSettingsProblem))]
    private RemoteAgentSnapshot? _snapshot;

    /// <summary>Why the control database couldn't be read at the last check.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAvailable), nameof(Headline), nameof(Health))]
    private string? _problem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private bool _hasChecked;

    /// <summary>The outcome of the last change made from Settings.</summary>
    [ObservableProperty]
    private string? _actionMessage;

    /// <summary>A change made from Settings is under way.</summary>
    [ObservableProperty]
    private bool _isBusy;

    public event EventHandler? Refreshed;

    public Guid? RemoteId => Registration.Id;
    public Guid Id => Registration.Id;
    public string Name => Registration.Name;
    public bool EmailAlerts => Registration.EmailAlerts;

    public string Location => Snapshot?.Row.Report?.MachineName is { Length: > 0 } machine
        ? $"{machine} · managed through {ControlText}"
        : $"Managed through {ControlText}";

    public ServerRegistration? ControlServer => _catalog.Find(Registration.ControlServerId);

    public string ControlText => $"{Registration.ControlDatabase} on {ControlServer?.EffectiveName ?? "a server no longer in your list"}";

    /// <summary>Empty when this computer can't read the agent's key.</summary>
    public string Fingerprint
    {
        get
        {
            try
            {
                return AgentKey.Of(Registration).Fingerprint;
            }
            catch (AgentUnavailableException)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>The agent's key is there; without it the app can only show that the agent is registered, and remove it.</summary>
    public bool HasKey => Fingerprint.Length > 0;

    public AgentStatus? Status => Snapshot?.Status;

    public bool HasSettingsProblem => Snapshot?.SettingsProblem is not null;

    /// <summary>Changes reach the control database; the agent picks them up when it runs.</summary>
    public bool IsAvailable => Snapshot is not null && Problem is null && Snapshot.SettingsProblem is null;

    public bool HasReported => Snapshot?.Row.Report is not null;

    public bool IsLate => Snapshot?.Row.ReportAge is { } age && age > LateAfter;

    public string MachineText => Snapshot?.Row.Report is { } report ? $"{report.MachineName} · version {report.Version}" : "Not installed yet";

    public string LastReportText => Snapshot?.Row is { Report: { } report } row
        ? $"Last report {AgentStatusText.Ago(DateTimeOffset.UtcNow - row.ReportAge!.Value, DateTimeOffset.UtcNow)}"
        : string.Empty;

    public string Headline
    {
        get
        {
            if (!HasChecked)
            {
                return "Checking…";
            }

            if (ControlServer is null)
            {
                return "The server that holds its control database isn't in your server list any more. Add it again on the Servers page.";
            }

            if (Problem is not null)
            {
                return Problem;
            }

            if (Snapshot is not { } snapshot)
            {
                return "Checking…";
            }

            if (snapshot.SettingsProblem is { } settings)
            {
                return settings;
            }

            if (snapshot.Row.Report is not { } report)
            {
                return "Waiting for the agent. Install its package on the server it should run on.";
            }

            if (IsLate)
            {
                return $"Not heard from since {AgentStatusText.Ago(DateTimeOffset.UtcNow - snapshot.Row.ReportAge!.Value, DateTimeOffset.UtcNow)}. " +
                       $"Check that the SQL Server Replicator Agent service runs on {report.MachineName} and can reach {Registration.ControlDatabase}.";
            }

            if (report.ConfigError is { } error)
            {
                return $"Running on {report.MachineName}, but: {error}";
            }

            if (report.ProtocolVersion != AgentProtocol.Version)
            {
                return $"Running on {report.MachineName} · version {report.Version}, a different version from this app. Install its package again to update it.";
            }

            if (snapshot.IsApplying)
            {
                return $"Running on {report.MachineName} · picking up the latest changes";
            }

            // Same protocol, so it keeps working; the newer version only arrives when its package is installed again.
            return SyncAgentService.IsNewer(SetupService.AppVersion, report.Version)
                ? $"Running on {report.MachineName} · version {report.Version}. Save its package and run Install.cmd again to update it to {SetupService.AppVersion}."
                : $"Running on {report.MachineName} · version {report.Version}";
        }
    }

    public HealthLevel Health
    {
        get
        {
            if (!HasChecked)
            {
                return HealthLevel.Unknown;
            }

            if (Snapshot?.SettingsProblem is not null)
            {
                return HealthLevel.Error;
            }

            if (ControlServer is null || Problem is not null)
            {
                return HealthLevel.Warning;
            }

            if (Snapshot?.Row.Report is not { } report)
            {
                return HealthLevel.Unknown; // Not installed yet.
            }

            if (IsLate)
            {
                return HealthLevel.Error;
            }

            return report.ConfigError is not null || report.ProtocolVersion != AgentProtocol.Version ? HealthLevel.Warning : HealthLevel.Healthy;
        }
    }

    public string AccountNote => Snapshot?.Row.Report?.MachineName is { Length: > 0 } machine
        ? $"The agent runs as the system account of {machine}. Servers that use Windows sign-in see it as that computer's domain account ({machine}$). " +
          "Give that account access, or use SQL Server sign-ins."
        : "The agent runs as the system account of its server. Servers that use Windows sign-in see it as that computer's domain account (SERVER$). " +
          "Give that account access, or use SQL Server sign-ins.";

    /// <summary>Talks to the agent through the control database.</summary>
    public ControlAgentClient ControlClient
    {
        get
        {
            var server = ControlServer ?? throw new AgentUnavailableException(
                $"The server that holds the control database of '{Name}' isn't in your server list. Add it again on the Servers page.");
            if (_client is null || !ReferenceEquals(server, _clientServer) || _client.Control.Database != Registration.ControlDatabase)
            {
                _client = new ControlAgentClient(new ControlDatabase(_connections, server, Registration.ControlDatabase), Registration.Id,
                    AgentKey.Of(Registration), $@"{Environment.UserDomainName}\{Environment.UserName} on {Environment.MachineName}");
                _clientServer = server;
            }

            return _client;
        }
    }

    public ISyncAgentClient Client => ControlClient;

    /// <summary>The next request uses the key and database of the new registration.</summary>
    partial void OnRegistrationChanged(RemoteAgentRegistration value) => _client = null;

    public async Task<AgentStatus?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await Task.Run(() => ControlClient.GetSnapshotAsync(cancellationToken), cancellationToken);
            Problem = null;
            Snapshot = snapshot;
            return snapshot.Status;
        }
        catch (AgentUnavailableException ex)
        {
            Problem = ex.Message;
            return null;
        }
        catch (AgentRequestException ex)
        {
            Problem = ex.Message;
            return null;
        }
        finally
        {
            HasChecked = true;
            OnPropertyChanged(nameof(Headline));
            OnPropertyChanged(nameof(Health));
            OnPropertyChanged(nameof(Location));
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Shows the saved settings again, e.g. after a switch was flipped but the change was refused.</summary>
    public void ShowRegistration() => OnPropertyChanged(nameof(EmailAlerts));

    /// <summary>The agent's health and its destinations, for the overview behind the dashboard and alerts.</summary>
    public (IReadOnlyList<SyncDestinationStatus> Syncs, RemoteAgentHealth Agent) GetHealth() =>
        (Status is { } status ? AgentStatusText.Destinations(status, Name, Registration.EmailAlerts) : [],
            new RemoteAgentHealth(Id, Name, Health, Headline));
}

/// <summary>
/// Every Sync Agent this app works with: the one on this computer and the ones on other servers,
/// managed through control databases.
/// </summary>
public sealed partial class AgentDirectory : ObservableObject
{
    /// <summary>How long removing an agent waits for it to stop its groups.</summary>
    private static readonly TimeSpan StopWait = TimeSpan.FromMinutes(1);

    private readonly SqliteRemoteAgentRepository _repository;
    private readonly ServerCatalog _catalog;
    private readonly ISqlConnectionFactory _connections;
    private readonly AppSettings _settings;
    private readonly HashSet<Guid> _delivering = [];
    private (EmailSettings, bool, bool)? _pushedAlerts;

    public AgentDirectory(
        SyncAgentService local, SqliteRemoteAgentRepository repository, ServerCatalog catalog, ISqlConnectionFactory connections, AppSettings settings)
    {
        Local = local;
        _repository = repository;
        _catalog = catalog;
        _connections = connections;
        _settings = settings;
        local.Refreshed += (_, _) => Refreshed?.Invoke(this, EventArgs.Empty);
        catalog.Saved += async (_, server) => await PushServerAsync(server);
        settings.AlertsChanged += async (_, _) =>
        {
            // Only the email settings and what to report matter to the agents.
            if (AgentAlertsKey != _pushedAlerts)
            {
                _pushedAlerts = AgentAlertsKey;
                await PushAlertsAsync();
            }
        };
        Remote.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRemote));
            OnPropertyChanged(nameof(All));
        };
    }

    public SyncAgentService Local { get; }

    public ObservableCollection<RemoteAgentHandle> Remote { get; } = [];

    public bool HasRemote => Remote.Count > 0;

    /// <summary>The agent on this computer first, then the others by name.</summary>
    public IReadOnlyList<ISyncAgentHandle> All => [Local, .. Remote];

    /// <summary>Raised after any agent was checked, on the UI thread.</summary>
    public event EventHandler? Refreshed;

    public async Task LoadAsync()
    {
        _pushedAlerts = AgentAlertsKey;
        foreach (var registration in await _repository.GetAllAsync())
        {
            Add(registration);
        }
    }

    public async Task<RemoteAgentHandle> AddAsync(RemoteAgentRegistration registration)
    {
        await _repository.SaveAsync(registration);
        return Find(registration.Id) is { } existing ? Update(existing, registration) : Add(registration);
    }

    public async Task SaveAsync(RemoteAgentHandle agent, RemoteAgentRegistration registration)
    {
        await _repository.SaveAsync(registration);
        Update(agent, registration);
    }

    /// <summary>Forgets the agent in this app only; its control database isn't changed.</summary>
    public async Task ForgetAsync(RemoteAgentHandle agent)
    {
        await _repository.DeleteAsync(agent.Id);
        Remote.Remove(agent);
        foreach (var change in Undelivered(agent))
        {
            await _settings.SetUndeliveredAsync(change, false);
        }

        Refreshed?.Invoke(this, EventArgs.Empty);
    }

    public RemoteAgentHandle? Find(Guid id) => Remote.FirstOrDefault(a => a.Id == id);

    /// <summary>The agent with that id, or this computer's for null; null when it's no longer known.</summary>
    public ISyncAgentHandle? Find(Guid? remoteId) => remoteId is { } id ? Find(id) : Local;

    /// <summary>The agent that runs a group, from the last check.</summary>
    public ISyncAgentHandle? FindRunning(Guid groupId) =>
        All.FirstOrDefault(a => a.Status?.Groups.Any(g => g.Group.Id == groupId) == true);

    /// <summary>Checks every agent: this computer's and, side by side, the ones on other servers.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(Remote.ToList().Select(a => a.RefreshAsync(cancellationToken)).Prepend(Local.RefreshAsync(cancellationToken)));
    }

    /// <summary>The destinations of every agent and the health of the agents, for the overview.</summary>
    public (IReadOnlyList<SyncDestinationStatus> Syncs, SyncAgentHealth? Local, IReadOnlyList<RemoteAgentHealth> Remote) Health()
    {
        var (syncs, local) = Local.Health();
        var all = syncs.ToList();
        var remote = new List<RemoteAgentHealth>();
        foreach (var agent in Remote)
        {
            var (agentSyncs, health) = agent.GetHealth();
            all.AddRange(agentSyncs);
            remote.Add(health);
        }

        // Without remote agents, an agent on this computer that was never installed says nothing.
        return (all, local, remote);
    }

    /// <summary>
    /// Sends the app's email settings to the agents that email their own alerts, after they changed.
    /// Incomplete settings turn the agents' emails off until they're complete again.
    /// </summary>
    public async Task PushAlertsAsync()
    {
        foreach (var agent in Remote.Where(a => a.EmailAlerts).ToList())
        {
            await DeliverAlertsAsync(agent);
        }
    }

    private async Task DeliverAlertsAsync(RemoteAgentHandle agent)
    {
        try
        {
            await agent.ControlClient.SetAlertsAsync(agent.EmailAlerts ? AgentAlerts : null);
            await _settings.SetUndeliveredAsync(AlertsChange(agent), false);
            agent.ActionMessage = null;
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            await _settings.SetUndeliveredAsync(AlertsChange(agent), ex is AgentUnavailableException);
            agent.ActionMessage = $"'{agent.Name}' still has the old email settings: {ex.Message}";
        }
    }

    private static string AlertsChange(RemoteAgentHandle agent) => $"{agent.Id}|alerts";

    private static string ServerChange(RemoteAgentHandle agent, Guid serverId) => $"{agent.Id}|{serverId}";

    private List<string> Undelivered(RemoteAgentHandle agent) =>
        _settings.UndeliveredAgentChanges.Where(c => c.StartsWith($"{agent.Id}|", StringComparison.Ordinal)).ToList();

    /// <summary>Sends what was changed while the agent's control database couldn't be reached, once it can be again.</summary>
    private async Task DeliverAsync(RemoteAgentHandle agent)
    {
        if (!agent.IsAvailable || agent.Status is not { } status || !_delivering.Add(agent.Id))
        {
            return;
        }

        try
        {
            foreach (var change in Undelivered(agent))
            {
                if (change == AlertsChange(agent))
                {
                    await DeliverAlertsAsync(agent);
                }
                else if (Guid.TryParse(change[(change.IndexOf('|') + 1)..], out var id) && _catalog.Find(id) is { } server && status.Servers.Any(s => s.Id == id))
                {
                    await DeliverServerAsync(agent, server);
                }
                else
                {
                    await _settings.SetUndeliveredAsync(change, false);
                }
            }
        }
        finally
        {
            _delivering.Remove(agent.Id);
        }
    }

    /// <summary>Turns an agent's own alert emails on or off.</summary>
    public async Task SetEmailAlertsAsync(RemoteAgentHandle agent, bool on)
    {
        await SaveAsync(agent, agent.Registration with { EmailAlerts = on });
        await _settings.SetUndeliveredAsync(AlertsChange(agent), true);
        await RunAsync(agent, async () =>
        {
            await agent.ControlClient.SetAlertsAsync(on ? AgentAlerts : null);
            await _settings.SetUndeliveredAsync(AlertsChange(agent), false);
            return on
                ? $"'{agent.Name}' emails its alerts to {string.Join(", ", _settings.Alerts.Email.Recipients)}."
                : $"'{agent.Name}' no longer emails its alerts.";
        }, "The change is saved in this app and reaches the agent when its control database can be reached");
    }

    /// <summary>
    /// What writing an agent's settings again would write, from the agent as it is now. Null when nothing can be written;
    /// the agent's message then says why.
    /// </summary>
    public async Task<SettingsRepair?> PlanRepairAsync(RemoteAgentHandle agent)
    {
        agent.IsBusy = true;
        try
        {
            await agent.RefreshAsync();
            if (agent.Problem is { } problem || agent.Snapshot is not { } snapshot)
            {
                agent.ActionMessage = $"The settings weren't written: {agent.Problem ?? "the agent's control database couldn't be read."}";
                return null;
            }

            agent.ActionMessage = null;
            return SettingsRepair.Plan(snapshot, _catalog.Find);
        }
        catch (AgentRequestException ex)
        {
            agent.ActionMessage = ex.Message;
            return null;
        }
        finally
        {
            agent.IsBusy = false;
        }
    }

    /// <summary>
    /// Writes an agent's settings again after they were changed outside the app: exactly the groups the person was shown,
    /// whatever the control database says by now.
    /// </summary>
    public Task RepairAsync(RemoteAgentHandle agent, SettingsRepair repair) => RunAsync(agent, async () =>
    {
        // Another console may have written them while the person was reading.
        if ((await agent.ControlClient.GetSnapshotAsync()).SettingsProblem is null)
        {
            return "The agent's settings are in order again. Nothing had to be written.";
        }

        await agent.ControlClient.ResetAsync(repair.Groups, repair.Servers, agent.EmailAlerts ? AgentAlerts : null);
        return $"Settings written again, with {repair.Groups.Count} sync group(s). The agent picks them up within a minute.";
    }, "The settings couldn't be written");

    /// <summary>
    /// Takes every group away from an agent before it's removed, and waits a minute for it to stop
    /// them. Returns whether it did (or never ran).
    /// </summary>
    public async Task<bool> StopAllAsync(RemoteAgentHandle agent)
    {
        agent.IsBusy = true;
        agent.ActionMessage = "Stopping its sync groups…";
        try
        {
            await agent.ControlClient.ResetAsync([], [], null);
            var until = DateTimeOffset.UtcNow + StopWait;
            while (true)
            {
                var snapshot = await agent.ControlClient.GetSnapshotAsync();
                if (!snapshot.HasReported || !snapshot.IsApplying)
                {
                    return true;
                }

                if (snapshot.Row.ReportAge > RemoteAgentHandle.LateAfter || DateTimeOffset.UtcNow >= until)
                {
                    return false;
                }

                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            agent.ActionMessage = ex.Message;
            return false;
        }
        finally
        {
            agent.IsBusy = false;
            if (agent.ActionMessage == "Stopping its sync groups…")
            {
                agent.ActionMessage = null;
            }
        }
    }

    private (EmailSettings, bool, bool) AgentAlertsKey => (_settings.Alerts.Email, _settings.Alerts.IncludeWarnings, _settings.Alerts.IncludeRecoveries);

    /// <summary>The app's email settings for an agent; null while they're incomplete.</summary>
    private AlertPreferences? AgentAlerts => _settings.Alerts.Email.Problem is null ? _settings.Alerts : null;

    private static async Task RunAsync(RemoteAgentHandle agent, Func<Task<string>> change, string failure)
    {
        agent.IsBusy = true;
        try
        {
            agent.ActionMessage = await change();
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            agent.ActionMessage = $"{failure}: {ex.Message}";
        }
        finally
        {
            agent.IsBusy = false;
        }

        await agent.RefreshAsync();
    }

    private RemoteAgentHandle Add(RemoteAgentRegistration registration)
    {
        var handle = new RemoteAgentHandle(registration, _catalog, _connections);
        handle.Refreshed += async (_, _) =>
        {
            Refreshed?.Invoke(this, EventArgs.Empty);
            await DeliverAsync(handle);
        };
        var index = 0;
        while (index < Remote.Count && string.Compare(Remote[index].Name, registration.Name, StringComparison.CurrentCultureIgnoreCase) < 0)
        {
            index++;
        }

        Remote.Insert(index, handle);
        return handle;
    }

    private static RemoteAgentHandle Update(RemoteAgentHandle handle, RemoteAgentRegistration registration)
    {
        handle.Registration = registration;
        return handle;
    }

    /// <summary>
    /// Agents keep their own copy of the servers their groups use. When the user changes one in the
    /// app, the agents on other servers get the new sign-in too (the one on this computer does it itself).
    /// </summary>
    private async Task PushServerAsync(ServerRegistration server)
    {
        foreach (var agent in Remote.ToList())
        {
            if (agent.Status is not { } status)
            {
                // Not checked yet, or out of reach: whether it uses the server shows when it can be read.
                await _settings.SetUndeliveredAsync(ServerChange(agent, server.Id), true);
            }
            else if (status.Servers.Any(s => s.Id == server.Id))
            {
                await DeliverServerAsync(agent, server);
            }
        }
    }

    private async Task DeliverServerAsync(RemoteAgentHandle agent, ServerRegistration server)
    {
        try
        {
            await agent.ControlClient.UpdateServerAsync(server);
            await _settings.SetUndeliveredAsync(ServerChange(agent, server.Id), false);
        }
        catch (Exception ex) when (ex is AgentUnavailableException or AgentRequestException)
        {
            await _settings.SetUndeliveredAsync(ServerChange(agent, server.Id), ex is AgentUnavailableException);
            agent.ActionMessage = $"'{agent.Name}' still uses the old sign-in for {server.EffectiveName}: {ex.Message}";
        }
    }
}
