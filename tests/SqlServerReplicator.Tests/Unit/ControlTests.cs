using System.Collections.Concurrent;
using System.Text.Json;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>The control database protocol: keys, signatures, sealed passwords, join files and scripts.</summary>
public sealed class ControlTests
{
    private static readonly Guid AgentId = Guid.NewGuid();

    private static ServerRegistration Server() =>
        new() { DisplayName = "SQL01", Address = "sql01", Authentication = AuthenticationKind.SqlLogin, UserName = "sync", Password = "Pa55word!" };

    [Fact]
    public void A_key_survives_a_round_trip_and_has_a_readable_fingerprint()
    {
        var key = AgentKey.Generate();
        var copy = AgentKey.FromBase64(key.ToBase64());
        Assert.Equal(key.Fingerprint, copy.Fingerprint);
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", key.Fingerprint);
        Assert.NotEqual(key.Fingerprint, AgentKey.Generate().Fingerprint);
        Assert.Throws<ControlSecurityException>(() => AgentKey.FromBase64("not base64!"));
        Assert.Throws<ControlSecurityException>(() => AgentKey.FromBase64(Convert.ToBase64String(new byte[16])));
    }

    [Fact]
    public void Signatures_hold_only_for_the_same_text_and_key()
    {
        var key = AgentKey.Generate();
        var signature = key.Sign("{\"revision\":1}");
        Assert.True(AgentKey.FromBase64(key.ToBase64()).Verify("{\"revision\":1}", signature));
        Assert.False(key.Verify("{\"revision\":2}", signature));
        Assert.False(AgentKey.Generate().Verify("{\"revision\":1}", signature));
        Assert.False(key.Verify("{\"revision\":1}", null));
        Assert.False(key.Verify("{\"revision\":1}", signature[..16]));
    }

    [Fact]
    public void Sealed_passwords_open_only_with_the_same_key_and_place()
    {
        var key = AgentKey.Generate();
        var sealedText = key.Seal("Pa55word!", "server:a:b");
        Assert.DoesNotContain("Pa55word!", sealedText);
        Assert.NotEqual(sealedText, key.Seal("Pa55word!", "server:a:b"));
        Assert.Equal("Pa55word!", key.Unseal(sealedText, "server:a:b"));

        // Moved to another server, opened with another key, or changed: refused, without saying what it holds.
        var moved = Assert.Throws<ControlSecurityException>(() => key.Unseal(sealedText, "server:a:c"));
        Assert.DoesNotContain("Pa55word!", moved.Message);
        Assert.Throws<ControlSecurityException>(() => AgentKey.Generate().Unseal(sealedText, "server:a:b"));
        var bytes = Convert.FromBase64String(sealedText["v1.".Length..]);
        bytes[^1] ^= 1;
        Assert.Throws<ControlSecurityException>(() => key.Unseal("v1." + Convert.ToBase64String(bytes), "server:a:b"));
        Assert.Throws<ControlSecurityException>(() => key.Unseal("plain text", "server:a:b"));
    }

    [Fact]
    public void Settings_are_signed_and_refused_when_changed()
    {
        var key = AgentKey.Generate();
        var server = Server();
        var config = new AgentConfig
        {
            AgentId = AgentId,
            Revision = 3,
            Groups = [Group(server)],
            Servers = [ControlServer.Create(server, key, AgentId)],
        };

        var (json, signature) = ControlDocument.Sign(config, key);
        Assert.DoesNotContain("Pa55word!", json);
        var opened = ControlDocument.Open<AgentConfig>(json, signature, key);
        Assert.Equal(3, opened.Revision);
        Assert.Equal("Pa55word!", opened.Servers.Single().Open(key, AgentId).Password);

        Assert.Throws<ControlSecurityException>(() => ControlDocument.Open<AgentConfig>(json.Replace("\"revision\":3", "\"revision\":4"), signature, key));
        Assert.Throws<ControlSecurityException>(() => ControlDocument.Open<AgentConfig>(json, signature, AgentKey.Generate()));
        Assert.Throws<ControlSecurityException>(() => ControlDocument.Open<AgentConfig>(json, null, key));

        // A server's sealed password belongs to its agent and server.
        Assert.Throws<ControlSecurityException>(() => opened.Servers.Single().Open(key, Guid.NewGuid()));
        Assert.Throws<ControlSecurityException>(() => (opened.Servers.Single() with { Id = Guid.NewGuid() }).Open(key, AgentId));
    }

