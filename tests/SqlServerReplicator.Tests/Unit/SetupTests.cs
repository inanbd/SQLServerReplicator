using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Setup;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Tests.Unit;

public sealed class SetupTests
{
    private const string Passphrase = "correct horse battery staple";

    private static readonly ServerRegistration Sql01 = new()
    {
        DisplayName = "Production",
        Address = "SQL01",
        Authentication = AuthenticationKind.SqlLogin,
        UserName = "repl_admin",
        Password = "Pr0d-Pa55!",
        Encryption = EncryptionMode.Strict,
        Group = "Prod",
        Notes = "Main publisher",
    };

    private static readonly ServerRegistration Branch = new() { DisplayName = "Branch", Address = @"BRANCH\SQLEXPRESS", Authentication = AuthenticationKind.Windows };

    private static readonly RemoteAgentRegistration Agent = new()
    {
        Name = "Berlin office",
        ControlServerId = Sql01.Id,
        ControlDatabase = "ReplicatorControl",
        SignIn = ControlSignIn.SqlLogin,
        Principal = "replicator_agent_Berlin",
        Password = "Ag3nt-Pa55!",
        Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
        EmailAlerts = true,
    };

    private static readonly SyncGroup Group = new()
    {
        Name = "Orders to Branch",
        SourceServerId = Sql01.Id,
        SourceDatabase = "Sales",
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = [new SyncMember { ServerId = Branch.Id, Database = "SalesCopy", Initialization = SyncInitialization.Resume }],
    };

    private static readonly AlertPreferences Alerts = new()
    {
        IncludeWarnings = true,
        SendEmail = true,
        KeepRunningInBackground = true,
        Email = new EmailSettings { Host = "smtp.example.com", UserName = "alerts", Password = "Ma1l-Pa55!", From = "repl@example.com", To = "dba@example.com" },
    };

    private static SetupContent Content => new() { Servers = [Sql01, Branch], RemoteAgents = [Agent], SyncGroups = [Group], Alerts = Alerts };

    private static readonly string[] Secrets = ["Pr0d-Pa55!", "Ag3nt-Pa55!", "Ma1l-Pa55!", Agent.Key];

    [Fact]
    public void A_file_with_a_passphrase_brings_everything_back()
    {
        var json = SetupFile.Write(Content, Passphrase, "WS042", "0.4.0");
        foreach (var secret in Secrets)
        {
            Assert.DoesNotContain(secret, json);
        }

        var summary = SetupFile.Summarize(json);
        Assert.Equal(("WS042", "0.4.0", true, 2, 1, 1, true),
            (summary.ExportedFrom, summary.AppVersion, summary.HasSecrets, summary.Servers, summary.RemoteAgents, summary.SyncGroups, summary.HasAlerts));

        var read = SetupFile.Read(json, Passphrase);
        Assert.True(read.HasSecrets);
        var server = read.Servers.Single(s => s.Id == Sql01.Id);
        Assert.Equal((Sql01.DisplayName, Sql01.Address, Sql01.Authentication, Sql01.UserName, Sql01.Password, Sql01.Encryption, Sql01.Group, Sql01.Notes),
            (server.DisplayName, server.Address, server.Authentication, server.UserName, server.Password, server.Encryption, server.Group, server.Notes));
        Assert.Null(read.Servers.Single(s => s.Id == Branch.Id).Password);
        Assert.Equal(Agent, Assert.Single(read.RemoteAgents));
        var group = Assert.Single(read.SyncGroups);
        Assert.Equal(Group.Id, group.Id);
        Assert.Equal(SyncInitialization.Resume, group.Members.Single().Initialization);
        Assert.Equal("dbo.Orders", group.Tables.Single().QualifiedName);
        Assert.Equal(Alerts.Email, read.Alerts!.Email);
        Assert.True(read.Alerts.IncludeWarnings);
        Assert.False(read.Alerts.KeepRunningInBackground); // That belongs to each computer.
    }

