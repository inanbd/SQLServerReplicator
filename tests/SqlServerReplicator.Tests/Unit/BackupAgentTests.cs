using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>When the agent backs up what, with a clock the test moves and a stand-in for SQL Server.</summary>
public sealed class BackupAgentTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-agent-backup-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();

    // Monday, 1 June 2026, 12:00: the plan's next times are 13:00, 17:00, 21:00 and 01:00.
    private readonly TestClock _clock = new();
    private readonly TestRunner _runner;
    private readonly ServerRegistration _server = Registration("SQL01");
    private AgentTestHost? _agent;

    public BackupAgentTests() => _runner = new TestRunner(_clock);

    private static ServerRegistration Registration(string name) =>
        new() { DisplayName = name, Address = name.ToLowerInvariant(), Authentication = AuthenticationKind.SqlLogin, UserName = "backup", Password = "secret" };

    public async ValueTask DisposeAsync()
    {
        _runner.Release();
        if (_agent is not null)
        {
            await _agent.DisposeAsync();
        }

        Directory.Delete(_folder, recursive: true);
    }

    private BackupPlan Plan(params string[] databases) =>
        new() { Name = "Nightly", Databases = databases.Select(d => new BackupTarget { ServerId = _server.Id, Database = d }).ToList(), CreatedUtc = _clock.GetUtcNow() };

    private async Task<AgentClient> StartAsync(Func<AgentOptions, AgentOptions>? configure = null)
    {
        _agent = await AgentTestHost.StartAsync(_folder, AgentTestHost.NewPipeName(), _log,
            o => (configure?.Invoke(o) ?? o) with { BackupPollInterval = TimeSpan.FromMilliseconds(20) },
            services =>
            {
                services.AddSingleton<IBackupRunner>(_runner);
                services.AddSingleton<TimeProvider>(_clock);
            });
        return _agent.Client;
    }

    private async Task<AgentClient> RestartAsync()
    {
        await _agent!.DisposeAsync();
        return await StartAsync();
    }

    private static async Task<BackupTargetStatus> StatusAsync(AgentClient client, string database)
    {
        var plans = (await client.GetStatusAsync()).Backups!;
        return plans.SelectMany(p => p.Databases.Select(s => (p.Plan.FindTarget(s.TargetId)!.Database, Status: s))).Single(s => s.Database == database).Status;
    }

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var giveUp = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, $"Never happened: {what}. Backups: {string.Join(", ", _runner.Started)}. Log: {string.Join(" | ", _log)}");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits for so many backups, and for the last one to be written down.</summary>
    private Task WaitForAsync(AgentClient client, int count) => WaitUntilAsync(
        async () => _runner.Started.Count >= count && (await client.GetStatusAsync()).Backups!.All(p => p.Databases.All(d => !d.IsRunning)), $"{count} backups");

    /// <summary>Long enough for a backup that shouldn't be made to show up.</summary>
    private static Task AWhileAsync() => Task.Delay(200, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Backups_follow_the_plan_full_first_and_then_differential()
    {
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales"), [_server], startNow: false);
        await AWhileAsync();
        Assert.Empty(_runner.Started);
        var waiting = await StatusAsync(client, "Sales");
        Assert.True(waiting.NextIsFull);
        Assert.Equal(_clock.GetUtcNow().AddHours(1), waiting.NextRunUtc);

        // 13:00, 17:00, 21:00 and 01:00.
        for (var i = 1; i <= 4; i++)
        {
            _clock.Advance(TimeSpan.FromHours(i == 1 ? 1 : 4));
            await WaitForAsync(client, i);
        }

        await AWhileAsync();
        Assert.Equal(["Full Sales", "Differential Sales", "Differential Sales", "Differential Sales"], _runner.Started);
        var status = await StatusAsync(client, "Sales");
        Assert.Equal((8, false), (status.FileCount, status.NextIsFull));
        Assert.NotNull(status.LastLogUtc);
        Assert.Equal(4, (await client.GetBackupDetailsAsync(await PlanIdAsync(client), status.TargetId)).Runs.Count);

        // Sunday comes: a full one again.
        _clock.Advance(TimeSpan.FromDays(6));
        await WaitForAsync(client, 5);
        Assert.Equal("Full Sales", _runner.Started.Last());
    }

    private static async Task<Guid> PlanIdAsync(AgentClient client) => (await client.GetStatusAsync()).Backups!.Single().Plan.Id;

    [Fact]
    public async Task One_server_backs_up_one_database_at_a_time_and_servers_dont_wait_for_each_other()
    {
        var other = Registration("SQL02");
        var third = Registration("SQL03");
        var plan = Plan("A", "B") with { };
        plan = plan with
        {
            Databases = [.. plan.Databases, new BackupTarget { ServerId = other.Id, Database = "C" }, new BackupTarget { ServerId = third.Id, Database = "D" }],
        };
        _runner.Hold("A", "C", "D");
        var client = await StartAsync(o => o with { MaxParallelBackups = 2 });
        await client.SaveBackupPlanAsync(plan, [_server, other, third], startNow: true);
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 2), "two backups");
        await AWhileAsync();
        Assert.Equal(["Full A", "Full C"], _runner.Started.Order());
        Assert.True((await StatusAsync(client, "B")).IsWaiting);
        Assert.Equal("Full backup, 40%", (await StatusAsync(client, "A")).Activity);

        _runner.Release();
        await WaitForAsync(client, 4);
        Assert.Equal(["Full A", "Full B", "Full C", "Full D"], _runner.Started.Order());
    }

    [Fact]
    public async Task A_backup_missed_while_the_agent_was_off_is_made_when_it_starts_and_only_once()
    {
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales"), [_server], startNow: true);
        await WaitForAsync(client, 1);

        await _agent!.DisposeAsync();
        _clock.Advance(TimeSpan.FromDays(2));
        client = await StartAsync();
        await WaitForAsync(client, 2);
        await AWhileAsync();
        Assert.Equal(["Full Sales", "Differential Sales"], _runner.Started);

        // Off over Sunday: the full backup is made up too.
        await _agent!.DisposeAsync();
        _clock.Advance(TimeSpan.FromDays(6));
        client = await StartAsync();
        await WaitForAsync(client, 3);
        Assert.Equal("Full Sales", _runner.Started.Last());
    }

    [Fact]
    public async Task A_backup_the_shutdown_interrupted_is_made_again()
    {
        _runner.Hold("Sales");
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales"), [_server], startNow: true);
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 1), "the backup");

        await _agent!.DisposeAsync();
        _runner.Release();
        client = await StartAsync();
        await WaitForAsync(client, 2);
        Assert.NotNull((await StatusAsync(client, "Sales")).LastSuccessUtc);
        Assert.Single((await client.GetBackupDetailsAsync(await PlanIdAsync(client), (await StatusAsync(client, "Sales")).TargetId)).Runs);
    }

    [Fact]
    public async Task A_failing_backup_shows_why_and_is_tried_again()
    {
        _runner.Errors["Sales"] = "The disk is full.";
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales"), [_server], startNow: true);
        await WaitForAsync(client, 1);
        var status = await StatusAsync(client, "Sales");
        Assert.Equal(("The disk is full.", 1, true), (status.LastError, status.ConsecutiveFailures, status.NextIsFull));
        Assert.Null(status.LastSuccessUtc);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), status.NextRunUtc);
        Assert.Contains(_log, l => l.Contains("The disk is full.", StringComparison.Ordinal));

        _runner.Errors.Clear();
        _clock.Advance(TimeSpan.FromMinutes(11));
        await WaitForAsync(client, 2);
        status = await StatusAsync(client, "Sales");
        Assert.Equal((null, 0), (status.LastError, status.ConsecutiveFailures));
        Assert.Equal("Full Sales", _runner.Started.Last());
    }

    [Fact]
    public async Task A_changed_sign_in_tries_the_failing_databases_again()
    {
        _runner.Errors["Sales"] = "Login failed.";
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales", "Stock"), [_server], startNow: true);
        await WaitForAsync(client, 2);

        _runner.Errors.Clear();
        var changed = _server.Clone();
        changed.Password = "new";
        await client.UpdateServerAsync(changed);
        await WaitForAsync(client, 3);
        Assert.Equal("Full Sales", _runner.Started.Last());
        Assert.Equal("new", _runner.Passwords.Last());
    }

    [Fact]
    public async Task Old_files_are_deleted_once_nothing_needs_them()
    {
        var client = await StartAsync();
        var plan = Plan("Sales") with { KeepDays = 3, Schedule = new BackupSchedule { FullDays = Enum.GetValues<DayOfWeek>(), DifferentialHours = 12 } };
        await client.SaveBackupPlanAsync(plan, [_server], startNow: false);
        _clock.Advance(TimeSpan.FromHours(1));
        for (var i = 1; i <= 16; i++)
        {
            await WaitForAsync(client, i);
            _clock.Advance(TimeSpan.FromHours(12));
        }

        var target = plan.Databases[0].Id;
        var details = await client.GetBackupDetailsAsync(plan.Id, target);
        Assert.NotEmpty(_runner.Deleted);
        Assert.Empty(details.Files.Select(f => f.Path).Intersect(_runner.Deleted));
        Assert.InRange(details.Files.Min(f => f.StartedUtc), _clock.GetUtcNow().AddDays(-5), _clock.GetUtcNow().AddDays(-3));
        Assert.Equal(details.Files.Count, (await StatusAsync(client, "Sales")).FileCount);
    }

    [Fact]
    public async Task Files_that_cant_be_deleted_are_reported_and_tried_again()
    {
        _runner.DeleteError = "Access denied.";
        var client = await StartAsync();
        var plan = Plan("Sales") with { KeepDays = 1, Schedule = new BackupSchedule { FullDays = Enum.GetValues<DayOfWeek>(), DifferentialHours = null } };
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        for (var i = 1; i <= 4; i++)
        {
            await WaitForAsync(client, i);
            _clock.Advance(TimeSpan.FromDays(1));
        }

        await WaitForAsync(client, 5);
        var status = await StatusAsync(client, "Sales");
        Assert.Contains("couldn't be deleted. Access denied.", status.Warning);
        Assert.Null(status.LastError);
        Assert.Equal(10, status.FileCount);

        _runner.DeleteError = null;
        await client.BackUpNowAsync(plan.Id, full: true);
        await WaitForAsync(client, 6);
        status = await StatusAsync(client, "Sales");
        Assert.Null(status.Warning);
        Assert.True(status.FileCount < 10);
    }

    [Fact]
    public async Task Back_up_now_makes_what_fits_or_a_full_one()
    {
        var client = await StartAsync();
        var plan = Plan("Sales", "Stock");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitForAsync(client, 2);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await client.BackUpNowAsync(plan.Id, plan.Databases[0].Id);
        await WaitForAsync(client, 3);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await client.BackUpNowAsync(plan.Id, plan.Databases[1].Id, full: true);
        await WaitForAsync(client, 4);
        await AWhileAsync();
        Assert.Equal(["Full Sales", "Full Stock", "Differential Sales", "Full Stock"], _runner.Started);
    }

    [Fact]
    public async Task Asked_for_while_one_is_being_made_another_one_follows()
    {
        _runner.Hold("Sales");
        var client = await StartAsync();
        var plan = Plan("Sales");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 1), "the backup");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await client.BackUpNowAsync(plan.Id);
        _runner.Release();
        await WaitForAsync(client, 2);
        await AWhileAsync();
        Assert.Equal(["Full Sales", "Differential Sales"], _runner.Started);
    }

    [Fact]
    public async Task Pausing_stops_the_backup_in_progress_and_resuming_waits_for_the_next_time()
    {
        var client = await StartAsync();
        var plan = Plan("Sales");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitForAsync(client, 1);
        _runner.Hold("Sales");
        _clock.Advance(TimeSpan.FromHours(1));
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 2), "the backup");

        await client.SetBackupPausedAsync(plan.Id, paused: true);
        await WaitUntilAsync(async () => !(await StatusAsync(client, "Sales")).IsRunning, "the end of the backup");
        Assert.Equal(1, _runner.Cancelled);
        Assert.Null((await StatusAsync(client, "Sales")).NextRunUtc);
        await Assert.ThrowsAsync<AgentRequestException>(() => client.BackUpNowAsync(plan.Id));
        _runner.Release();
        _clock.Advance(TimeSpan.FromDays(1));
        await AWhileAsync();
        Assert.Equal(2, _runner.Started.Count);

        client = await RestartAsync();
        Assert.True((await client.GetStatusAsync()).Backups!.Single().Plan.IsPaused);
        await client.SetBackupPausedAsync(plan.Id, paused: false);
        await AWhileAsync();
        Assert.Equal(2, _runner.Started.Count);
        Assert.Equal(_clock.GetUtcNow().Date.AddHours(17), (await StatusAsync(client, "Sales")).NextRunUtc!.Value.UtcDateTime);
    }

    [Fact]
    public async Task Another_place_starts_with_a_full_backup_and_another_schedule_doesnt()
    {
        var client = await StartAsync();
        var plan = Plan("Sales");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitForAsync(client, 1);

        plan = plan with { Schedule = plan.Schedule with { FullDays = Enum.GetValues<DayOfWeek>() } };
        await client.SaveBackupPlanAsync(plan, [], startNow: true);
        await AWhileAsync();
        Assert.Single(_runner.Started);
        Assert.False((await StatusAsync(client, "Sales")).NextIsFull);

        plan = plan with { Location = new BackupLocation { Storage = BackupStorage.SharedFolder, Path = @"\\nas01\backups" } };
        await client.SaveBackupPlanAsync(plan, [], startNow: false);
        Assert.True((await StatusAsync(client, "Sales")).NextIsFull);
        _clock.Advance(TimeSpan.FromHours(1));
        await WaitForAsync(client, 2);
        Assert.Equal(["Full Sales", "Full Sales"], _runner.Started);
        Assert.Equal(4, (await StatusAsync(client, "Sales")).FileCount);
    }

    [Fact]
    public async Task A_database_taken_out_or_swapped_leaves_nothing_behind()
    {
        _runner.Hold("Stock");
        var client = await StartAsync();
        var plan = Plan("Sales", "Stock");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 2), "the backups");

        // Stock is being backed up when another database takes its place under the same ID.
        var swapped = plan with { Databases = [plan.Databases[1] with { Database = "HR" }] };
        await client.SaveBackupPlanAsync(swapped, [], startNow: true);
        await WaitForAsync(client, 3);
        Assert.Equal("Full HR", _runner.Started.Last());
        var details = await client.GetBackupDetailsAsync(plan.Id, plan.Databases[1].Id);
        Assert.All(details.Files, f => Assert.Equal("HR", f.Database));
        Assert.Single(details.Runs);
        await Assert.ThrowsAsync<AgentRequestException>(() => client.GetBackupDetailsAsync(plan.Id, plan.Databases[0].Id));
    }

    [Fact]
    public async Task Deleting_a_plan_stops_its_backups_and_forgets_its_servers()
    {
        _runner.Hold("Sales");
        var client = await StartAsync();
        var plan = Plan("Sales");
        await client.SaveBackupPlanAsync(plan, [_server], startNow: true);
        await WaitUntilAsync(() => Task.FromResult(_runner.Started.Count == 1), "the backup");
        Assert.Single((await client.GetStatusAsync()).Servers);

        await client.DeleteBackupPlanAsync(plan.Id);
        await WaitUntilAsync(() => Task.FromResult(_runner.Cancelled == 1), "the end of the backup");
        var status = await client.GetStatusAsync();
        Assert.Empty(status.Backups!);
        Assert.Empty(status.Servers);
        Assert.Empty(_runner.Deleted);
        client = await RestartAsync();
        Assert.Empty((await client.GetStatusAsync()).Backups!);
    }

    [Fact]
    public async Task A_plan_that_cant_work_is_refused()
    {
        var client = await StartAsync();
        var plan = Plan("Sales");
        await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveBackupPlanAsync(plan, [], startNow: false));
        await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveBackupPlanAsync(plan with { KeepDays = 0 }, [_server], startNow: false));
        await client.SaveBackupPlanAsync(plan, [_server], startNow: false);
        var error = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveBackupPlanAsync(Plan("Sales") with { Name = "Second" }, [_server], startNow: false));
        Assert.Contains("Nightly", error.Message);
        Assert.Single((await client.GetStatusAsync()).Backups!);
    }

    [Fact]
    public async Task A_deleted_sync_group_doesnt_take_the_server_a_plan_uses()
    {
        var client = await StartAsync();
        await client.SaveBackupPlanAsync(Plan("Sales"), [_server], startNow: false);
        var other = Registration("SQL02");
        var group = new Core.Sync.SyncGroup
        {
            Name = "Orders", SourceServerId = _server.Id, SourceDatabase = "Sales", Tables = [new ArticleSelection("dbo", "Orders")],
            Members = [new Core.Sync.SyncMember { ServerId = other.Id, Database = "Copy" }], IsPaused = true,
        };
        await client.SaveGroupAsync(group, [_server, other]);
        await client.DeleteGroupAsync(group.Id);
        Assert.Equal([_server.Id], (await client.GetStatusAsync()).Servers.Select(s => s.Id));
    }

    /// <summary>Stands in for SQL Server: remembers what it was asked, can hold a backup and can fail one.</summary>
    private sealed class TestRunner(TestClock clock) : IBackupRunner
    {
        private readonly HashSet<string> _held = [];
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelled;

        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentQueue<string> Passwords { get; } = new();
        public ConcurrentQueue<string> Deleted { get; } = new();
        public ConcurrentDictionary<string, string> Errors { get; } = new();
        public string? DeleteError { get; set; }
        public int Cancelled => _cancelled;

        public void Hold(params string[] databases)
        {
            lock (_held)
            {
                _held.UnionWith(databases);
                _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Release()
        {
            lock (_held)
            {
                _held.Clear();
                _release.TrySetResult();
            }
        }

        public async Task<BackupOutcome> RunAsync(BackupRequest request, IProgress<string> activity, CancellationToken cancellationToken)
        {
            var started = clock.GetUtcNow();
            var database = request.Target.Database;
            var (kind, note) = BackupRules.Choose(request.FullDue, request.LastFull, false, request.LastFull?.SetId);
            Task? held;
            lock (_held)
            {
                held = _held.Contains(database) ? _release.Task : null;
            }

            activity.Report($"{kind.Describe()} backup, 40%");
            Started.Enqueue($"{kind} {database}");
            Passwords.Enqueue(request.Server.Password ?? string.Empty);
            if (held is not null)
            {
                try
                {
                    await held.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelled);
                    throw;
                }
            }

            BackupFile File(BackupKind of) => new()
            {
                PlanId = request.Plan.Id, TargetId = request.Target.Id, ServerId = request.Server.Id, Database = database, Kind = of,
                Path = $"{database}_{of}_{started:yyyyMMddHHmmss}_{Started.Count}", StartedUtc = started, FinishedUtc = started,
                SetId = Guid.NewGuid(), BaseSetId = of == BackupKind.Differential ? request.LastFull!.SetId : null, SizeBytes = 100, Note = note,
            };
            var error = Errors.GetValueOrDefault(database);
            return new BackupOutcome(new BackupRun
            {
                PlanId = request.Plan.Id, TargetId = request.Target.Id, StartedUtc = started, FinishedUtc = started, Kind = kind,
                Files = error is null ? [File(kind), File(BackupKind.Log)] : [], Error = error,
            });
        }

        public Task<string?> DeleteAsync(ServerRegistration server, BackupFile file, CancellationToken cancellationToken)
        {
            if (DeleteError is null)
            {
                Deleted.Enqueue(file.Path);
            }

            return Task.FromResult(DeleteError);
        }
    }
}
