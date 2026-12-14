namespace SqlServerReplicator.Core.Scripting;

/// <summary>Helpers for writing safe T-SQL text.</summary>
public static class TSql
{
    /// <summary>Quotes an identifier with square brackets, escaping any closing bracket.</summary>
    public static string QuoteName(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>Renders a Unicode string literal, or NULL.</summary>
    public static string Literal(string? value) => value is null ? "NULL" : "N'" + value.Replace("'", "''") + "'";
}
