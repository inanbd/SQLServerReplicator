using System.Data;
using System.Data.Common;

namespace SqlServerReplicator.SqlServer;

/// <summary>
/// Reads columns by name and tolerates columns that a given SQL Server version doesn't return,
/// because system procedure result sets change between versions.
/// </summary>
internal sealed class ColumnMap
{
    private readonly Dictionary<string, int> _ordinals;
    private readonly IDataRecord _record;

    public ColumnMap(DbDataReader reader)
    {
        _record = reader;
        _ordinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            _ordinals.TryAdd(reader.GetName(i), i);
        }
    }

    public bool Has(string column) => _ordinals.ContainsKey(column);

    public object? Value(string column)
    {
        if (!_ordinals.TryGetValue(column, out var ordinal) || _record.IsDBNull(ordinal))
        {
            return null;
        }

        return _record.GetValue(ordinal);
    }

    public string? String(string column) => Value(column)?.ToString();

    public int? Int(string column) => Value(column) switch
    {
        null => null,
        int i => i,
        IConvertible c => c.ToInt32(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    public bool Bool(string column) => Value(column) switch
    {
        null => false,
        bool b => b,
        string s => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1",
        IConvertible c => c.ToInt32(System.Globalization.CultureInfo.InvariantCulture) != 0,
        _ => false,
    };

    public DateTime? DateTime(string column) => Value(column) as DateTime?;

    public Guid? Guid(string column) => Value(column) as Guid?;
}
