using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;
using SqlServerReplicator.Sync.Mail;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Connects an agent that is managed from another computer to its control database. Every few
/// seconds it applies new signed settings, carries out signed commands, sends the runs that did
/// something and reports the agent's status with a heartbeat. It also emails the agent's alerts,
/// including when the control database can't be reached, because then nobody else can see the agent.
/// Anything it can't check (a signature, a sealed password) is refused and reported, never used.
/// </summary>
public sealed class ControlLink : BackgroundService
{
    private const int RunBatch = 200;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxEmailRetryDelay = TimeSpan.FromMinutes(15);
    private const int MaxUnsentAlerts = 50;

    private readonly SyncAgent _agent;
    private readonly AgentStore _store;
    private readonly ISqlConnectionFactory _connections;
    private readonly AgentOptions _options;
    private readonly ControlSettings _settings;
    private readonly ICredentialProtector _protector;
    private readonly IEmailSender _email;
    private readonly ILogger<ControlLink> _logger;
    private readonly TimeProvider _time;
    private readonly AlertMonitor _monitor = new();
    private readonly List<ReplicationAlert> _unsent = [];
    private readonly TaskCompletionSource _firstContact = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ControlDatabase? _control;
    private AgentKey? _key;
    private long _applied;
    private bool _appliedSinceStart;
    private string? _configError;
    private long _pushedRunId;
    private ControlAlerts? _alertSettings;
    private Dictionary<Guid, DateTimeOffset> _done = [];

    // Commands carried out or refused whose outcome couldn't be written yet, by their number in the control database.
    private readonly Dictionary<long, string?> _unwritten = [];
    private DateTimeOffset? _outageSince;
    private string? _outageReason;
    private bool _unregistered;
    private string? _lastReport;
    private DateTimeOffset _lastReportUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;
    private DateTimeOffset _nextEmailAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRound = DateTimeOffset.MinValue;
    private TimeSpan _emailRetryDelay = TimeSpan.FromMinutes(1);
    private long _rejectedRevision = -1;

    public ControlLink(
        SyncAgent agent, AgentStore store, ISqlConnectionFactory connections, AgentOptions options, ICredentialProtector protector,
        IEmailSender email, ILogger<ControlLink> logger, TimeProvider? time = null)
    {
        _agent = agent;
        _store = store;
        _connections = connections;
        _options = options;
        _settings = options.Control ?? throw new ArgumentException("The agent isn't managed through a control database.", nameof(options));
        _protector = protector;
        _email = email;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Completes after the first time the link reached the control database and did its round.</summary>
    public Task FirstContact => _firstContact.Task;

    /// <summary>Why the newest settings (or parts of them) weren't applied; null when they all were.</summary>
    public string? ConfigError => _configError;

    private Guid AgentId => _settings.AgentId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _agent.Ready.WaitAsync(stoppingToken);
            _key = _settings.OpenKey(_protector);
            _control = new ControlDatabase(_connections, _settings.OpenServer(_protector), _settings.Database);
            await LoadAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Without its key or its sign-in the agent can't be managed; it keeps running what it has.
            _logger.LogCritical(ex,
                "The Sync Agent can't read how to reach its control database {Control}. It keeps running its sync groups, " +
                "but can't take changes. Install the agent package from the app again.", _settings.Description);
            _firstContact.TrySetException(ex);
            return;
        }

