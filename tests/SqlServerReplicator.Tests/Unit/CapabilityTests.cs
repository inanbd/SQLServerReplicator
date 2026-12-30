using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class CapabilityTests
{
    [Theory]
    [InlineData(EngineEdition.Enterprise, true)]
    [InlineData(EngineEdition.Standard, true)]
    [InlineData(EngineEdition.AzureManagedInstance, true)]
    [InlineData(EngineEdition.Express, false)]
    [InlineData(EngineEdition.AzureSqlDatabase, false)]
    public void Distributor_requires_a_full_edition(EngineEdition edition, bool expected)
    {
        Assert.Equal(expected, ReplicationCapabilities.CanDistribute(TestData.Server(edition)).IsSupported);
    }

    [Theory]
    [InlineData(EngineEdition.Express)]
    [InlineData(EngineEdition.AzureSqlDatabase)]
    public void Express_and_Azure_SQL_Database_cannot_publish_but_point_to_the_sync_engine(EngineEdition edition)
    {
        var result = ReplicationCapabilities.CanPublish(TestData.Server(edition), ReplicationType.Transactional);

        Assert.False(result.IsSupported);
        Assert.True(result.AvailableWithSyncEngine);
        Assert.Contains("only receive", result.Reason);
    }

    [Fact]
    public void Standard_edition_has_no_peer_to_peer()
    {
        var standard = TestData.Server(EngineEdition.Standard);

        Assert.True(ReplicationCapabilities.CanPublish(standard, ReplicationType.Transactional).IsSupported);
        Assert.True(ReplicationCapabilities.CanPublish(standard, ReplicationType.Merge).IsSupported);
        Assert.False(ReplicationCapabilities.CanPublish(standard, ReplicationType.PeerToPeer).IsSupported);
    }

    [Theory]
    [InlineData(ReplicationType.Transactional, true)]
    [InlineData(ReplicationType.Snapshot, true)]
    [InlineData(ReplicationType.Merge, false)]
    [InlineData(ReplicationType.PeerToPeer, false)]
    public void Managed_Instance_supports_transactional_and_snapshot_only(ReplicationType type, bool expected)
    {
        var mi = TestData.Server(EngineEdition.AzureManagedInstance);

        Assert.Equal(expected, ReplicationCapabilities.CanPublish(mi, type).IsSupported);
        Assert.Equal(expected, ReplicationCapabilities.CanSubscribe(mi, type, SubscriptionKind.Push).IsSupported);
    }

    [Theory]
    [InlineData(EngineEdition.Express)]
    [InlineData(EngineEdition.AzureSqlDatabase)]
    public void Express_and_Azure_SQL_Database_are_push_only_subscribers(EngineEdition edition)
    {
        var server = TestData.Server(edition);

        Assert.True(ReplicationCapabilities.CanSubscribe(server, ReplicationType.Transactional, SubscriptionKind.Push).IsSupported);
        Assert.False(ReplicationCapabilities.CanSubscribe(server, ReplicationType.Transactional, SubscriptionKind.Pull).IsSupported);
    }

    [Fact]
    public void Azure_SQL_Database_cannot_subscribe_to_merge()
    {
        var result = ReplicationCapabilities.CanSubscribe(TestData.Server(EngineEdition.AzureSqlDatabase), ReplicationType.Merge, SubscriptionKind.Push);

        Assert.False(result.IsSupported);
    }

    [Fact]
    public void Peer_to_peer_cannot_be_set_up_in_this_version_yet()
    {
        Assert.True(ReplicationType.Transactional.IsSetupSupported());
        Assert.True(ReplicationType.Snapshot.IsSetupSupported());
        Assert.True(ReplicationType.Merge.IsSetupSupported());
        Assert.False(ReplicationType.PeerToPeer.IsSetupSupported());
    }
}

public class ArticleEligibilityTests
{
    [Fact]
    public void Transactional_needs_a_primary_key_but_snapshot_does_not()
    {
        var table = TestData.Table("dbo", "Log", primaryKey: false);

        var transactional = ArticleEligibility.Evaluate(table, ReplicationType.Transactional);
        Assert.False(transactional.IsSupported);
        Assert.Contains("primary key", transactional.Reason);
        Assert.True(ArticleEligibility.Evaluate(table, ReplicationType.Snapshot).IsSupported);
    }

    [Fact]
    public void Memory_optimized_temporal_and_file_tables_are_excluded()
    {
        var table = TestData.Table("dbo", "T");

        Assert.False(ArticleEligibility.Evaluate(table with { IsMemoryOptimized = true }, ReplicationType.Snapshot).IsSupported);
        Assert.False(ArticleEligibility.Evaluate(table with { IsFileTable = true }, ReplicationType.Snapshot).IsSupported);
        Assert.False(ArticleEligibility.Evaluate(table with { IsTemporal = true }, ReplicationType.Snapshot).IsSupported);
        Assert.False(ArticleEligibility.Evaluate(table with { IsTemporalHistory = true }, ReplicationType.Snapshot).IsSupported);
        Assert.True(ArticleEligibility.Evaluate(table, ReplicationType.Transactional).IsSupported);
    }
}

