namespace SqlServerReplicator.Core.Sync;

/// <summary>A foreign key between two synced tables: the child's rows point at the parent's.</summary>
public sealed record TableDependency(string ChildSchema, string ChildTable, string ParentSchema, string ParentTable);

/// <summary>
/// Orders tables so parents come before their children. Inserts and updates are applied in this
/// order and deletes in reverse, so foreign keys hold at every step.
/// </summary>
public static class SyncTableOrder
{
    public static IReadOnlyList<T> ParentsFirst<T>(IReadOnlyList<T> tables, Func<T, (string Schema, string Table)> name, IEnumerable<TableDependency> dependencies)
    {
        static string Key(string schema, string table) => $"{schema}.{table}".ToUpperInvariant();

        var byKey = tables.Select((t, i) => (Key: Key(name(t).Schema, name(t).Table), Index: i)).ToDictionary(x => x.Key, x => x.Index);
        var parents = tables.Select(_ => new HashSet<int>()).ToList();
        foreach (var dependency in dependencies)
        {
            if (byKey.TryGetValue(Key(dependency.ChildSchema, dependency.ChildTable), out var child) &&
                byKey.TryGetValue(Key(dependency.ParentSchema, dependency.ParentTable), out var parent) &&
                child != parent)
            {
                parents[child].Add(parent);
            }
        }

        // Repeatedly take, in the original order, every table whose parents are all placed. A cycle
        // (tables referencing each other) can't be ordered; its tables keep their original order.
        var placed = new bool[tables.Count];
        var result = new List<T>(tables.Count);
        while (result.Count < tables.Count)
        {
            var progress = false;
            for (var i = 0; i < tables.Count; i++)
            {
                if (!placed[i] && parents[i].All(p => placed[p]))
                {
                    placed[i] = true;
                    result.Add(tables[i]);
                    progress = true;
                }
            }

            if (!progress)
            {
                var next = Array.IndexOf(placed, false);
                placed[next] = true;
                result.Add(tables[next]);
            }
        }

        return result;
    }
}
