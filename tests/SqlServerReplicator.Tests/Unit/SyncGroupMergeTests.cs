using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>Two people changing the same sync group at once.</summary>
public sealed class SyncGroupMergeTests
{
    private static readonly SyncMember One = new() { ServerId = Guid.NewGuid(), Database = "One" };
    private static readonly SyncMember Two = new() { ServerId = Guid.NewGuid(), Database = "Two", Index = 2 };

    private static readonly SyncGroup Before = new()
    {
        Name = "Orders",
        SourceServerId = Guid.NewGuid(),
        SourceDatabase = "Shop",
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = [One, Two],
    };

    private static SyncMember Added(string database) => new() { ServerId = Guid.NewGuid(), Database = database, Index = 3 };

    private static void Refused(SyncGroup mine, SyncGroup? theirs) =>
        Assert.Contains("Someone else", Assert.Throws<AgentRequestException>(() => SyncGroupMerge.Merge(Before, mine, theirs)).Message);

    [Fact]
    public void Both_added_destinations_stay_and_get_their_own_number()
    {
        var (theirs, mine) = (Added("Theirs"), Added("Mine"));
        var merged = SyncGroupMerge.Merge(Before, Before with { Members = [One, Two, mine] }, Before with { Members = [One, Two, theirs] });

        Assert.Equal([One.Id, Two.Id, theirs.Id, mine.Id], merged.Members.Select(m => m.Id));
        Assert.Equal([1, 2, 3, 4], merged.Members.Select(m => m.Index)); // In two-way groups, the number is the range of identity values.
        SyncGroupRules.Validate(merged);
    }

    [Fact]
    public void Changes_to_different_things_are_all_kept()
    {
        var mine = Before with { IntervalSeconds = 60, Members = [One with { IntervalSeconds = 300 }, Two] };
        var theirs = Before with { IsPaused = true, Members = [One, Two with { IsPaused = true }] };

        var merged = SyncGroupMerge.Merge(Before, mine, theirs);
        Assert.Equal(60, merged.IntervalSeconds);
        Assert.True(merged.IsPaused);
        Assert.Equal(300, merged.FindMember(One.Id)!.IntervalSeconds);
        Assert.True(merged.FindMember(Two.Id)!.IsPaused);
    }

    [Fact]
    public void Removing_a_destination_leaves_the_one_that_was_added_meanwhile()
    {
        var theirs = Added("Theirs");
        var merged = SyncGroupMerge.Merge(Before, Before with { Members = [One] }, Before with { Members = [One, Two, theirs] });
        Assert.Equal([One.Id, theirs.Id], merged.Members.Select(m => m.Id));

        // And one that was removed meanwhile doesn't come back with an edit of something else.
        merged = SyncGroupMerge.Merge(Before, Before with { Name = "Renamed" }, Before with { Members = [One] });
        Assert.Equal("Renamed", merged.Name);
        Assert.Equal([One.Id], merged.Members.Select(m => m.Id));
    }

    [Fact]
    public void Where_destinations_stand_is_no_change()
    {
        var reported = Before with { Members = [One with { State = SyncMemberState.Ready }, Two with { State = SyncMemberState.NeedsReinitialization }] };
        var merged = SyncGroupMerge.Merge(reported, reported with { RetentionDays = 14 }, Before);
        Assert.Equal(14, merged.RetentionDays);
        Assert.Equal(2, merged.Members.Count);
    }

    [Fact]
    public void Saving_the_same_change_again_is_fine()
    {
        // The first save went through, but its answer got lost; the added destination got another number then.
        var mine = Added("Mine");
        var saved = Before with { Name = "Renamed", Members = [One, Two, mine with { Index = 4 }] };
        var merged = SyncGroupMerge.Merge(Before, Before with { Name = "Renamed", Members = [One, Two, mine] }, saved);
        Assert.Equal(4, merged.FindMember(mine.Id)!.Index);
        Assert.Equal(3, merged.Members.Count);
    }

    [Fact]
    public void Changing_the_same_thing_twice_is_refused()
    {
        Refused(Before with { IntervalSeconds = 60 }, Before with { IntervalSeconds = 120 });
        Refused(Before with { Tables = [.. Before.Tables, new ArticleSelection("dbo", "Customers")] }, Before with { RetentionDays = 3 });
        Refused(Before with { Members = [One with { IntervalSeconds = 60 }, Two] }, Before with { Members = [One with { IntervalSeconds = 120 }, Two] });
        Refused(Before with { Members = [One with { IntervalSeconds = 60 }, Two] }, Before with { Members = [Two] }); // Removed meanwhile.
        Refused(Before with { Members = [Two] }, Before with { Members = [One with { IntervalSeconds = 120 }, Two] }); // Changed meanwhile.
        Refused(Before with { Members = [One] }, Before with { Members = [Two] }); // Nothing would be left.
        Refused(Before with { IntervalSeconds = 60 }, null); // Deleted meanwhile.
    }
}
