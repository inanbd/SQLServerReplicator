using System.Security.Cryptography;
using System.Text;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>Validation rules for row and column filters.</summary>
public static class FilterRules
{
    public const int MaxRowFilterLength = 1000;

    /// <summary>
    /// Returns a friendly error, or <c>null</c> when the row filter is acceptable. A filter is one
    /// boolean expression: SQL Server stores it inside a view and a procedure, so statement
    /// separators and comments are refused.
    /// </summary>
    public static string? ValidateRowFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return null;
        }

        var text = filter.Trim();
        if (text.Length > MaxRowFilterLength)
        {
            return $"Row filters can be at most {MaxRowFilterLength} characters.";
        }

        if (text.StartsWith("WHERE ", StringComparison.OrdinalIgnoreCase))
        {
            return "Leave out the word WHERE; enter only the condition, e.g. [Region] = N'EU'.";
        }

        return CheckStructure(text);
    }

    /// <summary>
    /// Walks the filter outside string literals and quoted names: no statement separators or
    /// comments, balanced parentheses and closed quotes. This keeps the filter one expression, so it
    /// can't end the surrounding <c>WHERE (…)</c> early and add a statement of its own.
    /// </summary>
    private static string? CheckStructure(string text)
    {
        const string singleCondition = "A row filter is a single condition; it can't contain ';' or comments.";
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\'' or '[' or '"':
                    var close = c == '[' ? ']' : c;
                    var end = i + 1;
                    while (end < text.Length && !(text[end] == close && (end + 1 >= text.Length || text[end + 1] != close)))
                    {
                        end += text[end] == close ? 2 : 1;
                    }

                    if (end >= text.Length)
                    {
                        return c == '\'' ? "A text value in the row filter isn't closed with '." : $"A name in the row filter isn't closed with {close}.";
                    }

                    i = end;
                    break;
                case ';':
                    return singleCondition;
                case '-' when i + 1 < text.Length && text[i + 1] == '-':
                    return singleCondition;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    return singleCondition;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth < 0)
                    {
                        return "The parentheses in the row filter don't match.";
                    }

                    break;
            }
        }

        return depth == 0 ? null : "The parentheses in the row filter don't match.";
    }

    /// <summary>Returns a friendly error, or <c>null</c> when the column selection is acceptable.</summary>
    public static string? ValidateColumns(IReadOnlyList<ColumnInfo> tableColumns, IReadOnlyList<string>? selected,
        ReplicationType type = ReplicationType.Transactional)
    {
        if (selected is null)
        {
            return null;
        }

        if (selected.Count == 0)
        {
            return "Choose at least one column.";
        }

        var chosen = selected.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingKey = tableColumns.Where(c => c.IsPrimaryKey && !chosen.Contains(c.Name)).Select(c => c.Name).ToList();
        if (missingKey.Count > 0)
        {
            return $"Primary key columns must be replicated: {string.Join(", ", missingKey)}.";
        }

        var missingRequired = tableColumns.Where(c => type == ReplicationType.Merge && c.IsRequiredFor(type) && !chosen.Contains(c.Name)).Select(c => c.Name).ToList();
        if (missingRequired.Count > 0)
        {
            return $"Merge replication needs every NOT NULL column that has no default, so rows added at subscribers can be inserted here: {string.Join(", ", missingRequired)}.";
        }

        var unknown = selected.Where(c => !tableColumns.Any(t => string.Equals(t.Name, c, StringComparison.OrdinalIgnoreCase))).ToList();
        return unknown.Count > 0 ? $"These columns don't exist in the table: {string.Join(", ", unknown)}." : null;
    }
}

/// <summary>T-SQL for adding and removing the articles (tables) of snapshot and transactional publications.</summary>
public static class ArticleScriptBuilder
{
    internal const string TransactionalSchemaOption = "0x000000000803509F";
    internal const string SnapshotSchemaOption = "0x000000000803509D";

