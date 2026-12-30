using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Makes the backups: it keeps the backup plans, backs up each database when its plan says so, and deletes the files
/// that are no longer needed. One server backs up one database at a time; a few servers do it side by side.
/// </summary>
public sealed class BackupAgent(
    AgentStore store, IBackupRunner runner, SyncAgent sync, AgentOptions options, ILogger<BackupAgent> logger, TimeProvider? time = null) : BackgroundService
{
    /// <summary>After this many files in a row that can't be deleted, the rest wait for the next backup.</summary>
    private const int DeleteAttempts = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);

    // One record is saved at a time, so an older one never lands on top of a newer one.
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Guards everything below.
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, BackupPlan> _plans = [];
    private readonly Dictionary<(Guid Plan, Guid Target), BackupTargetRecord> _records = [];
    private readonly Dictionary<(Guid Plan, Guid Target), (int Count, long Bytes)> _files = [];
    private readonly Dictionary<(Guid Plan, Guid Target), Run> _running = [];

    /// <summary>A backup in progress.</summary>
    private sealed class Run(BackupTarget target, CancellationTokenSource cancellation)
    {
        public BackupTarget Target { get; } = target;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string Activity { get; set; } = "Starting";
        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>The database left the plan, or its place in it went to another: the result isn't wanted.</summary>
        public bool IsAbandoned { get; set; }
    }

    /// <summary>Completes once the plans are loaded and backups can start.</summary>
    public Task Ready => _loaded.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await sync.Ready.WaitAsync(stoppingToken); // It opens the store.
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
            StartDueBackups(stoppingToken);

            var now = _time.GetUtcNow();
            if (now >= nextPrune || now < nextPrune.AddHours(-1))
            {
                nextPrune = now.AddHours(1);
                TimeZoneInfo.ClearCachedData(); // The computer may have moved to another time zone.
                await PruneAsync(stoppingToken);
            }

            try
            {
                await _wake.WaitAsync(options.BackupPollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Task[] running;
        lock (_lock)
        {
            foreach (var run in _running.Values)
            {
                _ = run.Cancellation.CancelAsync(); // Not here: it waits for the connection, which may be waiting to report its progress.
            }

            running = [.. _running.Values.Select(r => r.Task)];
        }

        // SQL Server throws away a backup that is stopped halfway. It's made again after the restart.
        await Task.WhenAll(running.Select(r => r.ContinueWith(_ => { }, TaskScheduler.Default)));
    }

    public async Task<IReadOnlyList<BackupPlanStatus>> GetStatusAsync(CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            return _plans.Values
                .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new BackupPlanStatus(p, p.Databases.Select(d => Status(p, d, now)).ToList()))
                .ToList();
        }
    }

    public async Task<BackupPlan> SavePlanAsync(SaveBackupPlanRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        var plan = request.Plan;
        if (BackupRules.Problem(plan) is { } problem)
        {
            throw new AgentRequestException(problem);
        }

        await store.Definitions.WaitAsync(cancellationToken);
        try
        {
            BackupPlan? previous;
            lock (_lock)
            {
                previous = _plans.GetValueOrDefault(plan.Id);
                if (BackupRules.Overlap(plan, _plans.Values) is { } overlap)
                {
                    throw new AgentRequestException(overlap);
                }
            }

            plan = plan with { IsPaused = previous?.IsPaused ?? plan.IsPaused, CreatedUtc = previous?.CreatedUtc ?? plan.CreatedUtc };
            var known = await store.GetServersAsync(includePasswords: false, cancellationToken);
            var sent = request.Servers.ToDictionary(s => s.Id);
            var used = plan.Databases.Select(d => d.ServerId).ToHashSet();
            foreach (var id in used)
            {
                SyncGroupRules.CheckSignIn(sent.GetValueOrDefault(id) ?? known.GetValueOrDefault(id)
                    ?? throw new AgentRequestException("The plan uses a server the agent doesn't know. Send the server with the plan."));
            }

            foreach (var server in request.Servers.Where(s => used.Contains(s.Id)))
            {
                await store.SaveServerAsync(server, cancellationToken);
            }

            await store.SaveBackupPlanAsync(plan, cancellationToken);
            var removed = new List<Guid>();
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                var replaced = new List<Guid>();
                _plans[plan.Id] = plan;
                foreach (var target in plan.Databases)
                {
                    var key = (plan.Id, target.Id);
                    var before = previous?.FindTarget(target.Id);
                    if (before is null || !before.IsSameDatabase(target.ServerId, target.Database) || !_records.TryGetValue(key, out var record))
                    {
                        Forget(key);
                        replaced.Add(target.Id);
                        record = new BackupTargetRecord { PlanId = plan.Id, TargetId = target.Id, ScheduledFromUtc = now, RequestedUtc = request.StartNow ? now : null };
                    }

                    if (previous is not null && !previous.Schedule.Equals(plan.Schedule))
                    {
                        // Its new times count from now on: a full backup that would have been due last night isn't made at noon.
                        record = record with { ScheduledFromUtc = now, FullsFromUtc = now };
                    }

                    if (previous is not null && previous.Location != plan.Location)
                    {
                        // Files that need each other stay together.
                        record = record with { LastFull = null };
                    }

                    _records[key] = record;
                }

                foreach (var target in previous?.Databases.Where(d => plan.FindTarget(d.Id) is null) ?? [])
                {
                    Forget((plan.Id, target.Id));
                    removed.Add(target.Id);
                }

                removed.AddRange(replaced);
            }

            foreach (var targetId in removed)
            {
                await store.DeleteBackupsAsync(plan.Id, targetId, cancellationToken);
            }

            await SaveAsync(plan.Databases.Select(d => (plan.Id, d.Id)), cancellationToken);

            await store.DeleteUnusedServersAsync(cancellationToken);
            logger.LogInformation("Backup plan {Plan} saved with {Databases} database(s).", plan.Name, plan.Databases.Count);
            _wake.Release();
            return plan;
        }
        finally
        {
            store.Definitions.Release();
        }
    }

    /// <summary>Forgets a plan. The backup files stay where they are.</summary>
    public async Task DeletePlanAsync(Guid planId, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        await store.Definitions.WaitAsync(cancellationToken);
        try
        {
            BackupPlan plan;
            lock (_lock)
            {
                plan = Find(planId);
                _plans.Remove(planId);
                foreach (var target in plan.Databases)
                {
                    Forget((planId, target.Id));
                }
            }

            await store.DeleteBackupsAsync(planId, targetId: null, cancellationToken);
            await store.DeleteUnusedServersAsync(cancellationToken);
            logger.LogInformation("Backup plan {Plan} deleted.", plan.Name);
        }
        finally
        {
            store.Definitions.Release();
        }
    }

    /// <summary>Pauses a plan, which stops its backups in progress, or resumes it from its next time on.</summary>
    public async Task SetPausedAsync(SetBackupPausedRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        await store.Definitions.WaitAsync(cancellationToken);
        try
        {
            BackupPlan plan;
            lock (_lock)
            {
                plan = Find(request.PlanId);
                if (plan.IsPaused == request.Paused)
                {
                    return;
                }

                plan = plan with { IsPaused = request.Paused };
                _plans[plan.Id] = plan;
                foreach (var key in plan.Databases.Select(d => (plan.Id, d.Id)))
                {
                    if (request.Paused)
                    {
                        Stop(key);
                        continue;
                    }

                    _records[key] = _records[key] with { ScheduledFromUtc = _time.GetUtcNow() };
                }
            }

            await store.SaveBackupPlanAsync(plan, cancellationToken);
            await SaveAsync(plan.Databases.Select(d => (plan.Id, d.Id)), cancellationToken);
            logger.LogInformation(request.Paused ? "Backup plan {Plan} paused." : "Backup plan {Plan} resumed.", plan.Name);
            _wake.Release();
        }
        finally
        {
            store.Definitions.Release();
        }
    }

    public async Task BackUpNowAsync(BackUpNowRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        List<(Guid, Guid)> requested;
        lock (_lock)
        {
            var plan = Find(request.PlanId);
            if (plan.IsPaused)
            {
                throw new AgentRequestException($"{plan.Name} is paused. Resume it to make backups.");
            }

            var targets = request.TargetId is { } id ? [FindTarget(plan, id)] : plan.Databases;
            requested = targets.Select(t => (plan.Id, t.Id)).ToList();
            requested.ForEach(key => Request(key, request.Full));
        }

        await SaveAsync(requested, cancellationToken);
        _wake.Release();
    }

    /// <summary>A server's sign-in changed: databases there whose backups were failing are tried again at once.</summary>
    public async Task RetryAsync(Guid serverId, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        List<(Guid, Guid)> requested;
        lock (_lock)
        {
            requested = _plans.Values.Where(p => !p.IsPaused)
                .SelectMany(p => p.Databases.Where(d => d.ServerId == serverId).Select(d => (p.Id, d.Id)))
                .Where(key => _records[key].ConsecutiveFailures > 0)
                .ToList();
            requested.ForEach(key => Request(key, full: false));
        }

        await SaveAsync(requested, cancellationToken);
        _wake.Release();
    }

    public async Task<BackupDetails> GetDetailsAsync(BackupDetailsRequest request, CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken);
        lock (_lock)
        {
            FindTarget(Find(request.PlanId), request.TargetId);
        }

        var files = await store.GetBackupFilesAsync((request.PlanId, request.TargetId), cancellationToken);
        return new BackupDetails(
            files.OrderByDescending(f => f.StartedUtc).ToList(),
            await store.GetBackupRunsAsync(request.PlanId, request.TargetId, request.Runs, cancellationToken));
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var plans = await store.GetBackupPlansAsync(cancellationToken);
        var records = (await store.GetBackupTargetsAsync(cancellationToken)).ToDictionary(r => (r.PlanId, r.TargetId));
        var files = (await store.GetBackupFilesAsync(null, cancellationToken)).GroupBy(f => (f.PlanId, f.TargetId));
        lock (_lock)
        {
            foreach (var plan in plans)
            {
                _plans[plan.Id] = plan;
                foreach (var target in plan.Databases)
                {
                    var key = (plan.Id, target.Id);
                    _records[key] = records.GetValueOrDefault(key) ?? new BackupTargetRecord { PlanId = plan.Id, TargetId = target.Id, ScheduledFromUtc = _time.GetUtcNow() };
                }
            }

            foreach (var group in files)
            {
                _files[group.Key] = (group.Count(), group.Sum(f => f.SizeBytes));
            }
        }

        if (plans.Count > 0)
        {
            logger.LogInformation("{Plans} backup plan(s) loaded.", plans.Count);
        }
    }

    /// <summary>Starts what's due: first what someone asked for, then whatever has waited longest.</summary>
    private void StartDueBackups(CancellationToken stoppingToken)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var due = _plans.Values.Where(p => !p.IsPaused)
                .SelectMany(p => p.Databases.Select(d => (Plan: p, Target: d, Key: (p.Id, d.Id))))
                .Where(d => !_running.ContainsKey(d.Key))
                .Select(d => (d.Plan, d.Target, d.Key, Record: _records[d.Key], Due: _records[d.Key].NextRun(d.Plan.Schedule, now, _time.LocalTimeZone)))
                .Where(d => d.Due <= now)
                .OrderBy(d => d.Record.RequestedUtc is null)
                .ThenBy(d => d.Due)
                .ToList();
            foreach (var (plan, target, key, record, _) in due)
            {
                if (_running.Count >= options.MaxParallelBackups)
                {
                    return;
                }

                if (_running.Values.Any(r => r.Target.ServerId == target.ServerId))
                {
                    continue;
                }

                var run = new Run(target, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                _running[key] = run;
                run.Task = Task.Run(() => RunAsync(plan, target, record, run), CancellationToken.None);
            }
        }
    }

    private async Task RunAsync(BackupPlan plan, BackupTarget target, BackupTargetRecord record, Run run)
    {
        var key = (plan.Id, target.Id);
        var cancellationToken = run.Cancellation.Token;
        var started = _time.GetUtcNow();
        try
        {
            BackupOutcome outcome;
            try
            {
                var servers = await store.GetServersAsync(includePasswords: true, cancellationToken);
                var server = servers.GetValueOrDefault(target.ServerId) ?? throw new InvalidOperationException("The agent doesn't know the server any more. Edit the plan and save it again.");
                var request = new BackupRequest(plan, target, server, record.LastFull, record.IsFullDue(plan.Schedule, started, _time.LocalTimeZone), _time.LocalTimeZone);
                outcome = await runner.RunAsync(request, new ActivityReporter(this, run), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // Paused, deleted or shutting down. It's still due.
            }
            catch (Exception ex)
            {
                // The runner reports its own failures; this is the agent's (its database, a password it can't decrypt).
                logger.LogError(ex, "The agent failed to back up {Database}.", target.Database);
                outcome = new BackupOutcome(new BackupRun
                {
                    PlanId = plan.Id, TargetId = target.Id, StartedUtc = started, FinishedUtc = _time.GetUtcNow(), Error = $"The Sync Agent couldn't run: {ex.Message}",
                });
            }

            await RecordAsync(plan, target, outcome, run, started);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The agent couldn't write down the backup of {Database}.", target.Database);
        }
        finally
        {
            lock (_lock)
            {
                if (_running.GetValueOrDefault(key) == run)
                {
                    _running.Remove(key);
                }
            }

            run.Cancellation.Dispose();
            _wake.Release();
        }
    }

    private async Task RecordAsync(BackupPlan plan, BackupTarget target, BackupOutcome outcome, Run run, DateTimeOffset started)
    {
        var key = (plan.Id, target.Id);
        var result = outcome.Run;
        BackupTargetRecord previous;
        BackupTargetRecord updated;
        int keepDays;
        lock (_lock)
        {
            if (run.IsAbandoned || !_plans.TryGetValue(plan.Id, out var current) || !_records.TryGetValue(key, out previous!))
            {
                return;
            }

            keepDays = current.KeepDays;

            // Asked for again while this ran: that one is still to come.
            var answered = previous.RequestedUtc is { } requested && requested <= started;
            updated = previous with
            {
                LastStartedUtc = started,
                LastFinishedUtc = result.FinishedUtc,
                RequestedUtc = answered ? null : previous.RequestedUtc,
                FullRequested = !answered && previous.FullRequested,
            };
            if (result.Succeeded)
            {
                DateTimeOffset? Latest(BackupKind kind) => result.Files.LastOrDefault(f => f.Kind == kind)?.FinishedUtc;
                var full = result.Files.LastOrDefault(f => f.Kind == BackupKind.Full);
                updated = updated with
                {
                    LastSuccessUtc = result.FinishedUtc,
                    LastError = null,
                    Warning = result.Warning,
                    ConsecutiveFailures = 0,

                    // The plan got another place while this ran: the next backup is a full one, there.
                    LastFull = current.Location == plan.Location ? full ?? previous.LastFull : null,
                    LastDifferentialUtc = Latest(BackupKind.Differential) ?? previous.LastDifferentialUtc,
                    LastLogUtc = Latest(BackupKind.Log) ?? previous.LastLogUtc,
                };
            }
            else
            {
                // A full backup that was asked for and failed is still a full one when it's tried again.
                updated = updated with { LastError = result.Error, ConsecutiveFailures = previous.ConsecutiveFailures + 1, FullRequested = previous.FullRequested };
            }

            _records[key] = updated;
        }

        await store.AddBackupRunAsync(result, CancellationToken.None);
        if (outcome.IsLastFullMissing && previous.LastFull is { } missing)
        {
            await store.DeleteBackupFileAsync(missing.Id, CancellationToken.None);
        }

        if (result.Succeeded && await CleanUpAsync(target, key, keepDays, run) is { } leftover)
        {
            updated = updated with { Warning = updated.Warning is null ? leftover : $"{updated.Warning}\n{leftover}" };
        }

        var files = await store.GetBackupFilesAsync(key, CancellationToken.None);
        lock (_lock)
        {
            if (run.IsAbandoned || !_records.TryGetValue(key, out var latest))
            {
                return;
            }

            // What was asked for or changed since stays.
            updated = latest with { Warning = updated.Warning };
            _records[key] = updated;
            _files[key] = (files.Count, files.Sum(f => f.SizeBytes));
        }

        await SaveAsync([key], CancellationToken.None);
        if (!result.Succeeded && (previous.ConsecutiveFailures == 0 || previous.LastError != result.Error))
        {
            logger.LogWarning("Backup plan {Plan}: {Database} couldn't be backed up: {Error}", plan.Name, target.Database, result.Error);
        }
        else if (result.Succeeded && previous.ConsecutiveFailures > 0)
        {
            logger.LogInformation("Backup plan {Plan}: {Database} is backed up again.", plan.Name, target.Database);
        }

        if (updated.Warning is { } warning && warning != previous.Warning)
        {
            logger.LogWarning("Backup plan {Plan}: {Database}: {Warning}", plan.Name, target.Database, warning);
        }
    }

    /// <summary>
    /// Deletes the files nobody needs any more. Cloud storage does that itself, by a rule the person sets there; here they
    /// only leave the list. Returns what couldn't be deleted; it's tried again after the next backup.
    /// </summary>
    private async Task<string?> CleanUpAsync(BackupTarget target, (Guid, Guid) key, int keepDays, Run run)
    {
        var expired = BackupRetention.Expired(await store.GetBackupFilesAsync(key, CancellationToken.None), keepDays, _time.GetUtcNow());
        if (expired.Count == 0)
        {
            return null;
        }

        lock (_lock)
        {
            run.Activity = "Deleting old backups";
        }

        var servers = await store.GetServersAsync(includePasswords: true, CancellationToken.None);
        string? problem = null;
        var left = 0;
        var failedInARow = 0;
        foreach (var file in expired)
        {
            if (run.Cancellation.IsCancellationRequested)
            {
                break;
            }

            var error = file.IsCloud ? null
                : failedInARow >= DeleteAttempts ? problem
                : servers.GetValueOrDefault(target.ServerId) is { } server ? await runner.DeleteAsync(server, file, CancellationToken.None)
                : "The agent doesn't know the server any more.";
            if (error is null)
            {
                failedInARow = 0;
                await store.DeleteBackupFileAsync(file.Id, CancellationToken.None);
                continue;
            }

            problem ??= error;
            failedInARow++;
            left++;
        }

        return left == 0 ? null : $"{(left == 1 ? "An old backup file" : $"{left} old backup files")} couldn't be deleted. {problem}";
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.PruneBackupRunsAsync(_time.GetUtcNow() - options.HistoryRetention, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't remove old backup history.");
        }
    }

    /// <summary>Writes down where these databases stand now.</summary>
    private async Task SaveAsync(IEnumerable<(Guid, Guid)> keys, CancellationToken cancellationToken)
    {
        await _saving.WaitAsync(cancellationToken);
        try
        {
            foreach (var key in keys)
            {
                BackupTargetRecord? record;
                lock (_lock)
                {
                    record = _records.GetValueOrDefault(key);
                }

                if (record is not null)
                {
                    await store.SaveBackupTargetAsync(record, cancellationToken);
                }
            }
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>Only under the lock.</summary>
    private void Request((Guid, Guid) key, bool full)
    {
        var record = _records[key];
        _records[key] = record with { RequestedUtc = _time.GetUtcNow(), FullRequested = full || record.FullRequested };
    }

    /// <summary>Stops a backup in progress. Only under the lock.</summary>
    private void Stop((Guid, Guid) key)
    {
        if (_running.TryGetValue(key, out var run))
        {
            _ = run.Cancellation.CancelAsync(); // Not here: it waits for the connection, which may be waiting to report its progress.
        }
    }

    /// <summary>Only under the lock.</summary>
    private void Forget((Guid, Guid) key)
    {
        if (_running.TryGetValue(key, out var run))
        {
            run.IsAbandoned = true;
            _ = run.Cancellation.CancelAsync(); // Not here: it waits for the connection, which may be waiting to report its progress.
        }

        _records.Remove(key);
        _files.Remove(key);
    }

    private BackupPlan Find(Guid planId) =>
        _plans.GetValueOrDefault(planId) ?? throw new AgentRequestException("The agent doesn't have that backup plan (it may have been deleted).");

    private static BackupTarget FindTarget(BackupPlan plan, Guid targetId) =>
        plan.FindTarget(targetId) ?? throw new AgentRequestException("That database isn't in the backup plan any more.");

    private BackupTargetStatus Status(BackupPlan plan, BackupTarget target, DateTimeOffset now)
    {
        var key = (plan.Id, target.Id);
        var record = _records[key];
        var run = _running.GetValueOrDefault(key);
        var files = _files.GetValueOrDefault(key);
        DateTimeOffset? next = plan.IsPaused || run is not null ? null : record.NextRun(plan.Schedule, now, _time.LocalTimeZone);
        return new BackupTargetStatus
        {
            TargetId = target.Id,
            IsRunning = run is not null,
            Activity = run?.Activity,
            IsWaiting = next <= now,
            LastRunUtc = record.LastFinishedUtc,
            LastSuccessUtc = record.LastSuccessUtc,
            LastError = record.LastError,
            Warning = record.Warning,
            ConsecutiveFailures = record.ConsecutiveFailures,
            LastFullUtc = record.LastFull?.FinishedUtc,
            LastDifferentialUtc = record.LastDifferentialUtc,
            LastLogUtc = record.LastLogUtc,
            NextRunUtc = next,
            NextIsFull = next is { } at && record.IsFullDue(plan.Schedule, at, _time.LocalTimeZone),
            FileCount = files.Count,
            TotalBytes = files.Bytes,
        };
    }

    private sealed class ActivityReporter(BackupAgent agent, Run run) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (agent._lock)
            {
                run.Activity = value;
            }
        }
    }
}
