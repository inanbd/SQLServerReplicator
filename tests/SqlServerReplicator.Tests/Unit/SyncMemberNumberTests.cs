using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Tests.Unit;

public sealed class SyncMemberNumberTests
{
    private static readonly Guid Hq = Guid.NewGuid();
    private static readonly Guid Branch = Guid.NewGuid();

    private static SyncGroup Group(string sourceDatabase, string[] tables, params (string Database, int Index)[] members) => new()
    {
        Name = $"{sourceDatabase} {string.Join('+', tables)}",
        Direction = SyncDirection.TwoWay,
        SourceServerId = Hq,
        SourceDatabase = sourceDatabase,
        Tables = tables.Select(t => new ArticleSelection("dbo", t)).ToList(),
        Members = members.Select(m => new SyncMember { ServerId = Branch, Database = m.Database, Index = m.Index }).ToList(),
    };

    [Fact]
    public void A_group_of_its_own_counts_from_one()
    {
        Assert.Equal(1, SyncMemberNumbers.Next(Group("Shop", ["Orders"]), [(Branch, "Shop1")], []));
        Assert.Equal(4, SyncMemberNumbers.Next(Group("Shop", ["Orders"], ("Shop1", 1), ("Shop3", 3)), [(Branch, "Shop4")], []));

        // Other databases, other tables of the same database, one-way groups and the group itself don't matter.
        var group = Group("Shop", ["Orders"], ("Shop1", 1));
        SyncGroup[] others =
        [
            group,
            Group("Bank", ["Orders"], ("Bank1", 7)),
            Group("Shop", ["Products"], ("Shop1", 8)),
            Group("Shop", ["Orders"], ("Reports", 9)) with { Direction = SyncDirection.OneWay },
        ];
        Assert.Equal(2, SyncMemberNumbers.Next(group, [(Branch, "Shop2")], others));
    }

    [Fact]
    public void Groups_that_share_rows_share_the_numbers()
    {
        // A second group on the same table.
        var other = Group("Shop", ["Customers", "Orders"], ("Shop1", 1), ("Shop2", 2));
        Assert.Equal(3, SyncMemberNumbers.Next(Group("SHOP", ["orders"]), [(Branch, "Shop3")], [other]));

        // A destination of one group that is the source of the next, however far along.
        var chain = new[]
        {
            Group("Shop", ["Orders"], ("Shop1", 1)),
            Group("Shop1", ["Orders"], ("Shop2", 2)) with { SourceServerId = Branch },
            Group("Shop2", ["Orders"], ("Shop3", 3)) with { SourceServerId = Branch },
        };
        Assert.Equal(4, SyncMemberNumbers.Next(Group("Shop3", ["Orders"]) with { SourceServerId = Branch }, [(Branch, "Shop4")], chain));
        Assert.Equal(4, SyncMemberNumbers.Next(Group("Other", ["Orders"]), [(Branch, "Shop3")], chain));

        // The link has to be the same table: these only share a database.
        Assert.Equal(1, SyncMemberNumbers.Next(Group("Shop1", ["Tags"]) with { SourceServerId = Branch }, [(Branch, "Shop4")], chain));
    }

    [Fact]
    public void A_moved_destination_keeps_its_number_unless_it_is_taken_where_it_goes()
    {
        var group = Group("Shop", ["Orders"], ("Shop1", 1), ("Shop2", 2));
        Assert.Equal(1, SyncMemberNumbers.Next(group, [(Branch, "ShopNew")], [], group.Members[0]));

        var other = Group("Plant", ["Orders"], ("Plant1", 1));
        Assert.Equal(3, SyncMemberNumbers.Next(group, [(Branch, "Plant1")], [other], group.Members[0]));
    }
}