    /// <summary>
    /// One step that adds a table to a publication, including its column and row filters.
    /// Pass <paramref name="publicationIsLive"/> when the publication already exists: SQL Server then
    /// requires permission to invalidate the current snapshot.
    /// </summary>
    public static ScriptStep AddArticle(
        ScriptTarget publisher,
        string database,
        string publication,
        ReplicationType type,
        ArticleSelection article,
        string articleName,
        ExistingTableAction existingTableAction,
        bool publicationIsLive)
    {
        var transactional = type is ReplicationType.Transactional or ReplicationType.PeerToPeer;
        var add = new ProcCall("sys.sp_addarticle")
            .Arg("publication", publication)
            .Arg("article", articleName)
            .Arg("source_owner", article.Schema)
            .Arg("source_object", article.Table)
            .Arg("type", "logbased")
            .Arg("description", null)
            .Arg("creation_script", null)
            .Arg("pre_creation_cmd", existingTableAction switch
            {
                ExistingTableAction.Truncate => "truncate",
                ExistingTableAction.Keep => "none",
                _ => "drop",
            })
            .Raw("schema_option", transactional ? TransactionalSchemaOption : SnapshotSchemaOption)
            .Arg("identityrangemanagementoption", "manual")
            .Arg("destination_table", article.EffectiveDestinationTable)
            .Arg("destination_owner", article.EffectiveDestinationSchema)
            .TrueFalse("vertical_partition", article.HasColumnFilter);

        if (transactional)
        {
            var suffix = article.EffectiveDestinationSchema + article.EffectiveDestinationTable;
            if (suffix.Length <= 100)
            {
                add.Arg("ins_cmd", $"CALL {TSql.QuoteName("sp_MSins_" + suffix)}")
                    .Arg("del_cmd", $"CALL {TSql.QuoteName("sp_MSdel_" + suffix)}")
                    .Arg("upd_cmd", $"SCALL {TSql.QuoteName("sp_MSupd_" + suffix)}");
            }

            add.Arg("status", 24);
        }

        var force = publicationIsLive ? 1 : 0;
        add.Arg("force_invalidate_snapshot", force);
        var calls = new List<ProcCall> { add };

        // With vertical_partition = true SQL Server keeps only the key columns; add the chosen ones.
        if (article.HasColumnFilter)
        {
            foreach (var column in article.Columns!)
            {
                calls.Add(new ProcCall("sys.sp_articlecolumn")
                    .Arg("publication", publication)
                    .Arg("article", articleName)
                    .Arg("column", column)
                    .Arg("operation", "add")
                    .Arg("force_invalidate_snapshot", force)
                    .Arg("force_reinit_subscription", 0));
            }
        }

        if (article.HasRowFilter)
        {
            calls.Add(new ProcCall("sys.sp_articlefilter")
                .Arg("publication", publication)
                .Arg("article", articleName)
                .Arg("filter_name", FilterObjectName("FLTR", publication, articleName))
                .Arg("filter_clause", article.RowFilter!.Trim())
                .Arg("force_invalidate_snapshot", force)
                .Arg("force_reinit_subscription", 0));
        }

        // The synchronization view is what the Snapshot Agent reads, so it must reflect both filters.
        if (article.IsFiltered)
        {
            calls.Add(new ProcCall("sys.sp_articleview")
                .Arg("publication", publication)
                .Arg("article", articleName)
                .Arg("view_name", FilterObjectName("SYNC", publication, articleName))
                .Arg("filter_clause", article.HasRowFilter ? article.RowFilter!.Trim() : null)
                .Arg("force_invalidate_snapshot", force)
                .Arg("force_reinit_subscription", 0));
        }

        var filters = article.DescribeFilters();
        var description = $"Add table {article.QualifiedName}" + (filters is null ? string.Empty : $" ({filters})");
        var parts = calls.ToList<object>();
        if (publicationIsLive)
        {
            parts.Insert(0, RefusePartialSubscribers(publication));
            parts.Add(SubscribeExistingSubscribers(publication));
        }

        return StepFactory.Build(publisher, database, description, parts);
    }

