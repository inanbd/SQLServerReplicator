using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Agent;

public sealed record AgentOptions
{
    /// <summary>Holds the agent's database. Only the system and administrators can open it.</summary>
    public required string DataFolder { get; init; }
    public string PipeName { get; init; } = AgentProtocol.PipeName;

    /// <summary>Windows accounts (SIDs) allowed to use the pipe besides the system and administrators.</summary>
    public IReadOnlyList<string> AllowedUserSids { get; init; } = [];

    /// <summary>How many groups sync at the same time. A group's destinations always sync one after another.</summary>
    public int MaxParallelGroups { get; init; } = 4;
    public int MinIntervalSeconds { get; init; } = 5;
    public TimeSpan HistoryRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The longest wait between retries of a destination that keeps failing.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The control database this agent is managed through; null when the app on this computer manages it.</summary>
    public ControlSettings? Control { get; init; }

    /// <summary>How often a managed agent looks for new settings and commands.</summary>
    public TimeSpan ControlPollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How often a managed agent tells the control database it's alive, even when nothing changed.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a managed agent may lose its control database before it emails about it.</summary>
    public TimeSpan ControlOutageAlertAfter { get; init; } = TimeSpan.FromMinutes(2);

    public string DatabasePath => Path.Combine(DataFolder, "agent.db");

    public static string DefaultDataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SQL Server Replicator", "Agent");
}

/// <summary>
/// The Sync Agent: keeps the sync groups, runs each destination on its group's interval, and answers
/// the app's requests. Destinations of one group run one after another, so two runs never write to
/// the same source at once; different groups run side by side.
/// </summary>
public sealed class SyncAgent : BackgroundService
{
    private readonly AgentStore _store;
    private readonly SyncEngine _engine;
    private readonly AgentOptions _options;
    private readonly ILogger<SyncAgent> _logger;
    private readonly TimeProvider _time;

    // Serializes changes to the definitions (groups, servers) so they reach the store in order.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Guards everything below.
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, SyncGroup> _groups = [];
    private readonly Dictionary<(Guid Group, Guid Member), MemberRecord> _members = [];
    private readonly Dictionary<(Guid Group, Guid Member), DateTimeOffset> _due = [];
    private readonly Dictionary<(Guid Group, Guid Member), DateTimeOffset> _requested = [];
    private readonly Dictionary<(Guid Group, Guid Member), int> _generation = [];
    private readonly Dictionary<(Guid Group, Guid Member), string> _activity = [];

    // Where each destination's copied objects stand; the next run after a restart checks them again.
    private readonly Dictionary<(Guid Group, Guid Member), SyncObjectStatus> _objects = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _running = [];
    private readonly List<Task> _runners = [];

    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SyncAgent(AgentStore store, ISqlConnectionFactory connections, AgentOptions options, ILogger<SyncAgent> logger, TimeProvider? time = null)
    {
        _store = store;
        _engine = new SyncEngine(connections);
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Info = new AgentInfo
        {
            Version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0",
            MachineName = Environment.MachineName,
            Account = AccountName(),
            StartedUtc = _time.GetUtcNow(),
            ManagedBy = options.Control?.Description,
        };
    }

    public AgentInfo Info { get; }

