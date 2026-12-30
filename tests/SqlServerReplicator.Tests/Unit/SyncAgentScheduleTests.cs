using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>
/// When the agent runs what, with a clock the test moves and without a SQL Server: a run opens its source first, so the
/// stand-in for the connections sees every run start, can hold it, and then fails it.
/// </summary>
public sealed class SyncAgentScheduleTests : IAsyncDisposable
{
    private const int Day = 24 * 60 * 60;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-agent-schedule-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();
    private readonly TestClock _clock = new();
    private readonly TestRuns _runs = new();
    private readonly ServerRegistration _server = new() { DisplayName = "SQL01", Address = "sql01", Authentication = AuthenticationKind.SqlLogin, UserName = "sync", Password = "secret" };
    private AgentTestHost? _agent;
    private MemberRecord? _stopped;

    public async ValueTask DisposeAsync()
    {
        _runs.Release();
        if (_agent is not null)
        {
            await _agent.DisposeAsync();
        }

        Directory.Delete(_folder, recursive: true);
    }

    private SyncGroup Group(string source, int intervalSeconds, params SyncMember[] members) => new()
    {
        Name = source,
        SourceServerId = _server.Id,
        SourceDatabase = source,
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = members.Length > 0 ? members : [new SyncMember { ServerId = _server.Id, Database = source + "Copy" }],
        IntervalSeconds = intervalSeconds,
        CreatedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    /// <summary>Starts an agent that already knows the groups; the ones not named in <paramref name="copying"/> have their first copy.</summary>
    private async Task<AgentClient> StartAsync(Func<AgentOptions, AgentOptions> configure, IReadOnlyList<SyncGroup> groups, IReadOnlyList<string>? copying = null)
    {
        var store = new AgentStore(Path.Combine(_folder, "agent.db"), AgentTestHost.Protector);
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        await store.SaveServerAsync(_server, TestContext.Current.CancellationToken);
        foreach (var group in groups)
        {
            await store.SaveGroupAsync(group, TestContext.Current.CancellationToken);
            foreach (var member in group.Members)
            {
                if (_stopped is { } stopped && stopped.MemberId == member.Id)
                {
                    await store.SaveMemberAsync(stopped, TestContext.Current.CancellationToken);
                    continue;
                }

                var state = copying?.Contains(group.Name) == true ? SyncMemberState.Initializing : SyncMemberState.Ready;
                await store.SaveMemberAsync(new MemberRecord { GroupId = group.Id, MemberId = member.Id, State = state }, TestContext.Current.CancellationToken);
            }
        }

        _agent = await AgentTestHost.StartAsync(_folder, AgentTestHost.NewPipeName(), _log, configure, services =>
        {
            services.AddSingleton<ISqlConnectionFactory>(_runs);
            services.AddSingleton<TimeProvider>(_clock);
        });
        return _agent.Client;
    }

    private static async Task<AgentMemberStatus> MemberAsync(AgentClient client, Guid memberId) =>
        (await client.GetStatusAsync()).Groups.SelectMany(g => g.Members).Single(m => m.MemberId == memberId);

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var giveUp = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, $"Never happened: {what}. Runs: {string.Join(", ", _runs.Started)}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private Task WaitForRunsAsync(int count) => WaitUntilAsync(() => Task.FromResult(_runs.Started.Count >= count), $"{count} runs");

    [Fact]
    public async Task Every_group_gets_its_turn_when_more_are_due_than_can_run()
    {
        // One place, and by the time a run ends the group before it is due again.
        string[] names = ["A", "B", "C", "D", "E"];
        _runs.OnRun = (_, number) =>
        {
            if (number < 15)
            {
                _clock.Advance(TimeSpan.FromSeconds(10));
            }
        };
        await StartAsync(o => o with { MaxParallelGroups = 1, MaxRetryDelay = TimeSpan.FromSeconds(5) },
            [.. names.Select((n, i) => Group(n, 5) with { CreatedUtc = new DateTimeOffset(2026, 1, 1 + i, 0, 0, 0, TimeSpan.Zero) })]);

        await WaitForRunsAsync(15);
        Assert.Equal([.. names, .. names, .. names], _runs.Started.Take(15));
    }

    [Fact]
    public async Task First_copies_leave_a_place_for_the_groups_that_are_running()
    {
        string[] copying = ["Copy1", "Copy2", "Copy3"];
        _runs.Hold(copying);
        await StartAsync(o => o with { MaxParallelGroups = 3, MaxRetryDelay = TimeSpan.FromSeconds(5) },
            [.. copying.Select(n => Group(n, Day)), Group("Ready", 5) with { CreatedUtc = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero) }], copying);

        // Two copies hold two of the three places; the third is for the group that has its copy, again and again.
        await WaitForRunsAsync(3);
        for (var run = 1; run < 4; run++)
        {
            await WaitUntilAsync(() => Task.FromResult(_runs.Started.Count(s => s == "Ready") >= run), $"run {run} of the running group");
            _clock.Advance(TimeSpan.FromSeconds(6));
        }

        Assert.Equal(2, _runs.Started.Count(s => s.StartsWith("Copy", StringComparison.Ordinal)));
        _runs.Release();
        await WaitUntilAsync(() => Task.FromResult(copying.All(_runs.Started.Contains)), "the third copy, once a place is free");
    }

