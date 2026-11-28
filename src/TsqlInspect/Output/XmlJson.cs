using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace TsqlInspect.Output;

/// <summary>Generic XML → JSON conversion for DMV XML payloads (ring buffer records, Extended Events data).</summary>
public static class XmlJson
{
    /// <summary>
    /// Converts an element: attributes and child elements become members, repeated child names become arrays,
    /// an element with only text becomes a scalar (numbers and true/false are typed).
    /// When an element has both attributes/children and text, the text is stored under <c>#text</c>.
    /// </summary>
    public static JsonNode? Convert(XElement element, Func<string, string>? truncate = null)
    {
        JsonObject? obj = null;
        if (element.HasAttributes)
        {
            foreach (var a in element.Attributes())
            {
                if (a.IsNamespaceDeclaration) continue;
                obj ??= new JsonObject();
                obj[a.Name.LocalName] = Scalar(a.Value, truncate);
            }
        }

        if (!element.HasElements)
        {
            if (obj is null) return Scalar(element.Value, truncate);
            if (element.Value.Length > 0) obj["#text"] = Scalar(element.Value, truncate);
            return obj;
        }

        obj ??= new JsonObject();
        var grouped = new Dictionary<string, List<XElement>>(StringComparer.Ordinal);
        List<string>? order = null;
        foreach (var child in element.Elements())
        {
            var key = child.Name.LocalName;
            if (!grouped.TryGetValue(key, out var list))
            {
                grouped[key] = list = [];
                (order ??= []).Add(key);
            }
            list.Add(child);
        }
        if (order is not null)
        {
            foreach (var key in order)
            {
                var items = grouped[key];
                var targetKey = UniqueKey(obj, key);
                if (items.Count == 1)
                {
                    obj[targetKey] = Convert(items[0], truncate);
                }
                else
                {
                    var arr = new JsonArray();
                    foreach (var item in items) arr.Add(Convert(item, truncate));
                    obj[targetKey] = arr;
                }
            }
        }
        return obj;
    }

    /// <summary>Converts XML text; returns the raw string when it is not well-formed.</summary>
    public static JsonNode? Parse(string xml, Func<string, string>? truncate = null)
    {
        try
        {
            return Convert(XElement.Parse(xml), truncate);
        }
        catch (System.Xml.XmlException)
        {
            return JsonValue.Create(truncate is null ? xml : truncate(xml));
        }
    }

    /// <summary>Typed scalar: long, decimal, bool or (truncated) string.</summary>
    public static JsonNode? Scalar(string? text, Func<string, string>? truncate = null)
    {
        if (text is null) return null;
        var t = text.Trim();
        if (t.Length is > 0 and < 20 && (char.IsDigit(t[0]) || (t[0] == '-' && t.Length > 1)) && !LooksPadded(t))
        {
            if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
            if (decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
        }
        if (t is "true" or "false") return JsonValue.Create(t == "true");
        return JsonValue.Create(truncate is null ? text : truncate(text));
    }

    // "007" or "1.10" style identifiers should stay strings (leading zeros would be lost).
    private static bool LooksPadded(string t) => t.Length > 1 && t[0] == '0' && t[1] != '.';

    private static string UniqueKey(JsonObject obj, string key)
    {
        if (!obj.ContainsKey(key)) return key;
        for (var n = 2; ; n++)
        {
            var k = $"{key}_{n}";
            if (!obj.ContainsKey(k)) return k;
        }
    }
}