public class PrerequisiteCheckerTests
{
    [Theory]
    [InlineData("SQL01", "SQL01", true)]
    [InlineData("sql01", "SQL01", true)]
    [InlineData("tcp:SQL01,1433", "SQL01", true)]
    [InlineData("sql01.corp.example.com", "SQL01", true)]
    [InlineData("SQL01\\INST", "SQL01\\INST", true)]
    [InlineData("localhost", "SQL01", false)]
    [InlineData("10.0.0.5", "SQL01", false)]
    [InlineData("SQL02", "SQL01", false)]
    public void Address_matching_follows_how_replication_names_servers(string address, string serverName, bool expected)
    {
        Assert.Equal(expected, PrerequisiteChecker.AddressMatchesName(address, serverName));
    }

    [Fact]
    public void Ready_publisher_has_no_blockers()
    {
        var server = TestData.Server(distributor: new DistributorInfo(true, "SQL01", true, true, false, ["distribution"]), databases: TestData.Database("Sales"));

        var checks = PrerequisiteChecker.CheckPublisher(server, TestData.Target(), "Sales", ReplicationType.Transactional, "SQL01");

        Assert.DoesNotContain(checks, c => c.IsBlocking);
        Assert.Contains(checks, c => c.Title == "Distribution is configured on this server");
    }

    [Fact]
    public void Stopped_agent_renamed_server_and_invalid_owner_are_blockers_with_explanations()
    {
        var server = TestData.Server(agent: AgentServiceState.Stopped, databases: TestData.Database("Sales", ownerValid: false)) with
        {
            PropertyServerName = "NEWNAME",
        };

        var checks = PrerequisiteChecker.CheckPublisher(server, TestData.Target(), "Sales", ReplicationType.Transactional, "SQL01");

        Assert.Contains(checks, c => c.IsBlocking && c.Title.Contains("Agent is stopped"));
        Assert.Contains(checks, c => c.IsBlocking && c.Title.Contains("renamed") && c.Detail!.Contains("sp_addserver"));
        var owner = Assert.Single(checks, c => c.Title.Contains("invalid owner"));
        Assert.NotNull(owner.Fix);
        Assert.Contains("ALTER AUTHORIZATION", owner.Fix!.Sql);
    }

    [Fact]
    public void The_owner_is_repaired_with_the_built_in_administrator_even_if_it_was_renamed()
    {
        var step = MaintenanceScriptBuilder.FixDatabaseOwner(TestData.Target(), "Bob's [data]");

        Assert.Equal("master", step.Database);
        Assert.Equal(
            "DECLARE @set_owner nvarchar(max) = N'ALTER AUTHORIZATION ON DATABASE::[Bob''s [data]]] TO ' + QUOTENAME(SUSER_SNAME(0x01)) + N';';\n" +
            "EXEC sys.sp_executesql @set_owner;", step.Sql);
        Assert.DoesNotContain("[sa]", step.Sql);
    }

    [Fact]
    public void Missing_distribution_is_set_up_automatically_for_sysadmins()
    {
        var checks = PrerequisiteChecker.CheckPublisher(TestData.Server(databases: TestData.Database("Sales")), TestData.Target(), "Sales",
            ReplicationType.Transactional, "SQL01");

        var distribution = Assert.Single(checks, c => c.Title.Contains("Distribution"));
        Assert.Equal(CheckSeverity.Info, distribution.Severity);
    }

    [Fact]
    public void Publisher_with_a_remote_distributor_does_not_need_its_own_sql_server_agent()
    {
        var remote = new DistributorInfo(true, "DIST01", false, false, false, []);
        Assert.False(TestData.Server(distributor: remote).NeedsDistribution);
        Assert.True(TestData.Server(distributor: new DistributorInfo(true, "SQL01", false, false, false, [])).NeedsDistribution); // stopped halfway
        Assert.True(TestData.Server(distributor: new DistributorInfo(true, "SQL01", true, false, false, ["distribution"])).NeedsDistribution);
        var checks = PrerequisiteChecker.CheckPublisher(
            TestData.Server(agent: AgentServiceState.Stopped, distributor: remote, databases: TestData.Database("Sales")),
            TestData.Target(), "Sales", ReplicationType.Transactional, "SQL01");

        Assert.DoesNotContain(checks, c => c.Title.Contains("Agent is stopped"));
        var distribution = Assert.Single(checks, c => c.Title.Contains("distributor on DIST01"));
        Assert.Equal(CheckSeverity.Info, distribution.Severity);
        Assert.Contains("SQL Server Agent must be running on that server", distribution.Detail);
    }

    [Fact]
    public void Missing_distribution_blocks_non_sysadmins()
    {
        var checks = PrerequisiteChecker.CheckPublisher(TestData.Server(sysAdmin: false, databases: TestData.Database("Sales")), TestData.Target(), "Sales",
            ReplicationType.Transactional, "SQL01");

        Assert.Contains(checks, c => c.IsBlocking && c.Title.Contains("Distribution"));
    }

    [Fact]
    public void Connecting_through_localhost_explains_the_replication_name()
    {
        var checks = PrerequisiteChecker.CheckPublisher(TestData.Server(databases: TestData.Database("Sales")), TestData.Target(), "Sales",
            ReplicationType.Transactional, "localhost");

        Assert.Contains(checks, c => c.Severity == CheckSeverity.Info && c.Title.Contains("'SQL01'"));
    }

    [Fact]
    public void Pull_subscriptions_to_express_are_blocked()
    {
        var checks = PrerequisiteChecker.CheckSubscriber(TestData.Server(EngineEdition.Express, agent: AgentServiceState.NotAvailable),
            ReplicationType.Transactional, SubscriptionKind.Pull, "SQL01");

        Assert.Contains(checks, c => c.IsBlocking);
    }
}
