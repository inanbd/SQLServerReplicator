namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// Finds the procedures, functions, views, types, sequences and synonyms that belong with a set of
/// tables, so the wizard can tick them for the user: what uses the tables (directly or through other
/// objects), and what those objects and the tables themselves need to work.
/// </summary>
public static class SyncObjectRelations
{
    /// <summary>The related objects, each with a short reason such as "Uses dbo.Orders".</summary>
    public static IReadOnlyDictionary<SyncObjectName, string> Find(SyncObjectCatalog catalog, IReadOnlyCollection<(string Schema, string Table)> tables)
    {
        var names = Names(catalog);
        var tableKeys = tables.Select(t => Key(t.Schema, t.Table)).ToHashSet();
        var triggersOnTables = catalog.Modules
            .Where(m => m.Kind == SyncObjectKind.Trigger && m.ParentSchema is not null && m.ParentName is not null && tableKeys.Contains(Key(m.ParentSchema, m.ParentName)))
            .ToDictionary(m => Key(m.Schema, m.Name), m => $"{m.ParentSchema}.{m.ParentName}");
        var result = new Dictionary<SyncObjectName, string>();

        // What uses the tables, directly or through other objects that do.
        var users = new HashSet<string>(tableKeys);
        bool added;
        do
        {
            added = false;
            foreach (var dependency in catalog.Dependencies)
            {
                var key = Key(dependency.Schema, dependency.Name);
                if (names.TryGetValue(key, out var name) && !users.Contains(key) && users.Contains(Key(dependency.ReferencedSchema, dependency.ReferencedName)))
                {
                    users.Add(key);
                    result.TryAdd(name, $"Uses {dependency.ReferencedSchema}.{dependency.ReferencedName}");
                    added = true;
                }
            }
        }
        while (added);

        foreach (var synonym in catalog.Synonyms)
        {
            if (LastTwoParts(synonym.BaseObject) is { } target && tableKeys.Contains(Key(target.Schema, target.Name)))
            {
                result.TryAdd(synonym.ObjectName, $"Stands for {target.Schema}.{target.Name}");
            }
        }

        // What the tables (defaults, check constraints, computed columns, column types), their
        // triggers and the objects above need.
        var queue = new Queue<string>(tableKeys.Concat(triggersOnTables.Keys).Concat(result.Keys.Select(n => Key(n.Schema, n.Name))));
        var seen = new HashSet<string>(queue);
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            foreach (var dependency in catalog.Dependencies.Where(d => Key(d.Schema, d.Name) == key))
            {
                var usedKey = Key(dependency.ReferencedSchema, dependency.ReferencedName);
                if (!names.TryGetValue(usedKey, out var used) || !seen.Add(usedKey))
                {
                    continue;
                }

                var by = tableKeys.Contains(key) ? $"{dependency.Schema}.{dependency.Name}"
                    : triggersOnTables.TryGetValue(key, out var table) ? $"a trigger on {table}"
                    : $"{dependency.Schema}.{dependency.Name}";
                result.TryAdd(used, $"Used by {by}");
                queue.Enqueue(usedKey);
            }
        }

        return result;
    }

    /// <summary>The objects a group can take by name, by key.</summary>
    private static Dictionary<string, SyncObjectName> Names(SyncObjectCatalog catalog)
    {
        var names = new Dictionary<string, SyncObjectName>();
        foreach (var name in catalog.Modules.Where(m => m.Kind != SyncObjectKind.Trigger).Select(m => m.ObjectName)
                     .Concat(catalog.Types.Select(t => t.ObjectName))
                     .Concat(catalog.Sequences.Select(s => s.ObjectName))
                     .Concat(catalog.Synonyms.Select(s => s.ObjectName)))
        {
            names.TryAdd(Key(name.Schema, name.Name), name);
        }

        return names;
    }

    private static string Key(string schema, string name) => $"{schema}\u0001{name}".ToUpperInvariant();

    /// <summary>The schema and name at the end of a synonym's target, e.g. dbo and Orders in [Sales].[dbo].[Orders].</summary>
    private static (string Schema, string Name)? LastTwoParts(string baseObject)
    {
        var parts = new List<string>();
        var i = 0;
        while (i < baseObject.Length)
        {
            if (baseObject[i] == '[')
            {
                var end = i + 1;
                var sb = new System.Text.StringBuilder();
                while (end < baseObject.Length)
                {
                    if (baseObject[end] == ']')
                    {
                        if (end + 1 < baseObject.Length && baseObject[end + 1] == ']')
                        {
                            sb.Append(']');
                            end += 2;
                            continue;
                        }

                        break;
                    }

                    sb.Append(baseObject[end++]);
                }

                parts.Add(sb.ToString());
                i = end + 1;
            }
            else if (baseObject[i] == '.')
            {
                i++;
            }
            else
            {
                var end = baseObject.IndexOf('.', i);
                end = end < 0 ? baseObject.Length : end;
                parts.Add(baseObject[i..end]);
                i = end;
            }
        }

        return parts.Count >= 2 ? (parts[^2], parts[^1]) : null;
    }
}