    /// <summary>
    /// With immediate_sync off a script can subscribe someone to only some of the tables. SQL Server's
    /// sp_refreshsubscriptions gives such a subscriber all the others too, replacing tables of the same
    /// name there, so stop before anything changes and let the person decide.
    /// </summary>
    private static string RefusePartialSubscribers(string publication)
    {
        var pub = TSql.Literal(publication);
        return
            "DECLARE @partial_subscriber nvarchar(300) =\n" +
            "    (SELECT TOP (1) s.srvname + N' / ' + s.dest_db\n" +
            "     FROM dbo.syspublications AS p\n" +
            "     JOIN dbo.sysextendedarticlesview AS a ON a.pubid = p.pubid\n" +
            "     JOIN dbo.syssubscriptions AS s ON s.artid = a.artid AND s.srvid >= 0\n" +
            $"     WHERE p.name = {pub} AND p.immediate_sync = 0\n" +
            "       AND EXISTS (SELECT 1 FROM dbo.sysextendedarticlesview AS oa\n" +
            "                   WHERE oa.pubid = p.pubid\n" +
            "                     AND NOT EXISTS (SELECT 1 FROM dbo.syssubscriptions AS o WHERE o.artid = oa.artid AND o.srvid = s.srvid AND o.dest_db = s.dest_db)));\n" +
            "IF @partial_subscriber IS NOT NULL\n" +
            "BEGIN\n" +
            "    RAISERROR(N'The subscriber %s receives only some of this publication''s tables, and changing the tables here would give it all of them. Nothing was changed for this table. If it should receive all of them, run EXEC sys.sp_refreshsubscriptions @publication = N''%s''; in the published database, then try again.', 16, 1, " +
            $"@partial_subscriber, {pub});\n" +
            "    RETURN;\n" +
            "END;";
    }

    /// <summary>
    /// Gives the publication's existing subscribers a table that was just added. SQL Server does that
    /// by itself only when the publication has immediate_sync on, as this app's own publications have;
    /// SSMS and most scripts leave it off, and then the table would never reach anyone. It belongs to
    /// the same step as the article: with a gap in between, a run that stops there would leave the
    /// table without subscribers and nothing on the monitoring pages would show it.
    /// </summary>
    private static string SubscribeExistingSubscribers(string publication) =>
        $"IF EXISTS (SELECT 1 FROM dbo.syspublications WHERE name = {TSql.Literal(publication)} AND immediate_sync = 0)\n" +
        $"    EXEC sys.sp_refreshsubscriptions @publication = {TSql.Literal(publication)};";

    /// <summary>
    /// One step that stops replicating a table: its subscriptions are removed first (SQL Server
    /// requires that), then the article. The copies at the subscribers are left as they are.
    /// </summary>
    /// <param name="keepSubscriptions">
    /// The table is added again right afterwards. SQL Server removes a subscription entirely once it
    /// has no tables left, so refuse (and change nothing) when some subscriber receives only this table.
    /// </param>
    public static ScriptStep DropArticle(ScriptTarget publisher, string database, string publication, string articleName, string description, bool keepSubscriptions = false)
    {
        var pub = TSql.Literal(publication);
        var art = TSql.Literal(articleName);
        var drop =
            "IF EXISTS (SELECT 1 FROM dbo.syssubscriptions AS s\n" +
            "           JOIN dbo.sysarticles AS a ON a.artid = s.artid\n" +
            "           JOIN dbo.syspublications AS p ON p.pubid = a.pubid\n" +
            $"           WHERE p.name = {pub} AND a.name = {art} AND s.srvid >= 0)\n" +
            $"    EXEC sys.sp_dropsubscription @publication = {pub}, @article = {art}, @subscriber = N'all';\n" +
            $"EXEC sys.sp_droparticle @publication = {pub}, @article = {art}, @force_invalidate_snapshot = 1;";
        if (!keepSubscriptions)
        {
            return StepFactory.Sql(publisher, database, description, drop);
        }

        var guarded =
            RefusePartialSubscribers(publication) + "\n" +
            "IF EXISTS (SELECT 1 FROM dbo.syssubscriptions AS s\n" +
            "           JOIN dbo.sysarticles AS a ON a.artid = s.artid\n" +
            "           JOIN dbo.syspublications AS p ON p.pubid = a.pubid\n" +
            $"           WHERE p.name = {pub} AND a.name = {art} AND s.srvid >= 0\n" +
            "             AND NOT EXISTS (SELECT 1 FROM dbo.syssubscriptions AS o JOIN dbo.sysarticles AS oa ON oa.artid = o.artid\n" +
            "                             WHERE oa.pubid = a.pubid AND oa.artid <> a.artid AND o.srvid = s.srvid AND o.dest_db = s.dest_db))\n" +
            "    RAISERROR(N'Some subscribers receive only the table %s from this publication, so it can''t be removed and added again without ending their subscription. Nothing was changed for this table.', 16, 1, " +
            $"{art});\n" +
            "ELSE\n" +
            "BEGIN\n" +
            string.Concat(drop.Split('\n').Select(line => "    " + line + "\n")) +
            "END;";
        return StepFactory.Sql(publisher, database, description, guarded);
    }

