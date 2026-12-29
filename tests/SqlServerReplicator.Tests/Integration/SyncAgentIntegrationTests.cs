using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>The Sync Agent end to end: the app's requests over the pipe, scheduled runs, restarts.</summary>
[Collection(SqlServerFixture.Collection)]
public sealed class SyncAgentIntegrationTests(SqlServerFixture sql)
{
    [Fact]
    public async Task The_agent_syncs_the_groups_it_is_given()
    {
        sql.RequireServer();
        var source = $"ReplTest_Agent_{Guid.NewGuid().ToString("N")[..6]}";
        var destination = source + "_Dst";
        var folder = Path.Combine(Path.GetTempPath(), "replicator-agent-test-" + Guid.NewGuid().ToString("N"));
        var pipe = AgentTestHost.NewPipeName();
        var log = new ConcurrentQueue<string>();
        var server = sql.Server!.Clone();
        try
        {
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
            await sql.ExecAsync(
                """
                CREATE TABLE dbo.Items (Id int IDENTITY PRIMARY KEY, Name nvarchar(50) NOT NULL);
                CREATE TABLE dbo.Notes (Id int PRIMARY KEY, Text nvarchar(max) NULL);
                INSERT dbo.Items (Name) VALUES (N'one'), (N'two'), (N'three');
                INSERT dbo.Notes VALUES (1, N'a note');
                """, source);
            await PrepareSourceAsync(source, new ArticleSelection("dbo", "Items"), new ArticleSelection("dbo", "Notes"));
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(destination)};");

            var member = new SyncMember { ServerId = server.Id, Database = destination };
            var group = new SyncGroup
            {
                Name = "Agent test",
                SourceServerId = server.Id,
                SourceDatabase = source,
                Tables = [new ArticleSelection("dbo", "Items")],
                Members = [member],
                IntervalSeconds = 5,
            };

            await using (var agent = await AgentTestHost.StartAsync(folder, pipe, log))
            {
                var client = agent.Client;
                Assert.Equal(AgentProtocol.Version, (await client.HelloAsync()).ProtocolVersion);

                // A new group gets its first copy straight away.
                var saved = await client.SaveGroupAsync(group, [server]);
                Assert.Equal(group.Id, saved.Id);
                await WaitForAsync(client, group, s => s.State == SyncMemberState.Ready && !s.IsRunning, "the first copy");
                Assert.Equal(3, await sql.CountRowsAsync(destination, "dbo.Items"));

                await sql.ExecAsync("INSERT dbo.Items (Name) VALUES (N'four');", source);
                await client.SyncNowAsync(group.Id);
                await WaitForAsync(client, group, s => s.RowsToMember == 4 && !s.IsRunning, "the new row");
                Assert.Equal(4, await sql.CountRowsAsync(destination, "dbo.Items"));
                var history = await client.GetHistoryAsync(group.Id);
                Assert.Equal([SyncRunKind.Sync, SyncRunKind.Initialize], history.Select(r => r.Kind));
                Assert.All(history, r => Assert.True(r.Succeeded, r.Error));

                // A paused group doesn't sync, even when asked.
                await client.SetPausedAsync(group.Id, paused: true);
                var refused = await Assert.ThrowsAsync<AgentRequestException>(() => client.SyncNowAsync(group.Id));
                Assert.Contains("paused", refused.Message);
                await client.SetPausedAsync(group.Id, paused: false);

                // A sign-in that fails shows up as the destination's error, and new details fix it. (A login that
                // doesn't exist, rather than a wrong password, so this also fails when the tests use Windows sign-in.)
                var wrong = server.Clone();
                wrong.Authentication = AuthenticationKind.SqlLogin;
                wrong.UserName = "replicator_test_no_such_login";
                wrong.Password = "not-the-password";
                await client.UpdateServerAsync(wrong);
                await sql.ExecAsync("INSERT dbo.Items (Name) VALUES (N'five');", source);
                await client.SyncNowAsync(group.Id);
                var failing = await WaitForAsync(client, group, s => s.ConsecutiveFailures > 0 && !s.IsRunning, "the failed run");
                Assert.Contains("Login failed", failing.LastError);
                await client.UpdateServerAsync(server);
                await WaitForAsync(client, group, s => s.ConsecutiveFailures == 0 && s.RowsToMember == 5, "the retry");
            }

            // After a restart the agent still has the group, its progress and the saved password.
            await using (var agent = await AgentTestHost.StartAsync(folder, pipe, log))
            {
                var client = agent.Client;
                var status = await client.GetStatusAsync();
                var restored = Assert.Single(status.Groups);
                Assert.Equal(SyncMemberState.Ready, Assert.Single(restored.Members).State);
                Assert.Equal(5, restored.Members[0].RowsToMember);
                Assert.Equal(server.Address, Assert.Single(status.Servers).Address);

                // Adding a table copies just that table, on the next run.
                group = group with { Tables = [.. group.Tables, new ArticleSelection("dbo", "Notes")] };
                await client.SaveGroupAsync(group, [server.WithoutPassword()]);
                await WaitForAsync(client, group, s => s.State == SyncMemberState.Ready && !s.IsRunning && s.RowsToMember == 5 + 1, "the new table");
                Assert.Equal(1, await sql.CountRowsAsync(destination, "dbo.Notes"));
                var added = (await client.GetHistoryAsync(group.Id))[0];
                Assert.Equal(SyncRunKind.Sync, added.Kind);
                Assert.Equal(["Copied dbo.Notes, which was added to the group"], added.TableChanges);

                // One destination can be paused on its own, and follow a schedule of its own.
                group = group with { Members = [member with { IsPaused = true, IntervalSeconds = 3600 }] };
                await client.SaveGroupAsync(group, []);
                var refusedMember = await Assert.ThrowsAsync<AgentRequestException>(() => client.SyncNowAsync(group.Id, member.Id));
                Assert.Contains("paused", refusedMember.Message);
                await client.SyncNowAsync(group.Id); // Skips the paused destination.
                var paused = await WaitForAsync(client, group, s => !s.IsRunning, "the paused destination");
                Assert.Null(paused.NextRunUtc);
                group = group with { Members = [member with { IntervalSeconds = 3600 }] };
                await client.SaveGroupAsync(group, []);
                await WaitForAsync(client, group, s => !s.IsRunning && s.NextRunUtc > DateTimeOffset.UtcNow.AddMinutes(30), "the destination's own schedule");

                // A destination moved to another database gets its first copy there.
                await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(destination + "2")};");
                group = group with { Members = [member with { Database = destination + "2" }] };
                await client.SaveGroupAsync(group, []);
                await WaitForAsync(client, group, s => s.State == SyncMemberState.Ready && !s.IsRunning && s.RowsToMember == 5 + 1, "the copy to the new database");
                Assert.Equal(5, await sql.CountRowsAsync(destination + "2", "dbo.Items"));
                Assert.Equal(1, await sql.CountRowsAsync(destination + "2", "dbo.Notes"));
                member = group.Members[0];

                // The user can ask for a new copy too.
                await client.ReinitializeAsync(group.Id, member.Id, recreateTables: false);
                await WaitUntilAsync(async () => (await client.GetHistoryAsync(group.Id)).Count(r => r.Kind == SyncRunKind.Initialize) == 3, "the requested copy");
                await WaitForAsync(client, group, s => s.State == SyncMemberState.Ready && !s.IsRunning, "the requested copy to finish");

                await client.DeleteGroupAsync(group.Id);
                var empty = await client.GetStatusAsync();
                Assert.Empty(empty.Groups);
                Assert.Empty(empty.Servers); // The password goes with the last group that used it.
            }

