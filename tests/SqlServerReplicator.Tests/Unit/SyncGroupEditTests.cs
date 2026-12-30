using System.Text.Json;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>Editing groups and destinations: which tables a run copies, destinations' own settings.</summary>
public class SyncGroupEditTests
{
    private static SyncColumn Column(string name, int id, string type = "int", int keyOrdinal = 0) =>
        new() { Name = name, ColumnId = id, TypeName = type, KeyOrdinal = keyOrdinal, IsNullable = keyOrdinal == 0 };

    private static SyncTableSchema Table(string name, int objectId = 500) =>
        new() { Schema = "dbo", Name = name, ObjectId = objectId, Columns = [Column("Id", 1, keyOrdinal: 1), Column("Region", 2, "varchar") with { MaxLength = 10 }] };

    private static SyncTablePlan Plan(SyncTableSchema source, ArticleSelection? selection = null, int index = 0) =>
        new() { Source = source, Selection = selection ?? new ArticleSelection(source.Schema, source.Name), Index = index };

    private static readonly SyncTableSchema Orders = Table("Orders", 501);
    private static readonly SyncTableSchema Customers = Table("Customers", 502);

    private static SyncGroup Group(SyncDirection direction = SyncDirection.OneWay, params SyncMember[] members) => new()
    {
        Name = "Sales",
        Direction = direction,
        SourceServerId = Guid.NewGuid(),
        SourceDatabase = "Sales",
        Tables = [new ArticleSelection("dbo", "Orders") { RowFilter = "Amount > 0" }, new ArticleSelection("dbo", "Customers")],
        Members = members.Length == 0 ? [new SyncMember { ServerId = Guid.NewGuid(), Database = "Branch" }] : members,
    };

    [Fact]
    public void Without_a_record_no_table_is_copied()
    {
        Assert.Empty(SyncTableRefresh.Find([Plan(Orders)], null, [Orders]));
    }

    [Fact]
    public void Added_tables_filter_changes_and_missing_tables_are_copied()
    {
        // What the destination recorded: Orders with a filter, Customers without.
        var known = SyncColumnPlanner.Compare(
            [Plan(Orders, new ArticleSelection("dbo", "Orders") { RowFilter = " Region = 'N' " }, 0), Plan(Customers, index: 1)], [Orders, Customers], null, "Branch").Known;
        Assert.Equal("Region = 'N'", known.Find("dbo", "Orders")!.RowFilter);
        Assert.Equal("", known.Find("dbo", "Customers")!.RowFilter);
        var reread = SyncKnownColumns.Parse(known.Serialize())!;
        Assert.Equal("Region = 'N'", reread.Find("dbo", "Orders")!.RowFilter);

        // The same filter (spaces aside): nothing to copy.
        Assert.Empty(SyncTableRefresh.Find([Plan(Orders, new ArticleSelection("dbo", "Orders") { RowFilter = "Region = 'N'" })], reread, [Orders]));

        var invoices = Table("Invoices", 503);
        var copies = SyncTableRefresh.Find(
            [
                Plan(Orders, new ArticleSelection("dbo", "Orders") { RowFilter = "Region = 'S'" }, 0),
                Plan(Customers, index: 1),
                Plan(invoices, index: 2),
            ],
            reread, [Orders, invoices]);
        Assert.Equal(
            [("Orders", SyncTableCopyReason.FilterChanged), ("Customers", SyncTableCopyReason.Missing), ("Invoices", SyncTableCopyReason.Added)],
            copies.Select(c => (c.Plan.Source.Name, c.Reason)));
        Assert.Equal("Copied dbo.Invoices, which was added to the group", copies[2].Description);

        // A record from before filters were recorded can't tell, so it doesn't copy for that.
        var old = SyncKnownColumns.Parse("""{"dbo.Orders":{"o":501,"k":["Id"],"c":{"Id":{"i":1,"s":"x"}}}}""")!;
        Assert.Null(old.Find("dbo", "Orders")!.RowFilter);
        Assert.Empty(SyncTableRefresh.Find([Plan(Orders, new ArticleSelection("dbo", "Orders") { RowFilter = "Region = 'S'" })], old, [Orders]));
    }

    [Fact]
    public void A_destinations_own_filter_is_added_to_the_groups()
    {
        var member = new SyncMember
        {
            ServerId = Guid.NewGuid(),
            Database = "Branch",
            RowFilters = [new SyncRowFilter("DBO", "orders", "Region = 'N' OR Region IS NULL"), new SyncRowFilter("dbo", "Customers", " Region = 'N' ")],
        };
        var group = Group(members: member);
        var tables = group.TablesFor(member);
        Assert.Equal("(Amount > 0) AND (Region = 'N' OR Region IS NULL)", tables[0].RowFilter);
        Assert.Equal("Region = 'N'", tables[1].RowFilter);
        Assert.Same(group.Tables, group.TablesFor(member with { RowFilters = [] }));
        SyncGroupRules.Validate(group);
    }