    [Fact]
    public async Task A_group_with_a_new_destination_keeps_syncing_the_others_while_the_copy_waits()
    {
        _runs.Hold("Copy1");
        var ready = new SyncMember { ServerId = _server.Id, Database = "Has it" };
        var mixed = Group("Mixed", 5, ready);
        var client = await StartAsync(o => o with { MaxParallelGroups = 2 }, [Group("Copy1", Day), mixed], ["Copy1"]);
        await WaitForRunsAsync(2);

        var added = new SyncMember { ServerId = _server.Id, Database = "Gets it", Index = 2 };
        await client.SaveGroupAsync(mixed with { Members = [ready, added] }, []);
        await WaitForRunsAsync(3);
        await WaitUntilAsync(async () => !(await MemberAsync(client, ready.Id)).IsRunning, "the end of the run");
        Assert.Null((await MemberAsync(client, added.Id)).LastRunUtc);

        _runs.Release();
        await WaitUntilAsync(async () => (await MemberAsync(client, added.Id)).LastRunUtc is not null, "the copy of the new destination");
    }

    [Theory]
    [InlineData("table")]
    [InlineData("resume")]
    [InlineData("sign-in")]
    [InlineData("sync now")]
    public async Task What_changes_while_a_run_is_busy_applies_as_soon_as_it_ends(string change)
    {
        var group = Group("Daily", Day);
        _runs.Hold("Daily");
        var client = await StartAsync(o => o, [group]);
        await WaitForRunsAsync(1);

        switch (change)
        {
            case "table":
                await client.SaveGroupAsync(group with { Tables = [.. group.Tables, new ArticleSelection("dbo", "Customers")] }, []);
                break;
            case "resume":
                await client.SetPausedAsync(group.Id, paused: true);
                await client.SetPausedAsync(group.Id, paused: false);
                break;
            case "sign-in":
                await client.UpdateServerAsync(_server);
                break;
            default:
                await client.SyncNowAsync(group.Id);
                break;
        }

        // The clock stands still, so a run that waits for the interval would never come.
        _runs.Release();
        await WaitForRunsAsync(2);

        // Once: what was asked for is done, and the next one is a day away again.
        await WaitUntilAsync(async () => await MemberAsync(client, group.Members[0].Id) is { ConsecutiveFailures: 2, IsRunning: false }, "the end of the second run");
        Assert.True((await MemberAsync(client, group.Members[0].Id)).NextRunUtc > _clock.GetUtcNow());
        Assert.Equal(2, _runs.Started.Count);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("copied again")]
    [InlineData("removed and added")]
    public async Task A_run_that_was_busy_says_nothing_about_a_destination_that_starts_again(string change)
    {
        var member = new SyncMember { ServerId = _server.Id, Database = "OldDb" };
        var other = new SyncMember { ServerId = _server.Id, Database = "Other", Index = 2, IsPaused = true };
        var group = Group("Daily", Day, member, other);
        _runs.Hold("Daily");
        var client = await StartAsync(o => o, [group]);
        await WaitForRunsAsync(1);

        switch (change)
        {
            case "moved":
                await client.SaveGroupAsync(group with { Members = [member with { Database = "NewDb" }, other] }, []);
                break;
            case "copied again":
                await client.ReinitializeAsync(group.Id, member.Id, recreateTables: false);
                break;
            default:
                await client.SaveGroupAsync(group with { Members = [other] }, []);
                await client.SaveGroupAsync(group, []);
                break;
        }

        _runs.Release();
        await WaitForRunsAsync(2);
        await WaitUntilAsync(async () => await MemberAsync(client, member.Id) is { IsRunning: false, LastRunUtc: not null }, "the end of the second run");
        var status = await MemberAsync(client, member.Id);
        Assert.Equal(SyncMemberState.Initializing, status.State);
        Assert.Equal(1, status.ConsecutiveFailures); // The first run's failure isn't this copy's.
        Assert.Contains("run 2", status.LastError);
        Assert.Equal(SyncRunKind.Initialize, (await client.GetHistoryAsync(group.Id, member.Id))[0].Kind);
    }

