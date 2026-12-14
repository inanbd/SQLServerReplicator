using System.Globalization;
using System.Text;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>
/// Builds an <c>EXEC</c> statement for a system stored procedure with named arguments.
/// Normal values are written as literals; secrets become SQL parameters.
/// </summary>
public sealed class ProcCall
{
    private readonly string _procedure;
    private readonly List<(string Name, string? Literal, ScriptSecretValue? Secret)> _args = [];

    public ProcCall(string procedure) => _procedure = procedure;

    public ProcCall Arg(string name, string? value)
    {
        _args.Add((name, TSql.Literal(value), null));
        return this;
    }

    public ProcCall Arg(string name, int value)
    {
        _args.Add((name, value.ToString(CultureInfo.InvariantCulture), null));
        return this;
    }

    /// <summary>An argument written exactly as given, e.g. a binary literal such as 0x0803509F.</summary>
    public ProcCall Raw(string name, string sqlExpression)
    {
        _args.Add((name, sqlExpression, null));
        return this;
    }

    /// <summary>A <c>bit</c> argument rendered as 1 or 0.</summary>
    public ProcCall Bit(string name, bool value)
    {
        _args.Add((name, value ? "1" : "0", null));
        return this;
    }

    /// <summary>An <c>nvarchar</c> flag rendered as N'true' or N'false', as many replication procedures expect.</summary>
    public ProcCall TrueFalse(string name, bool value)
    {
        _args.Add((name, value ? "N'true'" : "N'false'", null));
        return this;
    }

    /// <summary>A password or other secret. NULL is written as NULL; any other value becomes a parameter.</summary>
    public ProcCall Secret(string name, string? value, string label)
    {
        _args.Add(value is null ? (name, "NULL", null) : (name, null, new ScriptSecretValue(value, label)));
        return this;
    }

    internal string Render(Func<ScriptSecretValue, string> registerSecret)
    {
        var sb = new StringBuilder();
        sb.Append("EXEC ").Append(_procedure);
        for (var i = 0; i < _args.Count; i++)
        {
            var (name, literal, secret) = _args[i];
            sb.Append(i == 0 ? "\n    " : ",\n    ");
            sb.Append('@').Append(name).Append(" = ");
            sb.Append(secret is null ? literal : registerSecret(secret));
        }

        sb.Append(';');
        return sb.ToString();
    }
}

internal sealed record ScriptSecretValue(string Value, string Label);

/// <summary>Creates <see cref="ScriptStep"/>s from procedure calls and raw T-SQL.</summary>
public static class StepFactory
{
    private static int _secretCounter;

    public static ScriptStep Exec(ScriptTarget target, string database, string description, params ProcCall[] calls) =>
        Build(target, database, description, calls.Select(c => (object)c));

    public static ScriptStep Sql(ScriptTarget target, string database, string description, string sql, bool continueOnError = false) =>
        new()
        {
            Target = target,
            Database = database,
            Description = description,
            Sql = sql,
            ContinueOnError = continueOnError,
        };

    /// <summary>Mixes raw T-SQL strings and <see cref="ProcCall"/>s into one batch.</summary>
    public static ScriptStep Build(
        ScriptTarget target,
        string database,
        string description,
        IEnumerable<object> parts,
        bool continueOnError = false,
        IEnumerable<ScriptSecret>? secrets = null)
    {
        // Give caller-supplied secrets unique names so steps can be combined into one script safely.
        var renamed = (secrets ?? [])
            .Select(s => (Original: s.ParameterName, Secret: s with { ParameterName = $"@__secret_{Interlocked.Increment(ref _secretCounter)}__" }))
            .ToList();
        var allSecrets = renamed.Select(r => r.Secret).ToList();
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(part switch
            {
                ProcCall call => call.Render(secret =>
                {
                    var parameterName = $"@__secret_{Interlocked.Increment(ref _secretCounter)}__";
                    allSecrets.Add(new ScriptSecret(parameterName, secret.Value, secret.Label));
                    return parameterName;
                }),
                string text => renamed.Aggregate(text, (current, r) => current.Replace(r.Original, r.Secret.ParameterName, StringComparison.Ordinal)),
                _ => throw new ArgumentException($"Unsupported script part: {part.GetType().Name}", nameof(parts)),
            });
        }

        return new ScriptStep
        {
            Target = target,
            Database = database,
            Description = description,
            Sql = sb.ToString(),
            Secrets = allSecrets,
            ContinueOnError = continueOnError,
        };
    }
}
