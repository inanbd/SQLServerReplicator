using System.Collections.Concurrent;
using System.Data;
using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Sync;

/// <summary>
/// Keeps a destination's procedures, functions, views, triggers, types, sequences, synonyms, indexes
/// and constraints in step with the source. Every run compares a cheap summary of both databases'
/// objects with the last check and only reads and compares everything when something changed (or
/// now and then, and sooner after a failure). Problems with objects never fail a run: they're
/// reported on the destination's status.
/// </summary>
public sealed class SyncObjectPass(TimeProvider? time = null)
{
    private const int CommandTimeoutSeconds = 3600;

    /// <summary>How long a check whose objects couldn't all be copied waits before it tries again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>The longest a destination goes without a full check (sequence positions catch up then).</summary>
    public static readonly TimeSpan FullCheckInterval = TimeSpan.FromHours(6);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(Guid Group, Guid Member), State> _states = new();

    private sealed record State(string Key, string? SourceFingerprint, string? DestinationFingerprint, bool HasRecords, SyncObjectStatus? Status);

    /// <summary>
    /// False when the group copies no objects and the last look found none the agent made at the
    /// destination: then a run needs no connection for objects at all.
    /// </summary>
    public bool MayHaveWork(SyncGroup group, SyncMember member, bool force) =>
        force || group.CopiesObjects || !_states.TryGetValue((group.Id, member.Id), out var state) || state.HasRecords;

    /// <summary>Forgets what's known about a destination, so its next run checks everything.</summary>
    public void Forget(Guid groupId, Guid memberId) => _states.TryRemove((groupId, memberId), out _);

