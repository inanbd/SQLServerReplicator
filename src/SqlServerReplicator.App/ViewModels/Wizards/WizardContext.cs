using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Services every wizard uses.</summary>
public sealed record WizardContext(
    ServerCatalog Catalog,
    ServerInspector Inspector,
    ScriptExecutionService Execution,
    DialogService Dialogs,
    WizardLauncher Launcher,
    SnapshotFolderService SnapshotFolders);

internal static class WizardHelpers
{
    /// <summary>Distribution setup with sensible defaults, used when a publisher has no distributor yet.</summary>
    public static ReplicationScript DefaultDistribution(ServerRegistration server, ServerInfo info) =>
        DistributionScriptBuilder.Build(new DistributionSetupRequest
        {
            Server = ScriptTarget.For(server),
            ReplicationName = info.ServerName,
            DistributionDatabase = ExistingDistributionDatabase(info) ?? DistributionSetupRequest.DefaultDatabase,
            SnapshotFolder = DistributionScriptBuilder.SuggestSnapshotFolder(info.DefaultDataPath),
        });

    /// <summary>The distribution database a server already has although its setup isn't finished, if any.</summary>
    public static string? ExistingDistributionDatabase(ServerInfo info) => info.Distributor.LocalDistributionDatabases.FirstOrDefault();

    /// <summary>
    /// The snapshot folder check for a publisher that is, or is about to become, its own distributor: its snapshots
    /// are written there. Null for a publisher with a distributor elsewhere (that one is checked from its own server).
    /// </summary>
    public static async Task<FinalAction?> SnapshotFolderCheckAsync(WizardContext context, ServerRegistration server, ServerInfo info)
    {
        var folder = info.NeedsDistribution ? DistributionScriptBuilder.SuggestSnapshotFolder(info.DefaultDataPath)
            : info.IsOwnDistributor ? (await OffUiThread(() => context.Inspector.GetDistributorDetailsAsync(server))).DefaultSnapshotFolder
            : null;
        return string.IsNullOrWhiteSpace(folder) ? null : context.SnapshotFolders.Action(server, info, folder);
    }

    public static string Describe(ServerInfo info) =>
        $"{info.VersionName} · {info.Edition}";

    /// <summary>Prefixes checks with a server name when several servers are involved.</summary>
    public static IEnumerable<PrerequisiteCheck> For(this IEnumerable<PrerequisiteCheck> checks, string serverName) =>
        checks.Select(c => c with { Title = $"{serverName}: {c.Title}" });

    public static async Task<T> OffUiThread<T>(Func<Task<T>> work) => await Task.Run(work);

    /// <summary>The server's remote distributor, or null when it is its own distributor (or has none).</summary>
    public static string? RemoteDistributorOf(ServerInfo? info) =>
        info is { UsesRemoteDistributor: true } ? info.Distributor.DistributorServer : null;

    /// <summary>"3: dbo.Customers, dbo.Orders, sales.Regions" (at most eight names).</summary>
    public static string DescribeTables(IReadOnlyCollection<ArticleSelection> articles) =>
        DescribeNames(articles.Select(a => a.QualifiedName).ToList());

    public static string DescribeNames(IReadOnlyList<string> names) => $"{names.Count}: {ListNames(names)}";

    public static string ListNames(IReadOnlyList<string> names) =>
        $"{string.Join(", ", names.Take(8))}{(names.Count > 8 ? $" and {names.Count - 8} more" : string.Empty)}";

    /// <summary>Asks SQL Server to compile every row filter (without running it) and reports the ones it rejects.</summary>
    public static async Task<IReadOnlyList<PrerequisiteCheck>> CheckFiltersAsync(
        WizardContext context, ServerRegistration server, string database, IEnumerable<ArticleSelection> articles)
    {
        var checks = new List<PrerequisiteCheck>();
        foreach (var article in articles.Where(a => a.HasRowFilter))
        {
            var error = await OffUiThread(() => context.Inspector.ValidateRowFilterAsync(server, database, article.Schema, article.Table, article.RowFilter!));
            if (error is not null)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"The row filter for {article.QualifiedName} isn't valid", $"{error} Go back to Tables and correct it."));
            }
        }

        return checks;
    }
}
