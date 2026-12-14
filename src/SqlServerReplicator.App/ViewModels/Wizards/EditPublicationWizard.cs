using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Changes the tables of an existing snapshot or transactional publication: add tables, stop
/// replicating tables, and change row and column filters, without recreating the publication.
/// </summary>
public sealed class EditPublicationWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly ServerRegistration _server;
    private readonly string _database;
    private readonly string _publication;
    private readonly ReplicationType _type;
    private readonly TablesStep _tables;
    private IReadOnlyList<ArticleInfo> _currentArticles = [];

    public EditPublicationWizard(WizardContext context, ServerRegistration server, string database, string publication, ReplicationType type)
        : base($"Change publication '{publication}'", $"{server.EffectiveName} · {database} · {type.DisplayName()} replication")
    {
        _context = context;
        _server = server;
        _database = database;
        _publication = publication;
        _type = type;
        _tables = new TablesStep(context, () => server, () => database, () => type, LoadCurrentAsync,
            "Tick tables to start replicating them, untick tables to stop. Use Filter to change which rows or columns are replicated.");
        var review = new ReviewStep("Apply changes", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => review.Script,
            "Publication updated",
            "The changes are in place. Added tables and new filters reach the subscribers once the new snapshot has been applied.");
        Initialize(_tables, review, execution);
    }

    private async Task<IReadOnlyList<ArticleSelection>> LoadCurrentAsync()
    {
        _currentArticles = await WizardHelpers.OffUiThread(() => _context.Inspector.GetArticlesAsync(_server, _database, _publication));
        return _currentArticles.Select(a => a.ToSelection()).ToList();
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var request = new PublicationChangeRequest
        {
            Publisher = ScriptTarget.For(_server),
            Database = _database,
            PublicationName = _publication,
            Type = _type,
            CurrentArticles = _currentArticles,
            DesiredArticles = _tables.SelectedArticles,
        };
        var plan = PublicationChangeScriptBuilder.Plan(request);
        var checks = new List<PrerequisiteCheck>();
        checks.AddRange(await WizardHelpers.CheckFiltersAsync(_context, _server, _database, plan.Added.Concat(plan.Changed.Select(c => c.Desired))));

        var summary = new List<SummaryItem>
        {
            new("Publication", $"{_publication} ({_server.EffectiveName} · {_database})"),
        };

        if (plan.IsEmpty)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "Nothing has changed yet",
                "Go back to Tables to add or remove tables, or to change a filter."));
            return new ReviewContent(summary, new ReplicationScript($"Change the tables of publication '{_publication}'"), checks);
        }

        if (plan.Added.Count > 0)
        {
            summary.Add(new("Tables to add", WizardHelpers.DescribeTables(plan.Added)));
        }

        if (plan.Changed.Count > 0)
        {
            summary.Add(new("New filters", string.Join("\n", plan.Changed.Select(c => $"{c.Desired.QualifiedName}: {c.Desired.DescribeFilters() ?? "no filters (all rows and columns)"}"))));
        }

        if (plan.Removed.Count > 0)
        {
            summary.Add(new("Tables to stop replicating", WizardHelpers.DescribeNames(plan.Removed.Select(a => a.QualifiedName).ToList())));
        }

        summary.Add(new("Subscribers",
            !plan.NeedsSnapshot ? "No data is copied again."
            : _type == ReplicationType.Snapshot ? "A new snapshot is started now; subscribers get the new tables and filters when it's applied."
            : plan.ReinitializesEverything ? "Every subscriber is reinitialized: the whole publication is copied to them again."
            : "Only the added and changed tables are copied to subscribers again; the other tables keep replicating as they are."));

        if (plan.ReinitializesEverything)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "All subscribers will be reinitialized",
                $"{plan.Changed[0].Current.QualifiedName} is the publication's only table, so its filters are changed in place. " +
                "The Log Reader Agent is paused for a moment and every subscriber receives a new snapshot."));
        }

        if (plan.Changed.Count > 0 && !plan.ReinitializesEverything)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Tables with new filters are recreated at the subscribers",
                "Their rows are copied again from a snapshot. Indexes or permissions you added to those tables at a subscriber are lost."));
        }

        if (plan.Removed.Any(a => a.SubscriptionCount > 0))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Tables you stop replicating stay at the subscribers",
                "Their data is kept but no longer updated. Drop those tables at the subscribers yourself if they're no longer needed."));
        }

        return new ReviewContent(summary, PublicationChangeScriptBuilder.Build(request), checks);
    }
}
