using System.Data;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.SqlServer;

public enum SnapshotFolderState
{
    /// <summary>SQL Server Agent's account made a folder and a file there.</summary>
    Writable,

    /// <summary>It couldn't: snapshots will fail.</summary>
    NotWritable,

    /// <summary>The check couldn't run (not Windows, SQL Server Agent stopped, an odd folder name, no answer).</summary>
    NotChecked,
}

/// <param name="Account">The account SQL Server Agent runs as, when SQL Server says.</param>
/// <param name="Message">What happened, in plain words; for <see cref="SnapshotFolderState.NotWritable"/>, with Windows' reason.</param>
public sealed record SnapshotFolderCheck(SnapshotFolderState State, string? Account, string Message);

/// <summary>Checks that the Snapshot Agent will be able to write snapshots, as described in <see cref="SnapshotFolderAccess"/>.</summary>
public sealed class SnapshotFolderChecker(ISqlConnectionFactory connections)
{
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// sys.dm_os_host_info came with SQL Server 2017; SQL Server 2016 only runs on Windows. SQL Server looks up every
    /// name in a statement before it runs any of it, so a CASE around the view isn't enough: it needs its own batch.
    /// </summary>
    internal const string ReadServerSql =
        """
        DECLARE @platform nvarchar(256) = N'Windows';
        IF OBJECT_ID(N'sys.dm_os_host_info') IS NOT NULL
            EXEC sys.sp_executesql N'SELECT TOP (1) @platform = host_platform FROM sys.dm_os_host_info;', N'@platform nvarchar(256) OUTPUT', @platform OUTPUT;
        SELECT @platform,
               (SELECT TOP (1) service_account FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server Agent%'),
               (SELECT TOP (1) status_desc FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server Agent%');
        """;

    public async Task<SnapshotFolderCheck> CheckAsync(ServerRegistration distributor, string folder, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(distributor, "msdb");
        await connection.OpenAsync(cancellationToken);

        var (platform, account, agentStatus) = await ReadAsync(connection, ReadServerSql, cancellationToken);

        if (!string.Equals(platform, "Windows", StringComparison.OrdinalIgnoreCase))
        {
            return new(SnapshotFolderState.NotChecked, account, "Only checked for SQL Server on Windows.");
        }

        if (!string.Equals(agentStatus, "Running", StringComparison.OrdinalIgnoreCase))
        {
            return new(SnapshotFolderState.NotChecked, account, "SQL Server Agent isn't running, so the snapshot folder couldn't be checked. Snapshots need it running anyway.");
        }

        if (SnapshotFolderAccess.Unsupported(folder) is { } unsupported)
        {
            return new(SnapshotFolderState.NotChecked, account, unsupported);
        }

        var id = Guid.NewGuid();
        var job = SnapshotFolderAccess.JobPrefix + id.ToString("N");
        await ExecuteAsync(connection,
            """
            EXEC msdb.dbo.sp_add_job @job_name = @job, @description = N'Checks that SQL Server Agent can write to the snapshot folder. SQL Server Replicator deletes it when it has run.';
            EXEC msdb.dbo.sp_add_jobstep @job_name = @job, @step_name = N'Write to the snapshot folder', @subsystem = N'CmdExec', @command = @command;
            EXEC msdb.dbo.sp_add_jobserver @job_name = @job;
            EXEC msdb.dbo.sp_start_job @job_name = @job;
            """, cancellationToken, ("@job", job), ("@command", SnapshotFolderAccess.CheckCommand(folder, id)));

        try
        {
            var deadline = DateTime.UtcNow + JobTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                var (status, message, _) = await ReadAsync(connection,
                    """
                    SELECT TOP (1) CONVERT(nvarchar(10), h.run_status), h.message, NULL
                    FROM msdb.dbo.sysjobhistory AS h JOIN msdb.dbo.sysjobs AS j ON j.job_id = h.job_id
                    WHERE j.name = @job AND h.step_id = 1
                    ORDER BY h.instance_id DESC;
                    """, cancellationToken, ("@job", job));

                if (status == "1")
                {
                    return new(SnapshotFolderState.Writable, account, $"SQL Server Agent can write to {folder}.");
                }

                if (status is not null)
                {
                    return new(SnapshotFolderState.NotWritable, account,
                        $"SQL Server Agent{(account is null ? string.Empty : $" ({account})")} can't write to the snapshot folder {folder}, so snapshots would fail. " +
                        $"Windows said: {Reason(message)}");
                }
            }

            return new(SnapshotFolderState.NotChecked, account, "The check didn't finish within a minute.");
        }
        finally
        {
            try
            {
                await ExecuteAsync(connection,
                    """
                    IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity AS a JOIN msdb.dbo.sysjobs AS j ON j.job_id = a.job_id
                               WHERE j.name = @job AND a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
                                 AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL)
                        EXEC msdb.dbo.sp_stop_job @job_name = @job;
                    EXEC msdb.dbo.sp_delete_job @job_name = @job;
                    """, CancellationToken.None, ("@job", job));
            }
            catch (SqlException)
            {
                // A job that can't be deleted is harmless: it's named for what it is and doesn't run again.
            }
        }
    }

    /// <summary>The useful part of SQL Server Agent's step message ("Access is denied."), without its bookkeeping.</summary>
    internal static string Reason(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "no reason given.";
        }

        var text = message.Trim();
        var executedAs = text.IndexOf("Executed as user:", StringComparison.OrdinalIgnoreCase);
        if (executedAs >= 0 && text.IndexOf('.', executedAs) is var end and > 0)
        {
            text = text[(end + 1)..].Trim();
        }

        var exitCode = text.IndexOf("Process Exit Code", StringComparison.OrdinalIgnoreCase);
        if (exitCode > 0)
        {
            text = text[..exitCode].Trim();
        }

        return text.Length == 0 ? "no reason given." : text;
    }

    private static async Task<(string?, string?, string?)> ReadAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, null, null);
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
        return (Text(0), Text(1), Text(2));
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlCommand Command(SqlConnection connection, string sql, (string Name, string Value)[] parameters)
    {
        var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.Add(new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = value });
        }

        return command;
    }
}
