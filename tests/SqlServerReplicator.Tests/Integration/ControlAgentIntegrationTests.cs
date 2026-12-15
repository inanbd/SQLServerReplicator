using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;
using SqlServerReplicator.Sync.Mail;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// An agent managed from another computer, end to end: a console writes signed settings and commands
/// to a real control database, and an agent signed in with its own limited login applies them,
/// reports back, refuses settings changed outside the app and emails its own alerts.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class ControlAgentIntegrationTests(SqlServerFixture sql)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task An_agent_is_managed_through_the_control_database()
    {
        sql.RequireServer();
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var controlDb = $"ReplTest_Control_{suffix}";
        var source = $"ReplTest_Managed_{suffix}";
        var destination = source + "_Dst";
        var login = $"replicator_agent_test_{suffix}";
        var password = ControlScriptBuilder.GeneratePassword();
        var agentId = Guid.NewGuid();
        var key = AgentKey.Generate();
        var folder = Path.Combine(Path.GetTempPath(), "replicator-managed-agent-" + Guid.NewGuid().ToString("N"));
        var log = new ConcurrentQueue<string>();
        var emails = new ConcurrentQueue<(EmailSettings Settings, AlertEmail Email)>();
        var server = sql.Server!.Clone();
        var agentSignIn = new ServerRegistration
        {
            Address = server.Address,
            Authentication = AuthenticationKind.SqlLogin,
            UserName = login,
            Password = password,
            Encryption = server.Encryption,
            TrustServerCertificate = server.TrustServerCertificate,
        };

        try
        {
            // What the wizard checks first: no database yet, a server that takes SQL logins.
            var before = await ControlDatabase.ProbeAsync(sql.Connections, server, controlDb, databaseExists: false, azureSqlDatabase: false, login);
            Assert.False(before.HasTables);
            Assert.False(before.LoginExists);
            Assert.False(before.WindowsSignInOnly);
            Assert.True(before.CanCreateLogins);

            // The console prepares the control database (twice: the wizard may run again) and registers the agent with its own login.
            await sql.RunAsync(new ReplicationScript("Control database",
                ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = sql.Target, Database = controlDb, CreateDatabase = true })));
            await sql.RunAsync(new ReplicationScript("Control database again",
                ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = sql.Target, Database = controlDb, CreateDatabase = true })));
            await sql.RunAsync(new ReplicationScript("Add agent", ControlScriptBuilder.AddAgent(new ControlAgentRequest
            {
                Server = sql.Target,
                Database = controlDb,
                AgentId = agentId,
                Name = "Branch test",
                SignIn = ControlSignIn.SqlLogin,
                Principal = login,
                Password = password,
            })));
            var console = new ControlAgentClient(new ControlDatabase(sql.Connections, server, controlDb), agentId, key, "integration test");
            await console.InitializeAsync();
            var after = await ControlDatabase.ProbeAsync(sql.Connections, server, controlDb, databaseExists: true, azureSqlDatabase: false, login);
            Assert.True(after.HasTables);
            Assert.True(after.LoginExists);
            Assert.True(after.UserExists);
            Assert.Equal((agentId, "Branch test"), Assert.Single(after.Agents));

            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(source)};");
            await sql.ExecAsync(
                """
                CREATE TABLE dbo.Items (Id int IDENTITY PRIMARY KEY, Name nvarchar(50) NOT NULL);
                INSERT dbo.Items (Name) VALUES (N'one'), (N'two'), (N'three');
                """, source);
            await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
            {
                Server = sql.Target,
                Database = source,
                Tables = [new ArticleSelection("dbo", "Items")],
            })));
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(destination)};");
            var group = new SyncGroup
            {
                Name = "Managed test",
                SourceServerId = server.Id,
                SourceDatabase = source,
                Tables = [new ArticleSelection("dbo", "Items")],
                Members = [new SyncMember { ServerId = server.Id, Database = destination }],
                IntervalSeconds = 5,
            };

            var join = new AgentJoin
            {
                AgentId = agentId,
                Name = "Branch test",
                Address = agentSignIn.Address,
                Database = controlDb,
                Authentication = AuthenticationKind.SqlLogin,
                UserName = login,
                Password = password,
                Encryption = agentSignIn.Encryption,
                TrustServerCertificate = agentSignIn.TrustServerCertificate,
                Key = key.ToBase64(),
            };
            await using (var agent = await AgentTestHost.StartAsync(folder, AgentTestHost.NewPipeName(), log,
                             o => o with
                             {
                                 Control = ControlSettings.FromJoin(join, AgentTestHost.Protector),
                                 ControlPollInterval = TimeSpan.FromMilliseconds(300),
                                 HeartbeatInterval = TimeSpan.FromSeconds(2),
                                 ControlOutageAlertAfter = TimeSpan.FromSeconds(1),
                             },
                             services => services.AddSingleton<IEmailSender>(new CapturingEmailSender(emails))))
            {
                var link = agent.Services.GetRequiredService<ControlLink>();
                await link.FirstContact.WaitAsync(Timeout);
                var first = await console.GetSnapshotAsync();
                Assert.True(first.HasReported);
                Assert.Equal(1, first.Row.Report!.AppliedRevision);
                Assert.Null(first.Row.Report.ConfigError);
                Assert.Equal(Environment.MachineName, first.Status.Agent.MachineName);

                // A group saved in the console reaches the agent, which makes the first copy.
                await console.SaveGroupAsync(group, [server]);
                var pending = await console.GetSnapshotAsync();
                if (pending.IsApplying)
                {
                    Assert.Equal("Waiting for the agent to pick up the change", pending.Status.Groups.Single().Members.Single().Activity);
                }

                await WaitForMemberAsync(console, s => s.State == SyncMemberState.Ready && !s.IsRunning, "the first copy");
                Assert.Equal(3, await sql.CountRowsAsync(destination, "dbo.Items"));

                // "Sync now" goes as a signed command; the agent marks it done.
                await sql.ExecAsync("INSERT dbo.Items (Name) VALUES (N'four');", source);
                await console.SyncNowAsync(group.Id);
                await WaitForMemberAsync(console, s => s.RowsToMember == 4 && !s.IsRunning, "the new row");
                await SqlServerFixture.WaitUntilAsync(async () =>
                        await sql.ScalarAsync<int>("SELECT COUNT(*) FROM replicator.agent_commands WHERE done_utc IS NULL;", controlDb) == 0,
                    Timeout, "the command to be marked done");
                Assert.Equal(0, await sql.ScalarAsync<int>("SELECT COUNT(*) FROM replicator.agent_commands WHERE error IS NOT NULL;", controlDb));

                // The runs that did something reach the control database.
                await SqlServerFixture.WaitUntilAsync(async () => (await console.GetHistoryAsync(group.Id)).Count >= 2, Timeout, "the runs");
                var history = await console.GetHistoryAsync(group.Id);
                Assert.Contains(history, r => r.Kind == SyncRunKind.Initialize && r.Succeeded);
                Assert.Contains(history, r => r.Kind == SyncRunKind.Sync && r.RowsToMember == 1);

                // Pausing goes through the settings; a paused group can't be asked to sync.
                await console.SetPausedAsync(group.Id, paused: true);
                await SqlServerFixture.WaitUntilAsync(async () => (await agent.Client.GetStatusAsync()).Groups.Single().Group.IsPaused, Timeout, "the pause");
                var refused = await Assert.ThrowsAsync<AgentRequestException>(() => console.SyncNowAsync(group.Id));
                Assert.Contains("paused", refused.Message);
                await console.SetPausedAsync(group.Id, paused: false);
                await SqlServerFixture.WaitUntilAsync(async () => !(await agent.Client.GetStatusAsync()).Groups.Single().Group.IsPaused, Timeout, "the resume");

                // The app on the agent's own computer can look, but not change.
                var local = await Assert.ThrowsAsync<AgentRequestException>(() => agent.Client.SetPausedAsync(group.Id, true));
                Assert.Contains(controlDb, local.Message);

                // The agent's login can do its part and nothing more.
                var denied = await Assert.ThrowsAsync<SqlException>(() =>
                    sql.ExecAsync($"UPDATE replicator.agents SET name = N'x' WHERE agent_id = '{agentId}';", controlDb, agentSignIn));
                Assert.Equal(229, denied.Number);
                denied = await Assert.ThrowsAsync<SqlException>(() =>
                    sql.ExecAsync($"INSERT replicator.agent_commands (agent_id, command, signature) VALUES ('{agentId}', N'{{}}', 0x00);", controlDb, agentSignIn));
                Assert.Equal(229, denied.Number);

                // Settings changed outside the app are refused, reported and repaired from the console.
                await sql.ExecAsync(
                    $"""
                    UPDATE replicator.agents
                    SET config = REPLACE(config, N'"intervalSeconds":5', N'"intervalSeconds":3600'), config_revision = config_revision + 1
                    WHERE agent_id = '{agentId}';
                    """, controlDb);
                await SqlServerFixture.WaitUntilAsync(async () => (await console.GetSnapshotAsync()).Row.Report?.ConfigError?.Contains("signature") == true,
                    Timeout, "the agent to refuse the changed settings");
                var tampered = await console.GetSnapshotAsync();
                Assert.NotNull(tampered.SettingsProblem);
                Assert.Null(tampered.Config);
                Assert.Equal(group.Id, tampered.Status.Groups.Single().Group.Id);
                Assert.Equal(5, (await agent.Client.GetStatusAsync()).Groups.Single().Group.IntervalSeconds);
                await Assert.ThrowsAsync<AgentRequestException>(() => console.SetPausedAsync(group.Id, true));

                await console.ResetAsync([group with { IntervalSeconds = 6 }], [server.WithoutPassword()], alerts: null);
                await SqlServerFixture.WaitUntilAsync(async () =>
                {
                    var snapshot = await console.GetSnapshotAsync();
                    return snapshot.SettingsProblem is null && snapshot.Row.Report is { ConfigError: null } report && report.AppliedRevision == snapshot.Config!.Revision;
                }, Timeout, "the repaired settings");
                Assert.Equal(6, (await agent.Client.GetStatusAsync()).Groups.Single().Group.IntervalSeconds);

                // The agent emails its own alerts: a destination that keeps failing, then works again.
                await console.SetAlertsAsync(new AlertPreferences
                {
                    SendEmail = true,
                    Email = new EmailSettings { Host = "smtp.test", UserName = "alerts", Password = "MailPa55", From = "agent@test.example", To = "dba@test.example" },
                });
                // A login that doesn't exist, so the sign-in fails with Windows sign-in as well as with a SQL login.
                var wrong = server.Clone();
                wrong.Authentication = AuthenticationKind.SqlLogin;
                wrong.UserName = "replicator_test_no_such_login";
                wrong.Password = "not-the-password";
                await console.UpdateServerAsync(wrong);
                await SqlServerFixture.WaitUntilAsync(() => Task.FromResult(emails.Any(e => e.Email.Subject.Contains("has a problem"))), Timeout, "the problem email");
                var (settings, problem) = emails.First(e => e.Email.Subject.Contains("has a problem"));
                Assert.Equal("MailPa55", settings.Password);
                Assert.Contains("Managed test", problem.Subject);
                Assert.Contains("Branch test", problem.Body);
                Assert.DoesNotContain("not-the-password", problem.Body);

                await console.UpdateServerAsync(server);
                await console.SyncNowAsync(group.Id);
                await SqlServerFixture.WaitUntilAsync(() => Task.FromResult(emails.Any(e => e.Email.Subject.Contains("works again"))), Timeout, "the recovery email");

                // Losing the control database is emailed too, and so is getting it back.
                await sql.ExecAsync($"ALTER LOGIN {TSql.QuoteName(login)} DISABLE;");
                await KillSessionsAsync(login);
                await SqlServerFixture.WaitUntilAsync(() => Task.FromResult(emails.Any(e => e.Email.Body.Contains("can't reach its control database"))),
                    Timeout, "the outage email");
                await sql.ExecAsync($"ALTER LOGIN {TSql.QuoteName(login)} ENABLE;");
                await SqlServerFixture.WaitUntilAsync(() => Task.FromResult(emails.Any(e => e.Email.Subject.Contains("The Sync Agent works again"))),
                    Timeout, "the email that the control database is back");

                // Removing the agent in the app first takes its groups away, and the agent stops them.
                await console.ResetAsync([], [], alerts: null);
                await SqlServerFixture.WaitUntilAsync(async () => !(await console.GetSnapshotAsync()).IsApplying, Timeout, "the agent to stop its groups");
                Assert.Empty((await agent.Client.GetStatusAsync()).Groups);
            }

            // Then the agent's rows, database user and login go.
            SqlConnection.ClearAllPools();
            await KillSessionsAsync(login);
            await sql.RunAsync(new ReplicationScript("Remove agent", ControlScriptBuilder.RemoveAgent(sql.Target, controlDb, agentId, login, dropSqlLogin: true)));
            var removed = await ControlDatabase.ProbeAsync(sql.Connections, server, controlDb, databaseExists: true, azureSqlDatabase: false, login);
            Assert.True(removed.HasTables);
            Assert.False(removed.LoginExists);
            Assert.False(removed.UserExists);
            Assert.Empty(removed.Agents);
            Assert.Equal(0, await sql.ScalarAsync<int>($"SELECT COUNT(*) FROM replicator.agent_runs WHERE agent_id = '{agentId}';", controlDb));

            Assert.DoesNotContain(log, l => l.Contains(password) || l.Contains("MailPa55"));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await KillSessionsAsync(login);
            await sql.ExecAsync($"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN {TSql.QuoteName(login)};");
            await sql.DropDatabaseAsync(controlDb);
            await sql.DropDatabaseAsync(destination);
            await sql.DropDatabaseAsync(source);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private async Task KillSessionsAsync(string login) =>
        await sql.ExecAsync(
            $"""
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'KILL ' + CAST(session_id AS nvarchar(10)) + N';' FROM sys.dm_exec_sessions WHERE login_name = N'{login}';
            EXEC (@sql);
            """);

    private static async Task WaitForMemberAsync(ControlAgentClient console, Func<AgentMemberStatus, bool> condition, string description) =>
        await SqlServerFixture.WaitUntilAsync(async () =>
        {
            var snapshot = await console.GetSnapshotAsync();
            return !snapshot.IsApplying && snapshot.Status.Groups.SingleOrDefault()?.Members.Single() is { } member && condition(member);
        }, Timeout, description);

    private sealed class CapturingEmailSender(ConcurrentQueue<(EmailSettings, AlertEmail)> emails) : IEmailSender
    {
        public Task SendAsync(EmailSettings settings, AlertEmail email, CancellationToken cancellationToken = default)
        {
            emails.Enqueue((settings, email));
            return Task.CompletedTask;
        }
    }
}
