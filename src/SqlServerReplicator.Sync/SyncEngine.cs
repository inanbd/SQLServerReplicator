using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Sync;

/// <summary>
/// Copies data and changes between a source database and its destinations with SQL Server Change
/// Tracking. Each run reads the changed rows from one side inside a snapshot transaction, stages them
/// in temporary tables on the other side, and applies them there in one transaction together with
/// the version they bring the database up to. A failed run changes nothing in the database it failed in
/// and is simply repeated.
/// </summary>
public sealed class SyncEngine(ISqlConnectionFactory connections)
{
    private const int CommandTimeoutSeconds = 3600;

    /// <summary>How long a statement waits for another session's locks before the run gives up and retries later.</summary>
    private const int LockTimeoutMilliseconds = 120_000;

    /// <param name="Plans">The group's tables as the run read them, for the objects pass that follows.</param>
    /// <param name="Columns">The column changes the run made at the destination.</param>
    private sealed record Outcome(
        long RowsToMember, long RowsToSource, int Conflicts, long? SourceVersion, long? MemberVersion, IReadOnlyList<SyncTablePlan>? Plans,
        ColumnWork? Columns = null);

    /// <summary>
    /// What a run does about changes to the tables themselves: the destination's tables were already
    /// changed when this is made; <paramref name="Fill"/> lists, per table, the columns whose values
    /// the run copies from the source, <paramref name="Copies"/> the tables it copies whole (added to
    /// the group, or with a new row filter), and <paramref name="Record"/> is what to note as the
    /// destination's tables (null when that's unchanged). <paramref name="Waiting"/> says which changes wait
    /// for this run's rows, because the destination's current ones don't fit them yet.
    /// </summary>
    private sealed record ColumnWork(
        IReadOnlyList<SyncTableColumnChanges> Tables, string? Record, IReadOnlyList<string> Changes, bool ObjectsDropped, bool Copying,
        IReadOnlyList<SyncTableCopy> Copies, string? Waiting = null)
    {
        public IEnumerable<(SyncTablePlan Plan, IReadOnlyList<SyncColumn> Columns)> Fill =>
            Copying ? [] : Tables.Where(t => !IsCopied(t.Plan)).Select(t => (t.Plan, t.Fill)).Where(f => f.Fill.Count > 0);

        /// <summary>The run has something to write even when no row changed.</summary>
        public bool HasWork => Record is not null || Copies.Count > 0 || Fill.Any();

        public bool IsCopied(SyncTablePlan plan) => Copies.Any(c => c.Plan.Index == plan.Index);

        public IReadOnlySet<int> CopiedIndexes => Copies.Select(c => c.Plan.Index).ToHashSet();

        /// <summary>The same with tables that were emptied at the source, which the run then copies whole too.</summary>
        public ColumnWork WithEmptied(IReadOnlyList<SyncTablePlan> tables)
        {
            var copies = tables.Select(t => new SyncTableCopy(t, SyncTableCopyReason.Truncated)).ToList();
            return copies.Count == 0 ? this : this with { Copies = [.. Copies, .. copies], Changes = [.. Changes, .. copies.Select(c => c.Description)] };
        }
    }

    private readonly SyncObjectPass _objects = new();

    /// <summary>Keeps the destinations' procedures, views, triggers, indexes and other objects in step with the source.</summary>
    public SyncObjectPass Objects => _objects;

    /// <summary>
    /// How far one side's changes were read: the Change Tracking version, and the marks of the tables'
    /// tracking (see <see cref="SyncSql.ReadVersions"/>) so a restart of tracking, or an emptied table, is noticed.
    /// </summary>
    private sealed record Position(long Version, string? Tracking);

