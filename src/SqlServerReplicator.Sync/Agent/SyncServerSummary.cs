using System.Globalization;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>Which destinations the Sync page lists.</summary>
public enum SyncListFilter
{
    All,

    /// <summary>Those with a warning or an error.</summary>
    NeedsAttention,
    Paused,
}

/// <summary>One destination in the list, whichever engine keeps it up to date.</summary>
/// <param name="FirstCopy">It hasn't got its first copy yet: it's waiting for it, or getting it now.</param>
public readonly record struct SyncListEntry(string SourceDatabase, HealthLevel Health, bool FirstCopy = false)
{
    public static SyncListEntry Of(SyncGroup group, AgentMemberStatus member) =>
        new(group.SourceDatabase, AgentStatusText.Health(group, member), member.State == SyncMemberState.Initializing);
}

/// <summary>How the Sync page picks and orders what it lists.</summary>
public static class SyncList
{
    /// <summary>Alphabetical, with numbers by their value: "SQL-2" comes before "SQL-10".</summary>
    public static IComparer<string> Names { get; } =
        StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    public static bool Shows(this SyncListFilter filter, HealthLevel health) => filter switch
    {
        SyncListFilter.NeedsAttention => health is HealthLevel.Error or HealthLevel.Warning,
        SyncListFilter.Paused => health == HealthLevel.Paused,
        _ => true,
    };
}

/// <summary>How the databases that sync from one source server are doing together: what its heading on the Sync page says.</summary>
public sealed record SyncServerSummary
{
    /// <summary>Source databases with at least one destination.</summary>
    public int Databases { get; init; }
    public int Destinations { get; init; }
    public int Errors { get; init; }
    public int Warnings { get; init; }

    /// <summary>Waiting for their first copy.</summary>
    public int NotStarted { get; init; }
    public int Paused { get; init; }

    /// <summary>Destinations that haven't got their first copy yet and aren't paused: waiting for it, or getting it now.</summary>
    public int FirstCopies { get; init; }

    public static SyncServerSummary Of(IEnumerable<SyncListEntry> destinations)
    {
        var all = destinations.ToList();
        return new SyncServerSummary
        {
            Databases = all.Select(d => d.SourceDatabase).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Destinations = all.Count,
            Errors = all.Count(d => d.Health == HealthLevel.Error),
            Warnings = all.Count(d => d.Health == HealthLevel.Warning),
            NotStarted = all.Count(d => d.Health == HealthLevel.Unknown),
            Paused = all.Count(d => d.Health == HealthLevel.Paused),
            FirstCopies = all.Count(d => d.FirstCopy && d.Health != HealthLevel.Paused),
        };
    }

    /// <summary>
    /// Whether the server's databases are shown without asking: something went wrong, or a first copy is under way and
    /// can be followed. Servers where everything runs as it should start collapsed.
    /// </summary>
    public bool StartsOpen => Errors > 0 || Warnings > 0 || FirstCopies > 0;

    /// <summary>Servers with errors come first, then those with warnings, then the rest.</summary>
    public int Rank => Errors > 0 ? 0 : Warnings > 0 ? 1 : 2;

    /// <summary>"7 databases", or "1 database, 3 destinations" when some have more than one destination.</summary>
    public string CountText
    {
        get
        {
            var databases = Databases == 1 ? "1 database" : $"{Databases} databases";
            return Destinations > Databases ? $"{databases}, {Destinations} destinations" : databases;
        }
    }

    /// <summary>The most serious thing to know about the server.</summary>
    public HealthBadge Badge =>
        Errors > 0 ? new(HealthLevel.Error, ErrorsText)
        : Warnings > 0 ? new(HealthLevel.Warning, WarningsText)
        : NotStarted > 0 ? new(HealthLevel.Unknown, $"{NotStarted} not started")
        : Paused > 0 ? new(HealthLevel.Paused, Paused == Destinations ? HealthLevel.Paused.Describe() : $"{Paused} paused")
        : new(HealthLevel.Healthy, HealthLevel.Healthy.Describe());

    /// <summary>All of it, e.g. "1 error, 2 paused, 4 healthy".</summary>
    public string Detail
    {
        get
        {
            var healthy = Destinations - Errors - Warnings - NotStarted - Paused;
            string?[] parts =
            [
                Errors > 0 ? ErrorsText : null,
                Warnings > 0 ? WarningsText : null,
                NotStarted > 0 ? $"{NotStarted} not started" : null,
                Paused > 0 ? $"{Paused} paused" : null,
                healthy > 0 ? $"{healthy} healthy" : null,
            ];
            return string.Join(", ", parts.OfType<string>());
        }
    }

    private string ErrorsText => Errors == 1 ? "1 error" : $"{Errors} errors";
    private string WarningsText => Warnings == 1 ? "1 warning" : $"{Warnings} warnings";
}
