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
    WizardLauncher Launcher);

internal static class WizardHelpers
{
    /// <summary>Distribution setup with sensible defaults, used when a publisher has no distributor yet.</summary>
    public static ReplicationScript DefaultDistribution(ServerRegistration server, ServerInfo info) =>
        DistributionScriptBuilder.Build(new DistributionSetupRequest
        {
            Server = ScriptTarget.For(server),
            ReplicationName = info.ServerName,
            SnapshotFolder = DistributionScriptBuilder.SuggestSnapshotFolder(info.DefaultDataPath),
        });

    public static string Describe(ServerInfo info) =>
        $"{info.VersionName} · {info.Edition}";

    /// <summary>Prefixes checks with a server name when several servers are involved.</summary>
    public static IEnumerable<PrerequisiteCheck> For(this IEnumerable<PrerequisiteCheck> checks, string serverName) =>
        checks.Select(c => c with { Title = $"{serverName}: {c.Title}" });

    public static async Task<T> OffUiThread<T>(Func<Task<T>> work) => await Task.Run(work);
}
