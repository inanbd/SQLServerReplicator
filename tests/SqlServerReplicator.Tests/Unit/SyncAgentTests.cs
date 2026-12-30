using System.Collections.Concurrent;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

public sealed class SyncAgentTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-agent-unit-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();
    private AgentTestHost _agent = null!;

    public async ValueTask InitializeAsync() => _agent = await AgentTestHost.StartAsync(_folder, AgentTestHost.NewPipeName(), _log);

    public async ValueTask DisposeAsync()
    {
        await _agent.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private static ServerRegistration Server(AuthenticationKind authentication = AuthenticationKind.SqlLogin) =>
        new() { DisplayName = "SQL01", Address = "sql01", Authentication = authentication, UserName = "sync", Password = "secret" };

    private static SyncGroup Group(ServerRegistration server, params SyncMember[] members) => new()
    {
        Name = "Orders",
        SourceServerId = server.Id,
        SourceDatabase = "Shop",
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = members.Length > 0 ? members : [new SyncMember { ServerId = server.Id, Database = "ShopCopy" }],
    };

    [Fact]
    public async Task Groups_the_agent_cannot_run_are_refused_with_the_reason()
    {
        var client = _agent.Client;
        var server = Server();

        async Task RefusedAsync(SyncGroup group, IReadOnlyList<ServerRegistration> servers, string reason)
        {
            var error = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveGroupAsync(group, servers));
            Assert.Contains(reason, error.Message);
        }

        var interactive = Server(AuthenticationKind.EntraInteractive);
        await RefusedAsync(Group(interactive), [interactive], "can't show");
        await RefusedAsync(Group(server) with { Direction = SyncDirection.TwoWay, Tables = [new ArticleSelection("dbo", "Orders") { RowFilter = "[Id] > 1" }] }, [server], "can't filter");
        await RefusedAsync(Group(server), [], "doesn't know");
        await RefusedAsync(Group(server, new SyncMember { ServerId = server.Id, Database = "SHOP" }), [server], "the source itself");
        await RefusedAsync(Group(server) with { IntervalSeconds = 1 }, [server], "Sync every");
        await RefusedAsync(Group(server) with { Name = " " }, [server], "name");
        await RefusedAsync(Group(server, new SyncMember { ServerId = server.Id, Database = "A" }, new SyncMember { ServerId = server.Id, Database = "B" }), [server], "own ID and number");

        var unknown = await Assert.ThrowsAsync<AgentRequestException>(() => client.SyncNowAsync(Guid.NewGuid()));
        Assert.Contains("doesn't have that sync group", unknown.Message);
        Assert.Empty((await client.GetStatusAsync()).Groups);
    }

    [Fact]
    public async Task Requests_one_after_another_are_all_answered()
    {
        // Each of these is refused at once, so the agent closes the connection straight away; the next
        // request must still find it listening.
        for (var i = 0; i < 300; i++)
        {
            var error = await Assert.ThrowsAsync<AgentRequestException>(() => _agent.Client.SyncNowAsync(Guid.NewGuid()));
            Assert.Contains("doesn't have that sync group", error.Message);
        }
    }

    [Fact]
    public async Task A_group_cannot_change_its_source_or_direction()
    {
        var client = _agent.Client;
        var server = Server();
        var group = Group(server) with { IsPaused = true }; // Paused, so the agent doesn't try to reach the server.
        await client.SaveGroupAsync(group, [server]);

        var direction = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveGroupAsync(group with { Direction = SyncDirection.TwoWay }, []));
        Assert.Contains("one-way and two-way", direction.Message);
        var source = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveGroupAsync(group with { SourceDatabase = "Other" }, []));
        Assert.Contains("source can't change", source.Message);

        // Saving again without the password keeps the stored one; the status never carries passwords.
        await client.SaveGroupAsync(group with { Description = "changed" }, [server.WithoutPassword()]);
        var status = await client.GetStatusAsync();
        Assert.Equal("changed", Assert.Single(status.Groups).Group.Description);
        Assert.Equal(SyncMemberState.Initializing, status.Groups[0].Group.Members[0].State);
        Assert.Null(status.Groups[0].Members[0].NextRunUtc); // Paused.
        Assert.Equal("sync", Assert.Single(status.Servers).UserName);
    }

    [Fact]
    public async Task An_edit_keeps_what_another_window_changed_since()
    {
        var client = _agent.Client;
        var server = Server();
        var first = new SyncMember { ServerId = server.Id, Database = "First" };
        var group = Group(server, first) with { IsPaused = true };
        await client.SaveGroupAsync(group, [server]);
        var opened = (await client.GetStatusAsync()).Groups.Single().Group;

        await client.SaveGroupAsync(opened with { Members = [first, new SyncMember { ServerId = server.Id, Database = "Second", Index = 2 }] }, [], editedFrom: opened);
        var saved = await client.SaveGroupAsync(
            opened with { Name = "Renamed", Members = [first, new SyncMember { ServerId = server.Id, Database = "Third", Index = 2 }] }, [], editedFrom: opened);

        var now = (await client.GetStatusAsync()).Groups.Single().Group;
        Assert.Equal("Renamed", now.Name);
        Assert.Equal(["First", "Second", "Third"], now.Members.Select(m => m.Database));
        Assert.Equal([1, 2, 3], now.Members.Select(m => m.Index));
        Assert.Equal(now.Members.Select(m => m.Id), saved.Members.Select(m => m.Id));

        var error = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveGroupAsync(opened with { Name = "Something else" }, [], editedFrom: opened));
        Assert.Contains("Someone else changed this group", error.Message);
        await client.DeleteGroupAsync(group.Id);
        error = await Assert.ThrowsAsync<AgentRequestException>(() => client.SaveGroupAsync(opened with { Name = "Something else" }, [], editedFrom: opened));
        Assert.Contains("deleted this group", error.Message);
    }

    [Fact]
    public async Task The_store_keeps_a_password_that_is_not_sent_again()
    {
        var store = new AgentStore(Path.Combine(_folder, "store.db"), new PlainProtector());
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        var server = Server();
        await store.SaveServerAsync(server, TestContext.Current.CancellationToken);
        await store.SaveServerAsync(server.WithoutPassword(), TestContext.Current.CancellationToken);

        Assert.Equal("secret", (await store.GetServersAsync(includePasswords: true, TestContext.Current.CancellationToken))[server.Id].Password);
        Assert.Null((await store.GetServersAsync(includePasswords: false, TestContext.Current.CancellationToken))[server.Id].Password);

        await store.DeleteServersExceptAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);
        Assert.Empty(await store.GetServersAsync(includePasswords: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_agent_that_is_not_running_is_reported_as_such()
    {
        var client = new AgentClient(new AgentClientOptions { PipeName = AgentTestHost.NewPipeName(), ConnectTimeout = TimeSpan.FromMilliseconds(300), RequireServiceOwner = false });
        var error = await Assert.ThrowsAsync<AgentUnavailableException>(() => client.HelloAsync(TestContext.Current.CancellationToken));
        Assert.Contains("isn't running", error.Message);
    }

    private sealed class PlainProtector : ICredentialProtector
    {
        public string Protect(string plainText) => "plain:" + plainText;

        public string Unprotect(string protectedText) => protectedText["plain:".Length..];
    }
}