    [Fact]
    public void A_destination_gets_the_groups_objects_or_its_own_choice()
    {
        var follows = new SyncMember { ServerId = Guid.NewGuid(), Database = "Branch" };
        var own = follows with { Id = Guid.NewGuid(), Database = "Reports", Index = 2, Objects = new SyncObjectOptions { Included = [new SyncObjectName(SyncObjectKind.Procedure, "dbo", "Report")] } };
        var none = follows with { Id = Guid.NewGuid(), Database = "Rows", Index = 3, Objects = new SyncObjectOptions() };
        var group = Group(members: [follows, own, none]) with { Objects = SyncObjectOptions.Everything };

        Assert.Same(group.Objects, group.ObjectsFor(follows));
        Assert.Same(own.Objects, group.ObjectsFor(own));
        Assert.Equal([true, true, false], group.Members.Select(group.CopiesObjectsTo));
        Assert.Equal([false, true, true], group.Members.Select(m => m.HasOwnSettings));
        Assert.Equal([false, true, false], (group with { Objects = null }).Members.Select((group with { Objects = null }).CopiesObjectsTo));
        SyncGroupRules.Validate(group);

        // The way to the agent and back: "nothing" must not come back as "the same as the group".
        var there = JsonSerializer.Deserialize<SyncGroup>(JsonSerializer.Serialize(group, AgentProtocol.Json), AgentProtocol.Json)!;
        Assert.Equal([null, own.Objects.Key(), none.Objects.Key()], there.Members.Select(m => m.Objects?.Key()));

        Assert.Contains("isn't a procedure",
            Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(Group(members: follows with
            {
                Objects = new SyncObjectOptions { Included = [new SyncObjectName(SyncObjectKind.Trigger, "dbo", "Audit")] },
            }))).Message);
    }

    [Fact]
    public void Destination_settings_are_checked()
    {
        var member = new SyncMember { ServerId = Guid.NewGuid(), Database = "Branch" };
        Assert.Contains("two-way sync can't filter rows",
            Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(
                Group(SyncDirection.TwoWay, member with { RowFilters = [new SyncRowFilter("dbo", "Customers", "1 = 1")] }) with
                {
                    Tables = [new ArticleSelection("dbo", "Customers")],
                })).Message);
        Assert.Contains("which the group doesn't sync",
            Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(Group(members: member with { RowFilters = [new SyncRowFilter("dbo", "Invoices", "1 = 1")] }))).Message);
        Assert.Contains("two row filters",
            Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(Group(members: member with
            {
                RowFilters = [new SyncRowFilter("dbo", "Orders", "1 = 1"), new SyncRowFilter("dbo", "ORDERS", "2 = 2")],
            }))).Message);
        Assert.Contains("every 5 seconds to once a day",
            Assert.Throws<AgentRequestException>(() => SyncGroupRules.Validate(Group(members: member with { IntervalSeconds = 1 }))).Message);
        SyncGroupRules.Validate(Group(members: member with { IntervalSeconds = 3600, IsPaused = true }));
        Assert.Equal(3600, Group().IntervalFor(member with { IntervalSeconds = 3600 }));
        Assert.Equal(SyncGroup.DefaultIntervalSeconds, Group().IntervalFor(member));
    }

    [Fact]
    public void A_paused_destination_shows_as_paused_without_alerting()
    {
        var member = new SyncMember { ServerId = Guid.NewGuid(), Database = "Branch", IsPaused = true };
        var group = Group(members: member);
        var report = new AgentMemberStatus { MemberId = member.Id, State = SyncMemberState.Ready, ConsecutiveFailures = 3 };
        Assert.Equal(HealthLevel.Paused, AgentStatusText.Health(group, report));
        Assert.Equal("Paused (this destination only)", AgentStatusText.State(group, report));
        Assert.Equal("Paused", AgentStatusText.State(group with { IsPaused = true }, report));
    }

    [Fact]
    public void A_copied_table_is_staged_whole_with_the_destinations_extra_rows_as_deletes()
    {
        var plan = Plan(Orders, new ArticleSelection("dbo", "Orders", "Sales", "Orders2") { RowFilter = "Region = 'N'" });
        var query = SyncSql.CopyQuery(plan);
        Assert.Contains("CAST(0 AS bit) AS [__deleted]", query);
        Assert.Contains("FROM [dbo].[Orders]\nWHERE (Region = 'N');", query);
        var missing = SyncSql.StageMissingRows(plan, plan.StagingTable('D'));
        Assert.Contains("INSERT #sr_d_0 ([Id], [__deleted])", missing);
        Assert.Contains("FROM [Sales].[Orders2] AS d", missing);
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM #sr_d_0 AS s WHERE d.[Id] = s.[Id]);", missing);
    }
}
