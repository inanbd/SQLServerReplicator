using System.Text.Json;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>
/// Two people can change the same group at once: one has a wizard open while the other adds a destination. A group is
/// saved as a whole, so without this the later save would silently undo the earlier one.
/// </summary>
public static class SyncGroupMerge
{
    public const string Conflict = "Someone else changed this group in the meantime. Close this window, refresh and make the change again.";

    /// <summary>
    /// The group with the changes of both: what <paramref name="edited"/> changed since <paramref name="editedFrom"/>, made
    /// to the group as it is now. The group's settings, whether it's paused and each destination count as one thing each;
    /// when both changed the same one, or the group is gone, the edit is refused.
    /// </summary>
    public static SyncGroup Merge(SyncGroup editedFrom, SyncGroup edited, SyncGroup? current)
    {
        if (current is null)
        {
            throw new AgentRequestException("Someone else deleted this group in the meantime. Close this window and refresh.");
        }

        var settings = Pick(Settings(editedFrom), Settings(edited), Settings(current))!;
        var paused = edited.IsPaused != editedFrom.IsPaused ? edited.IsPaused : current.IsPaused;

        // The destinations as they are now, changed or left out as the edit says, then the ones it adds.
        var members = current.Members
            .Select(m => Pick(Find(editedFrom, m.Id), Mine(m), WithoutState(m)))
            .OfType<SyncMember>()
            .ToList();
        foreach (var added in edited.Members.Where(m => members.All(known => known.Id != m.Id)))
        {
            if (Find(editedFrom, added.Id) is { } before)
            {
                // It was there and is gone: someone else removed it. That stands, unless this edit is about it.
                if (!Same(before, WithoutState(added)))
                {
                    throw new AgentRequestException(Conflict);
                }

                continue;
            }

            // Both may have given their new destination the same number. It stands for its own range of identity values,
            // which it only starts to use with its first copy, so it can still change here.
            members.Add(members.Any(m => m.Index == added.Index) ? added with { Index = members.Max(m => m.Index) + 1 } : added);
        }

        if (members.Count == 0)
        {
            throw new AgentRequestException(Conflict);
        }

        return settings with { IsPaused = paused, Members = members };

        // One this edit adds that is there already comes from a save whose answer got lost; its number may have changed then.
        SyncMember? Mine(SyncMember now) =>
            Find(edited, now.Id) is { } mine && editedFrom.FindMember(now.Id) is null ? mine with { Index = now.Index } : Find(edited, now.Id);
    }

    /// <summary>The side that changed it; what both changed the same way is fine too.</summary>
    private static T? Pick<T>(T? before, T? mine, T? theirs)
        where T : class =>
        Same(mine, before) || Same(mine, theirs) ? theirs
        : Same(theirs, before) ? mine
        : throw new AgentRequestException(Conflict);

    /// <summary>Records with lists don't compare by value, so compare what would be stored.</summary>
    private static bool Same<T>(T? a, T? b) => JsonSerializer.Serialize(a, AgentProtocol.Json) == JsonSerializer.Serialize(b, AgentProtocol.Json);

    private static SyncGroup Settings(SyncGroup group) => group with { IsPaused = false, Members = [] };

    /// <summary>Where a destination stands is the agent's to know, and no change to the group.</summary>
    private static SyncMember WithoutState(SyncMember member) => member with { State = SyncMemberState.Initializing };

    private static SyncMember? Find(SyncGroup group, Guid memberId) => group.FindMember(memberId) is { } member ? WithoutState(member) : null;
}
