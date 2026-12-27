using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// Turns the T-SQL of a source procedure, function, view or trigger into the statement that makes
/// its copy. The text is kept as written, comments included; only the parts that must change are
/// replaced: CREATE becomes ALTER when the copy exists (ALTER keeps the permissions granted at the
/// destination), a trigger is pointed at the destination's table, and a trigger at a two-way
/// destination gets a first line that skips the changes the Sync Engine applies.
/// </summary>
public static class SyncModuleScript
{
    private sealed record Edit(int Start, int Length, string Text);

    /// <summary>The statement that creates (or, with <paramref name="alter"/>, changes) the module's copy.</summary>
    /// <param name="triggerSchema">For a trigger: the schema of the table it goes on at the destination.</param>
    /// <param name="triggerTable">For a trigger: the table it goes on at the destination.</param>
    /// <param name="guard">For a trigger: add <see cref="SyncObjectSql.TriggerGuard"/> as its first statement.</param>
    /// <exception cref="SyncObjectException">The T-SQL couldn't be read.</exception>
    public static string Build(SyncModule module, bool alter, string? triggerSchema = null, string? triggerTable = null, bool guard = false)
    {
        var definition = module.Definition ?? throw new SyncObjectException(module.Problem ?? "Its T-SQL can't be read.");
        var parsed = Parse(definition, module.UsesQuotedIdentifier);
        var edits = new List<Edit>();
        var header = parsed is null ? FallbackHeader(definition) : Header(parsed.Value.Statement, parsed.Value.Tokens);
        if (header is null)
        {
            throw new SyncObjectException("Its T-SQL doesn't start with CREATE, so it can't be copied.");
        }

        edits.Add(new Edit(header.Value.Start, header.Value.End - header.Value.Start, alter ? "ALTER" : "CREATE"));

        if (module.Kind == SyncObjectKind.Trigger)
        {
            if (parsed?.Statement is not TriggerStatementBody trigger || trigger.StatementList is null)
            {
                throw new SyncObjectException("Its T-SQL couldn't be read, so it can't be pointed at the destination's table.");
            }

            var schema = triggerSchema ?? module.ParentSchema ?? module.Schema;
            var table = triggerTable ?? module.ParentName ?? throw new SyncObjectException("The table it's on isn't known.");
            var onName = trigger.TriggerObject.Name;
            var currentSchema = onName.SchemaIdentifier?.Value ?? module.ParentSchema ?? module.Schema;
            if (!Same(currentSchema, schema) || !Same(onName.BaseIdentifier.Value, table))
            {
                edits.Add(new Edit(trigger.Name.StartOffset, trigger.Name.FragmentLength, $"{TSql.QuoteName(schema)}.{TSql.QuoteName(module.Name)}"));
                edits.Add(new Edit(onName.StartOffset, onName.FragmentLength, $"{TSql.QuoteName(schema)}.{TSql.QuoteName(table)}"));
            }

            if (guard)
            {
                edits.Add(new Edit(trigger.StatementList.StartOffset, 0, SyncObjectSql.TriggerGuard + "\n"));
            }
        }

        var text = definition;
        foreach (var edit in edits.OrderByDescending(e => e.Start))
        {
            text = string.Concat(text.AsSpan(0, edit.Start), edit.Text, text.AsSpan(edit.Start + edit.Length));
        }

        return text;
    }

    /// <summary>
    /// The module's T-SQL as CREATE, so a copy and what it was made from compare equal whether they
    /// were made with CREATE, ALTER or CREATE OR ALTER. Null when the text can't be read.
    /// </summary>
    public static string? Normalize(string? definition, bool quotedIdentifier)
    {
        if (definition is null)
        {
            return null;
        }

        var parsed = Parse(definition, quotedIdentifier);
        var header = parsed is null ? FallbackHeader(definition) : Header(parsed.Value.Statement, parsed.Value.Tokens);
        return header is null
            ? definition
            : string.Concat(definition.AsSpan(0, header.Value.Start), "CREATE", definition.AsSpan(header.Value.End));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static (TSqlStatement Statement, IList<TSqlParserToken> Tokens)? Parse(string definition, bool quotedIdentifier)
    {
        var parser = new TSql170Parser(quotedIdentifier);
        using var reader = new StringReader(definition);
        var fragment = parser.Parse(reader, out var errors);
        if (errors.Count > 0 || fragment is not TSqlScript script)
        {
            return null;
        }

        var statement = script.Batches.SelectMany(b => b.Statements).FirstOrDefault();
        return statement is ProcedureStatementBodyBase or ViewStatementBody or TriggerStatementBody
            ? (statement, fragment.ScriptTokenStream)
            : null;
    }

    /// <summary>Where "CREATE" (or "CREATE OR ALTER") is, from the parsed tokens.</summary>
    private static (int Start, int End)? Header(TSqlStatement statement, IList<TSqlParserToken> tokens)
    {
        var first = statement.FirstTokenIndex;
        if (first < 0 || tokens[first].TokenType != TSqlTokenType.Create)
        {
            return null;
        }

        var end = tokens[first].Offset + tokens[first].Text.Length;
        var or = NextSignificant(tokens, first);
        if (or >= 0 && tokens[or].TokenType == TSqlTokenType.Or)
        {
            var alter = NextSignificant(tokens, or);
            if (alter >= 0 && tokens[alter].TokenType == TSqlTokenType.Alter)
            {
                end = tokens[alter].Offset + tokens[alter].Text.Length;
            }
        }

        return (tokens[first].Offset, end);
    }

    private static int NextSignificant(IList<TSqlParserToken> tokens, int index)
    {
        for (var i = index + 1; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Where "CREATE" (or "CREATE OR ALTER") is, for text the parser can't read: after any blanks and
    /// comments at the start.
    /// </summary>
    private static (int Start, int End)? FallbackHeader(string text)
    {
        var i = SkipTrivia(text, 0);
        if (!WordAt(text, i, "CREATE"))
        {
            return null;
        }

        var start = i;
        var end = i + "CREATE".Length;
        var next = SkipTrivia(text, end);
        if (WordAt(text, next, "OR"))
        {
            var alter = SkipTrivia(text, next + 2);
            if (WordAt(text, alter, "ALTER"))
            {
                end = alter + "ALTER".Length;
            }
        }

        return (start, end);
    }

    private static int SkipTrivia(string text, int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (i + 1 < text.Length && text[i] == '-' && text[i + 1] == '-')
            {
                var newline = text.IndexOf('\n', i);
                i = newline < 0 ? text.Length : newline + 1;
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                // Block comments nest in T-SQL.
                var depth = 0;
                do
                {
                    if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                while (depth > 0 && i < text.Length);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static bool WordAt(string text, int i, string word) =>
        i + word.Length <= text.Length &&
        string.Compare(text, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
        (i + word.Length == text.Length || !(char.IsLetterOrDigit(text[i + word.Length]) || text[i + word.Length] == '_'));
}

/// <summary>An object that can't be copied, with the reason in plain words.</summary>
public sealed class SyncObjectException(string message) : Exception(message);
