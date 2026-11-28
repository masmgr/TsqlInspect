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
            case System.Data.SqlTypes.SqlDecimal number:
                return JsonNode.Parse(number.ToString());
            case JsonNode n:
                return n;
            case string s:
                return JsonValue.Create(truncate is null ? s : truncate(s));
            case bool b:
                return JsonValue.Create(b);
            case byte v: return JsonValue.Create(v);
            case short v: return JsonValue.Create(v);
            case int v: return JsonValue.Create(v);
            case long v: return JsonValue.Create(v);
            // Normalize scale so 2.015000000000000000 becomes 2.015 (fewer tokens, same value).
            case decimal v: return JsonValue.Create(v / 1.000000000000000000000000000000000m);
            case double v: return double.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture));
            case float v: return float.IsFinite(v) ? JsonValue.Create(v) : JsonValue.Create(v.ToString(CultureInfo.InvariantCulture));
            case DateTime dt:
                return JsonValue.Create(dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
            case DateTimeOffset dto:
                return JsonValue.Create(dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));
            case TimeSpan ts:
                return JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture));
            case Guid g:
                return JsonValue.Create(g.ToString());
            case byte[] bytes:
                var hex = "0x" + Convert.ToHexString(bytes);
                return JsonValue.Create(truncate is null ? hex : truncate(hex));
            case IEnumerable<string> strings:
                return new JsonArray([.. strings.Select(x => (JsonNode?)JsonValue.Create(x))]);
            default:
                var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return JsonValue.Create(truncate is null ? text : truncate(text));
        }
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