    [Fact]
    public void Alert_settings_carry_the_mail_password_sealed()
    {
        var key = AgentKey.Generate();
        var preferences = new AlertPreferences
        {
            SendEmail = true,
            IncludeWarnings = true,
            Email = new EmailSettings { Host = "smtp.contoso.com", Port = 587, UserName = "alerts", Password = "MailPa55", From = "a@contoso.com", To = "b@contoso.com" },
        };
        var alerts = ControlAlerts.Create(preferences, key, AgentId);
        Assert.DoesNotContain("MailPa55", JsonSerializer.Serialize(alerts, AgentProtocol.Json));
        var email = alerts.OpenEmail(key, AgentId);
        Assert.Equal("MailPa55", email.Password);
        Assert.Equal("smtp.contoso.com", email.Host);
        Assert.True(alerts.Options.IncludeWarnings);
        Assert.Throws<ControlSecurityException>(() => alerts.OpenEmail(key, Guid.NewGuid()));
    }

    [Fact]
    public void What_became_of_a_request_is_read_from_the_newest_one()
    {
        var key = AgentKey.Generate();
        var (group, one, two) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        long id = 0;
        ControlCommandOutcome Sent(Guid? member, int minutesAgo, string? error = null, bool done = true, AgentKey? signedWith = null, Guid? agent = null)
        {
            var (json, signature) = ControlDocument.Sign(
                new AgentCommand { AgentId = agent ?? AgentId, IssuedUtc = DateTimeOffset.UtcNow, Kind = AgentCommandKind.SyncNow, GroupId = group, MemberId = member }, signedWith ?? key);
            return new ControlCommandOutcome(new ControlCommandRow(++id, json, signature), DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), TimeSpan.FromMinutes(minutesAgo), done, error);
        }

        RemoteAgentSnapshot Snapshot(params ControlCommandOutcome[] newestFirst) =>
            new(new ControlAgentRow { AgentId = AgentId, Name = "Branch" }, null, new AgentStatus(null!, [], [])) { Requests = SentRequest.Read(newestFirst, key, AgentId) };

        var refused = Snapshot(Sent(one, 5, "It must be copied again."));
        Assert.Equal("It must be copied again.", refused.FindRefused(group, one)!.Refusal);
        Assert.Null(refused.FindRefused(group, two));
        Assert.Null(refused.FindRefused(Guid.NewGuid(), one));

        // A request for the whole group counts for each destination; a newer one settles an older refusal.
        Assert.NotNull(Snapshot(Sent(null, 5, "Expired.")).FindRefused(group, two));
        Assert.Null(Snapshot(Sent(null, 1), Sent(one, 5, "Expired.")).FindRefused(group, one));
        Assert.Null(Snapshot(Sent(one, 1), Sent(null, 5, "Expired.")).FindRefused(group, one));
        Assert.NotNull(Snapshot(Sent(one, 1), Sent(null, 5, "Expired.")).FindRefused(group, two));

        // Never picked up: said once the agent wouldn't take it any more.
        Assert.Null(Snapshot(Sent(one, 14, done: false)).FindRefused(group, one));
        Assert.Contains("didn't pick up", Snapshot(Sent(one, 16, done: false)).FindRefused(group, one)!.Refusal);

