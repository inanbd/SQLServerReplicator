using SqlServerReplicator.App.Services;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>
/// One line of the Sync page's list: a database that is kept up to date somewhere else, whichever engine does it.
/// Rows are updated in place at every refresh, so the list doesn't jump.
/// </summary>
public abstract class SyncListRow : ObservableObject
{
    /// <summary>The same for as long as the destination exists.</summary>
    public abstract object Key { get; }

    /// <summary>The source server the row is listed under.</summary>
    public SyncServerGroup Server { get; set; } = null!;

    /// <summary>The sync group or publication the row is listed under, within its server.</summary>
    public SyncGroupHeading Heading { get; set; } = null!;

    /// <summary>The search and the status filter let the row through.</summary>
    public bool IsShown { get; set; } = true;

    /// <summary>Identifies the source server: its place in the server list, or its name when it isn't in there.</summary>
    public abstract string ServerKey { get; }
    public abstract string SourceServer { get; }
    public abstract string SourceDatabase { get; }

    /// <summary>Identifies the sync group or publication.</summary>
    public abstract string GroupKey { get; }

    /// <summary>The sync group's or publication's name.</summary>
    public abstract string GroupTitle { get; }

    /// <summary>The same where the database's name is shown already; null when it would say nothing new.</summary>
    public abstract string? GroupNote { get; }

    /// <summary>The second line of a group with several destinations.</summary>
    public abstract string GroupDetail { get; }

    /// <summary>
    /// A group with one destination takes one row, named after the source database. With more, the group gets a line of
    /// its own above them, and each row is named after its destination.
    /// </summary>
    public abstract bool IsOnlyDestination { get; }

    /// <summary>The destination: "localhost · ShopCopy".</summary>
    public abstract string Name { get; }
    public string Title => IsOnlyDestination ? SourceDatabase : Name;
    public string? TitleNote => IsOnlyDestination ? GroupNote : null;

    /// <summary>What keeps the destination up to date: "Sync Engine" (this app's own) or "SQL Server" (its replication).</summary>
    public abstract string EngineText { get; }

    /// <summary>Which kind of it: "One-way", "Transactional"…</summary>
    public abstract string EngineNote { get; }

    /// <summary>The engine in full, for the tooltip and the details.</summary>
    public abstract string EngineDetail { get; }

    public abstract HealthLevel Health { get; }
    public abstract string StateText { get; }

    /// <summary>What the row's second line starts with when something needs saying, e.g. "Must be copied again"; null when all is well.</summary>
    public abstract string? ProblemText { get; }

    /// <summary>Where the data goes, and anything else worth knowing; null when there's nothing to add to the row's name.</summary>
    public abstract string? Place { get; }

    /// <summary>How often it syncs; null for SQL Server's own replication, whose schedule is in its agents' jobs.</summary>
    public abstract string? Schedule { get; }

    /// <summary>
    /// The second line after the problem. When there's no room for all of it, it's cut short and <see cref="ScheduleText"/>
    /// stays; but a problem matters more than the schedule, so then the schedule is cut off with the rest.
    /// </summary>
    public string? PlaceText => ProblemText is null ? Place : Join(string.Empty, Place, Schedule);
    public string? ScheduleText => ProblemText is not null ? null : Place is null || Schedule is null ? Schedule : $" · {Schedule}";

    /// <summary>The whole second line, for its tooltip.</summary>
    public string Detail => Join(ProblemText, Place, Schedule);
    public abstract DateTimeOffset? LastSuccess { get; }

    /// <summary>What the row adds to its server's summary.</summary>
    public abstract SyncListEntry Entry { get; }

    /// <summary>What a screen reader says for the row, before its state.</summary>
    public string SpokenName => $"{(IsOnlyDestination ? $"{Title} to {Name}" : Name)}, {EngineText}";

    public override string ToString() => $"{SpokenName}, {StateText}";