    [Fact]
    public async Task New_sign_in_details_retry_the_failing_destinations_that_use_the_server()
    {
        var elsewhere = new ServerRegistration { DisplayName = "SQL02", Address = "sql02", Authentication = AuthenticationKind.Windows };
        var here = Group("Here", Day);
        var client = await StartAsync(o => o, [here]);
        await client.SaveGroupAsync(Group("Elsewhere", Day, new SyncMember { ServerId = elsewhere.Id, Database = "There" }) with { SourceServerId = elsewhere.Id }, [elsewhere]);
        await WaitUntilAsync(async () => (await client.GetStatusAsync()).Groups.All(g => g.Members[0] is { ConsecutiveFailures: 1, IsRunning: false }), "a failed run of both");

        await client.UpdateServerAsync(_server);
        await WaitUntilAsync(async () => await MemberAsync(client, here.Members[0].Id) is { ConsecutiveFailures: 2, IsRunning: false }, "another try");
        Assert.Equal(1, _runs.Started.Count(s => s == "Elsewhere"));
    }

    [Fact]
    public async Task A_clock_that_is_set_back_does_not_stop_the_groups()
    {
        // A virtual machine that starts ten hours ahead, until time synchronisation puts its clock right.
        _clock.Advance(TimeSpan.FromHours(10));
        var group = Group("Orders", 30);
        var client = await StartAsync(o => o, [group]);
        await WaitUntilAsync(async () => await MemberAsync(client, group.Members[0].Id) is { ConsecutiveFailures: 1, IsRunning: false }, "the first run");

        _clock.Advance(TimeSpan.FromHours(-10));
        await WaitUntilAsync(async () => (await MemberAsync(client, group.Members[0].Id)).NextRunUtc <= _clock.GetUtcNow().AddSeconds(30), "a next run within the interval");
        Assert.Single(_runs.Started); // Moved back, not run at once: the interval still counts.

        _clock.Advance(TimeSpan.FromSeconds(31));
        await WaitForRunsAsync(2);
    }

    [Theory]
    [InlineData(null, SyncRunKind.Sync, SyncInitialization.CopyData, false, SyncMemberState.Ready)] // Agents up to 0.6.1 didn't note their version.
    [InlineData("0.4.1", SyncRunKind.Sync, SyncInitialization.CopyData, false, SyncMemberState.Ready)]
    [InlineData("0.4.1", SyncRunKind.Sync, SyncInitialization.AlreadyInSync, false, SyncMemberState.Ready)]
    [InlineData("0.4.1", SyncRunKind.Initialize, SyncInitialization.CopyData, false, SyncMemberState.Initializing)]
    [InlineData("0.4.1", SyncRunKind.Initialize, SyncInitialization.AlreadyInSync, true, SyncMemberState.Initializing)]
    public async Task After_an_update_a_stopped_destination_tries_again_as_it_was(
        string? before, SyncRunKind lastRun, SyncInitialization initialization, bool copyRequested, SyncMemberState expected)
    {
        var member = await StartStoppedAsync(before, lastRun, initialization, copyRequested);

        // The clock stands still: it's due at once.
        await WaitForRunsAsync(1);
        await WaitUntilAsync(async () => await MemberAsync(_agent!.Client, member) is { ConsecutiveFailures: > 0, IsRunning: false } status && status.State == expected, "the try");
        Assert.Equal(expected == SyncMemberState.Ready ? SyncRunKind.Sync : SyncRunKind.Initialize,
            (await _agent!.Client.GetHistoryAsync((await _agent.Client.GetStatusAsync()).Groups[0].Group.Id, member))[0].Kind);
    }