        // Carried out before isn't a failure, and what isn't from an app or for this agent isn't shown.
        Assert.Null(Snapshot(Sent(one, 1, AgentCommand.AlreadyDone)).FindRefused(group, one));
        Assert.Null(Snapshot(Sent(one, 1, "Made up.", signedWith: AgentKey.Generate()), Sent(one, 1, "Another agent's.", agent: Guid.NewGuid())).FindRefused(group, one));
    }

    [Fact]
    public void Settings_are_only_written_again_from_a_report_that_lists_groups_and_the_person_sees_them()
    {
        var (source, branch) = (new ServerRegistration { DisplayName = "Head office", Address = "sql01" }, new ServerRegistration { DisplayName = "Branch", Address = "sql02" });
        var group = new SyncGroup
        {
            Name = "Orders",
            SourceServerId = source.Id,
            SourceDatabase = "Shop",
            Tables = [new ArticleSelection("dbo", "Orders") { RowFilter = "[Region] = N'EU'" }, new ArticleSelection("dbo", "Customers")],
            Members = [new SyncMember { ServerId = branch.Id, Database = "ShopCopy", RowFilters = [new SyncRowFilter("dbo", "Orders", "[Year] > 2025")] }],
        };
        ServerRegistration? Find(Guid id) => id == source.Id ? source : id == branch.Id ? branch : null;
        var info = new AgentInfo { Version = "0.6.0", MachineName = "BRANCH", Account = "SYSTEM", StartedUtc = DateTimeOffset.UtcNow };

        // The report names the servers as it likes; the names in the confirmation are the person's own.
        AgentStatus Report(params SyncGroup[] groups) =>
            new(info, groups.Select(g => new AgentGroupStatus(g, [])).ToList(), [new AgentServer(branch.Id, "Trust me", "sql02", AuthenticationKind.Windows, null)]);
        RemoteAgentSnapshot Snapshot(AgentStatus? reported, string? problem = "Changed outside the app.") =>
            new(new ControlAgentRow { AgentId = AgentId, Name = "Branch" }, null, reported ?? new AgentStatus(info, [], [])) { SettingsProblem = problem, Reported = reported };
        string Refusal(RemoteAgentSnapshot snapshot) => Assert.Throws<AgentRequestException>(() => SettingsRepair.Plan(snapshot, Find)).Message;

        Assert.Contains("in order again", Refusal(Snapshot(Report(group), problem: null)));
        Assert.Contains("hasn't reported", Refusal(Snapshot(null)));
        Assert.Contains("lists no sync groups", Refusal(Snapshot(Report())));
        Assert.Contains("isn't in your server list", Refusal(Snapshot(Report(group with { SourceServerId = Guid.NewGuid() }))));
        Assert.Contains("couldn't run ('Orders')", Refusal(Snapshot(Report(group with { Tables = [] }))));

        var planted = group with { Id = Guid.NewGuid(), Name = "Planted\n", SourceDatabase = "Payroll", Direction = SyncDirection.TwoWay, Tables = [new ArticleSelection("dbo", "Salaries")], Members = [new SyncMember { ServerId = branch.Id, Database = "Public" }] };
        var repair = SettingsRepair.Plan(Snapshot(Report(group, planted)), Find);
        Assert.Equal([group, planted], repair.Groups);
        Assert.Equal([source, branch], repair.Servers.OrderBy(s => s.Address));
        Assert.Equal(
            """
            Orders: one-way sync
            From Shop on Head office
            To ShopCopy on Branch, only dbo.Orders rows where [Year] > 2025
            Tables: dbo.Orders (rows where [Region] = N'EU'), dbo.Customers

            Planted : two-way sync
            From Payroll on Head office
            To Public on Branch
            Table: dbo.Salaries
            """, repair.Describe(), ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void Commands_are_valid_for_a_limited_time_either_way()
    {
        var now = DateTimeOffset.UtcNow;
        AgentCommand Issued(TimeSpan ago) => new() { AgentId = AgentId, IssuedUtc = now - ago, Kind = AgentCommandKind.SyncNow, GroupId = Guid.NewGuid() };
        Assert.True(Issued(TimeSpan.Zero).IsCurrent(now));
        Assert.True(Issued(TimeSpan.FromMinutes(10)).IsCurrent(now));
        Assert.True(Issued(TimeSpan.FromMinutes(-10)).IsCurrent(now));
        Assert.False(Issued(TimeSpan.FromMinutes(20)).IsCurrent(now));
        Assert.False(Issued(TimeSpan.FromMinutes(-20)).IsCurrent(now));
    }

    [Fact]
    public void Join_files_are_checked_and_never_quoted()
    {
        var join = Join();
        Assert.Null(join.Problem);
        var parsed = AgentJoin.Parse(join.ToJson());
        Assert.Equal(join, parsed);
        Assert.Equal("Pa55word!", parsed.ToServer().Password);

        Assert.NotNull((join with { Password = null }).Problem);
        Assert.NotNull((join with { Key = "short" }).Problem);
        Assert.NotNull((join with { Format = 99 }).Problem);
        Assert.NotNull((join with { Authentication = AuthenticationKind.EntraInteractive }).Problem);
        Assert.Null((join with { Authentication = AuthenticationKind.Windows, Password = null, UserName = null }).Problem);

        var broken = Assert.Throws<InvalidDataException>(() => AgentJoin.Parse("{\"password\":\"Pa55word!\","));
        Assert.DoesNotContain("Pa55word!", broken.Message);
    }

    [Fact]
    public void The_agent_keeps_the_join_secrets_encrypted_and_deletes_the_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), "replicator-join-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var join = Join();
            new AgentSettings { AllowedUserSids = ["S-1-5-21-1"] }.Write(folder);
            File.WriteAllText(Path.Combine(folder, AgentSettings.PendingJoinFileName), join.ToJson());

            var (settings, message) = AgentSettings.TakeInPendingJoin(folder, AgentTestHost.Protector);
            Assert.Contains("ReplicatorControl on ctrl01", message);
            Assert.False(File.Exists(Path.Combine(folder, AgentSettings.PendingJoinFileName)));
            Assert.Equal(["S-1-5-21-1"], settings.AllowedUserSids);

            var stored = File.ReadAllText(Path.Combine(folder, AgentSettings.FileName));
            Assert.DoesNotContain("Pa55word!", stored);
            Assert.DoesNotContain(join.Key, stored);
            var control = AgentSettings.Read(folder).Control!;
            Assert.Equal(join.AgentId, control.AgentId);
            Assert.Equal("Pa55word!", control.OpenServer(AgentTestHost.Protector).Password);
            Assert.Equal(AgentKey.FromBase64(join.Key).Fingerprint, control.OpenKey(AgentTestHost.Protector).Fingerprint);

            // Nothing pending: nothing changes.
            Assert.Null(AgentSettings.TakeInPendingJoin(folder, AgentTestHost.Protector).Message);

            // A broken file is reported and deleted, and the settings stay as they were.
            File.WriteAllText(Path.Combine(folder, AgentSettings.PendingJoinFileName), "{ not json");
            var (kept, problem) = AgentSettings.TakeInPendingJoin(folder, AgentTestHost.Protector);
            Assert.Contains("couldn't use its join file", problem);
            Assert.Equal(join.AgentId, kept.Control!.AgentId);
            Assert.False(File.Exists(Path.Combine(folder, AgentSettings.PendingJoinFileName)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_managed_agent_refuses_changes_from_the_app_on_its_own_computer()
    {
        var folder = Path.Combine(Path.GetTempPath(), "replicator-agent-managed-" + Guid.NewGuid().ToString("N"));
        var log = new ConcurrentQueue<string>();
        try
        {
            // Nothing listens on port 1: the link keeps retrying while the pipe answers.
            var join = Join() with { Address = "127.0.0.1,1" };
            await using var agent = await AgentTestHost.StartAsync(folder, AgentTestHost.NewPipeName(), log,
                o => o with { Control = ControlSettings.FromJoin(join, AgentTestHost.Protector) });
            var hello = await agent.Client.HelloAsync();
            Assert.Equal("ReplicatorControl on 127.0.0.1,1", hello.ManagedBy);

            var server = Server();
            var refused = await Assert.ThrowsAsync<AgentRequestException>(() => agent.Client.SaveGroupAsync(Group(server), [server]));
            Assert.Contains("managed through the control database ReplicatorControl", refused.Message);
            await Assert.ThrowsAsync<AgentRequestException>(() => agent.Client.UpdateServerAsync(server));
            Assert.Empty((await agent.Client.GetStatusAsync()).Groups);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void The_control_database_script_creates_tables_and_roles()
    {
        var target = ScriptTarget.For(Server());
        var steps = ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = target, Database = "ReplicatorControl", CreateDatabase = true });
        Assert.Equal(3, steps.Count);
        Assert.Equal(2, ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = target, Database = "ReplicatorControl" }).Count);
        var sql = string.Join("\n", steps.Select(s => s.Sql));
        foreach (var table in new[] { ControlScriptBuilder.AgentsTable, ControlScriptBuilder.StatusTable, ControlScriptBuilder.CommandsTable, ControlScriptBuilder.RunsTable })
        {
            Assert.Contains($"CREATE TABLE {table}", sql);
        }

        // Agents may only mark commands done, never write new ones or change settings.
        Assert.Contains("GRANT UPDATE (done_utc, error) ON [replicator].[agent_commands] TO [replicator_agent]", sql);
        Assert.Contains("GRANT SELECT ON [replicator].[agents] TO [replicator_agent]", sql);
        Assert.DoesNotContain("GRANT SELECT, INSERT, UPDATE, DELETE ON [replicator].[agents] TO [replicator_agent]", sql);
    }

    [Theory]
    [InlineData(ControlSignIn.SqlLogin)]
    [InlineData(ControlSignIn.ContainedUser)]
    public void Agent_passwords_stay_out_of_the_script_text(ControlSignIn signIn)
    {
        var steps = ControlScriptBuilder.AddAgent(new ControlAgentRequest
        {
            Server = ScriptTarget.For(Server()),
            Database = "ReplicatorControl",
            AgentId = AgentId,
            Name = "Branch O'Neil",
            SignIn = signIn,
            Principal = "replicator_agent_branch",
            Password = "Gen3rated!Secret",
        });
        var script = new ReplicationScript("Add agent", steps);
        Assert.DoesNotContain("Gen3rated!Secret", script.ToDisplayText());
        Assert.DoesNotContain("Gen3rated!Secret", string.Join("\n", steps.Select(s => s.Sql)));
        Assert.Contains(steps, s => s.Secrets.Any(secret => secret.Value == "Gen3rated!Secret"));
        Assert.Contains("N'Branch O''Neil'", steps[^1].Sql);
        Assert.Contains(AgentId.ToString(), steps[^1].Sql);
        Assert.Equal(signIn == ControlSignIn.SqlLogin ? "master" : "ReplicatorControl", steps[0].Database);
    }

    [Fact]
    public void Windows_accounts_get_a_login_and_names_are_checked()
    {
        var request = new ControlAgentRequest
        {
            Server = ScriptTarget.For(Server()),
            Database = "ReplicatorControl",
            AgentId = AgentId,
            Name = "Branch 1",
            SignIn = ControlSignIn.WindowsAccount,
            Principal = @"CONTOSO\BRANCH1$",
        };
        var steps = ControlScriptBuilder.AddAgent(request);
        Assert.Contains(@"CREATE LOGIN [CONTOSO\BRANCH1$] FROM WINDOWS", steps[0].Sql);
        Assert.All(steps, s => Assert.Empty(s.Secrets));
        Assert.Throws<ArgumentException>(() => ControlScriptBuilder.AddAgent(request with { Name = " " }));
        Assert.Throws<ArgumentException>(() => ControlScriptBuilder.AddAgent(request with { SignIn = ControlSignIn.SqlLogin }));
        Assert.Equal("replicator_agent_Branch1", ControlScriptBuilder.SuggestLogin("Branch 1"));
        Assert.Equal("replicator_agent_1", ControlScriptBuilder.SuggestLogin("!!"));

        var removal = ControlScriptBuilder.RemoveAgent(request.Server, "ReplicatorControl", AgentId, "replicator_agent_branch", dropSqlLogin: true);
        Assert.Equal(3, removal.Count);
        Assert.Contains("DROP LOGIN [replicator_agent_branch]", removal[^1].Sql);
    }

    private static AgentJoin Join() => new()
    {
        AgentId = AgentId,
        Name = "Branch 1",
        Address = "ctrl01",
        Database = "ReplicatorControl",
        Authentication = AuthenticationKind.SqlLogin,
        UserName = "replicator_agent_branch",
        Password = "Pa55word!",
        Key = AgentKey.Generate().ToBase64(),
    };

    private static SyncGroup Group(ServerRegistration server) => new()
    {
        Name = "Orders",
        SourceServerId = server.Id,
        SourceDatabase = "Shop",
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = [new SyncMember { ServerId = server.Id, Database = "ShopCopy" }],
    };
}