    /// <summary>
    /// One step that changes an article's filters where it is, then marks every subscription for
    /// reinitialization. Used when the table is the publication's only one: removing it, even
    /// briefly, would end the subscriptions.
    /// </summary>
    public static ScriptStep ChangeArticleInPlace(ScriptTarget publisher, string database, string publication, ArticleInfo current, ArticleSelection desired)
    {
        ProcCall Column(string? column, string operation) => new ProcCall("sys.sp_articlecolumn")
            .Arg("publication", publication)
            .Arg("article", current.Name)
            .Arg("column", column)
            .Arg("operation", operation)
            .Arg("force_invalidate_snapshot", 1)
            .Arg("force_reinit_subscription", 1);

        var parts = new List<object>();
        if (desired.Columns is null)
        {
            parts.Add(Column(null, "add"));
        }
        else
        {
            parts.AddRange(desired.Columns.Select(c => (object)Column(c, "add")));
            var keep = string.Join(", ", desired.Columns.Select(TSql.Literal));
            parts.Add(
                "DECLARE @column sysname;\n" +
                "DECLARE columns_to_drop CURSOR LOCAL FAST_FORWARD FOR\n" +
                "    SELECT c.name FROM dbo.sysarticlecolumns AS ac\n" +
                "    JOIN dbo.sysarticles AS a ON a.artid = ac.artid\n" +
                "    JOIN dbo.syspublications AS p ON p.pubid = a.pubid\n" +
                "    JOIN sys.columns AS c ON c.object_id = a.objid AND c.column_id = ac.colid\n" +
                $"    WHERE p.name = {TSql.Literal(publication)} AND a.name = {TSql.Literal(current.Name)} AND c.name NOT IN ({keep});\n" +
                "OPEN columns_to_drop;\n" +
                "FETCH NEXT FROM columns_to_drop INTO @column;\n" +
                "WHILE @@FETCH_STATUS = 0\n" +
                "BEGIN\n" +
                $"    EXEC sys.sp_articlecolumn @publication = {TSql.Literal(publication)}, @article = {TSql.Literal(current.Name)}, @column = @column,\n" +
                "        @operation = N'drop', @force_invalidate_snapshot = 1, @force_reinit_subscription = 1;\n" +
                "    FETCH NEXT FROM columns_to_drop INTO @column;\n" +
                "END;\n" +
                "CLOSE columns_to_drop;\n" +
                "DEALLOCATE columns_to_drop;");
        }

        if (desired.HasRowFilter || current.RowFilter is not null)
        {
            parts.Add(new ProcCall("sys.sp_articlefilter")
                .Arg("publication", publication)
                .Arg("article", current.Name)
                .Arg("filter_name", desired.HasRowFilter ? FilterObjectName("FLTR", publication, current.Name) : null)
                .Arg("filter_clause", desired.HasRowFilter ? desired.RowFilter!.Trim() : null)
                .Arg("force_invalidate_snapshot", 1)
                .Arg("force_reinit_subscription", 1));
        }

        parts.Add(new ProcCall("sys.sp_articleview")
            .Arg("publication", publication)
            .Arg("article", current.Name)
            .Arg("view_name", FilterObjectName("SYNC", publication, current.Name))
            .Arg("filter_clause", desired.HasRowFilter ? desired.RowFilter!.Trim() : null)
            .Arg("force_invalidate_snapshot", 1)
            .Arg("force_reinit_subscription", 1));

        var filters = desired.DescribeFilters() ?? "no filters";
        return StepFactory.Build(publisher, database, $"Change {current.QualifiedName} to {filters} and reinitialize its subscribers", parts);
    }

