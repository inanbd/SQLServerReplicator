using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.SqlServer;

public enum StepState
{
    Pending,
    Running,
    Succeeded,
    /// <summary>Failed, but the step allowed the script to continue.</summary>
    Warning,
    Failed,
    Skipped,
}

public sealed record StepProgress(int Index, ScriptStep Step, StepState State, string? Message = null, TimeSpan? Duration = null);

public sealed record ScriptRunResult(
    bool Succeeded,
    bool Cancelled,
    IReadOnlyList<StepProgress> Steps,
    string? ErrorMessage,
    string Log);

/// <summary>Runs a <see cref="ReplicationScript"/> step by step and reports progress.</summary>
public sealed class ScriptRunner(ISqlConnectionFactory connections)
{
    public async Task<ScriptRunResult> RunAsync(
        ReplicationScript script,
        IReadOnlyDictionary<Guid, ServerRegistration> servers,
        IProgress<StepProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = script.Steps.Select((s, i) => new StepProgress(i, s, StepState.Pending)).ToList();
        var log = new StringBuilder();
        log.AppendLine($"{DateTime.Now:HH:mm:ss}  {script.Title}");
        string? error = null;
        var cancelled = false;

        for (var i = 0; i < script.Steps.Count; i++)
        {
            var step = script.Steps[i];
            if (cancellationToken.IsCancellationRequested && error is null && !cancelled)
            {
                cancelled = true;
                log.AppendLine($"{DateTime.Now:HH:mm:ss}  Stopped at your request before step {i + 1}.");
            }

            if ((cancelled || error is not null) && !step.AlwaysRun)
            {
                results[i] = results[i] with { State = StepState.Skipped };
                progress?.Report(results[i]);
                continue;
            }

            results[i] = results[i] with { State = StepState.Running };
            progress?.Report(results[i]);
            log.AppendLine($"{DateTime.Now:HH:mm:ss}  [{i + 1}/{script.Steps.Count}] {step.Description} ({step.Target.DisplayName}, {step.Database})");

            var stopwatch = Stopwatch.StartNew();
            try
            {
                if (!servers.TryGetValue(step.Target.ServerId, out var server))
                {
                    throw new InvalidOperationException($"Server '{step.Target.DisplayName}' isn't registered in the app anymore.");
                }

                // A started step always runs to the end: stopping a replication procedure halfway can leave
                // objects half-created. Cancellation takes effect between steps.
                var messages = await ExecuteStepAsync(server, step, CancellationToken.None);
                stopwatch.Stop();
                foreach (var message in messages)
                {
                    log.AppendLine($"           {message}");
                }

                results[i] = results[i] with
                {
                    State = StepState.Succeeded,
                    Duration = stopwatch.Elapsed,
                    Message = messages.Count > 0 ? string.Join(Environment.NewLine, messages) : null,
                };
            }
            catch (Exception ex)
            {
                var friendly = SqlErrorTranslator.ToFriendlyMessage(ex);
                if (step.ContinueOnError || step.AlwaysRun)
                {
                    results[i] = results[i] with { State = StepState.Warning, Duration = stopwatch.Elapsed, Message = friendly };
                    log.AppendLine($"           Warning: {ex.Message}");
                }
                else
                {
                    error = $"Step {i + 1} \"{step.Description}\" failed on {step.Target.DisplayName}:\n{friendly}";
                    results[i] = results[i] with { State = StepState.Failed, Duration = stopwatch.Elapsed, Message = friendly };
                    log.AppendLine($"           Failed: {ex.Message}");
                }
            }

            progress?.Report(results[i]);
        }

        var succeeded = error is null && !cancelled;
        log.AppendLine($"{DateTime.Now:HH:mm:ss}  {(succeeded ? "Completed successfully." : cancelled ? "Cancelled." : "Stopped because of an error.")}");
        return new ScriptRunResult(succeeded, cancelled, results, error, log.ToString());
    }

    /// <summary>Informational messages that only confuse users.</summary>
    private static bool IsNoise(string message) =>
        message.StartsWith("DBCC execution completed", StringComparison.OrdinalIgnoreCase);

    private async Task<List<string>> ExecuteStepAsync(ServerRegistration server, ScriptStep step, CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        await using var connection = connections.Create(server, step.Database);
        connection.InfoMessage += (_, e) =>
        {
            foreach (SqlError info in e.Errors)
            {
                if (!string.IsNullOrWhiteSpace(info.Message) && !IsNoise(info.Message))
                {
                    messages.Add(info.Message.Trim());
                }
            }
        };

        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(step.Sql, connection) { CommandTimeout = step.TimeoutSeconds };
        foreach (var secret in step.Secrets)
        {
            command.Parameters.Add(new SqlParameter(secret.ParameterName, SqlDbType.NVarChar, 4000) { Value = secret.Value });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
        return messages;
    }
}
