using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>What consoles see of an agent through a real control database: refused requests, each other's changes and what they repair.</summary>
[Collection(SqlServerFixture.Collection)]
public sealed class ControlRequestIntegrationTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _database = $"ReplTest_Requests_{Guid.NewGuid().ToString("N")[..6]}";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-control-requests-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _agentId = Guid.NewGuid();
    private readonly AgentKey _key = AgentKey.Generate();
    private readonly ConcurrentQueue<string> _log = new();

    public async ValueTask InitializeAsync()
    {
        sql.RequireServer();
        await sql.RunAsync(new ReplicationScript("Control database",
            ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = sql.Target, Database = _database, CreateDatabase = true })));

        // Registered by hand: the agent signs in as this Windows account, so the test makes no login.
        await sql.ExecAsync($"INSERT replicator.agents (agent_id, name) VALUES ('{_agentId}', N'Requests test');", _database);
        await Console().InitializeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (sql.Server is null)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        await sql.DropDatabaseAsync(_database);
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private ControlDatabase Control => new(sql.Connections, sql.Server!, _database);

    private ControlAgentClient Console(TimeProvider? time = null) => new(Control, _agentId, _key, "integration test", time);

    private SyncGroup Group(params SyncMember[] members) => new()
    {
        Name = "Requests",
        SourceServerId = sql.Server!.Id,
        SourceDatabase = "ReplTest_NoSuchSource",
        Tables = [new ArticleSelection("dbo", "Items")],
        Members = members,
        IntervalSeconds = 3600,
    };

    private SyncMember Member(string database, int index = 1) => new() { ServerId = sql.Server!.Id, Database = database, Index = index };

    private Task<AgentTestHost> StartAgentAsync(TimeProvider? time = null) =>
        AgentTestHost.StartAsync(_folder, AgentTestHost.NewPipeName(), _log,
            o => o with
            {
                Control = ControlSettings.FromJoin(new AgentJoin
                {
                    AgentId = _agentId,
                    Name = "Requests test",
                    Address = sql.Server!.Address,
                    Database = _database,
                    Authentication = sql.Server.Authentication,
                    UserName = sql.Server.UserName,
                    Password = sql.Server.Password,
                    Encryption = sql.Server.Encryption,
                    TrustServerCertificate = sql.Server.TrustServerCertificate,
                    Key = _key.ToBase64(),
                }, AgentTestHost.Protector),
                ControlPollInterval = TimeSpan.FromMilliseconds(200),
            },
            services =>
            {
                if (time is not null)
                {
                    services.AddSingleton(time);
                }
            });

    /// <summary>A request signed like the app's, put in the control database without the app's own checks.</summary>
    private async Task SendAsync(SyncGroup group, SyncMember member, AgentCommandKind kind = AgentCommandKind.SyncNow)
    {
        var command = new AgentCommand { AgentId = _agentId, IssuedUtc = DateTimeOffset.UtcNow, Kind = kind, GroupId = group.Id, MemberId = member.Id };
        var (json, signature) = ControlDocument.Sign(command, _key);
        await Control.AddCommandAsync(_agentId, json, signature);
    }

    private async Task<SentRequest?> WaitForAnswersAsync(SyncGroup group, SyncMember member)
    {
        await SqlServerFixture.WaitUntilAsync(async () =>
            await sql.ScalarAsync<int>("SELECT COUNT(*) FROM replicator.agent_commands WHERE done_utc IS NULL;", _database) == 0, Timeout, "the agent's answers");
        return (await Console().GetSnapshotAsync()).FindRefused(group.Id, member.Id);
    }

    [Fact]
    public async Task Requests_the_agent_refuses_or_never_gets_are_told_to_the_app()
    {
        var (works, stopped) = (Member("ReplTest_Works"), Member("ReplTest_Stopped", 2));
        var group = Group(works, stopped);

        // The second destination must be copied again: only the agent knows.
        var store = new AgentStore(Path.Combine(_folder, "agent.db"), AgentTestHost.Protector);
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        await store.SaveServerAsync(sql.Server!, TestContext.Current.CancellationToken);
        await store.SaveGroupAsync(group, TestContext.Current.CancellationToken);
        await store.SaveMemberAsync(new MemberRecord { GroupId = group.Id, MemberId = stopped.Id, State = SyncMemberState.NeedsReinitialization }, TestContext.Current.CancellationToken);
        await Console().SaveGroupAsync(group, [sql.Server!]);

        // Nobody picks this up. After a while the agent wouldn't take it any more, and the app says so.
        await Console().SyncNowAsync(group.Id, works.Id);
        Assert.Null((await Console().GetSnapshotAsync()).FindRefused(group.Id, works.Id));
        await sql.ExecAsync("UPDATE replicator.agent_commands SET created_utc = DATEADD(minute, -16, created_utc);", _database);
        Assert.Contains("didn't pick up the request in time", (await Console().GetSnapshotAsync()).FindRefused(group.Id, works.Id)!.Refusal);

        // An app whose clock is 16 minutes behind: the agent refuses every request of it.
        var behind = new TestClock(DateTimeOffset.UtcNow.AddMinutes(-16));
        await Console(behind).SyncNowAsync(group.Id, works.Id);
        await Console(behind).ReinitializeAsync(group.Id, stopped.Id, recreateTables: false);
        await using var agent = await StartAgentAsync();
        Assert.Contains("clocks", (await WaitForAnswersAsync(group, works))!.Refusal);
        var expired = await WaitForAnswersAsync(group, stopped);
        Assert.Contains("clocks", expired!.Refusal);
        Assert.Equal(AgentCommandKind.Reinitialize, expired.Kind);

        // A request the agent refuses for its own reasons, and then one it carries out.
        await SendAsync(group, stopped);
        Assert.Contains("ReplTest_Stopped must be copied again", (await WaitForAnswersAsync(group, stopped))!.Refusal);
        Assert.Contains(_log, l => l.Contains("wasn't carried out") && l.Contains("ReplTest_Stopped must be copied again"));
        await Console().SyncNowAsync(group.Id, works.Id);
        Assert.Null(await WaitForAnswersAsync(group, works));

        // Once the agent has reported, the app doesn't send what will be refused.
        await SqlServerFixture.WaitUntilAsync(async () => (await Console().GetSnapshotAsync()).Reported?.Groups.Count == 1, Timeout, "the agent's report");
        var refused = await Assert.ThrowsAsync<AgentRequestException>(() => Console().SyncNowAsync(group.Id, stopped.Id));
        Assert.Contains("must be copied again", refused.Message);

        // Old requests go when a new one is sent, also the ones no agent ever answered.
        await sql.ExecAsync(
            $"""
            INSERT replicator.agent_commands (agent_id, command, signature, created_utc) VALUES ('{_agentId}', N'old', 0x00, DATEADD(day, -31, SYSUTCDATETIME()));
            INSERT replicator.agent_commands (agent_id, command, signature, created_utc) VALUES ('{Guid.NewGuid()}', N'another agent''s', 0x00, DATEADD(day, -31, SYSUTCDATETIME()));
            """, _database);
        await Console().SyncNowAsync(group.Id);
        Assert.Equal(1, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM replicator.agent_commands WHERE created_utc < DATEADD(day, -30, SYSUTCDATETIME());", _database));
    }

    [Fact]
    public async Task Two_consoles_changing_the_same_group_keep_each_others_changes()
    {
        var (a, b) = (Console(), Console());
        var first = Member("ReplTest_First");
        await a.SaveGroupAsync(Group(first), [sql.Server!]);
        var atA = (await a.GetStatusAsync()).Groups.Single().Group;
        var atB = (await b.GetStatusAsync()).Groups.Single().Group;

        await b.SaveGroupAsync(atB with { Members = [first, Member("ReplTest_FromB", 2)] }, [], editedFrom: atB);
        var saved = await a.SaveGroupAsync(atA with { IntervalSeconds = 60, Members = [first, Member("ReplTest_FromA", 2)] }, [], editedFrom: atA);
        var now = (await b.GetStatusAsync()).Groups.Single().Group;
        Assert.Equal(["ReplTest_First#1", "ReplTest_FromB#2", "ReplTest_FromA#3"], now.Members.Select(m => $"{m.Database}#{m.Index}"));
        Assert.Equal(60, now.IntervalSeconds);
        Assert.Equal(3, saved.Members.Count);

        // Both changed the same thing: the second one is told.
        var error = await Assert.ThrowsAsync<AgentRequestException>(() => b.SaveGroupAsync(atB with { IntervalSeconds = 120 }, [], editedFrom: atB));
        Assert.Contains("Someone else changed this group", error.Message);

        // Pausing and removing one destination from a page that hasn't refreshed touch only that destination.
        await b.SaveGroupAsync(atB with { Members = [first with { IsPaused = true }] }, [], editedFrom: atB);
        now = (await a.GetStatusAsync()).Groups.Single().Group;
        Assert.Equal([true, false, false], now.Members.Select(m => m.IsPaused));
        await b.SaveGroupAsync(now with { Members = [.. now.Members.Where(m => m.Database != "ReplTest_FromA")] }, [], editedFrom: now);
        Assert.Equal(["ReplTest_First", "ReplTest_FromB"], (await a.GetStatusAsync()).Groups.Single().Group.Members.Select(m => m.Database));

        await a.DeleteGroupAsync(atA.Id);
        error = await Assert.ThrowsAsync<AgentRequestException>(() => b.SaveGroupAsync(now, [], editedFrom: now));
        Assert.Contains("deleted this group", error.Message);
    }

    [Fact]
    public async Task Settings_are_not_written_again_from_a_report_that_is_missing_or_unreadable()
    {
        await Console().SaveGroupAsync(Group(Member("ReplTest_First")), [sql.Server!]);
        await sql.ExecAsync("UPDATE replicator.agents SET config = N'{}';", _database);
        string Refusal(RemoteAgentSnapshot snapshot) => Assert.Throws<AgentRequestException>(() => SettingsRepair.Plan(snapshot, _ => sql.Server)).Message;

        var missing = await Console().GetSnapshotAsync();
        Assert.NotNull(missing.SettingsProblem);
        Assert.Contains("hasn't reported", Refusal(missing));

        foreach (var status in new[] { "NULL", "N'not json'", "N'{}'", "N'{\"agent\":null,\"groups\":[],\"servers\":[]}'" })
        {
            await sql.ExecAsync(
                $"""
                DELETE replicator.agent_status;
                INSERT replicator.agent_status (agent_id, machine_name, version, protocol_version, account, started_utc, heartbeat_utc, applied_revision, status)
                VALUES ('{_agentId}', N'X', N'0.6.0', 1, N'X', SYSUTCDATETIME(), SYSUTCDATETIME(), 2, {status});
                """, _database);
            var unreadable = await Console().GetSnapshotAsync();
            Assert.Null(unreadable.Reported);
            Assert.Contains("can't be read", Refusal(unreadable));
        }
    }

    [Fact]
    public async Task The_heartbeat_goes_on_when_the_clock_is_set_back()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow.AddHours(10));
        await using var agent = await StartAgentAsync(clock);
        await agent.Services.GetRequiredService<ControlLink>().FirstContact.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        var before = (await Console().GetSnapshotAsync()).Row.Report!.HeartbeatUtc;

        // Nothing changes, so only a heartbeat is due; on the old time it would come in ten hours.
        clock.Advance(TimeSpan.FromHours(-10));
        await SqlServerFixture.WaitUntilAsync(async () => (await Console().GetSnapshotAsync()).Row.Report!.HeartbeatUtc > before, TimeSpan.FromSeconds(10), "a heartbeat");
    }
}