            // No password the agent was given reached the log or the agent's database in readable form: the server's own
            // (there is none with Windows sign-in) and the wrong one used above.
            foreach (var password in new[] { server.Password, "not-the-password" }.OfType<string>())
            {
                Assert.False(log.Any(l => l.Contains(password, StringComparison.Ordinal)), "A log message contains a password.");
                Assert.False(Directory.EnumerateFiles(folder).Any(f => File.ReadAllText(f, Encoding.Latin1).Contains(password, StringComparison.Ordinal)),
                    "The agent's database contains a password as written.");
            }
            Assert.DoesNotContain(log, l => l.StartsWith("Error", StringComparison.Ordinal) || l.StartsWith("Critical", StringComparison.Ordinal));

            // The failure is logged once (not on every retry), and so is the recovery.
            Assert.Single(log, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains($"{destination} couldn't sync: Login failed", StringComparison.Ordinal));
            Assert.Single(log, l => l.Contains($"{destination} syncs again", StringComparison.Ordinal));
        }
        finally
        {
            await sql.DropDatabaseAsync(destination + "2");
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private async Task PrepareSourceAsync(string database, params ArticleSelection[] tables) =>
        await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
        {
            Server = sql.Target,
            Database = database,
            Tables = tables,
        })));

    private static async Task<AgentMemberStatus> WaitForAsync(AgentClient client, SyncGroup group, Func<AgentMemberStatus, bool> condition, string description)
    {
        AgentMemberStatus? last = null;
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            var status = await client.GetStatusAsync();
            last = status.Groups.Single(g => g.Group.Id == group.Id).Members.Single();
            if (condition(last))
            {
                return last;
            }

            await Task.Delay(200);
        }

        Assert.Fail($"Timed out waiting for {description}. Last status: {JsonSerializer.Serialize(last, AgentProtocol.Json)}");
        return null!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(200);
        }

        Assert.Fail($"Timed out waiting for {description}.");
    }
}
