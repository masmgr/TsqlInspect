using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace TsqlInspect.Data;

/// <summary>One row of a result set. Column lookup is case-insensitive; SQL NULL is stored as null.</summary>
public sealed class Row : Dictionary<string, object?>
{
    public Row() : base(StringComparer.OrdinalIgnoreCase) { }
    public Row(int capacity) : base(capacity, StringComparer.OrdinalIgnoreCase) { }

    public object? Get(string column) => TryGetValue(column, out var v)
        ? (v is System.Data.SqlTypes.SqlDecimal number ? number.ToString() : v)
        : null;

    public string? Str(string column) => Get(column) switch
    {
        null => null,
        string s => s,
        var v => Convert.ToString(v, CultureInfo.InvariantCulture),
    };

    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Intentional typed column accessor matching Str/LongN/DblN/Bool.")]
    public int Int(string column) => IntN(column) ?? 0;

    public int? IntN(string column) => Get(column) switch
    {
        null => null,
        string s => int.Parse(s, CultureInfo.InvariantCulture),
        var v => Convert.ToInt32(v, CultureInfo.InvariantCulture),
    };

    public long? LongN(string column) => Get(column) switch
    {
        null => null,
        var v => Convert.ToInt64(v, CultureInfo.InvariantCulture),
    };

    public double? DblN(string column) => Get(column) switch
    {
        null => null,
        var v => Convert.ToDouble(v, CultureInfo.InvariantCulture),
    };

    public bool Bool(string column) => Get(column) switch
    {
        null => false,
        bool b => b,
        string s => s is "1" or "true" or "True",
        var v => Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0,
    };
}

public sealed record ColumnMeta(string Name, string SqlType);

public sealed class ResultSet
{
    public List<ColumnMeta> Columns { get; } = [];
    public List<Row> Rows { get; } = [];
    /// <summary>Total rows produced by the server (may exceed <see cref="Rows"/>.Count when limited).</summary>
    public long TotalRows { get; set; }
    public bool Truncated { get; set; }
}