    /// <summary>
    /// Name for the filter procedure or synchronization view SQL Server creates for an article.
    /// Readable, limited to safe characters, and unique per publication and article thanks to a short hash.
    /// </summary>
    public static string FilterObjectName(string prefix, string publication, string articleName)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{publication}\u0001{articleName}")))[..8];
        return $"{prefix}_{Safe(publication, 40)}_{Safe(articleName, 50)}_{hash}";
    }

    /// <summary>Chooses a unique article name: the table name, or schema_table when that is taken.</summary>
    public static string ChooseArticleName(ArticleSelection article, ICollection<string> takenNames)
    {
        var name = NameRules.SuggestArticleName(article.Table);
        return takenNames.Contains(name) ? ChooseQualifiedArticleName(article, takenNames) : name;
    }

    /// <summary>Chooses a unique article name that says the schema too.</summary>
    public static string ChooseQualifiedArticleName(ArticleSelection article, ICollection<string> takenNames)
    {
        var qualified = NameRules.SuggestArticleName($"{article.Schema}_{article.Table}");
        var name = qualified;
        for (var i = 2; takenNames.Contains(name); i++)
        {
            var suffix = $"_{i}";
            name = (qualified.Length + suffix.Length > 128 ? qualified[..(128 - suffix.Length)] : qualified) + suffix;
        }

        return name;
    }

    private static string Safe(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (sb.Length == max)
            {
                break;
            }

            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        }

        return sb.ToString();
    }
}

/// <summary>What the user wants a live publication's tables to look like.</summary>
public sealed record PublicationChangeRequest
{
    public required ScriptTarget Publisher { get; init; }
    public required string Database { get; init; }
    public required string PublicationName { get; init; }
    public required ReplicationType Type { get; init; }

    /// <summary>The articles as they are now (from the publication database).</summary>
    public required IReadOnlyList<ArticleInfo> CurrentArticles { get; init; }

    /// <summary>Every table that should be replicated afterwards, with its filters.</summary>
    public required IReadOnlyList<ArticleSelection> DesiredArticles { get; init; }

    /// <summary>What to do when an added table already exists at a subscriber.</summary>
    public ExistingTableAction ExistingTableAction { get; init; } = ExistingTableAction.DropAndRecreate;

    /// <summary>Generate the snapshot for added and changed tables right away.</summary>
    public bool StartSnapshotNow { get; init; } = true;
}

/// <summary>The difference between a publication's current and desired tables.</summary>
public sealed record PublicationChangePlan(
    IReadOnlyList<ArticleSelection> Added,
    IReadOnlyList<ArticleInfo> Removed,
    IReadOnlyList<(ArticleInfo Current, ArticleSelection Desired)> Changed,
    bool ChangesInPlace)
{
    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Changed.Count == 0;
    public bool NeedsSnapshot => Added.Count > 0 || Changed.Count > 0;

    /// <summary>
    /// Every subscriber reloads all its tables. Happens only when the publication's single table
    /// gets new filters; otherwise just the added and changed tables are reloaded.
    /// </summary>
    public bool ReinitializesEverything => ChangesInPlace;
}