    /// <summary>One table's mark in <see cref="Position.Tracking"/>: <c>id</c> (written by version 0.6 and older), <c>id:began</c> or <c>id:began:modified</c>.</summary>
    private sealed record TrackingMark(long? Began, string? Modified)
    {
        public static Dictionary<string, TrackingMark>? Parse(string? tracking) =>
            tracking?.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split(':')).DistinctBy(m => m[0]).ToDictionary(
                m => m[0],
                m => new TrackingMark(m.Length > 1 ? long.Parse(m[1], CultureInfo.InvariantCulture) : null, m.Length > 2 ? m[2] : null),
                StringComparer.Ordinal);
    }

    /// <summary>An identity counter as it was before a run, which <see cref="Upper"/> must not pass: another database's range starts there.</summary>
    private sealed record IdentityCounter(SyncTablePlan Plan, SyncColumn Column, string Table, decimal Value, decimal? Upper);

    /// <summary>A destination's table as it is now. <paramref name="HasIdentity"/>: the engine writes its identity column, which needs IDENTITY_INSERT.</summary>
    private sealed record MemberTable(SyncTableSchema Schema, bool HasIdentity);

    /// <summary>One statement of applying a table's staged changes. <paramref name="Inserts"/>: it adds the new rows, with every value they have.</summary>
    private sealed record ApplyStep(SyncTablePlan Plan, string Sql, bool Inserts = false);

    private sealed record ConflictRecord(string Table, string RowKey, char Winner, string LosingOperation, string? LosingValues);

    /// <summary>
    /// Gives a destination its first copy: every row of every table, or, when the destination already
    /// has the data, just the starting point for later changes. <paramref name="recreateTables"/> drops
    /// and recreates the destination tables first, for example after the source's tables changed.
    /// </summary>
    /// <param name="copied">
    /// Called when the destination has its rows and only the objects are left, which every run catches up on. From
    /// then on the copy mustn't be repeated: it would undo what was changed at the destination in the meantime.
    /// </param>
    public async Task<SyncRunResult> InitializeAsync(
        SyncGroup group,
        SyncMember member,
        IReadOnlyDictionary<Guid, ServerRegistration> servers,
        bool recreateTables = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        Func<Task>? copied = null)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            var outcome = (member.Initialization, recreateTables) switch
            {
                (SyncInitialization.AlreadyInSync, false) => await StartInSyncAsync(group, member, servers, progress, cancellationToken),
                (SyncInitialization.Resume, false) => await ResumeAsync(group, member, servers, cancellationToken),
                _ => await CopyAsync(group, member, servers, recreateTables, progress, cancellationToken),
            };
            if (copied is not null)
            {
                await copied();
            }

            progress?.Report("Copying procedures, views and other objects");
            var objects = await ObjectsAsync(group, member, servers, outcome.Plans, force: true, cancellationToken);
            return Success(group, member, SyncRunKind.Initialize, started, outcome, objects);
        }
        catch (Exception ex)
        {
            // Stopping the agent isn't a failure, whatever the interrupted statement says about it (SqlClient reports it as a SqlException).
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(group, member, SyncRunKind.Initialize, started, ex);
        }
    }

    /// <summary>Brings a destination up to date with the changes since its last run (both ways for two-way groups).</summary>
    public async Task<SyncRunResult> SyncAsync(
        SyncGroup group,
        SyncMember member,
        IReadOnlyDictionary<Guid, ServerRegistration> servers,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            var outcome = group.IsTwoWay
                ? await SyncTwoWayAsync(group, member, servers, cancellationToken)
                : await SyncOneWayAsync(group, member, servers, cancellationToken);
            var objects = await ObjectsAsync(group, member, servers, outcome.Plans,
                force: outcome.Columns is { } columns && (columns.ObjectsDropped || columns.Copies.Count > 0), cancellationToken);
            return Success(group, member, SyncRunKind.Sync, started, outcome, objects);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(group, member, SyncRunKind.Sync, started, ex);
        }
    }

    /// <summary>A plain-language reason for a failed run.</summary>
    public static string Describe(Exception exception) => exception switch
    {
        SyncSetupException or SyncReinitializationRequiredException => exception.Message,
        SqlException { Number: 3960 } =>
            "Rows changed while the sync was running, so it stopped. It carries on from there on the next run.",
        SqlException { Number: 1205 } =>
            "The sync was chosen as the victim of a deadlock with another session. It tries again on the next run.",
        SqlException { Number: 1222 } =>
            "Another session kept a table locked for too long, so the sync stopped. It carries on from there on the next run.",
        _ => SqlErrorTranslator.ToFriendlyMessage(exception),
    };

    private async Task<Outcome> CopyAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, bool recreateTables,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);

        // Foreign keys and schema-bound views the agent made would stop the tables being emptied or dropped.
        await _objects.PrepareForCopyAsync(source, target, group, member, plans, cancellationToken);
        await PrepareMemberAsync(target, group, member, plans, recreateTables, cancellationToken);
        if (group.IsTwoWay)
        {
            await ExecAsync(source, null, SyncSql.CreateConflictTable, cancellationToken);
        }

        // Kept tables get the source's columns; the copy fills them all in.
        var columns = await ReconcileAsync(source, target, group, member, plans, copying: true, fresh: recreateTables, cancellationToken);
        var tables = await CheckMemberTablesAsync(target, member, plans, cancellationToken);
        if (group.IsTwoWay)
        {
            await ExecAsync(target, null, SyncSql.CreateCopyMark(member.Id), cancellationToken);
        }

        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var version = await ReadVersionAsync(source, sourceTx, plans, atMember: false, group.SourceDatabase, last: null, cancellationToken);
        await using var targetTx = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (group.IsTwoWay)
        {
            // From here to the commit the member's users wait, so each of their changes is either replaced by the copy or comes after it.
            foreach (var plan in plans)
            {
                await ExecAsync(target, targetTx, SyncSql.LockTable(plan.DestinationName), cancellationToken);
            }
        }

        foreach (var plan in plans.Reverse())
        {
            await ExecAsync(target, targetTx, SyncSql.ClearTable(plan), cancellationToken);
        }

        long rows = 0;
        var number = 0;
        foreach (var plan in plans)
        {
            progress?.Report($"Copying {plan.DisplayName} ({++number} of {plans.Count})");
            var options = SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints;
            if (tables[plan.Index].HasIdentity)
            {
                options |= SqlBulkCopyOptions.KeepIdentity;
            }

            rows += await CopyRowsAsync(source, sourceTx, SyncSql.InitialLoadQuery(plan), null, target, targetTx, plan.DestinationName, options, cancellationToken);
        }

        await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, version, rows, cancellationToken);
        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        if (group.IsTwoWay)
        {
            // Still inside: the rows that waited for the copy must get numbers of the member's own range.
            await ReseedAsync(target, targetTx, member, plans, cancellationToken);
            await ExecAsync(target, targetTx, SyncSql.WriteCopyMark(member.Id), cancellationToken);
        }

        await targetTx.CommitAsync(cancellationToken);
        await sourceTx.CommitAsync(CancellationToken.None);

        // The rows are there now. What's left is quick, and leaving it out would mean copying everything again.
        var memberVersion = group.IsTwoWay
            ? await NoteCopiedAsync(source, target, group, member, plans, CancellationToken.None)
            : (long?)null;
        columns = await MakeNotNullAsync(target, group, member, columns, cancellationToken);
        return new Outcome(rows, 0, 0, version.Version, memberVersion, plans, columns);
    }

    /// <summary>
    /// Starts a destination that has the source's rows already: notes where to start from and which tables and
    /// columns it has, then syncs it like any other. That brings what changed since the person said it has the
    /// data, and the tables and columns it lacks.
    /// </summary>
    private async Task<Outcome> StartInSyncAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await using (var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken))
        {
            var plans = await LoadPlansAsync(source, group, member, cancellationToken);
            await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
            var names = plans.Select(p => (p.Selection.EffectiveDestinationSchema, p.Selection.EffectiveDestinationTable)).ToList();
            var destinations = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);
            var present = plans.Where(p => destinations.Any(d => d.Is(p.Selection.EffectiveDestinationSchema, p.Selection.EffectiveDestinationTable))).ToList();
            if (present.Count == 0)
            {
                return await CopyAsync(group, member, servers, recreateTables: false, progress, cancellationToken);
            }

            await PrepareMemberAsync(target, group, member, present, recreateTables: false, cancellationToken);

            // An earlier try that didn't get further keeps its starting point. Older positions are from before the destination was
            // moved here: this database's from when it was the destination before, the source's from the database it was moved from.
            var known = await ReadStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, cancellationToken);
            var starts = known is null || known.Version < member.StartVersion;
            if (group.IsTwoWay)
            {
                await ExecAsync(source, null, SyncSql.CreateConflictTable, cancellationToken);
                if (starts || await ReadStateAsync(source, null, group.Id, member.Id, SyncSql.FromMember, cancellationToken) is null)
                {
                    await ReseedAsync(target, null, member, present, cancellationToken);
                    var current = await ReadVersionAsync(target, null, present, atMember: true, member.Database, last: null, cancellationToken);
                    await WriteStateAsync(source, null, group.Id, member.Id, SyncSql.FromMember,
                        member.OwnStartVersion is { } start ? new Position(start, null) : current, 0, cancellationToken);
                }
            }

            if (starts)
            {
                var current = await ReadVersionAsync(source, null, plans, atMember: false, group.SourceDatabase, last: null, cancellationToken);
                await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                await WriteStateAsync(target, transaction, group.Id, member.Id, SyncSql.FromSource,
                    member.StartVersion is { } start ? new Position(start, null) : current, 0, cancellationToken);
                await WriteColumnRecordAsync(target, transaction, group, member, SyncColumnPlanner.Present(plans, destinations).Serialize(), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }

        return group.IsTwoWay
            ? await SyncTwoWayAsync(group, member, servers, cancellationToken)
            : await SyncOneWayAsync(group, member, servers, cancellationToken);
    }

    /// <summary>
    /// Takes over a destination another agent kept in sync: its position is in the databases, so
    /// nothing is copied. Without a position there's nothing to carry on from.
    /// </summary>
    private async Task<Outcome> ResumeAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
        var down = await ReadStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, cancellationToken);
        var up = group.IsTwoWay ? await ReadStateAsync(source, null, group.Id, member.Id, SyncSql.FromMember, cancellationToken) : down;
        if (down is null || up is null)
        {
            throw new SyncReinitializationRequiredException(
                $"{member.Database} has no record of where its last sync stopped, so this agent can't carry on from there. Reinitialize it to copy the data again.");
        }

        await CheckMemberTablesAsync(target, member, plans, cancellationToken);
        return new Outcome(0, 0, 0, down.Version, group.IsTwoWay ? up.Version : null, plans);
    }

    private async Task<Outcome> SyncOneWayAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
        var last = await ReadStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, cancellationToken)
                   ?? throw NotCopiedYet(member);
        var columns = await ReconcileAsync(source, target, group, member, plans, copying: false, fresh: false, cancellationToken);
        var tables = await CheckMemberTablesAsync(target, member, plans, cancellationToken);

        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var emptied = new List<SyncTablePlan>();
        var suspects = new List<SyncTablePlan>();
        var version = await ReadVersionAsync(source, sourceTx, plans, atMember: false, member.Database, last, cancellationToken, columns.CopiedIndexes, suspects, emptied);
        columns = columns.WithEmptied(emptied);
        var copied = columns.CopiedIndexes;
        ThrowIfStillWaiting(columns, sourceChanged: version.Version != last.Version);
        if (version == last && !columns.HasWork)
        {
            await sourceTx.CommitAsync(cancellationToken);
            return new Outcome(0, 0, 0, version.Version, null, plans, columns);
        }

        await using var targetTx = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await FillAsync(source, sourceTx, target, targetTx, columns, SyncContext.FromSource(group.Id, member.Id), cancellationToken);
        var staged = new Dictionary<int, long>();
        foreach (var plan in plans)
        {
            staged[plan.Index] = copied.Contains(plan.Index)
                ? await StageCopyAsync(source, sourceTx, target, targetTx, plan, plan.StagingTable('D'), cancellationToken)
                : await StageAsync(source, sourceTx, SyncSql.ChangesQuery(plan, withCommitTime: false), last.Version, exclude: null,
                    target, targetTx, plan, plan.StagingTable('D'), cancellationToken);
        }

        foreach (var plan in suspects)
        {
            if (await HasUnchangedRowAsync(source, sourceTx, plan, last.Version, exclude: null, atMember: false, cancellationToken))
            {
                continue;
            }

            // Every row the source has is staged, so what the destination has besides was there before the table was emptied.
            await using var command = Command(target, targetTx, SyncSql.StageMissingRows(plan, plan.StagingTable('D')));
            if (await command.ExecuteNonQueryAsync(cancellationToken) is var gone and > 0)
            {
                staged[plan.Index] += gone;
                columns = columns with { Changes = [.. columns.Changes, new SyncTableCopy(plan, SyncTableCopyReason.Truncated).Description] };
            }
        }

        var rows = staged.Values.Sum();
        await ApplyAsync(target, targetTx, member, plans, staged, p => p.StagingTable('D'), p => p.DestinationName, p => tables[p.Index].HasIdentity,
            keepIdentityCounter: false, SyncContext.FromSource(group.Id, member.Id), cancellationToken);
        await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, version, rows, cancellationToken);
        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        await targetTx.CommitAsync(cancellationToken);
        await sourceTx.CommitAsync(CancellationToken.None);
        columns = await MakeNotNullAsync(target, group, member, columns, cancellationToken);
        return new Outcome(rows, 0, 0, version.Version, null, plans, columns);
    }

    /// <summary>
    /// One two-way run between the source and one member. Both sides read their changes in snapshot
    /// transactions, rows changed on both sides are settled by the conflict policy, and each side's
    /// changes are applied on the other. Writes happen inside the same snapshot transactions, so a row
    /// someone changes while the run is in progress makes SQL Server stop the run (error 3960) instead
    /// of the run overwriting that change; the next run picks it up as an ordinary change.
    /// </summary>
    private async Task<Outcome> SyncTwoWayAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, CancellationToken cancellationToken)
    {
        var counters = new List<IdentityCounter>();
        var memberCounters = new List<IdentityCounter>();
        try
        {
            return await SyncTwoWayAsync(group, member, servers, counters, memberCounters, cancellationToken);
        }
        catch
        {
            // Undoing the rows doesn't undo what inserting them did to the identity counters.
            await RestoreCountersAsync(servers, group.SourceServerId, group.SourceDatabase, counters);
            await RestoreCountersAsync(servers, member.ServerId, member.Database, memberCounters);
            throw;
        }
    }

    /// <param name="counters">Gets the source's identity counters before the run writes there.</param>
    /// <param name="memberCounters">Gets the member's.</param>
    private async Task<Outcome> SyncTwoWayAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers,
        List<IdentityCounter> counters, List<IdentityCounter> memberCounters, CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
        _ = await ReadStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, cancellationToken) ?? throw NotCopiedYet(member);
        var columns = await ReconcileAsync(source, target, group, member, plans, copying: false, fresh: false, cancellationToken);
        var tables = await CheckMemberTablesAsync(target, member, plans, cancellationToken);
        var copied = columns.CopiedIndexes;

        // A table the member gets whole takes its identity range before rows arrive, like at the first copy.
        await ReseedAsync(target, null, member, columns.Copies.Select(c => c.Plan).ToList(), cancellationToken);
        await KeepIdentityRangesAsync(source, target, group, member, plans, cancellationToken);
        var withTime = group.ConflictPolicy == SyncConflictPolicy.LatestChangeWins;
        if (withTime)
        {
            await using var command = Command(source, null, SyncSql.KeepChangeTimes);
            command.Parameters.Add(new SqlParameter("@days", SqlDbType.Int) { Value = group.RetentionDays });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var toMember = SyncContext.FromSource(group.Id, member.Id);
        var toSource = SyncContext.FromMember(group.Id, member.Id);

        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        await using var targetTx = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var lastDown = await ReadStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, cancellationToken) ?? throw NotCopiedYet(member);
        var lastUp = await ReadStateAsync(source, sourceTx, group.Id, member.Id, SyncSql.FromMember, cancellationToken) ?? throw NotCopiedYet(member);
        var suspects = new List<SyncTablePlan>();
        var memberSuspects = new List<SyncTablePlan>();
        var sourceVersion = await ReadVersionAsync(source, sourceTx, plans, atMember: false, member.Database, lastDown, cancellationToken, copied, suspects);
        var memberVersion = await ReadVersionAsync(target, targetTx, plans, atMember: true, member.Database, lastUp, cancellationToken, copied, memberSuspects);
        var sourceChanged = sourceVersion != lastDown;
        var memberChanged = memberVersion != lastUp;
        ThrowIfStillWaiting(columns, sourceVersion.Version != lastDown.Version);
        if (!sourceChanged && !memberChanged && !columns.HasWork)
        {
            await targetTx.CommitAsync(cancellationToken);
            await sourceTx.CommitAsync(cancellationToken);
            return new Outcome(0, 0, 0, sourceVersion.Version, memberVersion.Version, plans, columns);
        }

        await FillAsync(source, sourceTx, target, targetTx, columns, toMember, cancellationToken);

        var down = new Dictionary<int, long>();
        var up = new Dictionary<int, long>();
        foreach (var plan in plans)
        {
            if (copied.Contains(plan.Index))
            {
                // The member's copy is replaced by the source's, so it has nothing of its own to send.
                down[plan.Index] = await StageCopyAsync(source, sourceTx, target, targetTx, plan, plan.StagingTable('D'), cancellationToken);
                up[plan.Index] = 0;
                continue;
            }

            down[plan.Index] = !sourceChanged ? 0 : await StageAsync(source, sourceTx, SyncSql.ChangesQuery(plan, withTime), lastDown.Version, toSource,
                target, targetTx, plan, plan.StagingTable('D'), cancellationToken);
            up[plan.Index] = !memberChanged ? 0 : await StageAsync(target, targetTx, SyncSql.ChangesQuery(plan, withTime, atMember: true), lastUp.Version, toMember,
                source, sourceTx, plan, plan.StagingTable('U'), cancellationToken,
                // Values that don't fit the source's changed column yet may lose to the source's own change of the row.
                types: columns.Waiting is null ? null : tables[plan.Index].Schema);
        }

        foreach (var plan in suspects)
        {
            if (!await HasUnchangedRowAsync(source, sourceTx, plan, lastDown.Version, toSource, atMember: false, cancellationToken) &&
                await HasLeftRowsAsync(target, targetTx, plan, plan.StagingTable('D'), lastUp.Version, atSource: false, cancellationToken))
            {
                throw Emptied(plan, member.Database, atMember: false);
            }
        }

        foreach (var plan in memberSuspects)
        {
            if (!await HasUnchangedRowAsync(target, targetTx, plan, lastUp.Version, toMember, atMember: true, cancellationToken) &&
                await HasLeftRowsAsync(source, sourceTx, plan, plan.StagingTable('U'), lastDown.Version, atSource: true, cancellationToken))
            {
                throw Emptied(plan, member.Database, atMember: true);
            }
        }

        var conflicts = new List<ConflictRecord>();
        foreach (var plan in plans.Where(p => down[p.Index] > 0 && up[p.Index] > 0))
        {
            conflicts.AddRange(await ResolveConflictsAsync(group, plan, source, sourceTx, target, targetTx, lastUp.Version, toMember, withTime, cancellationToken));
        }

        // The source's half goes first, all of it. If the member's half then fails, the source's changes are still
        // waiting on the next run. The other way round, a failed source half would lose changes: the rows
        // written at the member take the place of what its users changed there, and nothing would tell
        // that change, or a conflict, on the next run.
        var rowsDown = down.Values.Sum();
        var rowsUp = up.Values.Sum();
        if (rowsUp > 0)
        {
            counters.AddRange(await ReadCountersAsync(source, sourceTx, plans, group, member: null, cancellationToken));
        }

        await ApplyAsync(source, sourceTx, member, plans, up, p => p.StagingTable('U'), p => p.SourceName, p => p.HasIdentity,
            keepIdentityCounter: true, toSource, cancellationToken, atSource: true);
        if (withTime)
        {
            // For the other members these changes would seem to be from now, and win over later ones of theirs.
            foreach (var plan in plans.Where(p => up[p.Index] > 0))
            {
                await ExecAsync(source, sourceTx, SyncSql.NoteChangeTimes(plan, plan.StagingTable('U')), cancellationToken, toSource);
            }
        }

        if (conflicts.Count > 0)
        {
            await WriteConflictsAsync(source, sourceTx, group, member, conflicts, cancellationToken);
        }

        if (memberChanged || copied.Count > 0)
        {
            await WriteStateAsync(source, sourceTx, group.Id, member.Id, SyncSql.FromMember, memberVersion, rowsUp, cancellationToken);
        }

        await sourceTx.CommitAsync(cancellationToken);

        if (rowsDown > 0)
        {
            memberCounters.AddRange(await ReadCountersAsync(target, targetTx, plans, group, member, cancellationToken));
        }

        await ApplyAsync(target, targetTx, member, plans, down, p => p.StagingTable('D'), p => p.DestinationName, p => tables[p.Index].HasIdentity,
            keepIdentityCounter: true, toMember, cancellationToken);
        // A copied table's tracking is new on both sides; its mark has to be noted even if nothing else changed.
        if (sourceChanged || copied.Count > 0)
        {
            await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, sourceVersion, rowsDown, cancellationToken);
        }

        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        await targetTx.CommitAsync(cancellationToken);
        columns = await MakeNotNullAsync(target, group, member, columns, cancellationToken);
        return new Outcome(rowsDown, rowsUp, conflicts.Count, sourceVersion.Version, memberVersion.Version, plans, columns);
    }

    /// <summary>
    /// Finds rows of one table that both sides changed since the last run, decides which change wins,
    /// and drops the losing change from its staging table (after recording it for the conflict log).
    /// </summary>
    private static async Task<IReadOnlyList<ConflictRecord>> ResolveConflictsAsync(
        SyncGroup group, SyncTablePlan plan,
        SqlConnection source, SqlTransaction sourceTx, SqlConnection target, SqlTransaction targetTx,
        long lastUp, byte[] toMember, bool withTime, CancellationToken cancellationToken)
    {
        DataTable? sourceLoses = null;
        DataTable? memberLoses = null;
        var keyCount = plan.Keys.Count;
        await using (var command = Command(target, targetTx, SyncSql.ConflictQuery(plan, plan.StagingTable('D'), withTime)))
        {
            command.Parameters.Add(new SqlParameter("@last", SqlDbType.BigInt) { Value = lastUp });
            command.Parameters.Add(Binary("@exclude", toMember));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sourceDeleted = reader.GetBoolean(keyCount);
                var sourceTime = reader.IsDBNull(keyCount + 1) ? (DateTime?)null : reader.GetDateTime(keyCount + 1);
                var memberDeleted = reader.GetBoolean(keyCount + 2);
                var memberTime = reader.IsDBNull(keyCount + 3) ? (DateTime?)null : reader.GetDateTime(keyCount + 3);
                if (sourceDeleted && memberDeleted)
                {
                    continue; // Both deleted the row: same outcome either way.
                }

                var memberWins = group.ConflictPolicy switch
                {
                    SyncConflictPolicy.DestinationWins => true,
                    SyncConflictPolicy.LatestChangeWins => memberTime is not null && sourceTime is not null && memberTime > sourceTime,
                    _ => false,
                };
                var keys = memberWins ? sourceLoses ??= KeyTable(reader, keyCount) : memberLoses ??= KeyTable(reader, keyCount);
                var values = new object[keyCount];
                for (var i = 0; i < keyCount; i++)
                {
                    values[i] = reader.GetValue(i);
                }

                keys.Rows.Add(values);
            }
        }

        var records = new List<ConflictRecord>();
        if (memberLoses is not null)
        {
            // The member's change lost; it is waiting at the source to be applied there.
            records.AddRange(await DropLosersAsync(source, sourceTx, plan, plan.StagingTable('U'), memberLoses, winner: 'S', cancellationToken));
        }

        if (sourceLoses is not null)
        {
            // The source's change lost; it is waiting at the member.
            records.AddRange(await DropLosersAsync(target, targetTx, plan, plan.StagingTable('D'), sourceLoses, winner: 'M', cancellationToken));
        }

        return records;
    }

    private static DataTable KeyTable(SqlDataReader reader, int keyCount)
    {
        var table = new DataTable();
        for (var i = 0; i < keyCount; i++)
        {
            table.Columns.Add(reader.GetName(i), reader.GetFieldType(i));
        }

        return table;
    }

    private static async Task<IReadOnlyList<ConflictRecord>> DropLosersAsync(
        SqlConnection connection, SqlTransaction transaction, SyncTablePlan plan, string staging, DataTable keys, char winner, CancellationToken cancellationToken)
    {
        var losers = plan.LosersTable;
        await ExecAsync(connection, transaction,
            $"IF OBJECT_ID(N'tempdb..{losers}') IS NOT NULL DROP TABLE {losers};\n{SyncSql.CreateKeyTable(plan, losers)}", cancellationToken);
        using (var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = losers, BulkCopyTimeout = 0 })
        {
            foreach (DataColumn column in keys.Columns)
            {
                bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulk.WriteToServerAsync(keys, cancellationToken);
        }

        var records = new List<ConflictRecord>();
        await using (var command = Command(connection, transaction, SyncSql.LosingRows(plan, staging, losers)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                records.Add(new ConflictRecord(plan.DisplayName, reader.GetString(0), winner, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        await ExecAsync(connection, transaction, SyncSql.RemoveLosers(plan, staging, losers), cancellationToken);
        return records;
    }

    private static async Task WriteConflictsAsync(
        SqlConnection source, SqlTransaction transaction, SyncGroup group, SyncMember member, IReadOnlyList<ConflictRecord> conflicts, CancellationToken cancellationToken)
    {
        var table = new DataTable();
        table.Columns.Add("group_id", typeof(Guid));
        table.Columns.Add("member_id", typeof(Guid));
        table.Columns.Add("table_name", typeof(string));
        table.Columns.Add("row_key", typeof(string));
        table.Columns.Add("winner", typeof(string));
        table.Columns.Add("losing_operation", typeof(string));
        table.Columns.Add("losing_values", typeof(string));
        table.Columns.Add("detected_utc", typeof(DateTime));
        var now = DateTime.UtcNow;
        foreach (var conflict in conflicts)
        {
            table.Rows.Add(group.Id, member.Id, conflict.Table, conflict.RowKey, conflict.Winner.ToString(), conflict.LosingOperation,
                (object?)conflict.LosingValues ?? DBNull.Value, now);
        }

        using var bulk = new SqlBulkCopy(source, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = SyncSql.ConflictTable };
        foreach (DataColumn column in table.Columns)
        {
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await bulk.WriteToServerAsync(table, cancellationToken);
    }

    /// <summary>
    /// After a member's copy in a two-way group: records the version the copy was committed as, so every
    /// change made at the member since then travels to the source, and the rows just copied, which came
    /// from there, don't.
    /// </summary>
    private static async Task<long> NoteCopiedAsync(
        SqlConnection source, SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        var baseline = await ReadVersionAsync(target, null, plans, atMember: true, member.Database, last: null, cancellationToken);
        await using (var command = Command(target, null, SyncSql.ReadCopyMark(member.Id)))
        {
            if (await command.ExecuteScalarAsync(cancellationToken) is long committed)
            {
                baseline = baseline with { Version = committed };
            }
        }

        await WriteStateAsync(source, null, group.Id, member.Id, SyncSql.FromMember, baseline, 0, cancellationToken);
        await ExecAsync(target, null, SyncSql.DropCopyMark(member.Id), cancellationToken);
        return baseline.Version;
    }

    /// <summary>
    /// The identity counters of one side's tables, each with the end of the range this database gives out
    /// numbers from. <paramref name="member"/> is null for the source, whose range ends where the lowest of
    /// the members' begins.
    /// </summary>
    private static async Task<IReadOnlyList<IdentityCounter>> ReadCountersAsync(
        SqlConnection connection, SqlTransaction? transaction, IReadOnlyList<SyncTablePlan> plans, SyncGroup group, SyncMember? member, CancellationToken cancellationToken)
    {
        var tables = plans
            .Where(p => p.Source.IdentityColumn is { } identity && p.Columns.Contains(identity) && group.Members.All(m => m.Index <= IdentityRanges.MaxMembers(identity)))
            .Select(p => (Plan: p, Column: p.Source.IdentityColumn!, Table: member is null ? p.SourceName : p.DestinationName))
            .ToList();
        if (tables.Count == 0)
        {
            return [];
        }

        await using var command = Command(connection, transaction, SyncSql.ReadIdentities(tables.Count));
        for (var i = 0; i < tables.Count; i++)
        {
            command.Parameters.AddWithValue($"@table{i}", tables[i].Table);
        }

        var counters = new List<IdentityCounter>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        for (var i = 0; i < tables.Count; i++)
        {
            if (reader.IsDBNull(i))
            {
                continue; // The destination's own table, without an identity column.
            }

            var (plan, column, table) = tables[i];
            var value = reader.GetDecimal(i);
            decimal? upper = member is null
                ? group.Members.Select(m => IdentityRanges.ReseedValue(column, m.Index)).Where(v => v >= value).Select(v => (decimal?)v).Min()
                : IdentityRanges.IsInRange(column, member.Index, value) ? IdentityRanges.HighestValue(column, member.Index) : null;
            counters.Add(new IdentityCounter(plan, column, table, value, upper));
        }

        return counters;
    }

    /// <summary>
    /// Before a two-way run: brings back identity counters that are in another database's range, where a run
    /// that was cut off (the agent killed, a server gone) can leave them. Two databases would give out the
    /// same numbers otherwise.
    /// </summary>
    private static async Task KeepIdentityRangesAsync(
        SqlConnection source, SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        var strays = (await ReadCountersAsync(target, null, plans, group, member, cancellationToken)).Where(c => c.Upper is null).Select(c => c.Plan).ToList();
        await ReseedAsync(target, null, member, strays, cancellationToken);
        foreach (var counter in await ReadCountersAsync(source, null, plans, group, member: null, cancellationToken))
        {
            if (group.Members.Any(m => counter.Value > IdentityRanges.ReseedValue(counter.Column, m.Index) && counter.Value <= IdentityRanges.HighestValue(counter.Column, m.Index)))
            {
                var upper = group.Members.Min(m => IdentityRanges.ReseedValue(counter.Column, m.Index));
                if (await RestoreCounterAsync(source, counter.Table, counter.Column, before: null, upper, unlessMember: true, cancellationToken))
                {
                    throw new SyncSetupException(
                        $"{counter.Plan.DisplayName} has used up its {counter.Column.TypeName} identity numbers at the source: the ones after {upper.ToString(CultureInfo.InvariantCulture)} belong to the destinations, " +
                        "so new rows there would get numbers that are used elsewhere. Change the column to bigint, and copy the data again with the tables recreated.");
                }
            }
        }
    }

    /// <summary>
    /// After a two-way run that was undone: puts back identity counters its rows moved into another database's
    /// range. As far as possible: the server may be the reason the run failed, and the next run looks again.
    /// </summary>
    private async Task RestoreCountersAsync(
        IReadOnlyDictionary<Guid, ServerRegistration> servers, Guid serverId, string database, IReadOnlyList<IdentityCounter> counters)
    {
        var bounded = counters.Where(c => c.Upper is not null).ToList();
        if (bounded.Count == 0)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var connection = await OpenAsync(servers, serverId, database, "database", timeout.Token);
            foreach (var counter in bounded)
            {
                await RestoreCounterAsync(connection, counter.Table, counter.Column, counter.Value, counter.Upper!.Value, unlessMember: false, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or OperationCanceledException or SyncSetupException)
        {
            // The next run's check does it.
        }
    }

    /// <returns>True when there are no numbers left up to <paramref name="upper"/> (only without <paramref name="before"/>).</returns>
    private static async Task<bool> RestoreCounterAsync(
        SqlConnection connection, string table, SyncColumn column, decimal? before, decimal upper, bool unlessMember, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, SyncSql.RestoreIdentity(table, column.Name, unlessMember));
        command.Parameters.Add(new SqlParameter("@before", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = (object?)before ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@upper", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = upper });
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    /// <summary>
    /// Column changes that wait for rows from the source only do so while there are rows to come: without
    /// any, it's the destination's own rows that don't fit, and the person has to look at them.
    /// </summary>
    private static void ThrowIfStillWaiting(ColumnWork columns, bool sourceChanged)
    {
        if (columns.Waiting is { } waiting && !sourceChanged)
        {
            throw new SyncSetupException(waiting);
        }
    }

    /// <summary>
    /// Moves the identity counters of a two-way member's tables into the member's own range, so rows
    /// inserted there never get a number used elsewhere.
    /// </summary>
    private static async Task ReseedAsync(
        SqlConnection target, SqlTransaction? transaction, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        foreach (var plan in plans)
        {
            if (plan.Source.IdentityColumn is not { } identity || !plan.Columns.Contains(identity))
            {
                continue;
            }

            if (member.Index > IdentityRanges.MaxMembers(identity))
            {
                throw new SyncSetupException(
                    $"{plan.DisplayName} has an {identity.TypeName} identity column, which has room for the identity ranges of {IdentityRanges.MaxMembers(identity)} destinations; this is destination number {member.Index}.");
            }

            var low = IdentityRanges.ReseedValue(identity, member.Index);
            var column = TSql.QuoteName(identity.Name);
            await using var command = Command(target, transaction,
                $"""
                IF IDENT_CURRENT({TSql.Literal(plan.DestinationName)}) IS NOT NULL
                BEGIN
                    DECLARE @reseed numeric(38, 0) = ISNULL((SELECT MAX({column}) FROM {plan.DestinationName} WHERE {column} > @low AND {column} <= @high), @low);
                    DBCC CHECKIDENT ({TSql.Literal(plan.DestinationName)}, RESEED, @reseed) WITH NO_INFOMSGS;
                END;
                """);
            command.Parameters.Add(new SqlParameter("@low", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = low });
            command.Parameters.Add(new SqlParameter("@high", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = IdentityRanges.HighestValue(identity, member.Index) });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Reads the source's tables as <paramref name="member"/> gets them (with its own row filters), checks
    /// them, and orders them parents first.
    /// </summary>
    private static async Task<IReadOnlyList<SyncTablePlan>> LoadPlansAsync(SqlConnection source, SyncGroup group, SyncMember member, CancellationToken cancellationToken)
    {
        if (group.Tables.Count == 0)
        {
            throw new SyncSetupException("The sync group has no tables.");
        }

        var tables = group.TablesFor(member);
        var names = tables.Select(t => (t.Schema, t.Table)).ToList();
        var schemas = await SyncSchemaReader.ReadAsync(source, names, cancellationToken: cancellationToken);
        var plans = new List<SyncTablePlan>();
        for (var i = 0; i < tables.Count; i++)
        {
            var selection = tables[i];
            var schema = schemas.FirstOrDefault(s => selection.IsSameTable(s.Schema, s.Name))
                         ?? throw new SyncSetupException($"Table {selection.QualifiedName} no longer exists in {group.SourceDatabase}.");
            if (schema.Problem(group.Direction) is { } problem)
            {
                throw new SyncSetupException($"{selection.QualifiedName}: {problem}");
            }

            if (group.IsTwoWay && selection.IsFiltered)
            {
                throw new SyncSetupException($"{selection.QualifiedName}: two-way sync can't filter rows or columns.");
            }

            plans.Add(new SyncTablePlan { Source = schema, Selection = selection, Index = i });
        }

        var dependencies = await SyncSchemaReader.ReadDependenciesAsync(source, names, cancellationToken: cancellationToken);
        return SyncTableOrder.ParentsFirst(plans, p => (p.Source.Schema, p.Source.Name), dependencies);
    }

    /// <summary>
    /// Checks that every destination table has the columns the engine writes, and returns the tables by the plans' indexes.
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, MemberTable>> CheckMemberTablesAsync(
        SqlConnection target, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        var names = plans.Select(p => (p.Selection.EffectiveDestinationSchema, p.Selection.EffectiveDestinationTable)).ToList();
        var schemas = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);
        var tables = new Dictionary<int, MemberTable>();
        foreach (var plan in plans)
        {
            var schema = plan.Selection.EffectiveDestinationSchema;
            var table = plan.Selection.EffectiveDestinationTable;
            var destination = schemas.FirstOrDefault(s =>
                                  string.Equals(s.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(s.Name, table, StringComparison.OrdinalIgnoreCase))
                              ?? throw new SyncReinitializationRequiredException(
                                  $"Table {schema}.{table} is missing in {member.Database}. Copy the data again to recreate it.");
            foreach (var column in plan.Columns)
            {
                if (destination.Find(column.Name) is not { IsCopied: true })
                {
                    throw new SyncReinitializationRequiredException(
                        $"{member.Database}'s copy of {plan.DisplayName} has no column {column.Name}. The table was probably changed at the source; copy the data again with the tables recreated.");
                }
            }

            tables[plan.Index] = new MemberTable(destination,
                destination.IdentityColumn is { } id && plan.Columns.Any(c => string.Equals(c.Name, id.Name, StringComparison.OrdinalIgnoreCase)));
        }

        return tables;
    }

    /// <summary>
    /// Makes the destination's tables follow the column changes at the source since the last run, in
    /// one transaction before the run's own: new columns are added (and filled in by the run), changed
    /// ones altered, renamed ones renamed and dropped ones dropped. What can't be followed that way, such
    /// as a new primary key, still needs a new copy. <paramref name="copying"/>: the run copies every
    /// row anyway, so nothing needs filling in; <paramref name="fresh"/>: the tables were just created
    /// from the source's, so what was recorded about them no longer applies.
    /// </summary>
    private async Task<ColumnWork> ReconcileAsync(
        SqlConnection source, SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, bool copying, bool fresh, CancellationToken cancellationToken)
    {
        await ExecAsync(target, null, SyncSql.AddColumnRecord, cancellationToken);
        string? recorded;
        await using (var command = Command(target, null, SyncSql.ReadColumnRecord))
        {
            AddStateKey(command, group.Id, member.Id, SyncSql.FromSource);
            recorded = await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        var known = fresh ? null : SyncKnownColumns.Parse(recorded);
        async Task RecordAsync(SqlTransaction? transaction, SyncKnownColumns columns)
        {
            var text = columns.Serialize();
            await WriteColumnRecordAsync(target, transaction, group, member, text == recorded ? null : text, cancellationToken);
            recorded = text;
        }

        var names = plans.Select(p => (p.Selection.EffectiveDestinationSchema, p.Selection.EffectiveDestinationTable)).ToList();
        var destinations = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);

        // Tables added to the group, given a new row filter or gone at the destination are copied whole
        // by this run; the ones that don't exist yet are created first. As before a first copy, the foreign keys,
        // check constraints and schema-bound modules the agent made on them go first: a destination's own filter on
        // a parent table would otherwise make its deletes fail on the key from a child table, run after run. The
        // objects pass after the run, which copies force, makes them again where they still apply.
        var copies = copying ? [] : SyncTableRefresh.Find(plans, known, destinations);
        if (copies.Count > 0)
        {
            // Once a missing table is made again it looks like one that has its rows, so if this run fails after
            // that, the next one has to find it unknown and copy it.
            if (copies.Where(c => c.Reason == SyncTableCopyReason.Missing).Select(c => c.Plan).ToList() is { Count: > 0 } missing)
            {
                known = known!.Without(missing);
                await RecordAsync(null, known);
            }

            await _objects.PrepareForCopyAsync(source, target, group, member, copies.Select(c => c.Plan).ToList(), cancellationToken);
            await PrepareMemberAsync(target, group, member, copies.Select(c => c.Plan).ToList(), recreateTables: false, cancellationToken);
            destinations = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);
        }

        var definitionsVisible = known is null || await SyncObjectReader.CanReadDefinitionsAsync(source, null, cancellationToken);
        var comparison = SyncColumnPlanner.Compare(plans, destinations, known, member.Database, definitionsVisible);
        if (comparison.CopyRequired is { } reason)
        {
            throw new SyncReinitializationRequiredException(reason);
        }

        // A new computed column or default may use a function that is new too.
        if (!copying && comparison.Tables.Any(t => t.Changes.Any(c => c.Kind != SyncColumnChangeKind.Fill && c.Source is { } s &&
                (s.IsComputed || s.DefaultDefinition?.Contains("].[", StringComparison.Ordinal) == true))))
        {
            await _objects.PrepareForColumnsAsync(source, target, group, member, plans, cancellationToken);
        }

        var script = new SyncColumnScript();
        string? waiting = null, notYet = null;
        if (comparison.ChangesTables)
        {
            // What the run still has to fill in is noted as unknown, in the same transaction, until it has.
            Func<SqlTransaction, Task>? noteUnfilled = copying ? null
                : transaction => RecordAsync(transaction, (known ?? comparison.Known).WithoutFilled(comparison.Tables));
            try
            {
                script = await RunColumnScriptAsync(target, group, member, comparison, noteUnfilled, cancellationToken);
            }
            catch (SqlException ex) when (IsUnfitData(ex) && comparison.Conversions.Any())
            {
                // The destination's rows don't fit the new definitions. When all of them are replaced they don't have
                // to; otherwise the changes that made the source's rows fit are probably among this run's.
                if (!copying)
                {
                    var problem = CantFollow(string.Join("; ", comparison.Conversions.Select(c => c.Description)), ex);
                    waiting = problem + "Change the rows there, or copy the data again.";
                    notYet = problem + "If that keeps failing, change the rows there, or copy the data again.";
                }

                comparison = copying ? comparison.ReplaceConverted() : comparison.Postpone();
                try
                {
                    script = comparison.ChangesTables
                        ? await RunColumnScriptAsync(target, group, member, comparison, noteUnfilled, cancellationToken)
                        : script;
                }
                catch (SqlException again) when (again.Number is not (1205 or 1222 or -2) && !cancellationToken.IsCancellationRequested)
                {
                    throw new SyncSetupException(CantFollow(Describe(comparison), again) + "Fix the problem, or copy the data again with the tables recreated.");
                }
            }
            catch (SqlException ex) when (ex.Number is not (1205 or 1222 or -2) && !cancellationToken.IsCancellationRequested)
            {
                // Not for good: whatever is in the way can be put right, and the next run tries again.
                throw new SyncSetupException(CantFollow(Describe(comparison), ex) + "Fix the problem, or copy the data again with the tables recreated.");
            }
        }

        string Describe(SyncColumnComparison changes) => string.Join("; ", changes.Tables.SelectMany(t => t.Changes).Select(c => c.Description));
        string CantFollow(string changes, SqlException ex) =>
            $"{member.Database} couldn't follow the column changes at the source ({changes}): {SyncEngine.Describe(ex)} Nothing was changed, and the sync tries again on its next run. ";

        var record = comparison.Known.Serialize();
        var filled = copying ? [] : comparison.Tables
            .Where(t => !copies.Any(c => c.Plan.Index == t.Plan.Index))
            .SelectMany(t => t.Changes.Where(c => c.Kind == SyncColumnChangeKind.Fill).Select(c => c.Description));
        return new ColumnWork(comparison.Tables, record == recorded ? null : record,
            [.. copies.Select(c => c.Description), .. script.Changes, .. filled, .. notYet is null ? [] : new[] { notYet }], script.ObjectsDropped, copying, copies, waiting);
    }

    /// <summary>
    /// Errors that say a table's rows don't fit a changed column or its index: text that would be cut off or
    /// isn't a number or a date, a number out of range, a duplicate value.
    /// </summary>
    private static bool IsUnfitData(SqlException exception) =>
        exception.Number is 2628 or 8152 or 220 or 232 or 235 or 236 or 241 or 242 or 244 or 245 or 248 or 257 or 295 or 296 or 8114 or 8115 or 8169 or 1505;

    /// <summary>
    /// Makes column changes at the destination in one transaction, with <paramref name="note"/> writing down
    /// what's left to do in the same one.
    /// </summary>
    private static async Task<SyncColumnScript> RunColumnScriptAsync(
        SqlConnection target, SyncGroup group, SyncMember member, SyncColumnComparison comparison, Func<SqlTransaction, Task>? note, CancellationToken cancellationToken)
    {
        var tables = comparison.Tables.Where(t => t.ChangesTable).Select(t => (t.Destination.Schema, t.Destination.Name)).ToList();
        var dependents = await SyncColumnDependentReader.ReadAsync(target, tables, cancellationToken: cancellationToken);
        var catalog = await SyncObjectReader.ReadAsync(target, tables, cancellationToken);
        var records = await SyncObjectReader.ReadRecordsAsync(target, group.Id, member.Id, cancellationToken);
        var script = SyncColumnPlanner.Script(comparison, dependents, catalog, records, member.Database);
        if (script.Problem is { } problem)
        {
            throw new SyncSetupException(problem);
        }

        await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        foreach (var statement in script.Statements)
        {
            await ExecAsync(target, transaction, statement, cancellationToken);
        }

        if (note is not null)
        {
            await note(transaction);
        }

        await transaction.CommitAsync(cancellationToken);
        return script;
    }

    /// <summary>Copies the values of columns a destination just got from the source, inside the run's transactions.</summary>
    private static async Task FillAsync(
        SqlConnection source, SqlTransaction sourceTx, SqlConnection target, SqlTransaction targetTx, ColumnWork columns, byte[] context,
        CancellationToken cancellationToken)
    {
        foreach (var (plan, fill) in columns.Fill)
        {
            await ExecAsync(target, targetTx,
                $"IF OBJECT_ID(N'tempdb..{plan.FillTable}') IS NOT NULL DROP TABLE {plan.FillTable};\n{SyncSql.CreateFillTable(plan, fill, plan.FillTable)}", cancellationToken);
            await CopyRowsAsync(source, sourceTx, SyncSql.FillQuery(plan, fill), null, target, targetTx, plan.FillTable, SqlBulkCopyOptions.KeepNulls, cancellationToken);
            await ExecAsync(target, targetTx, SyncSql.ApplyFill(plan, fill, plan.FillTable), cancellationToken, context);
        }
    }

    private static async Task WriteColumnRecordAsync(
        SqlConnection target, SqlTransaction? transaction, SyncGroup group, SyncMember member, string? record, CancellationToken cancellationToken)
    {
        if (record is null)
        {
            return;
        }

        await using var command = Command(target, transaction, SyncSql.WriteColumnRecord);
        AddStateKey(command, group.Id, member.Id, SyncSql.FromSource);
        command.Parameters.Add(new SqlParameter("@columns", SqlDbType.NVarChar, -1) { Value = record });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Makes NOT NULL the columns that had to allow nulls until every row had a value: new ones that were
    /// filled in, and changed ones whose empty rows this run updated. If a row still has no value (somebody
    /// added it at a two-way destination meanwhile), the column keeps allowing nulls; that doesn't stop the sync.
    /// </summary>
    private static async Task<ColumnWork> MakeNotNullAsync(
        SqlConnection target, SyncGroup group, SyncMember member, ColumnWork columns, CancellationToken cancellationToken)
    {
        var tables = columns.Tables.Where(t => t.MakeNotNull.Count > 0).ToList();
        if (tables.Count == 0)
        {
            return columns;
        }

        try
        {
            var current = await SyncSchemaReader.ReadAsync(target, tables.Select(t => (t.Destination.Schema, t.Destination.Name)).ToList(), cancellationToken: cancellationToken);
            var changes = new List<SyncTableColumnChanges>();
            foreach (var table in tables)
            {
                if (current.FirstOrDefault(s => s.Is(table.Destination.Schema, table.Destination.Name)) is not { } schema)
                {
                    continue;
                }

                var withNulls = new List<string>();
                foreach (var column in table.MakeNotNull.Where(c => schema.Find(c.Name) is { IsNullable: true }))
                {
                    await using var command = Command(target, null,
                        $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {table.TableName} WHERE {TSql.QuoteName(column.Name)} IS NULL) THEN 1 ELSE 0 END;");
                    if (await command.ExecuteScalarAsync(cancellationToken) is 1)
                    {
                        withNulls.Add(column.Name);
                    }
                }

                if (SyncColumnPlanner.NotNullChanges(table, schema, withNulls) is { Changes.Count: > 0 } change)
                {
                    changes.Add(change);
                }
            }

            if (changes.Count > 0)
            {
                var script = await RunColumnScriptAsync(target, group, member, new SyncColumnComparison { Tables = changes }, note: null, cancellationToken);
                return columns with { ObjectsDropped = columns.ObjectsDropped || script.ObjectsDropped };
            }
        }
        catch (Exception ex) when (ex is SqlException or SyncSetupException or OperationCanceledException)
        {
            // Left allowing nulls: the rows are right, and the run is done.
        }

        return columns;
    }

    /// <summary>Runs the same idempotent T-SQL the wizards show, so a destination is ready even if it changed since.</summary>
    private static async Task PrepareMemberAsync(
        SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, bool recreateTables, CancellationToken cancellationToken)
    {
        foreach (var plan in plans)
        {
            if (SyncScriptBuilder.DestinationColumns(plan.Source, plan.Selection).FirstOrDefault(c => c is { IsComputed: true, ComputedDefinition: null }) is { } unreadable)
            {
                throw new SyncSetupException($"The Sync Agent's sign-in can't read how the computed column {unreadable.Name} of {plan.DisplayName} is made. Give it VIEW DEFINITION on the source database.");
            }
        }

        var request = new SyncDestinationRequest
        {
            Server = new ScriptTarget(member.ServerId, member.Database, target.DataSource),
            Database = member.Database,
            Tables = plans.Select(p => new SyncDestinationTable(p.Source, p.Selection)).ToList(),
            Initialization = SyncInitialization.CopyData, // The tables it's asked for are the ones to have, however the member started.
            ExistingTables = recreateTables ? ExistingTableAction.DropAndRecreate : ExistingTableAction.Keep,
            Direction = group.Direction,
            RetentionDays = group.RetentionDays,
        };
        foreach (var step in SyncScriptBuilder.PrepareDestination(request))
        {
            await ExecAsync(target, null, step.Sql, cancellationToken);
        }
    }

    /// <summary>
    /// Reads a database's current Change Tracking position and checks that every table still has the
    /// changes since <paramref name="last"/>.
    /// </summary>
    /// <param name="copied">Tables the run copies whole: what they missed doesn't matter.</param>
    /// <param name="suspects">
    /// Gets the tables that may have been emptied with TRUNCATE TABLE since <paramref name="last"/>: they were altered, and
    /// where nothing was changed in the whole database since a table's tracking began, that looks the same.
    /// </param>
    /// <param name="emptied">
    /// Gets the tables that were certainly emptied that way, for a run that can copy them whole; without it (two-way),
    /// they stop the sync.
    /// </param>
    private static async Task<Position> ReadVersionAsync(
        SqlConnection connection, SqlTransaction? transaction, IReadOnlyList<SyncTablePlan> plans, bool atMember,
        string memberDatabase, Position? last, CancellationToken cancellationToken, IReadOnlySet<int>? copied = null,
        List<SyncTablePlan>? suspects = null, List<SyncTablePlan>? emptied = null)
    {
        await using var command = Command(connection, transaction, SyncSql.ReadVersions(plans.Count));
        for (var i = 0; i < plans.Count; i++)
        {
            command.Parameters.AddWithValue($"@table{i}", atMember ? plans[i].DestinationName : plans[i].SourceName);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.IsDBNull(0))
        {
            throw new SyncSetupException($"Change Tracking is off in {connection.Database}. Run the setup again to turn it on.");
        }

        var current = reader.GetInt64(0);
        var marks = new string[plans.Count];
        var previousMarks = TrackingMark.Parse(last?.Tracking);
        for (var i = 0; i < plans.Count; i++)
        {
            var name = atMember ? $"{plans[i].Selection.EffectiveDestinationSchema}.{plans[i].Selection.EffectiveDestinationTable}" : plans[i].DisplayName;
            const int minimum = 2, mark = 3, start = 4, changed = 5;
            if (i > 0 && !await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("The version check returned too few rows.");
            }

            if (reader.IsDBNull(minimum))
            {
                throw new SyncSetupException($"Change Tracking is off for {name} in {connection.Database}. Run the setup again to turn it on.");
            }

            // Without permission to see the internal table the mark is missing; the version checks still apply.
            var id = reader.IsDBNull(mark) ? "" : reader.GetInt32(mark).ToString(CultureInfo.InvariantCulture);
            var began = reader.IsDBNull(start) ? (long?)null : reader.GetInt64(start);
            var modified = reader.IsDBNull(changed) ? null : reader.GetDateTime(changed).ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            marks[i] = id.Length == 0 || began is null ? id
                : began == current && modified is not null ? string.Create(CultureInfo.InvariantCulture, $"{id}:{began}:{modified}")
                : string.Create(CultureInfo.InvariantCulture, $"{id}:{began}");
            if (last is null || copied?.Contains(plans[i].Index) == true)
            {
                continue;
            }

            if (id.Length > 0 && previousMarks is not null)
            {
                if (!previousMarks.TryGetValue(id, out var before))
                {
                    throw new SyncReinitializationRequiredException(atMember
                        ? $"Change Tracking for {name} in {memberDatabase} was turned off and on again, so the changes made there while it was off weren't recorded. Copy the data again."
                        : $"Change Tracking for {name} at the source was turned off and on again since {memberDatabase} was last synced, so the changes made while it was off weren't recorded. Copy the data again.");
                }

                if (before.Began is { } recorded ? recorded != began : began > last.Version)
                {
                    (emptied ?? throw Emptied(plans[i], memberDatabase, atMember)).Add(plans[i]);
                    continue;
                }

                if (before.Modified is not null && before.Modified != modified)
                {
                    suspects?.Add(plans[i]);
                }
            }

            if (reader.GetInt64(minimum) > last.Version)
            {
                throw new SyncReinitializationRequiredException(atMember
                    ? $"{memberDatabase}'s changes to {name} weren't sent to the source for longer than {memberDatabase} keeps them, so they are gone. Copy the data again."
                    : $"{memberDatabase} wasn't synced for longer than the source keeps its changes, so the changes to {name} it missed are gone. Copy the data again.");
            }
        }

        if (last is not null && current < last.Version)
        {
            throw new SyncReinitializationRequiredException(atMember
                ? $"{memberDatabase}'s change history is older than what the source already received from it (was {memberDatabase} restored from a backup?). Copy the data again."
                : $"The source's change history is older than what {memberDatabase} already received (was the source restored from a backup?). Copy the data again.");
        }

        return new Position(current, string.Join(',', marks));
    }

    private static SyncReinitializationRequiredException Emptied(SyncTablePlan plan, string memberDatabase, bool atMember) => new(atMember
        ? $"{plan.Selection.EffectiveDestinationSchema}.{plan.Selection.EffectiveDestinationTable} in {memberDatabase} was emptied with TRUNCATE TABLE, which SQL Server doesn't record as a change, so the source still has the rows. Copy the data again."
        : $"{plan.DisplayName} was emptied with TRUNCATE TABLE at the source, which SQL Server doesn't record as a change, so {memberDatabase} still has the old rows. Copy the data again.");

    private static async Task<bool> HasUnchangedRowAsync(
        SqlConnection connection, SqlTransaction transaction, SyncTablePlan plan, long last, byte[]? exclude, bool atMember, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, SyncSql.HasUnchangedRow(plan, atMember));
        command.Parameters.Add(new SqlParameter("@last", SqlDbType.BigInt) { Value = last });
        command.Parameters.Add(Binary("@exclude", exclude));
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    private static async Task<bool> HasLeftRowsAsync(
        SqlConnection connection, SqlTransaction transaction, SyncTablePlan plan, string staging, long last, bool atSource, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, SyncSql.CountLeftRows(plan, staging, atSource));
        command.Parameters.Add(new SqlParameter("@last", SqlDbType.BigInt) { Value = last });
        return await command.ExecuteScalarAsync(cancellationToken) is > 0L;
    }

    private static async Task<Position?> ReadStateAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid groupId, Guid memberId, string direction, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, SyncSql.ReadState);
        AddStateKey(command, groupId, memberId, direction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new Position(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    private static async Task WriteStateAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid groupId, Guid memberId, string direction, Position position, long rows,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, SyncSql.WriteState);
        AddStateKey(command, groupId, memberId, direction);
        command.Parameters.Add(new SqlParameter("@version", SqlDbType.BigInt) { Value = position.Version });
        command.Parameters.Add(new SqlParameter("@tracking", SqlDbType.VarChar, -1) { Value = (object?)position.Tracking ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@rows", SqlDbType.BigInt) { Value = rows });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddStateKey(SqlCommand command, Guid groupId, Guid memberId, string direction)
    {
        command.Parameters.Add(new SqlParameter("@group", SqlDbType.UniqueIdentifier) { Value = groupId });
        command.Parameters.Add(new SqlParameter("@member", SqlDbType.UniqueIdentifier) { Value = memberId });
        command.Parameters.Add(new SqlParameter("@direction", SqlDbType.Char, 1) { Value = direction });
    }

    /// <summary>Creates a staging table on one side and fills it with the other side's changes.</summary>
    private static async Task<long> StageAsync(
        SqlConnection from, SqlTransaction fromTx, string query, long last, byte[]? exclude,
        SqlConnection to, SqlTransaction toTx, SyncTablePlan plan, string staging, CancellationToken cancellationToken, SyncTableSchema? types = null)
    {
        await ExecAsync(to, toTx, $"IF OBJECT_ID(N'tempdb..{staging}') IS NOT NULL DROP TABLE {staging};\n{SyncSql.CreateStagingTable(plan, staging, types)}", cancellationToken);
        return await CopyRowsAsync(from, fromTx, query, command =>
        {
            command.Parameters.Add(new SqlParameter("@last", SqlDbType.BigInt) { Value = last });
            command.Parameters.Add(Binary("@exclude", exclude));
        }, to, toTx, staging, SqlBulkCopyOptions.KeepNulls, cancellationToken);
    }

    /// <summary>
    /// Stages a whole table for a destination that gets it again: every source row, plus the
    /// destination's rows the source doesn't have, as deletes. Applying it like ordinary changes
    /// leaves the destination's copy just like the source's, without emptying it first.
    /// </summary>
    private static async Task<long> StageCopyAsync(
        SqlConnection source, SqlTransaction sourceTx, SqlConnection target, SqlTransaction targetTx, SyncTablePlan plan, string staging,
        CancellationToken cancellationToken)
    {
        await ExecAsync(target, targetTx, $"IF OBJECT_ID(N'tempdb..{staging}') IS NOT NULL DROP TABLE {staging};\n{SyncSql.CreateStagingTable(plan, staging)}", cancellationToken);
        var rows = await CopyRowsAsync(source, sourceTx, SyncSql.CopyQuery(plan), null, target, targetTx, staging, SqlBulkCopyOptions.KeepNulls, cancellationToken);
        await using var command = Command(target, targetTx, SyncSql.StageMissingRows(plan, staging));
        return rows + await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> CopyRowsAsync(
        SqlConnection from, SqlTransaction? fromTx, string query, Action<SqlCommand>? parameters,
        SqlConnection to, SqlTransaction? toTx, string destination, SqlBulkCopyOptions options, CancellationToken cancellationToken)
    {
        await using var command = Command(from, fromTx, query);
        parameters?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        using var bulk = new SqlBulkCopy(to, options, toTx)
        {
            DestinationTableName = destination,
            BulkCopyTimeout = 0,
            EnableStreaming = true,
        };
        for (var i = 0; i < reader.FieldCount; i++)
        {
            bulk.ColumnMappings.Add(reader.GetName(i), reader.GetName(i));
        }

        await bulk.WriteToServerAsync(reader, cancellationToken);
        return bulk.RowsCopied64;
    }

    /// <summary>
    /// Applies staged changes: deletes children first, then updates and inserts parents first. A step that
    /// a foreign key or a unique value blocks waits for the others, which may clear the way: orders moved to
    /// another customer before the customer is deleted, a deleted customer's e-mail address given to another.
    /// Tables that point at each other can still block each other's new rows; those go in without the
    /// references first and get them afterwards. If nothing helps, the run fails with SQL Server's reason.
    /// </summary>
    private static async Task ApplyAsync(
        SqlConnection connection, SqlTransaction transaction, SyncMember member, IReadOnlyList<SyncTablePlan> plans, IReadOnlyDictionary<int, long> staged,
        Func<SyncTablePlan, string> staging, Func<SyncTablePlan, string> target, Func<SyncTablePlan, bool> hasIdentity,
        bool keepIdentityCounter, byte[] context, CancellationToken cancellationToken, bool atSource = false)
    {
        var withChanges = plans.Where(p => staged.GetValueOrDefault(p.Index) > 0).ToList();
        var deletes = Enumerable.Reverse(withChanges).Select(p => new ApplyStep(p, SyncSql.ApplyDeletes(p, staging(p), target(p)))).ToList();
        var steps = new List<ApplyStep>();
        foreach (var plan in withChanges)
        {
            if (SyncSql.ApplyUpdates(plan, staging(plan), target(plan)) is { } update)
            {
                steps.Add(new ApplyStep(plan, update));
            }

            steps.Add(new ApplyStep(plan, SyncSql.ApplyInserts(plan, staging(plan), target(plan), hasIdentity(plan), keepIdentityCounter), Inserts: true));
        }

        if (steps.Count > 0 && await DeletesCascadeAsync())
        {
            // Rows moved to another parent have to be there before the old parent goes: it would take them with it, and
            // what hangs below them, which nothing brings back.
            var waiting = steps;
            for (var before = waiting.Count + 1; waiting.Count > 0 && waiting.Count < before;)
            {
                before = waiting.Count;
                (waiting, _) = await TryAsync(waiting);
            }

            // If one still waits, the deletes may take a row along after all; running them all again brings it back.
            if (waiting.Count == 0)
            {
                steps = waiting;
            }
        }

        steps = [.. deletes, .. steps];
        while (steps.Count > 0)
        {
            var (blocked, reason) = await TryAsync(steps);
            if (blocked.Count == steps.Count && !await InsertWithoutReferencesAsync(blocked))
            {
                ExceptionDispatchInfo.Throw(reason!);
            }

            steps = blocked;
        }

        async Task<bool> DeletesCascadeAsync()
        {
            await using var command = Command(connection, transaction, "SELECT TOP (1) 1 FROM sys.foreign_keys WHERE delete_referential_action = 1;");
            return await command.ExecuteScalarAsync(cancellationToken) is 1;
        }

        async Task<(List<ApplyStep> Blocked, SqlException? Reason)> TryAsync(List<ApplyStep> tried)
        {
            var blocked = new List<ApplyStep>();
            SqlException? reason = null;
            foreach (var step in tried)
            {
                try
                {
                    await ExecAsync(connection, transaction, step.Sql, cancellationToken, context);
                }
                catch (SqlException ex) when (ex.Number is 547 or 2601 or 2627)
                {
                    // Only the statement was undone; the transaction goes on.
                    blocked.Add(step);
                    reason ??= ex;
                }
                catch (SqlException ex) when (ex.Number == 515 || IsUnfitData(ex))
                {
                    throw await DoesNotFitAsync(step.Plan, ex);
                }
            }

            return (blocked, reason);
        }

        // Every run would fail the same way, both ways, so it has to say what to put right.
        async Task<SyncSetupException> DoesNotFitAsync(SyncTablePlan plan, SqlException ex)
        {
            if (!atSource)
            {
                return new SyncSetupException($"A row of {plan.DisplayName} doesn't fit the table in {member.Database}: {ex.Message} " +
                                              "If the two tables differ, copy the data again with the tables recreated.");
            }

            string? rows = null;
            if (ex.Number == 515 && SyncSql.RowsWithoutValue(plan, staging(plan)) is { } query)
            {
                await using var command = Command(connection, transaction, query);
                rows = await command.ExecuteScalarAsync(cancellationToken) as string;
            }

            return new SyncSetupException($"A row of {plan.DisplayName} changed in {member.Database} doesn't fit the source's table: {ex.Message} " +
                                          $"Correct it in {member.Database}{(rows is null ? string.Empty : $" (rows without a value: {rows})")}, and the sync goes on with its next run.");
        }

        // Replaces the blocked inserts that can leave their references to other rows out for now.
        async Task<bool> InsertWithoutReferencesAsync(List<ApplyStep> blocked)
        {
            var changed = false;
            for (var i = blocked.Count - 1; i >= 0; i--)
            {
                var plan = blocked[i].Plan;
                if (!blocked[i].Inserts)
                {
                    continue;
                }

                var references = new List<string>();
                await using (var command = Command(connection, transaction, SyncSql.NullableForeignKeyColumns))
                {
                    command.Parameters.AddWithValue("@table", target(plan));
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        references.Add(reader.GetString(0));
                    }
                }

                references.RemoveAll(r => !plan.DataColumns.Any(c => string.Equals(c.Name, r, StringComparison.OrdinalIgnoreCase)));
                if (references.Count == 0)
                {
                    continue;
                }

                blocked[i] = new ApplyStep(plan, SyncSql.ApplyInserts(plan, staging(plan), target(plan), hasIdentity(plan), keepIdentityCounter, references));
                blocked.Add(new ApplyStep(plan, SyncSql.ApplyUpdates(plan, staging(plan), target(plan))!));
                changed = true;
            }

            return changed;
        }
    }

    private async Task<SqlConnection> OpenAsync(
        IReadOnlyDictionary<Guid, ServerRegistration> servers, Guid serverId, string database, string role, CancellationToken cancellationToken)
    {
        if (!servers.TryGetValue(serverId, out var server))
        {
            throw new SyncSetupException($"The {role}'s server isn't known to the Sync Engine any more. Remove the sync and set it up again.");
        }

        var connection = connections.Create(server, database);
        try
        {
            await connection.OpenAsync(cancellationToken);
            // The mark lets copies of triggers at two-way destinations skip the changes the engine applies.
            await ExecAsync(connection, null, $"SET XACT_ABORT OFF; SET LOCK_TIMEOUT {LockTimeoutMilliseconds}; {SyncObjectSql.SetSessionContext}", cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken cancellationToken, byte[]? context = null)
    {
        await using var command = Command(connection, transaction, sql);
        if (context is not null)
        {
            command.Parameters.Add(Binary("@context", context));
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql) =>
        new(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };

    private static SqlParameter Binary(string name, byte[]? value) =>
        new(name, SqlDbType.VarBinary, 128) { Value = (object?)value ?? DBNull.Value };

    private static SyncReinitializationRequiredException NotCopiedYet(SyncMember member) =>
        new($"{member.Database} hasn't received its first copy of the data yet.");

    /// <summary>
    /// Brings the destination's copied objects up to date after a successful run. A problem here is
    /// reported on the destination's status and never fails the run.
    /// </summary>
    private async Task<SyncObjectStatus?> ObjectsAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, IReadOnlyList<SyncTablePlan>? plans,
        bool force, CancellationToken cancellationToken)
    {
        if (plans is null || !_objects.MayHaveWork(group, member, force))
        {
            return null;
        }

        try
        {
            await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
            await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
            var status = await _objects.RunAsync(source, target, group, member, plans, force, cancellationToken);

            // What it reports as failed then was only interrupted.
            cancellationToken.ThrowIfCancellationRequested();
            return status;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The agent is stopping. The rows are done, and that's what the run has to report; the objects follow on the next one.
            _objects.Forget(group.Id, member.Id);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SyncObjectStatus
            {
                CheckedUtc = DateTimeOffset.UtcNow,
                Failed = [new SyncObjectIssue("Objects", $"The Sync Agent couldn't compare the objects: {Describe(ex)}")],
            };
        }
    }

    private static SyncRunResult Success(SyncGroup group, SyncMember member, SyncRunKind kind, DateTimeOffset started, Outcome outcome, SyncObjectStatus? objects) => new()
    {
        GroupId = group.Id,
        MemberId = member.Id,
        Kind = kind,
        StartedUtc = started,
        FinishedUtc = DateTimeOffset.UtcNow,
        Succeeded = true,
        RowsToMember = outcome.RowsToMember,
        RowsToSource = outcome.RowsToSource,
        Conflicts = outcome.Conflicts,
        SourceVersion = outcome.SourceVersion,
        MemberVersion = outcome.MemberVersion,
        Objects = objects,
        ObjectsChanged = objects is null || objects.CheckedUtc < started ? 0 : objects.Applied + objects.Dropped,
        TableChanges = outcome.Columns?.Changes ?? [],
    };

    private static SyncRunResult Failure(SyncGroup group, SyncMember member, SyncRunKind kind, DateTimeOffset started, Exception exception) => new()
    {
        GroupId = group.Id,
        MemberId = member.Id,
        Kind = kind,
        StartedUtc = started,
        FinishedUtc = DateTimeOffset.UtcNow,
        Succeeded = false,
        Error = Describe(exception),
        NeedsReinitialization = exception is SyncReinitializationRequiredException,
    };
}