    [Fact]
    public void A_file_without_a_passphrase_has_no_secrets_at_all()
    {
        var json = SetupFile.Write(Content, passphrase: null, "WS042", "0.4.0");
        foreach (var secret in Secrets)
        {
            Assert.DoesNotContain(secret, json);
        }

        Assert.False(SetupFile.Summarize(json).HasSecrets);
        var read = SetupFile.Read(json, Passphrase);
        Assert.False(read.HasSecrets);
        Assert.All(read.Servers, s => Assert.Null(s.Password));
        Assert.Equal(string.Empty, read.RemoteAgents.Single().Key);
        Assert.Null(read.RemoteAgents.Single().Password);
        Assert.Null(read.Alerts!.Email.Password);
    }

    [Fact]
    public void Secrets_stay_closed_without_the_right_passphrase()
    {
        var json = SetupFile.Write(Content, Passphrase, "WS042", "0.4.0");

        var wrong = Assert.Throws<SetupFileException>(() => SetupFile.Read(json, "not the passphrase"));
        Assert.Equal("The passphrase isn't right.", wrong.Message);

        var without = SetupFile.Read(json, passphrase: null);
        Assert.False(without.HasSecrets);
        Assert.Null(without.Servers.Single(s => s.Id == Sql01.Id).Password);
        Assert.Equal(string.Empty, without.RemoteAgents.Single().Key);
    }

    [Fact]
    public void Damaged_or_foreign_files_are_refused_without_quoting_them()
    {
        var garbage = Assert.Throws<SetupFileException>(() => SetupFile.Summarize("{ \"password\": \"Hunter2\" "));
        Assert.DoesNotContain("Hunter2", garbage.Message);
        Assert.Throws<SetupFileException>(() => SetupFile.Summarize("{ \"format\": \"something-else\", \"version\": 1 }"));

        var json = SetupFile.Write(Content, Passphrase, "WS042", "0.4.0");
        var newer = Assert.Throws<SetupFileException>(() => SetupFile.Summarize(json.Replace("\"version\": 1", "\"version\": 99")));
        Assert.Contains("newer version", newer.Message);

        // A file can't make the app spend minutes on its passphrase, or make guessing it cheap.
        var weakened = json.Replace("\"iterations\": 600000", "\"iterations\": 1");
        Assert.Contains("doesn't know", Assert.Throws<SetupFileException>(() => SetupFile.Read(weakened, Passphrase)).Message);

        var tampered = json.Replace("\"cipherText\": \"", "\"cipherText\": \"AAAA");
        Assert.Throws<SetupFileException>(() => SetupFile.Read(tampered, Passphrase));
    }

    [Theory]
    [InlineData("", "", false)]
    [InlineData("short", "short", false)]
    [InlineData("long enough phrase", "long enough phrasE", false)]
    [InlineData("long enough phrase", "long enough phrase", true)]
    public void Passphrases_must_be_long_and_typed_twice_the_same(string passphrase, string repeated, bool usable) =>
        Assert.Equal(usable, SetupFile.PassphraseProblem(passphrase, repeated) is null);

    private static SetupImportPlan Plan(SetupContent content, SetupImportTarget? target = null) =>
        SetupImportPlan.Create(content, target ?? new SetupImportTarget { LocalGroups = [] });

    private static SetupContent Opened => SetupFile.Read(SetupFile.Write(Content, Passphrase, "WS042", "0.4.0"), Passphrase);

    [Fact]
    public void Into_an_empty_app_everything_can_come_but_groups_wait_to_be_chosen()
    {
        var plan = Plan(Opened);

        Assert.All(plan.Items, i => Assert.True(i.CanImport, i.Note));
        Assert.True(plan.Items.Single(i => i.Kind == SetupItemKind.Server && i.Id == Sql01.Id).SelectedByDefault);
        var agent = plan.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent);
        Assert.True(agent.SelectedByDefault);
        Assert.Equal([Sql01.Id], agent.NeedsServers);

        // Two agents must never run one group: moving it is a choice, with a warning.
        var group = plan.Items.Single(i => i.Kind == SetupItemKind.SyncGroup);
        Assert.False(group.SelectedByDefault);
        Assert.Contains("computer it came from", group.Caution);
        Assert.Equal(new[] { Sql01.Id, Branch.Id }.Order(), group.NeedsServers.Order());

