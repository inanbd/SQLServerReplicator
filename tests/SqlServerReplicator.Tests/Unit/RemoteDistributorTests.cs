using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class RemoteDistributorTests
{
    private static readonly ScriptTarget Publisher = TestData.Target("SQL01");
    private static readonly ScriptTarget Distributor = TestData.Target("DIST01");

    private static RemoteDistributorRequest Request() => new()
    {
        Publisher = Publisher,
        PublisherReplicationName = "SQL01",
        Distributor = Distributor,
        DistributorReplicationName = "DIST01",
        DistributionDatabase = "distribution",
        SnapshotFolder = @"\\DIST01\ReplData",
        AdministratorPassword = "Adm1n!pass",
    };

    private static List<string> FirstLines(ReplicationScript script) => script.Steps.Select(s => s.Sql.Split('\n')[0]).ToList();

    [Fact]
    public void Existing_distributor_registers_the_publisher_before_the_publisher_points_to_it()
    {
        var script = RemoteDistributorScriptBuilder.Build(Request());

        Assert.Equal(["EXEC sys.sp_adddistpublisher", "EXEC sys.sp_adddistributor"], FirstLines(script));
        Assert.Equal(["DIST01", "SQL01"], script.Steps.Select(s => s.Target.DisplayName).ToList());
        Assert.All(script.Steps, s => Assert.Equal("master", s.Database));

        var register = script.Steps[0].Sql;
        Assert.Contains("@publisher = N'SQL01'", register);
        Assert.Contains("@distribution_db = N'distribution'", register);
        Assert.Contains("@security_mode = 1", register);
        Assert.Contains(@"@working_directory = N'\\DIST01\ReplData'", register);
        Assert.DoesNotContain("@login", register);

        // The administrative password is a parameter, never a literal in the script.
        var connect = script.Steps[1];
        Assert.Contains("@distributor = N'DIST01'", connect.Sql);
        Assert.DoesNotContain("Adm1n!pass", connect.Sql);
        Assert.Contains(connect.Secrets, s => s.Value == "Adm1n!pass");
        Assert.DoesNotContain("trust_distributor_certificate", connect.Sql);
    }

    [Fact]
    public void New_distributor_is_set_up_and_given_the_password_first()
    {
        var script = RemoteDistributorScriptBuilder.Build(Request() with
        {
            DistributorSetup = new DistributionSetupRequest
            {
                Server = Distributor,
                ReplicationName = "DIST01",
                SnapshotFolder = @"D:\ReplData",
            },
            SnapshotFolder = @"D:\ReplData",
        });

        var lines = FirstLines(script);
        Assert.Contains("EXEC sys.sp_adddistributor", script.Steps[0].Sql);
        Assert.Equal(["EXEC sys.sp_changedistributor_password", "EXEC sys.sp_adddistpublisher", "EXEC sys.sp_adddistributor"], lines[^3..]);
        Assert.All(script.Steps.SkipLast(1), s => Assert.Equal("DIST01", s.Target.DisplayName));
        Assert.Equal("SQL01", script.Steps[^1].Target.DisplayName);
        Assert.Contains(script.Steps[^3].Secrets, s => s.Value == "Adm1n!pass");

        // The distributor's own entry comes from the setup; this publisher's comes after it.
        Assert.Contains("@publisher = N'DIST01'", script.Steps.First(s => s.Sql.Contains("EXEC sys.sp_adddistpublisher", StringComparison.Ordinal)).Sql);
        Assert.Contains("@publisher = N'SQL01'", script.Steps[^2].Sql);
    }

    [Fact]
    public void Password_is_only_changed_when_asked_and_a_known_publisher_is_not_registered_again()
    {
        var script = RemoteDistributorScriptBuilder.Build(Request() with { SetAdministratorPassword = true, RegisterPublisher = false });

        Assert.Equal(["EXEC sys.sp_changedistributor_password", "EXEC sys.sp_adddistributor"], FirstLines(script));
    }

    [Theory]
    [InlineData(true, "@trust_distributor_certificate = N'yes'")]
    [InlineData(false, "@trust_distributor_certificate = N'no'")]
    public void Certificate_trust_is_passed_when_the_publisher_supports_it(bool trust, string expected)
    {
        var script = RemoteDistributorScriptBuilder.Build(Request() with { TrustDistributorCertificate = trust });

        Assert.Contains(expected, script.Steps[^1].Sql);
    }

    [Fact]
    public void Agents_can_sign_in_to_the_publisher_with_a_sql_login()
    {
        var login = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl_agent", "L0gin!pass");
        var script = RemoteDistributorScriptBuilder.Build(Request() with { PublisherConnection = login });

        var register = script.Steps[0];
        Assert.Contains("@security_mode = 0", register.Sql);
        Assert.Contains("@login = N'repl_agent'", register.Sql);
        Assert.DoesNotContain("L0gin!pass", register.Sql);
        Assert.Contains(register.Secrets, s => s.Value == "L0gin!pass");
    }

    [Theory]
    [InlineData("SQL01", "Adm1n!pass", "distribution", "different server")]
    [InlineData("DIST01", "", "distribution", "administrative password")]
    [InlineData("DIST01", "Adm1n!pass", " ", "distribution database")]
    public void Invalid_requests_are_refused(string distributorName, string password, string database, string message)
    {
        var request = Request() with { DistributorReplicationName = distributorName, AdministratorPassword = password, DistributionDatabase = database };

        var error = Assert.Throws<ArgumentException>(() => RemoteDistributorScriptBuilder.Build(request));
        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Disconnect_removes_the_setting_at_the_publisher_then_the_entry_at_the_distributor()
    {
        var script = RemoteDistributorScriptBuilder.Disconnect(Publisher, "SQL01", Distributor, "DIST01");

        Assert.Equal(["EXEC sys.sp_dropdistributor;", "EXEC sys.sp_dropdistpublisher"], FirstLines(script));
        Assert.Equal(["SQL01", "DIST01"], script.Steps.Select(s => s.Target.DisplayName).ToList());
        Assert.Contains("@publisher = N'SQL01'", script.Steps[1].Sql);

        // An unregistered distributor keeps its entry; only the publisher side is changed.
        Assert.Single(RemoteDistributorScriptBuilder.Disconnect(Publisher, "SQL01", null, "DIST01").Steps);
    }

    [Theory]
    [InlineData(16, 16, true)]
    [InlineData(17, 15, true)]
    [InlineData(15, 16, false)]
    public void A_distributor_needs_the_same_or_a_later_version(int distributor, int publisher, bool compatible)
    {
        Assert.Equal(compatible, RemoteDistributorScriptBuilder.IsVersionCompatible(distributor, publisher));
    }

    [Fact]
    public void Generated_passwords_are_strong_and_different()
    {
        var first = RemoteDistributorScriptBuilder.GeneratePassword();
        var second = RemoteDistributorScriptBuilder.GeneratePassword();

        Assert.NotEqual(first, second);
        Assert.True(first.Length >= 20);
        Assert.Contains(first, char.IsUpper);
        Assert.Contains(first, char.IsLower);
        Assert.Contains(first, char.IsDigit);
    }

    [Fact]
    public void Distributor_details_tell_its_own_entry_from_remote_publishers()
    {
        var details = new DistributorDetails("DIST01", ["distribution"],
        [
            new DistributorPublisher("DIST01", "distribution", @"D:\ReplData", true),
            new DistributorPublisher("SQL01", "distribution", @"\\DIST01\ReplData", true),
        ]);

        Assert.Equal("SQL01", Assert.Single(details.RemotePublishers).Name);
        Assert.Equal(@"D:\ReplData", details.DefaultSnapshotFolder);
        Assert.NotNull(details.FindPublisher("sql01"));
        Assert.Null(new DistributorDetails("DIST01", [], []).DefaultSnapshotFolder);
    }
}

public class PublisherConnectionTests
{
    private static readonly ConnectionCredential Login = new(ConnectionCredentialMode.SqlLogin, "repl_agent", "L0gin!pass");

    [Fact]
    public void Log_reader_and_snapshot_agents_use_windows_authentication_by_default()
    {
        var script = PublicationScriptBuilder.Build(new PublicationRequest
        {
            Publisher = TestData.Target(),
            Database = "Sales",
            PublicationName = "Sales_Pub",
            Articles = [new ArticleSelection("dbo", "Orders")],
        });

        var agents = script.Steps.Where(s => s.Sql.Contains("sp_addlogreader_agent") || s.Sql.Contains("sp_addpublication_snapshot")).ToList();
        Assert.Equal(2, agents.Count);
        Assert.All(agents, s => Assert.Contains("@publisher_security_mode = 1", s.Sql));
        Assert.All(agents, s => Assert.DoesNotContain("@publisher_login", s.Sql));
    }

    [Fact]
    public void Agents_at_a_remote_distributor_can_sign_in_to_the_publisher_with_a_sql_login()
    {
        var script = PublicationScriptBuilder.Build(new PublicationRequest
        {
            Publisher = TestData.Target(),
            Database = "Sales",
            PublicationName = "Sales_Pub",
            Articles = [new ArticleSelection("dbo", "Orders")],
            AgentSecurity = AgentSecurity.ServiceAccount with { PublisherConnection = Login },
        });

        var agents = script.Steps.Where(s => s.Sql.Contains("sp_addlogreader_agent") || s.Sql.Contains("sp_addpublication_snapshot")).ToList();
        Assert.Equal(2, agents.Count);
        Assert.All(agents, s =>
        {
            Assert.Contains("@publisher_security_mode = 0", s.Sql);
            Assert.Contains("@publisher_login = N'repl_agent'", s.Sql);
            Assert.DoesNotContain("L0gin!pass", s.Sql);
            Assert.Contains(s.Secrets, secret => secret.Value == "L0gin!pass");
        });
    }

    [Fact]
    public void Push_merge_agent_signs_in_to_the_publisher_as_configured()
    {
        var script = SubscriptionScriptBuilder.Build(new SubscriptionRequest
        {
            Publisher = TestData.Target(),
            PublisherReplicationName = "SQL01",
            PublisherDatabase = "Sales",
            Publication = "Sales_Merge",
            PublicationType = ReplicationType.Merge,
            Subscriber = TestData.Target("SQL02"),
            SubscriberReplicationName = "SQL02",
            SubscriberDatabase = "Sales",
            AgentSecurity = AgentSecurity.ServiceAccount with { PublisherConnection = Login },
        });

        var agent = Assert.Single(script.Steps, s => s.Sql.Contains("sp_addmergepushsubscription_agent"));
        Assert.Contains("@publisher_security_mode = 0", agent.Sql);
        Assert.Contains("@publisher_login = N'repl_agent'", agent.Sql);
    }
}
