using System.Data;
using System.Globalization;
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
/// the version they bring the database up to. A failed run changes nothing and is simply repeated.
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
    /// destination's tables (null when that's unchanged).
    /// </summary>
    private sealed record ColumnWork(
        IReadOnlyList<SyncTableColumnChanges> Tables, string? Record, IReadOnlyList<string> Changes, bool ObjectsDropped, bool Copying,
        IReadOnlyList<SyncTableCopy> Copies)
    {
        public IEnumerable<(SyncTablePlan Plan, IReadOnlyList<SyncColumn> Columns)> Fill =>
            Copying ? [] : Tables.Where(t => !IsCopied(t.Plan)).Select(t => (t.Plan, t.Fill)).Where(f => f.Fill.Count > 0);

        /// <summary>The run has something to write even when no row changed.</summary>
        public bool HasWork => Record is not null || Copies.Count > 0 || Fill.Any();

        public bool IsCopied(SyncTablePlan plan) => Copies.Any(c => c.Plan.Index == plan.Index);

        public IReadOnlySet<int> CopiedIndexes => Copies.Select(c => c.Plan.Index).ToHashSet();
    }

    private readonly SyncObjectPass _objects = new();

    /// <summary>Keeps the destinations' procedures, views, triggers, indexes and other objects in step with the source.</summary>
    public SyncObjectPass Objects => _objects;

    /// <summary>
    /// How far one side's changes were read: the Change Tracking version, and the marks of the tables'
    /// tracking (see <see cref="SyncSql.ReadVersions"/>) so a restart of tracking is noticed.
    /// </summary>
    private sealed record Position(long Version, string? Tracking);

    private sealed record ConflictRecord(string Table, string RowKey, char Winner, string LosingOperation, string? LosingValues);

    /// <summary>
    /// Gives a destination its first copy: every row of every table, or, when the destination already
    /// has the data, just the starting point for later changes. <paramref name="recreateTables"/> drops
    /// and recreates the destination tables first, for example after the source's tables changed.
    /// </summary>
    public async Task<SyncRunResult> InitializeAsync(
        SyncGroup group,
        SyncMember member,
        IReadOnlyDictionary<Guid, ServerRegistration> servers,
        bool recreateTables = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            var outcome = (member.Initialization, recreateTables) switch
            {
                (SyncInitialization.AlreadyInSync, false) => await MarkInSyncAsync(group, member, servers, cancellationToken),
                (SyncInitialization.Resume, false) => await ResumeAsync(group, member, servers, cancellationToken),
                _ => await CopyAsync(group, member, servers, recreateTables, progress, cancellationToken),
            };
            progress?.Report("Copying procedures, views and other objects");
            var objects = await ObjectsAsync(group, member, servers, outcome.Plans, force: true, cancellationToken);
            return Success(group, member, SyncRunKind.Initialize, started, outcome, objects);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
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
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            return Failure(group, member, SyncRunKind.Sync, started, ex);
        }
    }

    /// <summary>A plain-language reason for a failed run.</summary>
    public static string Describe(Exception exception) => exception switch
    {
        SyncSetupException or SyncReinitializationRequiredException => exception.Message,
        SqlException { Number: 3960 } =>
            "Rows changed while the sync was running, so it stopped without changing anything. It tries again on the next run.",
        SqlException { Number: 1205 } =>
            "The sync was chosen as the victim of a deadlock with another session. It tries again on the next run.",
        SqlException { Number: 1222 } =>
            "Another session kept a table locked for too long, so the sync stopped without changing anything. It tries again on the next run.",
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
        var identity = await CheckMemberTablesAsync(target, member, plans, cancellationToken);

        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var version = await ReadVersionAsync(source, sourceTx, plans, atMember: false, group.SourceDatabase, last: null, cancellationToken);
        await using var targetTx = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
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
            if (identity[plan.Index])
            {
                options |= SqlBulkCopyOptions.KeepIdentity;
            }

            rows += await CopyRowsAsync(source, sourceTx, SyncSql.InitialLoadQuery(plan), null, target, targetTx, plan.DestinationName, options, cancellationToken);
        }

        await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, version, rows, cancellationToken);
        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        await targetTx.CommitAsync(cancellationToken);
        await sourceTx.CommitAsync(cancellationToken);
        await MakeNotNullAsync(target, columns, cancellationToken);

        var memberVersion = group.IsTwoWay
            ? await FinishTwoWaySetupAsync(source, target, group, member, plans, cancellationToken)
            : (long?)null;
        return new Outcome(rows, 0, 0, version.Version, memberVersion, plans, columns);
    }

    private async Task<Outcome> MarkInSyncAsync(
        SyncGroup group, SyncMember member, IReadOnlyDictionary<Guid, ServerRegistration> servers, CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
        await PrepareMemberAsync(target, group, member, plans, recreateTables: false, cancellationToken);
        if (group.IsTwoWay)
        {
            await ExecAsync(source, null, SyncSql.CreateConflictTable, cancellationToken);
        }

        var columns = await ReconcileAsync(source, target, group, member, plans, copying: true, fresh: false, cancellationToken);
        await CheckMemberTablesAsync(target, member, plans, cancellationToken);
        var version = await ReadVersionAsync(source, null, plans, atMember: false, group.SourceDatabase, last: null, cancellationToken);
        await WriteStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, version, 0, cancellationToken);
        await WriteColumnRecordAsync(target, null, group, member, columns.Record, cancellationToken);
        await MakeNotNullAsync(target, columns, cancellationToken);
        var memberVersion = group.IsTwoWay
            ? await FinishTwoWaySetupAsync(source, target, group, member, plans, cancellationToken)
            : (long?)null;
        return new Outcome(0, 0, 0, version.Version, memberVersion, plans, columns);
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
        var identity = await CheckMemberTablesAsync(target, member, plans, cancellationToken);

        var copied = columns.CopiedIndexes;
        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var version = await ReadVersionAsync(source, sourceTx, plans, atMember: false, member.Database, last, cancellationToken, copied);
        if (version.Version == last.Version && !columns.HasWork)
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

        var rows = staged.Values.Sum();
        await ApplyAsync(target, targetTx, plans, staged, p => p.StagingTable('D'), p => p.DestinationName, p => identity[p.Index],
            keepIdentityCounter: false, SyncContext.FromSource(group.Id, member.Id), cancellationToken);
        await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, version, rows, cancellationToken);
        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        await targetTx.CommitAsync(cancellationToken);
        await sourceTx.CommitAsync(cancellationToken);
        await MakeNotNullAsync(target, columns, cancellationToken);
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
        await using var source = await OpenAsync(servers, group.SourceServerId, group.SourceDatabase, "source", cancellationToken);
        var plans = await LoadPlansAsync(source, group, member, cancellationToken);
        await using var target = await OpenAsync(servers, member.ServerId, member.Database, "destination", cancellationToken);
        _ = await ReadStateAsync(target, null, group.Id, member.Id, SyncSql.FromSource, cancellationToken) ?? throw NotCopiedYet(member);
        var columns = await ReconcileAsync(source, target, group, member, plans, copying: false, fresh: false, cancellationToken);
        var identity = await CheckMemberTablesAsync(target, member, plans, cancellationToken);
        var copied = columns.CopiedIndexes;

        // A table the member gets whole takes its identity range before rows arrive, like at the first copy.
        await ReseedAsync(target, member, columns.Copies.Select(c => c.Plan).ToList(), cancellationToken);
        var withTime = group.ConflictPolicy == SyncConflictPolicy.LatestChangeWins;
        var toMember = SyncContext.FromSource(group.Id, member.Id);
        var toSource = SyncContext.FromMember(group.Id, member.Id);

        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        await using var targetTx = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        var lastDown = await ReadStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, cancellationToken) ?? throw NotCopiedYet(member);
        var lastUp = await ReadStateAsync(source, sourceTx, group.Id, member.Id, SyncSql.FromMember, cancellationToken) ?? throw NotCopiedYet(member);
        var sourceVersion = await ReadVersionAsync(source, sourceTx, plans, atMember: false, member.Database, lastDown, cancellationToken, copied);
        var memberVersion = await ReadVersionAsync(target, targetTx, plans, atMember: true, member.Database, lastUp, cancellationToken, copied);
        var sourceChanged = sourceVersion.Version != lastDown.Version;
        var memberChanged = memberVersion.Version != lastUp.Version;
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
                source, sourceTx, plan, plan.StagingTable('U'), cancellationToken);
        }

        var conflicts = new List<ConflictRecord>();
        foreach (var plan in plans.Where(p => down[p.Index] > 0 && up[p.Index] > 0))
        {
            conflicts.AddRange(await ResolveConflictsAsync(group, plan, source, sourceTx, target, targetTx, lastUp.Version, toMember, withTime, cancellationToken));
        }

        var rowsDown = down.Values.Sum();
        var rowsUp = up.Values.Sum();
        await ApplyAsync(target, targetTx, plans, down, p => p.StagingTable('D'), p => p.DestinationName, p => identity[p.Index],
            keepIdentityCounter: true, toMember, cancellationToken);
        // A copied table's tracking is new on both sides; its mark has to be noted even if nothing else changed.
        if (sourceChanged || copied.Count > 0)
        {
            await WriteStateAsync(target, targetTx, group.Id, member.Id, SyncSql.FromSource, sourceVersion, rowsDown, cancellationToken);
        }

        await WriteColumnRecordAsync(target, targetTx, group, member, columns.Record, cancellationToken);
        await targetTx.CommitAsync(cancellationToken);
        await MakeNotNullAsync(target, columns, cancellationToken);

        // If this half fails, the member's changes stay pending and are read again on the next run.
        await ApplyAsync(source, sourceTx, plans, up, p => p.StagingTable('U'), p => p.SourceName, p => p.HasIdentity,
            keepIdentityCounter: true, toSource, cancellationToken);
        if (conflicts.Count > 0)
        {
            await WriteConflictsAsync(source, sourceTx, group, member, conflicts, cancellationToken);
        }

        if (memberChanged || copied.Count > 0)
        {
            await WriteStateAsync(source, sourceTx, group.Id, member.Id, SyncSql.FromMember, memberVersion, rowsUp, cancellationToken);
        }

        await sourceTx.CommitAsync(cancellationToken);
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
    /// After a member's first copy in a two-way group: moves the member's identity counters into its
    /// own range, and records the member's current version, so only changes made from now on travel
    /// to the source (the rows just copied came from there).
    /// </summary>
    private static async Task<long> FinishTwoWaySetupAsync(
        SqlConnection source, SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        await ReseedAsync(target, member, plans, cancellationToken);
        var baseline = await ReadVersionAsync(target, null, plans, atMember: true, member.Database, last: null, cancellationToken);
        await WriteStateAsync(source, null, group.Id, member.Id, SyncSql.FromMember, baseline, 0, cancellationToken);
        return baseline.Version;
    }

    /// <summary>
    /// Moves the identity counters of a two-way member's tables into the member's own range, so rows
    /// inserted there never get a number used elsewhere.
    /// </summary>
    private static async Task ReseedAsync(SqlConnection target, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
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
            await using var command = Command(target, null,
                $"""
                DECLARE @reseed numeric(38, 0) = ISNULL((SELECT MAX({column}) FROM {plan.DestinationName} WHERE {column} > @low AND {column} <= @high), @low);
                DBCC CHECKIDENT ({TSql.Literal(plan.DestinationName)}, RESEED, @reseed) WITH NO_INFOMSGS;
                """);
            command.Parameters.Add(new SqlParameter("@low", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = low });
            command.Parameters.Add(new SqlParameter("@high", SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = low + IdentityRanges.BlockSize(identity) });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Reads the source's tables, checks them, and orders them parents first.</summary>
    /// <summary>The group's tables as <paramref name="member"/> gets them (with its own row filters).</summary>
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
    /// Checks that every destination table has the columns the engine writes, and returns, per table,
    /// whether the engine writes its identity column (which needs IDENTITY_INSERT).
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, bool>> CheckMemberTablesAsync(
        SqlConnection target, SyncMember member, IReadOnlyList<SyncTablePlan> plans, CancellationToken cancellationToken)
    {
        var names = plans.Select(p => (p.Selection.EffectiveDestinationSchema, p.Selection.EffectiveDestinationTable)).ToList();
        var schemas = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);
        var identity = new Dictionary<int, bool>();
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

            identity[plan.Index] = destination.IdentityColumn is { } id && plan.Columns.Any(c => string.Equals(c.Name, id.Name, StringComparison.OrdinalIgnoreCase));
        }

        return identity;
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
            await _objects.PrepareForCopyAsync(source, target, group, member, copies.Select(c => c.Plan).ToList(), cancellationToken);
            await PrepareMemberAsync(target, group, member, copies.Select(c => c.Plan).ToList(), recreateTables: false, cancellationToken);
            destinations = await SyncSchemaReader.ReadAsync(target, names, cancellationToken: cancellationToken);
        }

        var comparison = SyncColumnPlanner.Compare(plans, destinations, known, member.Database);
        if (comparison.CopyRequired is { } reason)
        {
            throw new SyncReinitializationRequiredException(reason);
        }

        var script = new SyncColumnScript();
        if (comparison.ChangesTables)
        {
            var tables = comparison.Tables.Where(t => t.ChangesTable).Select(t => (t.Destination.Schema, t.Destination.Name)).ToList();
            var dependents = await SyncColumnDependentReader.ReadAsync(target, tables, cancellationToken: cancellationToken);
            var catalog = await SyncObjectReader.ReadAsync(target, tables, cancellationToken);
            var records = await SyncObjectReader.ReadRecordsAsync(target, group.Id, member.Id, cancellationToken);
            script = SyncColumnPlanner.Script(comparison, dependents, catalog, records, member.Database);
            if (script.Problem is { } problem)
            {
                throw new SyncSetupException(problem);
            }

            await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            try
            {
                foreach (var statement in script.Statements)
                {
                    await ExecAsync(target, transaction, statement, cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch (SqlException ex) when (ex.Number is not (1205 or 1222 or -2))
            {
                throw new SyncReinitializationRequiredException(
                    $"{member.Database} couldn't follow the column changes at the source ({string.Join("; ", script.Changes)}): {Describe(ex)} " +
                    "Nothing was changed. Fix the problem, or copy the data again with the tables recreated.");
            }
        }

        var record = comparison.Known.Serialize();
        var filled = copying ? [] : comparison.Tables
            .Where(t => !copies.Any(c => c.Plan.Index == t.Plan.Index))
            .SelectMany(t => t.Changes.Where(c => c.Kind == SyncColumnChangeKind.Fill).Select(c => c.Description));
        return new ColumnWork(comparison.Tables, record == recorded ? null : record,
            [.. copies.Select(c => c.Description), .. script.Changes, .. filled], script.ObjectsDropped, copying, copies);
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
    /// Makes NOT NULL the new columns that were added allowing nulls so they could be filled in. If a
    /// row still has no value (somebody added it at a two-way destination meanwhile), the column keeps
    /// allowing nulls; that doesn't stop the sync.
    /// </summary>
    private static async Task MakeNotNullAsync(SqlConnection target, ColumnWork columns, CancellationToken cancellationToken)
    {
        foreach (var table in columns.Tables)
        {
            foreach (var column in table.MakeNotNull)
            {
                try
                {
                    await ExecAsync(target, null, SyncColumnPlanner.MakeNotNull(table.TableName, column), cancellationToken);
                }
                catch (SqlException)
                {
                    // Left allowing nulls.
                }
            }
        }
    }

    /// <summary>Runs the same idempotent T-SQL the wizards show, so a destination is ready even if it changed since.</summary>
    private static async Task PrepareMemberAsync(
        SqlConnection target, SyncGroup group, SyncMember member, IReadOnlyList<SyncTablePlan> plans, bool recreateTables, CancellationToken cancellationToken)
    {
        var request = new SyncDestinationRequest
        {
            Server = new ScriptTarget(member.ServerId, member.Database, target.DataSource),
            Database = member.Database,
            Tables = plans.Select(p => new SyncDestinationTable(p.Source, p.Selection)).ToList(),
            Initialization = member.Initialization,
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
    private static async Task<Position> ReadVersionAsync(
        SqlConnection connection, SqlTransaction? transaction, IReadOnlyList<SyncTablePlan> plans, bool atMember,
        string memberDatabase, Position? last, CancellationToken cancellationToken, IReadOnlySet<int>? copied = null)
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
        var previousMarks = last?.Tracking?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < plans.Count; i++)
        {
            var name = atMember ? $"{plans[i].Selection.EffectiveDestinationSchema}.{plans[i].Selection.EffectiveDestinationTable}" : plans[i].DisplayName;
            int minimum = 1 + (2 * i), mark = minimum + 1;
            if (reader.IsDBNull(minimum))
            {
                throw new SyncSetupException($"Change Tracking is off for {name} in {connection.Database}. Run the setup again to turn it on.");
            }

            var isCopied = copied?.Contains(plans[i].Index) == true;
            if (last is not null && !isCopied && reader.GetInt64(minimum) > last.Version)
            {
                throw new SyncReinitializationRequiredException(atMember
                    ? $"{memberDatabase}'s changes to {name} weren't sent to the source for longer than {memberDatabase} keeps them, so they are gone. Copy the data again."
                    : $"{memberDatabase} wasn't synced for longer than the source keeps its changes, so the changes to {name} it missed are gone. Copy the data again.");
            }

            // Without permission to see the internal table the mark is missing; the version checks still apply.
            marks[i] = reader.IsDBNull(mark) ? "" : reader.GetInt32(mark).ToString(CultureInfo.InvariantCulture);
            if (previousMarks is not null && !isCopied && marks[i].Length > 0 && !previousMarks.Contains(marks[i]))
            {
                throw new SyncReinitializationRequiredException(atMember
                    ? $"Change Tracking for {name} in {memberDatabase} was turned off and on again, so the changes made there while it was off weren't recorded. Copy the data again."
                    : $"Change Tracking for {name} at the source was turned off and on again since {memberDatabase} was last synced, so the changes made while it was off weren't recorded. Copy the data again.");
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
        SqlConnection to, SqlTransaction toTx, SyncTablePlan plan, string staging, CancellationToken cancellationToken)
    {
        await ExecAsync(to, toTx, $"IF OBJECT_ID(N'tempdb..{staging}') IS NOT NULL DROP TABLE {staging};\n{SyncSql.CreateStagingTable(plan, staging)}", cancellationToken);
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
    /// Applies staged changes: deletes children first, then inserts and updates parents first. Deletes
    /// a foreign key blocks are tried again after the updates, which may have pointed the referencing
    /// rows elsewhere; if they're still blocked then, the run fails as it should.
    /// </summary>
    private static async Task ApplyAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<SyncTablePlan> plans, IReadOnlyDictionary<int, long> staged,
        Func<SyncTablePlan, string> staging, Func<SyncTablePlan, string> target, Func<SyncTablePlan, bool> hasIdentity,
        bool keepIdentityCounter, byte[] context, CancellationToken cancellationToken)
    {
        var withChanges = plans.Where(p => staged.GetValueOrDefault(p.Index) > 0).ToList();
        var later = new List<SyncTablePlan>();
        foreach (var plan in Enumerable.Reverse(withChanges))
        {
            await using var command = Command(connection, transaction, SyncSql.ApplyDeletes(plan, staging(plan), target(plan), laterIfReferenced: true));
            command.Parameters.Add(Binary("@context", context));
            if (Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture))
            {
                later.Add(plan);
            }
        }

        foreach (var plan in withChanges)
        {
            await ExecAsync(connection, transaction,
                SyncSql.ApplyUpserts(plan, staging(plan), target(plan), hasIdentity(plan), keepIdentityCounter), cancellationToken, context);
        }

        foreach (var plan in later)
        {
            await ExecAsync(connection, transaction, SyncSql.ApplyDeletes(plan, staging(plan), target(plan)), cancellationToken, context);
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
            await ExecAsync(connection, null, $"SET LOCK_TIMEOUT {LockTimeoutMilliseconds}; {SyncObjectSql.SetSessionContext}", cancellationToken);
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
            return await _objects.RunAsync(source, target, group, member, plans, force, cancellationToken);
        }
        catch (Exception ex) when (ex is SqlException or SyncSetupException)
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
