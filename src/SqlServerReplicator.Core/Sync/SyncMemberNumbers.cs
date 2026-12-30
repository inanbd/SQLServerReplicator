namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// Gives the destinations of two-way groups their numbers (<see cref="SyncMember.Index"/>). A number picks the
/// range of identity values a database gives out, so it has to be unique among all databases that end up with
/// each other's rows. That can be more than one group: two groups with the same source table, or a group whose
/// source is another group's destination.
/// </summary>
public static class SyncMemberNumbers
{
    /// <summary>A table in one of the databases it's synced between.</summary>
    private readonly record struct Place(Guid ServerId, string Database, string Table);

    /// <summary>The next free number for a new destination of <paramref name="group"/>.</summary>
    /// <param name="destinations">The databases about to become destinations of the group.</param>
    /// <param name="others">The other sync groups there are, whichever agent runs them.</param>
    /// <param name="moving">The destination that moves to another database: it keeps its number if it can.</param>
    public static int Next(
        SyncGroup group, IEnumerable<(Guid ServerId, string Database)> destinations, IEnumerable<SyncGroup> others, SyncMember? moving = null)
    {
        var staying = group.Members.Where(m => m.Id != moving?.Id).ToList();
        var taken = staying.Select(m => m.Index).ToHashSet();
        if (group.IsTwoWay)
        {
            // Everywhere this group's rows end up, group by group.
            var reached = PlacesByTable(group, [.. Databases(staying), .. destinations]).SelectMany(p => p).ToHashSet();
            var waiting = others.Where(o => o.IsTwoWay && o.Id != group.Id).Select(o => (Group: o, Tables: PlacesByTable(o, Databases(o.Members)).ToList())).ToList();
            while (waiting.FindIndex(o => o.Tables.Any(t => t.Any(reached.Contains))) is var i and >= 0)
            {
                taken.UnionWith(waiting[i].Group.Members.Select(m => m.Index));
                reached.UnionWith(waiting[i].Tables.Where(t => t.Any(reached.Contains)).SelectMany(t => t).ToList());
                waiting.RemoveAt(i);
            }
        }

        return moving is not null && !taken.Contains(moving.Index) ? moving.Index : taken.DefaultIfEmpty().Max() + 1;
    }

    private static IEnumerable<(Guid ServerId, string Database)> Databases(IEnumerable<SyncMember> members) => members.Select(m => (m.ServerId, m.Database));

    /// <summary>For each table of a group: where it is at the source and at the destinations.</summary>
    private static IEnumerable<IReadOnlyList<Place>> PlacesByTable(SyncGroup group, IEnumerable<(Guid ServerId, string Database)> destinations) =>
        group.Tables.Select(t => (IReadOnlyList<Place>)
        [
            At(group.SourceServerId, group.SourceDatabase, t.Schema, t.Table),
            .. destinations.Select(d => At(d.ServerId, d.Database, t.EffectiveDestinationSchema, t.EffectiveDestinationTable)),
        ]);

    private static Place At(Guid server, string database, string schema, string table) =>
        new(server, database.Trim().ToUpperInvariant(), $"{schema}.{table}".ToUpperInvariant());
}