    [Theory]
    [InlineData(true, SyncInitialization.CopyData)] // The version that stopped it is still the one that runs.
    [InlineData(false, SyncInitialization.AlreadyInSync)] // It never got started, so it would miss what changed since it was added.
    public async Task A_stopped_destination_that_cannot_do_better_waits_for_the_person(bool sameVersion, SyncInitialization initialization)
    {
        var version = typeof(SyncAgent).Assembly.GetName().Version!.ToString(3);
        var member = await StartStoppedAsync(sameVersion ? version : "0.4.1", sameVersion ? SyncRunKind.Sync : SyncRunKind.Initialize, initialization, copyRequested: false);

        Assert.Equal(SyncMemberState.NeedsReinitialization, (await MemberAsync(_agent!.Client, member)).State);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Empty(_runs.Started);

        // Noted, so the next start doesn't take itself for an update.
        Assert.Equal(version, await new AgentStore(Path.Combine(_folder, "agent.db"), AgentTestHost.Protector).GetSettingAsync("agent.version", TestContext.Current.CancellationToken));
    }

    /// <summary>Starts this version on the data of another one, whose last run found that the destination must be copied again.</summary>
    private async Task<Guid> StartStoppedAsync(string? before, SyncRunKind lastRun, SyncInitialization initialization, bool copyRequested)
    {
        var token = TestContext.Current.CancellationToken;
        var member = new SyncMember { ServerId = _server.Id, Database = "Copy", Initialization = initialization };
        var group = Group("Orders", Day, member);
        var store = new AgentStore(Path.Combine(_folder, "agent.db"), AgentTestHost.Protector);
        await store.InitializeAsync(token);
        if (before is not null)
        {
            await store.SetSettingAsync("agent.version", before, token);
        }

        var ended = _clock.GetUtcNow().AddDays(-1);
        await store.AddRunAsync(new SyncRunResult
        {
            GroupId = group.Id, MemberId = member.Id, Kind = lastRun, StartedUtc = ended, FinishedUtc = ended,
            Succeeded = false, NeedsReinitialization = true, Error = "Orders's copy of dbo.Orders has no column Discount.",
        }, token);
        _stopped = new MemberRecord { GroupId = group.Id, MemberId = member.Id, State = SyncMemberState.NeedsReinitialization, ConsecutiveFailures = 1, CopyRequested = copyRequested };
        await StartAsync(o => o, [group]);
        return member.Id;
    }

    /// <summary>Notes which source every run opens, and fails the run. The databases on hold wait first.</summary>
    private sealed class TestRuns : ISqlConnectionFactory
    {
        private readonly ManualResetEventSlim _released = new(initialState: false);
        private HashSet<string> _held = [];
        private int _number;

        public ConcurrentQueue<string> Started { get; } = new();

        /// <summary>What happens in a run: its source and how many runs there were with it.</summary>
        public Action<string, int>? OnRun { get; set; }

        public void Hold(params string[] databases) => _held = [.. databases];

        public void Release() => _released.Set();

        public SqlConnection Create(ServerRegistration server, string? database = null)
        {
            var number = Interlocked.Increment(ref _number);
            OnRun?.Invoke(database!, number);
            Started.Enqueue(database!);
            if (_held.Contains(database!))
            {
                _released.Wait();
            }

            throw new InvalidOperationException($"There is no server in this test (run {number}).");
        }
    }
}
