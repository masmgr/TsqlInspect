using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TsqlInspect.Output;

public static class Json
{
    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions Indented = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static string Serialize(JsonNode? node, bool pretty) =>
        node is null ? "null" : node.ToJsonString(pretty ? Indented : Compact);

    public static void Write(JsonNode node, bool pretty)
    {
        var stdout = Console.Out;
        stdout.Write(Serialize(node, pretty));
        stdout.Write('\n');
        stdout.Flush();
    }

    /// <summary>Converts a CLR value read from SQL Server into a JSON node.</summary>
    public static JsonNode? From(object? value, Func<string, string>? truncate = null)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case JsonNode n:
                return n;
            case string s:
                return JsonValue.Create(truncate is null ? s : truncate(s));
            case byte[] bytes:
                var hex = "0x" + Convert.ToHexString(bytes);
                return JsonValue.Create(truncate is null ? hex : truncate(hex));
            case IEnumerable<string> strings:
                return new JsonArray([.. strings.Select(x => (JsonNode?)JsonValue.Create(x))]);
            default:
                if (TryConvertScalar(value, out var node))
                    return node;
                var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return JsonValue.Create(truncate is null ? text : truncate(text));
        }
    }

    private static bool TryConvertScalar(object value, out JsonNode? node)
    {
        node = value switch
        {
            System.Data.SqlTypes.SqlDecimal number => JsonNode.Parse(number.ToString()),
            bool b => JsonValue.Create(b),
            byte v => JsonValue.Create(v),
            short v => JsonValue.Create(v),
            int v => JsonValue.Create(v),
            long v => JsonValue.Create(v),
            // Normalize scale so 2.015000000000000000 becomes 2.015 (fewer tokens, same value).
            decimal v => JsonValue.Create(v / 1.000000000000000000000000000000000m),
            double v => double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)),
            float v => float.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)),
            DateTime dt => JsonValue.Create(dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
            DateTimeOffset dto => JsonValue.Create(dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)),
            TimeSpan ts => JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture)),
            Guid g => JsonValue.Create(g.ToString()),
            _ => null,
        };
        return node is not null;
    }

    /// <summary>Copies (deep clones) every member of <paramref name="source"/> into <paramref name="target"/>, overwriting existing keys.</summary>
    public static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (k, v) in source) target[k] = v?.DeepClone();
    }

    public static JsonArray Array(IEnumerable<JsonNode?> items) => new([.. items]);

    public static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(x => (JsonNode?)JsonValue.Create(x))]);

    /// <summary>"ParameterCompiledValue" -> "parameterCompiledValue".</summary>
    public static string CamelCase(string name) =>
        string.IsNullOrEmpty(name) || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