    public bool Matches(string search) =>
        search.Length == 0 ||
        new[] { Name, GroupTitle, SourceServer, SourceDatabase }.Any(text => text.Contains(search, StringComparison.OrdinalIgnoreCase));

    protected static string Join(params string?[] parts) => string.Join(" · ", parts.OfType<string>());
}

/// <summary>A subscription: a database that SQL Server's own replication keeps up to date. It's managed on the Subscriptions page.</summary>
public sealed class NativeSyncRow : SyncListRow
{
    private string _name = string.Empty;
    private string _serverKey = string.Empty;
    private string _sourceServer = string.Empty;
    private bool _isOnly = true;
    private int _count = 1;

    public static object KeyOf(SubscriptionStatus status) => status.Key;

    /// <summary>The same subscription as the Subscriptions page shows it.</summary>
    public SubscriptionRow Subscription { get; private set; } = null!;
    private SubscriptionStatus Status => Subscription.Status;

    public override object Key => KeyOf(Status);
    public override string ServerKey => _serverKey;
    public override string SourceServer => _sourceServer;
    public override string SourceDatabase => Status.PublisherDatabase;
    public override string GroupKey => Status.PublicationKey;
    public override string GroupTitle => Status.Publication;
    public override string? GroupNote => string.Equals(Status.Publication, SourceDatabase, StringComparison.OrdinalIgnoreCase) ? null : Status.Publication;
    public override string GroupDetail => $"{_count} destinations";
    public override bool IsOnlyDestination => _isOnly;
    public override string Name => _name;
    public override string EngineText => "SQL Server";
    public override string EngineNote => Status.Type.DisplayName();
    public override string EngineDetail => $"SQL Server replication ({Subscription.TypeText.ToLowerInvariant()})";
    public override HealthLevel Health => Status.Health;
    public override string StateText => Status.StateText;
    public override string? ProblemText => Health == HealthLevel.Healthy ? null : Problem;
    public override string? Place => IsOnlyDestination ? $"to {Name}" : ProblemText is null ? StateText : null;
    public override string? Schedule => null;
    public override DateTimeOffset? LastSuccess => Status.LastSync;
    public override SyncListEntry Entry => new(SourceDatabase, Health);

    /// <summary>A warning says more than the agent's state, which is "Running" then.</summary>
    private string Problem => Health == HealthLevel.Warning && Subscription.WarningText is { Length: > 0 } warning
        ? char.ToUpper(warning[0], System.Globalization.CultureInfo.CurrentCulture) + warning[1..]
        : StateText;

    /// <param name="count">The publication's subscriptions.</param>
    /// <param name="others">The Sync Engine's rows: a publisher that isn't in the app's server list may be the source of some, under the same name.</param>
    public void Update(SubscriptionStatus status, ServerCatalog catalog, int count, IEnumerable<SyncDestinationRow> others)
    {
        Subscription = new SubscriptionRow(status);
        var publisher = catalog.FindByName(status.Publisher);
        _serverKey = publisher?.Id.ToString() ??
                     others.FirstOrDefault(r => string.Equals(r.SourceServer, status.Publisher, StringComparison.OrdinalIgnoreCase))?.ServerKey ??
                     $"name:{status.Publisher.ToUpperInvariant()}";
        _sourceServer = publisher?.EffectiveName ?? status.Publisher;
        _name = $"{catalog.FindByName(status.Subscriber)?.EffectiveName ?? status.Subscriber} · {status.SubscriberDatabase}";
        _isOnly = count == 1;
        _count = count;

        // Every displayed value derives from the fields above.
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>What the Sync page's list shows above the destinations of one sync group or publication.</summary>
public sealed partial class SyncGroupHeading(SyncListRow first) : ObservableObject
{
    /// <summary>One of the group's destinations: each of them knows the group.</summary>
    [ObservableProperty]
    private SyncListRow _first = first;

    public override string ToString() => First.GroupTitle;
}