    /// <summary>
    /// Brings the destination's objects up to date. Returns null when the group copies no objects and
    /// the agent never made any at the destination.
    /// </summary>
    public async Task<SyncObjectStatus?> RunAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        bool force, CancellationToken cancellationToken)
    {
        var key = (group.Id, member.Id);
        var optionsKey = OptionsKey(group, member, tables);
        _states.TryGetValue(key, out var state);
        try
        {
            if (!group.CopiesObjects)
            {
                if (state is { HasRecords: false } && state.Key == optionsKey && !force)
                {
                    return null;
                }

                var records = await SyncObjectReader.ReadRecordsAsync(destination, group.Id, member.Id, cancellationToken);
                if (records.Count == 0)
                {
                    _states[key] = new State(optionsKey, null, null, HasRecords: false, Status: null);
                    return null;
                }
            }

            var sourceFingerprint = await SyncObjectReader.FingerprintAsync(source, cancellationToken);
            var destinationFingerprint = await SyncObjectReader.FingerprintAsync(destination, cancellationToken);
            var now = _time.GetUtcNow();
            if (!force && state?.Status is { } last && state.Key == optionsKey &&
                state.SourceFingerprint == sourceFingerprint && state.DestinationFingerprint == destinationFingerprint &&
                now - last.CheckedUtc < (last.HasProblems ? RetryAfterFailure : FullCheckInterval))
            {
                return last;
            }

            var status = await ApplyAsync(source, destination, group, member, tables, SyncObjectStage.All, cancellationToken);
            var after = await SyncObjectReader.FingerprintAsync(destination, cancellationToken);
            _states[key] = new State(optionsKey, sourceFingerprint, after, HasRecords: true, status);
            return status;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or SyncObjectException)
        {
            // Reading the catalogs failed (permissions, say): report it and try again on the next run.
            var status = new SyncObjectStatus
            {
                CheckedUtc = _time.GetUtcNow(),
                Wanted = state?.Status?.Wanted ?? 0,
                Failed = [new SyncObjectIssue("Objects", $"The Sync Agent couldn't compare the objects: {SyncEngine.Describe(ex)}")],
            };
            _states[key] = new State(optionsKey, null, null, HasRecords: true, status);
            return status;
        }
    }

    /// <summary>
    /// Before a destination's tables are emptied or recreated for a new copy: drops the foreign keys,
    /// check constraints and schema-bound views and functions the agent made on them, then makes the
    /// types and functions the tables' computed columns may need. Problems are left for the pass after the copy.
    /// </summary>
    public async Task PrepareForCopyAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        CancellationToken cancellationToken)
    {
        Forget(group.Id, member.Id);
        var records = await SyncObjectReader.ReadRecordsAsync(destination, group.Id, member.Id, cancellationToken);
        if (records.Count > 0)
        {
            var catalog = await SyncObjectReader.ReadAsync(destination, DestinationTables(tables), cancellationToken);
            foreach (var step in SyncObjectPlanner.BeforeCopy(tables, catalog, records))
            {
                try
                {
                    await RunStepAsync(destination, step, 0, cancellationToken);
                }
                catch (StepException ex)
                {
                    // The copy can't go ahead with it in place.
                    ExceptionDispatchInfo.Throw(ex.Error);
                }
            }
        }

        if (group.CopiesObjects)
        {
            try
            {
                await ApplyAsync(source, destination, group, member, tables, SyncObjectStage.BeforeTables, cancellationToken);
            }
            catch (Exception ex) when (ex is SqlException or StepException)
            {
                // The pass after the copy tries again and reports what's wrong.
            }
        }
    }

    private static List<(string, string)> DestinationTables(IReadOnlyList<SyncTablePlan> tables) =>
        tables.Select(t => (t.Selection.EffectiveDestinationSchema, t.Selection.EffectiveDestinationTable)).ToList();

    private static string OptionsKey(SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables) =>
        $"{group.Objects?.Key()}|{group.Direction}|{member.Index}|" +
        string.Join(",", tables.Select(t => $"{t.Source.Schema}.{t.Source.Name}>{t.Selection.EffectiveDestinationSchema}.{t.Selection.EffectiveDestinationTable}:{t.Selection.DescribeFilters()}"));

    private async Task<SyncObjectStatus> ApplyAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        SyncObjectStage stage, CancellationToken cancellationToken)
    {
        var sourceCatalog = await SyncObjectReader.ReadAsync(source, tables.Select(t => (t.Source.Schema, t.Source.Name)).ToList(), cancellationToken);
        var destinationCatalog = await SyncObjectReader.ReadAsync(destination, DestinationTables(tables), cancellationToken);
        var records = await SyncObjectReader.ReadRecordsAsync(destination, group.Id, member.Id, cancellationToken);
        var plan = SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = group.Objects ?? new SyncObjectOptions(),
            TwoWay = group.IsTwoWay,
            MemberIndex = member.Index,
            Tables = tables,
            Source = sourceCatalog,
            Destination = destinationCatalog,
            Records = records,
            Stage = stage,
        });
        return await ApplyPlanAsync(destination, plan, group.Id, member.Id, cancellationToken);
    }

    /// <summary>Runs a plan at a destination: drops, then creates and changes, trying again while that gets further.</summary>
    public async Task<SyncObjectStatus> ApplyPlanAsync(SqlConnection destination, SyncObjectPlan plan, Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        var failed = new List<SyncObjectIssue>();
        var applied = 0;
        var dropped = 0;
        if (plan.HasWork)
        {
            await ExecAsync(destination, SyncObjectSql.CreateRecordTable, cancellationToken);
            foreach (var schema in plan.Schemas)
            {
                await ExecAsync(destination, SyncObjectSql.EnsureSchema(schema), cancellationToken);
            }
        }

        foreach (var step in plan.Drops)
        {
            try
            {
                await RunStepAsync(destination, step, 0, cancellationToken);
                await NoteAsync(destination, step, groupId, memberId, cancellationToken);
                dropped++;
            }
            catch (StepException ex)
            {
                failed.Add(new SyncObjectIssue(step.Description, $"It couldn't be dropped: {Message(ex.Error)}"));
            }
        }

        foreach (var record in plan.Stale)
        {
            await NoteAsync(destination, new SyncObjectStep { Object = record, Description = "", Statements = [], Note = SyncObjectNote.Forget },
                groupId, memberId, cancellationToken);
        }

        // Objects that need others are made after them; whatever still fails is tried again while
        // each round makes something new (a view over a view the ordering couldn't see, say).
        var pending = plan.Creates.Select(s => (Step: s, Done: 0, Error: (string?)null)).ToList();
        bool progress;
        do
        {
            progress = false;
            for (var i = 0; i < pending.Count; i++)
            {
                var (step, done, _) = pending[i];
                try
                {
                    done = await RunStepAsync(destination, step, done, cancellationToken);
                    await NoteAsync(destination, step, groupId, memberId, cancellationToken);
                    pending.RemoveAt(i--);
                    applied++;
                    progress = true;
                }
                catch (StepException ex)
                {
                    pending[i] = (step, ex.Done, Message(ex.Error));
                    progress |= ex.Done > done;
                }
            }
        }
        while (progress && pending.Count > 0);

        failed.AddRange(pending.Select(p => new SyncObjectIssue(p.Step.Description, p.Error ?? "It couldn't be copied.")));
        return new SyncObjectStatus
        {
            CheckedUtc = _time.GetUtcNow(),
            Wanted = plan.Wanted,
            Applied = applied,
            Dropped = dropped,
            Skipped = plan.Skipped,
            Failed = failed,
        };
    }

    private sealed class StepException(SqlException error, int done) : Exception(error.Message, error)
    {
        public SqlException Error { get; } = error;
        public int Done { get; } = done;
    }

    /// <summary>
    /// Runs a step's statements from <paramref name="from"/> on, with the settings a module keeps.
    /// Returns how many have run; a failure says how many had run before it.
    /// </summary>
    private static async Task<int> RunStepAsync(SqlConnection connection, SyncObjectStep step, int from, CancellationToken cancellationToken)
    {
        var settings = !step.AnsiNulls || !step.QuotedIdentifier;
        if (settings)
        {
            await ExecAsync(connection, $"SET ANSI_NULLS {(step.AnsiNulls ? "ON" : "OFF")}; SET QUOTED_IDENTIFIER {(step.QuotedIdentifier ? "ON" : "OFF")};", cancellationToken);
        }

        var done = from;
        try
        {
            for (; done < step.Statements.Count; done++)
            {
                await ExecAsync(connection, step.Statements[done], cancellationToken);
            }

            return done;
        }
        catch (SqlException ex)
        {
            throw new StepException(ex, done);
        }
        finally
        {
            if (settings)
            {
                await ExecAsync(connection, "SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;", CancellationToken.None);
            }
        }
    }

    private static async Task NoteAsync(SqlConnection connection, SyncObjectStep step, Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        if (step.Note == SyncObjectNote.Leave)
        {
            return;
        }

        await using var command = new SqlCommand(step.Note == SyncObjectNote.Keep ? SyncObjectSql.WriteRecord : SyncObjectSql.DeleteRecord, connection)
        {
            CommandTimeout = CommandTimeoutSeconds,
        };
        command.Parameters.Add(new SqlParameter("@group", SqlDbType.UniqueIdentifier) { Value = groupId });
        command.Parameters.Add(new SqlParameter("@member", SqlDbType.UniqueIdentifier) { Value = memberId });
        command.Parameters.Add(new SqlParameter("@kind", SqlDbType.VarChar, 20) { Value = step.Object.Kind.ToString() });
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = step.Object.Schema });
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = step.Object.Name });
        command.Parameters.Add(new SqlParameter("@parent", SqlDbType.NVarChar, 300) { Value = step.Object.Parent });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>SQL Server's first message, which names what's wrong ("Invalid object name 'dbo.X'.").</summary>
    private static string Message(SqlException ex) => ex.Errors.Count > 0 ? ex.Errors[0].Message : ex.Message;
}