    /// <summary>
    /// The account the agent runs as, as Windows names it to SQL Server on this computer: NT AUTHORITY\SYSTEM for the
    /// service. (Environment.UserDomainName and UserName give WORKGROUP\COMPUTER$ for that account, which no server knows.)
    /// </summary>
    private static string AccountName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Environment.UserName;
        }

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.Name;
    }

    /// <summary>Completes once the groups are loaded and runs can start.</summary>
    public Task Ready => _loaded.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await LoadAsync(stoppingToken);
            _loaded.TrySetResult();
        }
        catch (Exception ex)
        {
            _loaded.TrySetException(ex);
            throw;
        }

        var nextPrune = _time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            StartDueRuns(stoppingToken);
            if (_time.GetUtcNow() >= nextPrune)
            {
                nextPrune = _time.GetUtcNow().AddHours(1);
                await PruneAsync(stoppingToken);
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Task[] runners;
        lock (_lock)
        {
            foreach (var cancellation in _running.Values)
            {
                cancellation.Cancel();
            }

            runners = [.. _runners];
        }

        // Runs stop at their next statement; their transactions roll back and they are repeated after the restart.
        await Task.WhenAll(runners.Select(r => r.ContinueWith(_ => { }, TaskScheduler.Default)));
    }

    public async Task<AgentStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        var servers = await _store.GetServersAsync(includePasswords: false, cancellationToken);
        lock (_lock)
        {
            var groups = _groups.Values
                .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => new AgentGroupStatus(WithStates(g), g.Members.Select(m => MemberStatus(g, m)).ToList()))
                .ToList();
            return new AgentStatus(
                Info,
                groups,
                servers.Values.Select(s => new AgentServer(s.Id, s.EffectiveName, s.Address, s.Authentication, s.UserName)).ToList());
        }
    }

    public async Task<SyncGroup> SaveGroupAsync(SaveGroupRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        var group = request.Group;
        SyncGroupRules.Validate(group, _options.MinIntervalSeconds);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var known = await _store.GetServersAsync(includePasswords: false, cancellationToken);
            var sent = request.Servers.ToDictionary(s => s.Id);
            var used = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).ToHashSet();
            foreach (var id in used)
            {
                var server = sent.GetValueOrDefault(id) ?? known.GetValueOrDefault(id)
                             ?? throw new AgentRequestException("The group uses a server the agent doesn't know. Send the server with the group.");
                SyncGroupRules.CheckSignIn(server);
            }

            SyncGroup? previous;
            lock (_lock)
            {
                previous = _groups.GetValueOrDefault(group.Id);
            }

            SyncGroupRules.CheckChange(previous, group);

            foreach (var server in request.Servers.Where(s => used.Contains(s.Id)))
            {
                await _store.SaveServerAsync(server, cancellationToken);
            }

            // States are the agent's to keep; whatever the request says about them is ignored.
            var stored = group with { Members = group.Members.Select(m => m with { State = SyncMemberState.Initializing }).ToList() };
            await _store.SaveGroupAsync(stored, cancellationToken);

            var changed = new List<MemberRecord>();
            var removed = new List<Guid>();
            lock (_lock)
            {
                _groups[group.Id] = stored;
                var now = _time.GetUtcNow();
                foreach (var member in group.Members)
                {
                    var key = (group.Id, member.Id);
                    var before = previous?.FindMember(member.Id);
                    var moved = before is not null && (before.ServerId != member.ServerId ||
                                                       !string.Equals(before.Database, member.Database, StringComparison.OrdinalIgnoreCase));
                    if (_members.ContainsKey(key) && !moved)
                    {
                        // Whatever changed (tables, filters, schedule, objects…), the next run picks it up:
                        // added tables and new row filters are copied on their own, not the whole group.
                        _due[key] = now;
                        continue;
                    }

                    if (moved)
                    {
                        // A destination moved to another database starts again there, like a new one. A run
                        // still busy with the old database doesn't get to decide the new one's state.
                        var generation = _generation.GetValueOrDefault(key) + 1;
                        Forget(key);
                        _generation[key] = generation;
                    }

                    var record = new MemberRecord { GroupId = group.Id, MemberId = member.Id };
                    _members[key] = record;
                    _due[key] = now;
                    changed.Add(record);
                }

                if (previous is not null)
                {
                    foreach (var member in previous.Members.Where(m => group.FindMember(m.Id) is null))
                    {
                        Forget((group.Id, member.Id));
                        removed.Add(member.Id);
                    }
                }
            }

            foreach (var record in changed)
            {
                await _store.SaveMemberAsync(record, cancellationToken);
            }

            foreach (var memberId in removed)
            {
                await _store.DeleteMemberAsync(group.Id, memberId, cancellationToken);
            }

            await DeleteUnusedServersAsync(cancellationToken);
            _logger.LogInformation("Sync group {Group} saved with {Members} destination(s).", group.Name, group.Members.Count);
            _wake.Release();
            lock (_lock)
            {
                return WithStates(stored);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            SyncGroup group;
            lock (_lock)
            {
                group = FindGroup(groupId);
                _groups.Remove(groupId);
                foreach (var member in group.Members)
                {
                    Forget((groupId, member.Id));
                }

                if (_running.TryGetValue(groupId, out var cancellation))
                {
                    cancellation.Cancel();
                }
            }

            await _store.DeleteGroupAsync(groupId, cancellationToken);
            await DeleteUnusedServersAsync(cancellationToken);
            _logger.LogInformation("Sync group {Group} deleted.", group.Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SyncNowAsync(SyncNowRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        lock (_lock)
        {
            var group = FindGroup(request.GroupId);
            if (group.IsPaused)
            {
                throw new AgentRequestException($"{group.Name} is paused. Resume it to sync.");
            }

            var members = request.MemberId is { } memberId
                ? [group.FindMember(memberId) ?? throw new AgentRequestException("That destination isn't in the group any more.")]
                : group.Members;
            var now = _time.GetUtcNow();
            foreach (var member in members)
            {
                var key = (group.Id, member.Id);
                if (member.IsPaused)
                {
                    if (request.MemberId is not null)
                    {
                        throw new AgentRequestException($"{member.Database} is paused. Resume it to sync.");
                    }

                    continue;
                }

                if (_members[key].State == SyncMemberState.NeedsReinitialization)
                {
                    if (request.MemberId is not null)
                    {
                        throw new AgentRequestException($"{member.Database} must be copied again before it can sync. Choose \"Copy the data again\".");
                    }

                    continue;
                }

                _due[key] = now;
                _requested[key] = now;
            }
        }

        _wake.Release();
    }

    public async Task ReinitializeAsync(ReinitializeRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            MemberRecord record;
            lock (_lock)
            {
                var group = FindGroup(request.GroupId);
                var member = group.FindMember(request.MemberId) ?? throw new AgentRequestException("That destination isn't in the group any more.");
                var key = (group.Id, member.Id);
                record = _members[key] with { State = SyncMemberState.Initializing, CopyRequested = true, RecreateTables = request.RecreateTables };
                _members[key] = record;
                _generation[key] = _generation.GetValueOrDefault(key) + 1;
                _due[key] = _time.GetUtcNow();
                _requested[key] = _time.GetUtcNow();
            }

            await _store.SaveMemberAsync(record, cancellationToken);
            _wake.Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetPausedAsync(SetPausedRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            SyncGroup group;
            lock (_lock)
            {
                group = FindGroup(request.GroupId) with { IsPaused = request.Paused };
                _groups[group.Id] = group;
                if (!request.Paused)
                {
                    foreach (var member in group.Members)
                    {
                        _due[(group.Id, member.Id)] = _time.GetUtcNow();
                    }
                }
            }

            await _store.SaveGroupAsync(group, cancellationToken);
            _logger.LogInformation(request.Paused ? "Sync group {Group} paused." : "Sync group {Group} resumed.", group.Name);
            _wake.Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateServerAsync(ServerRegistration server, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        SyncGroupRules.CheckSignIn(server);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var known = await _store.GetServersAsync(includePasswords: false, cancellationToken);
            if (!known.ContainsKey(server.Id))
            {
                throw new AgentRequestException("No sync group uses that server.");
            }

            await _store.SaveServerAsync(server, cancellationToken);
            lock (_lock)
            {
                // Destinations that were failing get another try straight away with the new details.
                foreach (var (key, record) in _members.Where(m => m.Value.ConsecutiveFailures > 0 && m.Value.State != SyncMemberState.NeedsReinitialization))
                {
                    _due[key] = _time.GetUtcNow();
                }
            }

            _wake.Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncRunResult>> GetHistoryAsync(HistoryRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        lock (_lock)
        {
            FindGroup(request.GroupId);
        }

        return await _store.GetRunsAsync(request.GroupId, request.MemberId, request.Count, cancellationToken);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        await _store.InitializeAsync(cancellationToken);
        var groups = await _store.GetGroupsAsync(cancellationToken);
        var records = (await _store.GetMembersAsync(cancellationToken)).ToDictionary(r => (r.GroupId, r.MemberId));
        var missing = new List<MemberRecord>();
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var group in groups)
            {
                _groups[group.Id] = group;
                foreach (var member in group.Members)
                {
                    var key = (group.Id, member.Id);
                    if (!records.TryGetValue(key, out var record))
                    {
                        record = new MemberRecord { GroupId = group.Id, MemberId = member.Id };
                        missing.Add(record);
                    }

                    _members[key] = record;
                    _due[key] = now;
                }
            }
        }

        foreach (var record in missing)
        {
            await _store.SaveMemberAsync(record, cancellationToken);
        }

        _logger.LogInformation("Sync Agent {Version} started with {Groups} sync group(s).", Info.Version, groups.Count);
    }

    private void StartDueRuns(CancellationToken stoppingToken)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var group in _groups.Values.OrderBy(g => g.CreatedUtc))
            {
                if (_running.Count >= _options.MaxParallelGroups)
                {
                    return;
                }

                if (group.IsPaused || _running.ContainsKey(group.Id))
                {
                    continue;
                }

                var due = group.Members.Where(m => !m.IsPaused && IsDue((group.Id, m.Id), now)).Select(m => m.Id).ToList();
                if (due.Count == 0)
                {
                    continue;
                }

                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                _running[group.Id] = cancellation;
                var runner = Task.Run(() => RunGroupAsync(group.Id, due, cancellation.Token), CancellationToken.None);
                _runners.Add(runner);
                _ = runner.ContinueWith(_ =>
                {
                    lock (_lock)
                    {
                        if (_running.TryGetValue(group.Id, out var current) && current == cancellation)
                        {
                            _running.Remove(group.Id);
                        }

                        _runners.Remove(runner);
                    }

                    cancellation.Dispose();
                    _wake.Release();
                }, TaskScheduler.Default);
            }
        }
    }

    private bool IsDue((Guid, Guid) key, DateTimeOffset now) =>
        _members.TryGetValue(key, out var record) &&
        record.State != SyncMemberState.NeedsReinitialization &&
        _due.TryGetValue(key, out var due) && due <= now;

    private async Task RunGroupAsync(Guid groupId, IReadOnlyList<Guid> memberIds, CancellationToken cancellationToken)
    {
        foreach (var memberId in memberIds)
        {
            SyncGroup? group;
            SyncMember? member;
            MemberRecord? record;
            int generation;
            var key = (groupId, memberId);
            lock (_lock)
            {
                // Read the latest definition: the group may have changed since the run was planned.
                group = _groups.GetValueOrDefault(groupId);
                member = group?.FindMember(memberId);
                record = _members.GetValueOrDefault(key);
                generation = _generation.GetValueOrDefault(key);
                if (cancellationToken.IsCancellationRequested || group is null || member is null || record is null ||
                    group.IsPaused || member.IsPaused || record.State == SyncMemberState.NeedsReinitialization)
                {
                    continue;
                }

                _activity[key] = record.State == SyncMemberState.Initializing ? "Starting the first copy" : "Syncing";
            }

            var started = _time.GetUtcNow();
            SyncRunResult result;
            try
            {
                var servers = await _store.GetServersAsync(includePasswords: true, cancellationToken);
                if (record.State == SyncMemberState.Initializing)
                {
                    var target = record.CopyRequested ? member with { Initialization = SyncInitialization.CopyData } : member;
                    result = await _engine.InitializeAsync(group, target, servers, record.RecreateTables, new ActivityReporter(this, key), cancellationToken);
                }
                else
                {
                    result = await _engine.SyncAsync(group, member, servers, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (_lock)
                {
                    _activity.Remove(key);
                }

                return;
            }
            catch (Exception ex)
            {
                // The engine reports its own failures; this is the agent's (its database, a password it can't decrypt).
                _logger.LogError(ex, "Sync Agent failed to run {Group} → {Database}.", group.Name, member.Database);
                result = new SyncRunResult
                {
                    GroupId = groupId,
                    MemberId = memberId,
                    Kind = record.State == SyncMemberState.Initializing ? SyncRunKind.Initialize : SyncRunKind.Sync,
                    StartedUtc = started,
                    FinishedUtc = _time.GetUtcNow(),
                    Error = $"The Sync Agent couldn't run: {ex.Message}",
                };
            }

            await RecordAsync(group, member, result, started, generation);
        }
    }

    private async Task RecordAsync(SyncGroup group, SyncMember member, SyncRunResult result, DateTimeOffset started, int generation)
    {
        var key = (group.Id, member.Id);
        MemberRecord previous;
        MemberRecord updated;
        lock (_lock)
        {
            _activity.Remove(key);
            if (!_groups.ContainsKey(group.Id) || !_members.TryGetValue(key, out previous!))
            {
                return; // Deleted while it ran.
            }

            updated = previous with { LastRunUtc = result.FinishedUtc };
            updated = result.Succeeded
                ? updated with
                {
                    LastSuccessUtc = result.FinishedUtc,
                    LastError = null,
                    ConsecutiveFailures = 0,
                    RowsToMember = previous.RowsToMember + result.RowsToMember,
                    RowsToSource = previous.RowsToSource + result.RowsToSource,
                    Conflicts = previous.Conflicts + result.Conflicts,
                }
                : updated with { LastError = result.Error, ConsecutiveFailures = previous.ConsecutiveFailures + 1 };

            // Unless the user asked for something else while this ran (a new copy, say), the result decides the state.
            if (_generation.GetValueOrDefault(key) == generation)
            {
                if (result.Succeeded)
                {
                    updated = updated with { State = SyncMemberState.Ready, CopyRequested = false, RecreateTables = false };
                }
                else if (result.NeedsReinitialization)
                {
                    updated = updated with { State = SyncMemberState.NeedsReinitialization };
                }
            }

            _members[key] = updated;
            var previousObjects = _objects.GetValueOrDefault(key);
            if (result.Objects is { } objects)
            {
                _objects[key] = objects;
                if (objects.Failed.Count > 0 && (previousObjects is null || previousObjects.Failed.Count == 0 || previousObjects.Failed[0] != objects.Failed[0]))
                {
                    _logger.LogWarning("Sync group {Group}: {Count} object(s) couldn't be copied to {Database}, e.g. {Problem}",
                        group.Name, objects.Failed.Count, member.Database, objects.Failed[0].ToString());
                }
            }
            else if (result.Succeeded)
            {
                _objects.Remove(key);
            }

            var now = _time.GetUtcNow();
            if (_requested.TryGetValue(key, out var requested) && requested > started)
            {
                _due[key] = now; // Asked for again while it ran.
            }
            else
            {
                _requested.Remove(key);
                _due[key] = now + Delay(_groups.GetValueOrDefault(group.Id) ?? group, member, updated);
            }
        }

        await _store.SaveMemberAsync(updated, CancellationToken.None);
        if (result.Kind == SyncRunKind.Initialize || !result.Succeeded || result.RowsToMember > 0 || result.RowsToSource > 0 || result.Conflicts > 0 ||
            result.ObjectsChanged > 0 || result.TableChanges.Count > 0)
        {
            await _store.AddRunAsync(result, CancellationToken.None);
        }

        if (!result.Succeeded && (previous.ConsecutiveFailures == 0 || previous.LastError != result.Error))
        {
            _logger.LogWarning("Sync group {Group}: {Database} {What}: {Error}", group.Name, member.Database,
                result.NeedsReinitialization ? "must be copied again" : "couldn't sync", result.Error);
        }
        else if (result.Succeeded && previous.ConsecutiveFailures > 0)
        {
            _logger.LogInformation("Sync group {Group}: {Database} syncs again.", group.Name, member.Database);
        }
    }

    /// <summary>The destination's interval after a success; after failures, longer and longer up to the maximum.</summary>
    private TimeSpan Delay(SyncGroup group, SyncMember member, MemberRecord record)
    {
        var interval = TimeSpan.FromSeconds(group.IntervalFor(group.FindMember(member.Id) ?? member));
        if (record.ConsecutiveFailures == 0)
        {
            return interval;
        }

        var backoff = interval * Math.Pow(2, Math.Min(record.ConsecutiveFailures - 1, 10));
        return backoff > _options.MaxRetryDelay ? (interval > _options.MaxRetryDelay ? interval : _options.MaxRetryDelay) : backoff;
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _store.PruneRunsAsync(_time.GetUtcNow() - _options.HistoryRetention, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't remove old sync history.");
        }
    }

    private async Task DeleteUnusedServersAsync(CancellationToken cancellationToken)
    {
        HashSet<Guid> used;
        lock (_lock)
        {
            used = _groups.Values.SelectMany(g => g.Members.Select(m => m.ServerId).Append(g.SourceServerId)).ToHashSet();
        }

        await _store.DeleteServersExceptAsync(used, cancellationToken);
    }

    private void Forget((Guid Group, Guid Member) key)
    {
        _objects.Remove(key);
        _engine.Objects.Forget(key.Group, key.Member);
        _members.Remove(key);
        _due.Remove(key);
        _requested.Remove(key);
        _generation.Remove(key);
    }

    private SyncGroup FindGroup(Guid groupId) =>
        _groups.GetValueOrDefault(groupId) ?? throw new AgentRequestException("The agent doesn't have that sync group (it may have been deleted).");

    private SyncGroup WithStates(SyncGroup group) =>
        group with
        {
            Members = group.Members
                .Select(m => m with { State = _members.TryGetValue((group.Id, m.Id), out var r) ? r.State : SyncMemberState.Initializing })
                .ToList(),
        };

    private AgentMemberStatus MemberStatus(SyncGroup group, SyncMember member)
    {
        var key = (group.Id, member.Id);
        var record = _members.GetValueOrDefault(key) ?? new MemberRecord { GroupId = group.Id, MemberId = member.Id };
        var running = _activity.TryGetValue(key, out var activity);
        return new AgentMemberStatus
        {
            MemberId = member.Id,
            State = record.State,
            IsRunning = running,
            Activity = activity,
            LastRunUtc = record.LastRunUtc,
            LastSuccessUtc = record.LastSuccessUtc,
            LastError = record.LastError,
            ConsecutiveFailures = record.ConsecutiveFailures,
            NextRunUtc = group.IsPaused || member.IsPaused || running || record.State == SyncMemberState.NeedsReinitialization ? null : _due.GetValueOrDefault(key),
            RowsToMember = record.RowsToMember,
            RowsToSource = record.RowsToSource,
            Conflicts = record.Conflicts,
            Objects = _objects.GetValueOrDefault(key),
        };
    }

    private sealed class ActivityReporter(SyncAgent agent, (Guid, Guid) key) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (agent._lock)
            {
                if (agent._activity.ContainsKey(key))
                {
                    agent._activity[key] = value;
                }
            }
        }
    }
}