        Assert.True(plan.Items.Single(i => i.Kind == SetupItemKind.Alerts).SelectedByDefault);
        Assert.Empty(plan.SelectionProblems(plan.Items));
        var withoutServers = plan.Items.Where(i => i.Kind != SetupItemKind.Server).ToList();
        Assert.Equal(2 + 1, plan.SelectionProblems(withoutServers).Count); // The agent's server, and the group's two.
    }

    [Fact]
    public void Servers_already_here_are_kept_and_everything_else_points_at_them()
    {
        var mine = new ServerRegistration { DisplayName = "My SQL01", Address = "sql01", Authentication = AuthenticationKind.SqlLogin, UserName = "REPL_ADMIN" };
        var plan = Plan(Opened, new SetupImportTarget { Servers = [mine, Branch], LocalGroups = [] });

        var servers = plan.Items.Where(i => i.Kind == SetupItemKind.Server).ToList();
        Assert.All(servers, s => Assert.False(s.CanImport));
        Assert.Contains("My SQL01", servers.Single(s => s.Id == Sql01.Id).Note);
        Assert.Equal(mine.Id, plan.MapServer(Sql01.Id));
        Assert.Equal(Branch.Id, plan.MapServer(Branch.Id));

        Assert.Empty(plan.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent).NeedsServers);
        Assert.Equal(mine.Id, plan.MapAgent(Agent).ControlServerId);
        var group = plan.MapGroup(Group);
        Assert.Equal(mine.Id, group.SourceServerId);
        Assert.Equal(Branch.Id, group.Members.Single().ServerId);
        Assert.Empty(plan.SelectionProblems(plan.Items.Where(i => i.CanImport).ToList()));
    }

    [Fact]
    public void What_can_not_come_in_says_why()
    {
        var withoutSecrets = SetupFile.Read(SetupFile.Write(Content, null, "WS042", "0.4.0"), null);
        var plan = Plan(withoutSecrets, new SetupImportTarget
        {
            LocalGroups = null,
            LocalAgentProblem = "The Sync Agent on this computer isn't running.",
            Alerts = new AlertPreferences { Email = new EmailSettings { Host = "smtp.mine.example" } },
        });

        var agent = plan.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent);
        Assert.False(agent.CanImport);
        Assert.Contains("passphrase", agent.Note);
        var group = plan.Items.Single(i => i.Kind == SetupItemKind.SyncGroup);
        Assert.False(group.CanImport);
        Assert.Equal("The Sync Agent on this computer isn't running.", group.Note);
        var server = plan.Items.Single(i => i.Kind == SetupItemKind.Server && i.Id == Sql01.Id);
        Assert.True(server.CanImport);
        Assert.Contains("password", server.Note);
        var alerts = plan.Items.Single(i => i.Kind == SetupItemKind.Alerts);
        Assert.False(alerts.SelectedByDefault); // This app has its own email settings already.
        Assert.Contains("Replaces", alerts.Note);
        Assert.Contains("email password", alerts.Note);

        var running = Plan(Opened, new SetupImportTarget
        {
            RemoteAgents = [Agent with { Id = Guid.NewGuid() }],
            LocalGroups = [Group with { Id = Guid.NewGuid() }],
            RunningGroups = new Dictionary<Guid, string>(),
        });
        Assert.Contains("another agent called", running.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent).Note);
        Assert.Contains("another group called", running.Items.Single(i => i.Kind == SetupItemKind.SyncGroup).Note);

        var here = Plan(Opened, new SetupImportTarget
        {
            RemoteAgents = [Agent],
            LocalGroups = [],
            RunningGroups = new Dictionary<Guid, string> { [Group.Id] = "the Sync Agent 'Amsterdam'" },
        });
        Assert.Equal("Already in this app.", here.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent).Note);
        Assert.Equal("Already runs on the Sync Agent 'Amsterdam'.", here.Items.Single(i => i.Kind == SetupItemKind.SyncGroup).Note);

        // An agent whose key this computer can't read any more gets it back from the file.
        var keyless = Plan(Opened, new SetupImportTarget { RemoteAgents = [Agent with { Key = string.Empty, Password = null }], LocalGroups = [], RunningGroups = new Dictionary<Guid, string>() });
        Assert.True(keyless.Items.Single(i => i.Kind == SetupItemKind.RemoteAgent).CanImport);
    }
}