        _logger.LogInformation("The Sync Agent is managed through {Control} as '{Name}'.", _settings.Description, _settings.Name);
        while (!stoppingToken.IsCancellationRequested)
        {
            FollowClock();
            try
            {
                await PollAsync(stoppingToken);
                if (_outageSince is not null)
                {
                    _logger.LogInformation("The Sync Agent reaches its control database {Control} again.", _settings.Description);
                }

                _outageSince = null;
                _outageReason = null;
                _firstContact.TrySetResult();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var reason = ex is SqlException sql ? SqlErrorTranslator.ToFriendlyMessage(sql) : ex.Message;
                if (_outageSince is null || _outageReason != reason)
                {
                    if (ex is SqlException)
                    {
                        _logger.LogWarning("The Sync Agent can't reach its control database {Control}: {Reason} It keeps running its sync groups and tries again.",
                            _settings.Description, reason);
                    }
                    else
                    {
                        _logger.LogError(ex, "The Sync Agent's link to its control database {Control} failed.", _settings.Description);
                    }
                }

                _outageSince ??= _time.GetUtcNow();
                _outageReason = reason;
            }

            await AlertAsync(stoppingToken);
            try
            {
                await Task.Delay(_options.ControlPollInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// When the clock was set back, what was planned or noted by it moves back too. Otherwise the agent would send no
    /// heartbeat, and the app say it isn't heard from, until the clock is where it was before.
    /// </summary>
    private void FollowClock()
    {
        var now = _time.GetUtcNow();
        if (now < _lastRound)
        {
            var back = _lastRound - now;
            _lastReport = null;
            _nextPrune = now;
            _nextEmailAttempt = _nextEmailAttempt > now ? _nextEmailAttempt - back : _nextEmailAttempt;
            _outageSince -= back;
        }

        _lastRound = now;
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        _applied = long.TryParse(await _store.GetSettingAsync(Setting("applied_revision"), cancellationToken), NumberStyles.None, CultureInfo.InvariantCulture, out var applied)
            ? applied
            : 0;
        _pushedRunId = long.TryParse(await _store.GetSettingAsync(Setting("pushed_run"), cancellationToken), NumberStyles.None, CultureInfo.InvariantCulture, out var pushed)
            ? pushed
            : 0;
        if (await _store.GetSettingAsync(Setting("alerts"), cancellationToken) is { } alerts)
        {
            _alertSettings = JsonSerializer.Deserialize<ControlAlerts>(alerts, AgentProtocol.Json);
        }

        if (await _store.GetSettingAsync(Setting("commands"), cancellationToken) is { } done)
        {
            _done = JsonSerializer.Deserialize<Dictionary<Guid, DateTimeOffset>>(done, AgentProtocol.Json) ?? [];
        }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        var row = await _control!.GetConfigAsync(AgentId, cancellationToken);
        if (row is null)
        {
            if (!_unregistered)
            {
                _logger.LogWarning("The Sync Agent isn't registered in {Control} any more. It keeps running its last settings.", _settings.Description);
            }

            _unregistered = true;
            return;
        }

        _unregistered = false;
        await ApplyConfigAsync(row, cancellationToken);
        await RunCommandsAsync(cancellationToken);
        await PushRunsAsync(cancellationToken);
        await ReportAsync(cancellationToken);

        var now = _time.GetUtcNow();
        if (now >= _nextPrune)
        {
            _nextPrune = now + PruneInterval;
            await _control.PruneAsync(AgentId, now - _options.HistoryRetention, cancellationToken);
        }
    }

    private async Task ApplyConfigAsync(ControlConfigRow row, CancellationToken cancellationToken)
    {
        if (row.Revision < _applied)
        {
            Reject(row.Revision,
                $"The control database has older settings (revision {row.Revision}) than the agent already applied (revision {_applied}), " +
                "so they were ignored. If the control database was restored from a backup, change anything about this agent's sync groups " +
                "in the app to send its settings again.");
            return;
        }

        if (row.Revision == _applied && _appliedSinceStart)
        {
            return;
        }

        if (row.Config is null)
        {
            // Never written: nothing to apply yet.
            if (row.Revision != 0)
            {
                Reject(row.Revision, Unsigned);
            }

            return;
        }

        AgentConfig config;
        try
        {
            config = ControlDocument.Open<AgentConfig>(row.Config, row.Signature, _key!);
            if (config.AgentId != AgentId || config.Revision != row.Revision)
            {
                throw new ControlSecurityException("The settings are for another agent or another revision.");
            }
        }
        catch (Exception ex) when (ex is ControlSecurityException or JsonException)
        {
            Reject(row.Revision, Unsigned);
            return;
        }

        var problems = new List<string>();
        var servers = new Dictionary<Guid, ServerRegistration>();
        foreach (var server in config.Servers)
        {
            try
            {
                servers[server.Id] = server.Open(_key!, AgentId);
            }
            catch (ControlSecurityException ex)
            {
                problems.Add($"{server.DisplayName}: {ex.Message}");
            }
        }

        await ApplyGroupsAsync(config, servers, problems, cancellationToken);

        _alertSettings = config.Alerts;
        await _store.SetSettingAsync(Setting("alerts"),
            config.Alerts is null ? null : JsonSerializer.Serialize(config.Alerts, AgentProtocol.Json), cancellationToken);
        _applied = row.Revision;
        _appliedSinceStart = true;
        _rejectedRevision = -1;
        await _store.SetSettingAsync(Setting("applied_revision"), row.Revision.ToString(CultureInfo.InvariantCulture), cancellationToken);
        _configError = problems.Count == 0 ? null : string.Join("\n", problems);
        if (_configError is null)
        {
            _logger.LogInformation("Applied settings revision {Revision} from {Control}: {Groups} sync group(s).",
                row.Revision, _settings.Description, config.Groups.Count);
        }
        else
        {
            _logger.LogWarning("Applied settings revision {Revision} from {Control}, except: {Problems}",
                row.Revision, _settings.Description, _configError);
        }
    }

    private const string Unsigned =
        "The agent's settings in the control database don't carry a valid signature from its key, so they were ignored. " +
        "They were changed outside the app, or the agent was installed with another agent's package.";

    private void Reject(long revision, string reason)
    {
        _configError = reason;
        if (_rejectedRevision != revision)
        {
            _rejectedRevision = revision;
            _logger.LogWarning("Settings revision {Revision} from {Control} were ignored: {Reason}", revision, _settings.Description, reason);
        }
    }

    /// <summary>Makes the agent's groups and servers what the settings say.</summary>
    private async Task ApplyGroupsAsync(AgentConfig config, IReadOnlyDictionary<Guid, ServerRegistration> servers, List<string> problems, CancellationToken cancellationToken)
    {
        var current = (await _agent.GetStatusAsync(cancellationToken)).Groups.ToDictionary(g => g.Group.Id, g => g.Group);
        foreach (var group in config.Groups)
        {
            try
            {
                var used = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).Distinct().ToList();
                if (used.Any(id => !servers.ContainsKey(id)))
                {
                    problems.Add($"'{group.Name}' wasn't changed: the agent can't read the details of a server it uses.");
                    continue;
                }

                if (!current.TryGetValue(group.Id, out var existing) || !SameDefinition(existing, group))
                {
                    await _agent.SaveGroupAsync(new SaveGroupRequest(group, used.Select(id => servers[id]).ToList()), cancellationToken);
                }
                else if (existing.IsPaused != group.IsPaused)
                {
                    await _agent.SetPausedAsync(new SetPausedRequest(group.Id, group.IsPaused), cancellationToken);
                }
            }
            catch (AgentRequestException ex)
            {
                problems.Add($"'{group.Name}' wasn't changed: {ex.Message}");
            }
        }

        foreach (var (id, group) in current.Where(c => config.FindGroup(c.Key) is null))
        {
            try
            {
                await _agent.DeleteGroupAsync(id, cancellationToken);
            }
            catch (AgentRequestException ex)
            {
                problems.Add($"'{group.Name}' wasn't removed: {ex.Message}");
            }
        }

        // New sign-in details for servers of groups that didn't change otherwise.
        var stored = await _store.GetServersAsync(includePasswords: true, cancellationToken);
        foreach (var server in servers.Values)
        {
            if (stored.TryGetValue(server.Id, out var known) && !SameServer(known, server))
            {
                try
                {
                    await _agent.UpdateServerAsync(server, cancellationToken);
                }
                catch (AgentRequestException ex)
                {
                    problems.Add($"{server.EffectiveName}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>The same group apart from whether it's paused and where its destinations stand (the agent's to know).</summary>
    private static bool SameDefinition(SyncGroup a, SyncGroup b) =>
        JsonSerializer.Serialize(Normalize(a), AgentProtocol.Json) == JsonSerializer.Serialize(Normalize(b), AgentProtocol.Json);

    private static SyncGroup Normalize(SyncGroup group) => group with
    {
        IsPaused = false,
        Members = group.Members.Select(m => m with { State = SyncMemberState.Initializing }).ToList(),
    };

    private static bool SameServer(ServerRegistration a, ServerRegistration b) =>
        a.EffectiveName == b.EffectiveName &&
        string.Equals(a.Address, b.Address, StringComparison.OrdinalIgnoreCase) &&
        a.Authentication == b.Authentication &&
        string.Equals(a.UserName, b.UserName, StringComparison.Ordinal) &&
        a.Encryption == b.Encryption &&
        a.TrustServerCertificate == b.TrustServerCertificate &&
        (!b.RequiresPassword || string.Equals(a.Password, b.Password, StringComparison.Ordinal));

    private async Task RunCommandsAsync(CancellationToken cancellationToken)
    {
        var rows = await _control!.GetPendingCommandsAsync(AgentId, cancellationToken);
        if (rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (!_unwritten.TryGetValue(row.Id, out var error))
            {
                try
                {
                    error = await RunCommandAsync(row, cancellationToken);
                }
                catch (AgentRequestException ex)
                {
                    error = ex.Message;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "The Sync Agent failed to carry out a request from {Control}.", _settings.Description);
                    error = $"The agent couldn't carry out the request: {ex.Message}";
                }

                if (error is not null)
                {
                    _logger.LogWarning("A request from {Control} wasn't carried out: {Reason}", _settings.Description, error);
                }

                // Remembered until it's written: the app shows it to whoever asked. Asked again after a failed write, the
                // answer would only be that the request was carried out before.
                _unwritten[row.Id] = error;
                await RememberDoneAsync(cancellationToken);
            }

            await _control.CompleteCommandAsync(row.Id, error, cancellationToken);
            _unwritten.Remove(row.Id);
        }
    }

    /// <summary>Remembers what was done, also over a restart, for as long as a copy of it could still be accepted.</summary>
    private async Task RememberDoneAsync(CancellationToken cancellationToken)
    {
        var keep = _time.GetUtcNow() - AgentCommand.Lifetime * 2;
        _done = _done.Where(d => d.Value > keep).ToDictionary();
        await _store.SetSettingAsync(Setting("commands"), JsonSerializer.Serialize(_done, AgentProtocol.Json), cancellationToken);
    }

    private async Task<string?> RunCommandAsync(ControlCommandRow row, CancellationToken cancellationToken)
    {
        AgentCommand command;
        try
        {
            command = ControlDocument.Open<AgentCommand>(row.Command, row.Signature, _key!);
        }
        catch (Exception ex) when (ex is ControlSecurityException or JsonException)
        {
            return "The request doesn't carry a valid signature from this agent's key, so it was ignored.";
        }

        if (command.AgentId != AgentId)
        {
            return "The request is for another agent, so it was ignored.";
        }

        if (!command.IsCurrent(_time.GetUtcNow()))
        {
            return "The request expired before the agent got it. If the clocks of this server and the app's computer are far apart, set them right.";
        }

        if (!_done.TryAdd(command.Id, command.IssuedUtc))
        {
            return AgentCommand.AlreadyDone;
        }

        switch (command.Kind)
        {
            case AgentCommandKind.SyncNow:
                await _agent.SyncNowAsync(new SyncNowRequest(command.GroupId, command.MemberId), cancellationToken);
                return null;
            case AgentCommandKind.Reinitialize when command.MemberId is { } memberId:
                await _agent.ReinitializeAsync(new ReinitializeRequest(command.GroupId, memberId, command.RecreateTables), cancellationToken);
                return null;
            case AgentCommandKind.Reinitialize:
                return "The request doesn't say which destination to copy again.";
            default:
                return "The agent doesn't know this request. Update the agent to the app's version.";
        }
    }

    private async Task PushRunsAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var runs = await _store.GetRunsAfterAsync(_pushedRunId, RunBatch, cancellationToken);
            if (runs.Count == 0)
            {
                return;
            }

            await _control!.AddRunsAsync(AgentId, runs.Select(r => r.Run).ToList(), cancellationToken);
            _pushedRunId = runs[^1].Id;
            await _store.SetSettingAsync(Setting("pushed_run"), _pushedRunId.ToString(CultureInfo.InvariantCulture), cancellationToken);
            if (runs.Count < RunBatch)
            {
                return;
            }
        }
    }

    private async Task ReportAsync(CancellationToken cancellationToken)
    {
        var status = await _agent.GetStatusAsync(cancellationToken);
        var json = JsonSerializer.Serialize(status, AgentProtocol.Json);
        var report = $"{_applied}\n{_configError}\n{json}";
        var now = _time.GetUtcNow();
        if (report == _lastReport && now - _lastReportUtc < _options.HeartbeatInterval)
        {
            return;
        }

        await _control!.WriteReportAsync(AgentId, new ControlAgentReport
        {
            MachineName = status.Agent.MachineName,
            Version = status.Agent.Version,
            ProtocolVersion = status.Agent.ProtocolVersion,
            Account = status.Agent.Account,
            StartedUtc = status.Agent.StartedUtc,
            AppliedRevision = _applied,
            ConfigError = _configError,
            Status = json,
        }, cancellationToken);
        _lastReport = report;
        _lastReportUtc = now;
    }

    /// <summary>Emails what changed for the worse (or better), if the settings say where to.</summary>
    private async Task AlertAsync(CancellationToken cancellationToken)
    {
        var settings = _alertSettings;
        if (settings is null)
        {
            _unsent.Clear();
            return;
        }

        AgentStatus status;
        try
        {
            status = await _agent.GetStatusAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var machine = status.Agent.MachineName;
        var health = _outageSince is { } since && now - since >= _options.ControlOutageAlertAfter
            ? new SyncAgentHealth(HealthLevel.Error,
                $"The Sync Agent on {machine} can't reach its control database {_settings.Description} since " +
                $"{since.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}: {_outageReason} " +
                "It keeps running its sync groups, but changes made in the app don't reach it and the app can't see how it's doing.")
            : _configError is { } error
                ? new SyncAgentHealth(HealthLevel.Warning, $"The Sync Agent on {machine} couldn't apply all of its settings: {error}")
                : new SyncAgentHealth(HealthLevel.Healthy, $"The Sync Agent on {machine} works.");
        var overview = new ReplicationOverview([], [], [], now)
        {
            Syncs = AgentStatusText.Destinations(status),
            SyncAgent = health,
        };
        _unsent.AddRange(_monitor.Process(overview, settings.Options, now));
        if (_unsent.Count > MaxUnsentAlerts)
        {
            _unsent.RemoveRange(0, _unsent.Count - MaxUnsentAlerts);
        }

        if (_unsent.Count == 0 || now < _nextEmailAttempt)
        {
            return;
        }

        try
        {
            var email = AlertText.ForEmail(_unsent, machine,
                $"Sent by the Sync Agent '{_settings.Name}' on {machine}. Open SQL Server Replicator where you manage this agent for details and actions.");
            await _email.SendAsync(settings.OpenEmail(_key!, AgentId), email, cancellationToken);
            _unsent.Clear();
            _emailRetryDelay = TimeSpan.FromMinutes(1);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The Sync Agent couldn't email its alerts: {Reason}", ex is ControlSecurityException ? ex.Message : EmailSender.Describe(ex));
            _nextEmailAttempt = now + _emailRetryDelay;
            _emailRetryDelay = TimeSpan.FromTicks(Math.Min(_emailRetryDelay.Ticks * 2, MaxEmailRetryDelay.Ticks));
        }
    }

    private string Setting(string name) => $"control.{AgentId:N}.{name}";
}