/// <summary>
/// Changes the tables of a live snapshot or transactional publication. Added tables and tables
/// whose filters change are delivered to subscribers with a snapshot of just those tables;
/// everything else keeps replicating untouched.
/// </summary>
public static class PublicationChangeScriptBuilder
{
    public static PublicationChangePlan Plan(PublicationChangeRequest request)
    {
        var added = new List<ArticleSelection>();
        var changed = new List<(ArticleInfo, ArticleSelection)>();
        foreach (var desired in request.DesiredArticles)
        {
            var current = request.CurrentArticles.FirstOrDefault(a => desired.IsSameTable(a.SourceSchema, a.SourceTable));
            if (current is null)
            {
                added.Add(desired);
            }
            else if (!current.ToSelection().HasSameFilters(desired))
            {
                changed.Add((current, desired));
            }
        }

        var removed = request.CurrentArticles
            .Where(a => !request.DesiredArticles.Any(d => d.IsSameTable(a.SourceSchema, a.SourceTable)))
            .ToList();

        // Removing and re-adding a table needs another table to keep the subscriptions alive.
        var inPlace = changed.Count > 0 && request.CurrentArticles.Count == 1 && added.Count == 0;
        return new PublicationChangePlan(added, removed, changed, inPlace);
    }

    public static ReplicationScript Build(PublicationChangeRequest request)
    {
        Validate(request);
        var plan = Plan(request);
        var p = request.Publisher;
        var db = request.Database;
        var pub = request.PublicationName;
        var script = new ReplicationScript($"Change the tables of publication '{pub}'");
        if (plan.IsEmpty)
        {
            return script;
        }

        // SQL Server refuses to change articles while a snapshot is being generated.
        script.Add(MaintenanceScriptBuilder.SnapshotAgentGuard(p, db, pub, stop: false));

        // Order matters: SQL Server ends a subscription once it has no tables left, so tables are
        // added first and removed last, keeping every subscriber subscribed to something throughout.
        var taken = request.CurrentArticles.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var article in plan.Added)
        {
            var name = ArticleScriptBuilder.ChooseArticleName(article, taken);
            taken.Add(name);
            script.Add(ArticleScriptBuilder.AddArticle(p, db, pub, request.Type, article, name, request.ExistingTableAction, publicationIsLive: true));
        }

        foreach (var (current, desired) in plan.Changed)
        {
            if (plan.ChangesInPlace)
            {
                // Reinitializing flushes the publication database's log, which the running Log Reader
                // Agent holds; pause it for the change and always start it again afterwards.
                script.Add(MaintenanceScriptBuilder.PauseLogReader(p, db));
                script.Add(ArticleScriptBuilder.ChangeArticleInPlace(p, db, pub, current, desired));
                script.Add(MaintenanceScriptBuilder.ResumeLogReader(p, db));
                continue;
            }

            script.Add(ArticleScriptBuilder.DropArticle(p, db, pub, current.Name, $"Remove {current.QualifiedName} to change its filters", keepSubscriptions: true));

            // The subscriber table is recreated, because its columns may change.
            script.Add(ArticleScriptBuilder.AddArticle(p, db, pub, request.Type,
                desired with { DestinationSchema = current.DestinationSchema, DestinationTable = current.DestinationTable },
                current.Name, ExistingTableAction.DropAndRecreate, publicationIsLive: true));
        }

        foreach (var article in plan.Removed)
        {
            script.Add(ArticleScriptBuilder.DropArticle(p, db, pub, article.Name, $"Stop replicating {article.QualifiedName}"));
        }

        if (plan.NeedsSnapshot && request.StartSnapshotNow)
        {
            script.Add(PublicationScriptBuilder.StartSnapshot(p, db, pub));
        }

        return script;
    }

    private static void Validate(PublicationChangeRequest request)
    {
        if (request.Type is not (ReplicationType.Transactional or ReplicationType.Snapshot))
        {
            throw new NotSupportedException($"Changing the tables of {request.Type.DisplayName().ToLowerInvariant()} publications isn't supported here.");
        }

        if (request.DesiredArticles.Count == 0)
        {
            throw new ArgumentException("A publication needs at least one table. To stop replicating everything, remove the publication instead.", nameof(request));
        }

        foreach (var article in request.DesiredArticles)
        {
            if (FilterRules.ValidateRowFilter(article.RowFilter) is { } error)
            {
                throw new ArgumentException($"{article.QualifiedName}: {error}", nameof(request));
            }
        }
    }
}
