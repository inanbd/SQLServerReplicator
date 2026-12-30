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
    /// False when the destination gets no objects and the last look found none the agent made there:
    /// then a run needs no connection for objects at all.
    /// </summary>
    public bool MayHaveWork(SyncGroup group, SyncMember member, bool force) =>
        force || group.CopiesObjectsTo(member) || !_states.TryGetValue((group.Id, member.Id), out var state) || state.HasRecords;

    /// <summary>Forgets what's known about a destination, so its next run checks everything.</summary>
    public void Forget(Guid groupId, Guid memberId) => _states.TryRemove((groupId, memberId), out _);

    /// <summary>
    /// Brings the destination's objects up to date. Returns null when it gets no objects and the
    /// agent never made any there.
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
            if (!group.CopiesObjectsTo(member))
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
            // A statement stopped halfway ends in an error too, but stopping isn't a problem to report.
            cancellationToken.ThrowIfCancellationRequested();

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
    /// <exception cref="SyncSetupException">What would be dropped couldn't be made again.</exception>
    public async Task PrepareForCopyAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        CancellationToken cancellationToken)
    {
        Forget(group.Id, member.Id);
        var records = await SyncObjectReader.ReadRecordsAsync(destination, group.Id, member.Id, cancellationToken);
        if (records.Count > 0)
        {
            var catalog = await SyncObjectReader.ReadAsync(destination, DestinationTables(tables), cancellationToken);
            var steps = SyncObjectPlanner.BeforeCopy(tables, catalog, records);
            if (steps.Count > 0 && group.CopiesObjectsTo(member) && !await SyncObjectReader.CanReadDefinitionsAsync(source, null, cancellationToken))
            {
                throw new SyncSetupException(
                    $"{CantReadDefinitions(source)} Without it the constraints and views the Sync Agent has to move out of the way for the copy couldn't be made again, so nothing was copied.");
            }

            foreach (var step in steps)
            {
                try
                {
                    await RunStepAsync(destination, step, group.Id, member.Id, cancellationToken);
                }
                catch (StepException ex)
                {
                    // The copy can't go ahead with it in place.
                    ExceptionDispatchInfo.Throw(ex.Error);
                }
            }
        }

        await PrepareForColumnsAsync(source, destination, group, member, tables, cancellationToken);
    }

    /// <summary>
    /// Makes the types and functions that the tables' computed columns and defaults may need, before columns are
    /// added or changed. Problems are left for the pass after the run.
    /// </summary>
    public async Task PrepareForColumnsAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        CancellationToken cancellationToken)
    {
        if (!group.CopiesObjectsTo(member))
        {
            return;
        }

        try
        {
            await ApplyAsync(source, destination, group, member, tables, SyncObjectStage.BeforeTables, cancellationToken);
        }
        catch (Exception ex) when (ex is SqlException or StepException or SyncObjectException)
        {
            // The pass after the run tries again and reports what's wrong.
        }
    }

    private static string CantReadDefinitions(SqlConnection source) =>
        $"The source's sign-in may not see how the objects in {source.Database} are defined. Give it the VIEW DEFINITION permission on that database.";

    private static List<(string, string)> DestinationTables(IReadOnlyList<SyncTablePlan> tables) =>
        tables.Select(t => (t.Selection.EffectiveDestinationSchema, t.Selection.EffectiveDestinationTable)).ToList();

    private static string OptionsKey(SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables) =>
        $"{group.ObjectsFor(member)?.Key()}|{group.Direction}|{member.Index}|{member.Initialization}|" +
        string.Join(",", tables.Select(t => $"{t.Source.Schema}.{t.Source.Name}>{t.Selection.EffectiveDestinationSchema}.{t.Selection.EffectiveDestinationTable}:{t.Selection.DescribeFilters()}"));

    private async Task<SyncObjectStatus> ApplyAsync(
        SqlConnection source, SqlConnection destination, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> tables,
        SyncObjectStage stage, CancellationToken cancellationToken)
    {
        // Without the permission, objects are missing or have no T-SQL, as if they had been dropped or emptied.
        // Taking away the copies of a destination that no longer gets objects needs nothing from the source.
        if (group.CopiesObjectsTo(member) && !await SyncObjectReader.CanReadDefinitionsAsync(source, null, cancellationToken))
        {
            throw new SyncObjectException($"{CantReadDefinitions(source)} Until then, the copies at the destination stay as they are.");
        }

        var sourceCatalog = await SyncObjectReader.ReadAsync(source, tables.Select(t => (t.Source.Schema, t.Source.Name)).ToList(), cancellationToken);
        var destinationCatalog = await SyncObjectReader.ReadAsync(destination, DestinationTables(tables), cancellationToken);
        var records = await SyncObjectReader.ReadRecordsAsync(destination, group.Id, member.Id, cancellationToken);
        var plan = SyncObjectPlanner.Plan(new SyncObjectPlanRequest
        {
            Options = group.ObjectsFor(member) ?? new SyncObjectOptions(),
            TwoWay = group.IsTwoWay,
            MemberIndex = member.Index,
            Tables = tables,
            Source = sourceCatalog,
            Destination = destinationCatalog,
            Records = records,
            OtherRecords = await SyncObjectReader.ReadOtherRecordsAsync(destination, group.Id, member.Id, cancellationToken),
            AlreadyInSync = member.Initialization == SyncInitialization.AlreadyInSync,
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

        foreach (var record in plan.Adopted)
        {
            await NoteAsync(destination, null, record, SyncObjectNote.Keep, groupId, memberId, cancellationToken);
        }

        var stillThere = new List<SyncObjectRecord>();
        foreach (var step in plan.Drops)
        {
            try
            {
                await RunStepAsync(destination, step, groupId, memberId, cancellationToken);
                dropped++;
            }
            catch (StepException ex)
            {
                failed.Add(new SyncObjectIssue(step.Description, $"It couldn't be dropped: {Message(ex.Error)}"));
                stillThere.Add(step.Object);
            }
        }

        foreach (var record in plan.Stale)
        {
            await NoteAsync(destination, null, record, SyncObjectNote.Forget, groupId, memberId, cancellationToken);
        }

        // Objects that need others are made after them; whatever still fails is tried again while
        // each round makes something new (a view over a view the ordering couldn't see, say). What couldn't be
        // dropped can't be made again and is reported already.
        var pending = plan.Creates.Where(s => !stillThere.Any(s.Object.Matches)).Select(s => (Step: s, Error: (string?)null)).ToList();
        bool progress;
        do
        {
            progress = false;
            for (var i = 0; i < pending.Count; i++)
            {
                var step = pending[i].Step;
                try
                {
                    await RunStepAsync(destination, step, groupId, memberId, cancellationToken);
                    pending.RemoveAt(i--);
                    applied++;
                    progress = true;
                }
                catch (StepException ex)
                {
                    pending[i] = (step, Message(ex.Error));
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

    private sealed class StepException(SqlException error) : Exception(error.Message, error)
    {
        public SqlException Error { get; } = error;
    }

    /// <summary>
    /// Runs a step's statements, with the settings a module keeps, and notes what happened, all or
    /// nothing: the note is what tells the agent's objects from the destination's own.
    /// </summary>
    private static async Task RunStepAsync(SqlConnection connection, SyncObjectStep step, Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        var settings = !step.AnsiNulls || !step.QuotedIdentifier;
        if (settings)
        {
            await ExecAsync(connection, $"SET ANSI_NULLS {(step.AnsiNulls ? "ON" : "OFF")}; SET QUOTED_IDENTIFIER {(step.QuotedIdentifier ? "ON" : "OFF")};", cancellationToken);
        }

        try
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            foreach (var statement in step.Statements)
            {
                await ExecAsync(connection, statement, cancellationToken, transaction);
            }

            await NoteAsync(connection, transaction, step.Object, step.Note, groupId, memberId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException ex)
        {
            throw new StepException(ex);
        }
        finally
        {
            if (settings)
            {
                await ExecAsync(connection, "SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;", CancellationToken.None);
            }
        }
    }

    private static async Task NoteAsync(
        SqlConnection connection, SqlTransaction? transaction, SyncObjectRecord record, SyncObjectNote note, Guid groupId, Guid memberId, CancellationToken cancellationToken)
    {
        if (note == SyncObjectNote.Leave)
        {
            return;
        }

        await using var command = new SqlCommand(note == SyncObjectNote.Keep ? SyncObjectSql.WriteRecord : SyncObjectSql.DeleteRecord, connection, transaction)
        {
            CommandTimeout = CommandTimeoutSeconds,
        };
        command.Parameters.Add(new SqlParameter("@group", SqlDbType.UniqueIdentifier) { Value = groupId });
        command.Parameters.Add(new SqlParameter("@member", SqlDbType.UniqueIdentifier) { Value = memberId });
        command.Parameters.Add(new SqlParameter("@kind", SqlDbType.VarChar, 20) { Value = record.Kind.ToString() });
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = record.Schema });
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = record.Name });
        command.Parameters.Add(new SqlParameter("@parent", SqlDbType.NVarChar, 300) { Value = record.Parent });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>SQL Server's first message, which names what's wrong ("Invalid object name 'dbo.X'.").</summary>
    private static string Message(SqlException ex) => ex.Errors.Count > 0 ? ex.Errors[0].Message : ex.Message;
}
