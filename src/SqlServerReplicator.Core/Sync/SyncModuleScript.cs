using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// Turns the T-SQL of a source procedure, function, view or trigger into the statement that makes
/// its copy. The text is kept as written, comments included; only the parts that must change are
/// replaced: CREATE becomes ALTER when the copy exists (ALTER keeps the permissions granted at the
/// destination), a module that was renamed or moved to another schema gets its current name (SQL
/// Server leaves the old one in the text), a trigger is pointed at the destination's table, and a
/// trigger at a two-way destination gets a first line that skips the changes the Sync Engine applies.
/// </summary>
public static class SyncModuleScript
{
    /// <summary>The schema a name without one ends up in.</summary>
    private const string DefaultSchema = "dbo";

    private sealed record Edit(int Start, int Length, string Text);

    /// <summary>A piece of the T-SQL, by offset.</summary>
    private readonly record struct Span(int Start, int End);

    /// <summary>How a module's T-SQL starts: "CREATE" (or "CREATE OR ALTER"), and the name as written.</summary>
    private sealed record Header(Span Create, Span NameSpan, string? Schema, string Name);

    /// <summary>The statement that creates (or, with <paramref name="alter"/>, changes) the module's copy.</summary>
    /// <param name="triggerSchema">For a trigger: the schema of the table it goes on at the destination.</param>
    /// <param name="triggerTable">For a trigger: the table it goes on at the destination.</param>
    /// <param name="guard">For a trigger: add <see cref="SyncObjectSql.TriggerGuard"/> as its first statement.</param>
    /// <exception cref="SyncObjectException">The T-SQL couldn't be read.</exception>
    public static string Build(SyncModule module, bool alter, string? triggerSchema = null, string? triggerTable = null, bool guard = false)
    {
        var definition = module.Definition ?? throw new SyncObjectException(module.Problem ?? "Its T-SQL can't be read.");
        var header = ReadHeader(definition, module.UsesQuotedIdentifier)
                     ?? throw new SyncObjectException("Its T-SQL doesn't start with CREATE and a name, so it can't be copied.");
        var edits = new List<Edit> { Replace(header.Create, alter ? "ALTER" : "CREATE") };
        var schema = module.Schema;
        var renamed = !Same(header.Name, module.Name);

        if (module.Kind == SyncObjectKind.Trigger)
        {
            if (ParseTrigger(definition, module.UsesQuotedIdentifier) is not { StatementList: { } statements } trigger)
            {
                throw new SyncObjectException("Its T-SQL couldn't be read, so it can't be pointed at the destination's table.");
            }

            schema = triggerSchema ?? module.ParentSchema ?? module.Schema;
            var table = triggerTable ?? module.ParentName ?? throw new SyncObjectException("The table it's on isn't known.");
            var onName = trigger.TriggerObject.Name;
            var writtenSchema = onName.SchemaIdentifier?.Value;
            var moved = !Same(writtenSchema ?? module.ParentSchema ?? module.Schema, schema) || !Same(onName.BaseIdentifier.Value, table);
            if (moved || !Finds(writtenSchema, schema))
            {
                edits.Add(new Edit(onName.StartOffset, onName.FragmentLength, Qualified(schema, table)));
            }

            renamed |= moved;
            if (guard)
            {
                edits.Add(new Edit(statements.StartOffset, 0, SyncObjectSql.TriggerGuard + "\n"));
            }
        }

        // Only a name that would make another object is replaced: copies made from the text as it is stay equal to it.
        if (renamed || !Finds(header.Schema, schema))
        {
            edits.Add(Replace(header.NameSpan, Qualified(schema, module.Name)));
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

        return ReadHeader(definition, quotedIdentifier) is { } header
            ? string.Concat(definition.AsSpan(0, header.Create.Start), "CREATE", definition.AsSpan(header.Create.End))
            : definition;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a name written with this schema (or without one) means an object in <paramref name="schema"/>.</summary>
    private static bool Finds(string? written, string schema) => Same(written ?? DefaultSchema, schema);

    private static string Qualified(string schema, string name) => $"{TSql.QuoteName(schema)}.{TSql.QuoteName(name)}";

    private static Edit Replace(Span span, string text) => new(span.Start, span.End - span.Start, text);

    private static TriggerStatementBody? ParseTrigger(string definition, bool quotedIdentifier)
    {
        using var reader = new StringReader(definition);
        var fragment = new TSql170Parser(quotedIdentifier).Parse(reader, out var errors);
        return errors.Count > 0
            ? null
            : (fragment as TSqlScript)?.Batches.SelectMany(b => b.Statements).FirstOrDefault() as TriggerStatementBody;
    }

    /// <summary>
    /// Reads the start of a module from its tokens, so it also works for T-SQL newer than the parser
    /// knows. Null when it doesn't start with CREATE and a name.
    /// </summary>
    private static Header? ReadHeader(string definition, bool quotedIdentifier)
    {
        using var reader = new StringReader(definition);
        var tokens = new TSql170Parser(quotedIdentifier).GetTokenStream(reader, out _);
        var i = Next(tokens, -1);
        if (TypeAt(tokens, i) != TSqlTokenType.Create)
        {
            return null;
        }

        var create = new Span(tokens[i].Offset, End(tokens[i]));
        i = Next(tokens, i);
        if (TypeAt(tokens, i) == TSqlTokenType.Or && Next(tokens, i) is var alter && TypeAt(tokens, alter) == TSqlTokenType.Alter)
        {
            create = create with { End = End(tokens[alter]) };
            i = Next(tokens, alter);
        }

        // PROC, PROCEDURE, FUNCTION, VIEW or TRIGGER, then the name.
        string? schema = null;
        string? name = null;
        var start = 0;
        var end = 0;
        do
        {
            i = Next(tokens, i);
            if (i < 0 || !IsName(tokens[i]))
            {
                return null;
            }

            schema = name;
            start = name is null ? tokens[i].Offset : start;
            name = Identifier.DecodeIdentifier(tokens[i].Text, out _);
            end = End(tokens[i]);
            i = Next(tokens, i);
        }
        while (TypeAt(tokens, i) == TSqlTokenType.Dot);

        return new Header(create, new Span(start, end), schema, name);
    }

    private static int End(TSqlParserToken token) => token.Offset + token.Text.Length;

    private static TSqlTokenType TypeAt(IList<TSqlParserToken> tokens, int index) => index < 0 ? TSqlTokenType.None : tokens[index].TokenType;

    private static bool IsName(TSqlParserToken token) =>
        token.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier or TSqlTokenType.AsciiStringOrQuotedIdentifier ||
        (token.Text is { Length: > 0 } text && (char.IsLetter(text[0]) || text[0] == '_'));

    /// <summary>The next token that isn't blank or a comment, or -1.</summary>
    private static int Next(IList<TSqlParserToken> tokens, int index)
    {
        for (var i = index + 1; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
            {
                return tokens[i].TokenType == TSqlTokenType.EndOfFile ? -1 : i;
            }
        }

        return -1;
    }
}

/// <summary>An object that can't be copied, with the reason in plain words.</summary>
public sealed class SyncObjectException(string message) : Exception(message);
