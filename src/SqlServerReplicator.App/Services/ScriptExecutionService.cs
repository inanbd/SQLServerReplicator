using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>Runs replication scripts against registered servers and records them in the activity history.</summary>
public sealed class ScriptExecutionService(ScriptRunner runner, ServerCatalog catalog, IActivityLog activityLog)
{
    private int _running;

    /// <summary>Whether changes are being made to a server right now, so the app must not end.</summary>
    public bool IsBusy => Volatile.Read(ref _running) > 0;

    /// <summary>Marks work that must not be cut off, until the result is disposed. Scripts run here are marked already.</summary>
    public IDisposable Begin()
    {
        Interlocked.Increment(ref _running);
        return new Work(this);
    }

    public async Task<ScriptRunResult> RunAsync(ReplicationScript script, IProgress<StepProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var work = Begin();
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

    private sealed class Work(ScriptExecutionService service) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (!_ended)
            {
                _ended = true;
                Interlocked.Decrement(ref service._running);
            }
        }
    }
}
