using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>Runs replication scripts against registered servers and records them in the activity history.</summary>
public sealed class ScriptExecutionService(ScriptRunner runner, ServerCatalog catalog, IActivityLog activityLog)
{
    public async Task<ScriptRunResult> RunAsync(ReplicationScript script, IProgress<StepProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var servers = catalog.AsDictionary();
        var result = await Task.Run(() => runner.RunAsync(script, servers, progress, cancellationToken), CancellationToken.None);

        try
        {
            await activityLog.AddAsync(new ActivityEntry
            {
                Title = script.Title,
                Outcome = result.Succeeded ? ActivityOutcome.Succeeded : result.Cancelled ? ActivityOutcome.Cancelled : ActivityOutcome.Failed,
                Servers = string.Join(", ", script.Servers.Select(s => s.DisplayName)),
                Details = result.Succeeded ? result.Log : $"{result.ErrorMessage}\n\n{result.Log}",
                Script = script.ToDisplayText(),
            });
        }
        catch (Exception)
        {
            // History is best-effort and must never hide the real result.
        }

        foreach (var server in script.Servers)
        {
            catalog.Invalidate(server.ServerId);
        }

        return result;
    }
}
