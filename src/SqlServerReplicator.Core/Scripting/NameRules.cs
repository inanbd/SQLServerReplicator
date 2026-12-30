namespace SqlServerReplicator.Core.Scripting;

/// <summary>Validation rules for names used by replication.</summary>
public static class NameRules
{
    /// <summary>What SQL Server refuses in the names of publications and of their articles.</summary>
    private static readonly char[] InvalidPublicationChars = ['%', '*', '[', ']', '|', ':', '"', '?', '\'', '\\', '/', '<', '>'];

    /// <summary>Returns a friendly error message, or <c>null</c> when the name is valid.</summary>
    public static string? ValidatePublicationName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Enter a publication name.";
        }

        if (name.Length > 128)
        {
            return "Publication names can be at most 128 characters.";
        }

        if (name.IndexOfAny(InvalidPublicationChars) >= 0)
        {
            return "Publication names can't contain any of these characters: % * [ ] | : \" ? ' \\ / < >";
        }

        if (string.Equals(name.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            return "\"all\" is reserved by SQL Server and can't be used as a publication name.";
        }

        return null;
    }

    public static string? ValidateDatabaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Enter a database name.";
        }

        if (name.Length > 128)
        {
            return "Database names can be at most 128 characters.";
        }

        if (name.Trim() != name)
        {
            return "Database names can't start or end with spaces.";
        }

        return null;
    }

    /// <summary>Turns a database name into a default publication name, e.g. "Sales" → "Sales_Publication".</summary>
    public static string SuggestPublicationName(string database, string pattern = "{Database}_Publication")
    {
        var name = ApplyPattern(pattern, database);
        return Replaceable(name);
    }

    /// <summary>
    /// Turns a table's name into one SQL Server takes for an article: table names may have characters that
    /// article names may not, such as brackets and apostrophes. The two needn't be the same.
    /// </summary>
    public static string SuggestArticleName(string table)
    {
        var name = Replaceable(table).Trim();
        return name.Length == 0 || string.Equals(name, "all", StringComparison.OrdinalIgnoreCase) ? $"{name}_" : name;
    }

    private static string Replaceable(string name)
    {
        foreach (var c in InvalidPublicationChars)
        {
            name = name.Replace(c, '_');
        }

        return name.Length > 128 ? name[..128] : name;
    }

    public static string ApplyPattern(string pattern, string database) =>
        pattern.Replace("{Database}", database, StringComparison.OrdinalIgnoreCase);
}
