namespace SqlServerReplicator.Core.Models;

/// <summary>
/// A conflict merge replication recorded at the publisher: the same row changed in two places (or a
/// change could not be applied), and the conflict policy chose a winner.
/// </summary>
public sealed record MergeConflict(
    string Article,
    string SourceSchema,
    string SourceTable,
    string? ConflictTable,
    Guid RowGuid,
    string OriginDatasource,
    Guid? OriginDatasourceId,
    int ConflictType,
    string? Reason,
    DateTimeOffset? Time)
{
    public string QualifiedTable => $"{SourceSchema}.{SourceTable}";
    public string TypeText => MergeConflictText.Describe(ConflictType);

    /// <summary>
    /// Both versions of the row still exist, so the losing version can replace the winner.
    /// Only for update conflicts; deletes and failed changes can only be dismissed.
    /// </summary>
    public bool CanApplyLosingVersion => ConflictTable is not null && ConflictType is 1 or 2;
}

/// <summary>One column of a conflicting row, with the value that won and the value that lost.</summary>
public sealed record ConflictColumnValue(string Column, string? WinningValue, string? LosingValue, bool CanApply)
{
    public bool Differs => !string.Equals(WinningValue, LosingValue, StringComparison.Ordinal);

    /// <summary>What a screen reader says for the column, as the window shows it.</summary>
    public override string ToString() => $"{Column}: {WinningValue ?? "NULL"}, {LosingValue ?? "NULL"}";
}

/// <summary>Both versions of a conflicting row, column by column.</summary>
public sealed record MergeConflictDetail(
    MergeConflict Conflict,
    string RowGuidColumn,
    bool WinningRowExists,
    bool LosingRowExists,
    IReadOnlyList<ConflictColumnValue> Columns)
{
    public bool CanApplyLosingVersion =>
        Conflict.CanApplyLosingVersion && WinningRowExists && LosingRowExists && Columns.Any(c => c.CanApply);
}

public static class MergeConflictText
{
    /// <summary>Plain-language meaning of <c>MSmerge_conflicts_info.conflict_type</c>.</summary>
    public static string Describe(int conflictType) => conflictType switch
    {
        1 => "Changed in two places",
        2 => "Same column changed in two places",
        3 => "Changed in one place, deleted in another (the delete won)",
        4 => "Changed in one place, deleted in another (the change won)",
        5 => "A subscriber's insert couldn't be applied at the publisher",
        6 => "An insert couldn't be applied at the subscriber",
        7 => "A subscriber's delete couldn't be applied at the publisher",
        8 => "A delete couldn't be applied at the subscriber",
        9 => "A subscriber's change couldn't be applied at the publisher",
        10 => "A change couldn't be applied at the subscriber",
        11 => "Conflict resolved by the resolver",
        12 => "Related rows changed and deleted (the change won)",
        13 => "Related rows inserted and changed in two places",
        14 => "Related rows changed and deleted (the delete won)",
        _ => $"Conflict type {conflictType}",
    };
}
