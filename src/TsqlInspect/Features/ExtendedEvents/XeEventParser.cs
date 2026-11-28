using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TsqlInspect.Output;

namespace TsqlInspect.Features.ExtendedEvents;

/// <summary>One Extended Events event: name, UTC timestamp and its &lt;event&gt; XML.</summary>
public sealed record XeEvent(string Name, DateTimeOffset? Timestamp, XElement Element);

/// <summary>Filters applied to events (name list, time window, substring of the event XML).</summary>
public sealed record XeFilter(IReadOnlyCollection<string> Events, DateTimeOffset? From, DateTimeOffset? To, string? Contains)
{
    public static readonly XeFilter None = new([], null, null, null);

    public bool Matches(XeEvent e, string? rawXml = null)
    {
        if (Events.Count > 0 && !Events.Contains(e.Name, StringComparer.OrdinalIgnoreCase)) return false;
        if (From is { } f && e.Timestamp is { } t1 && t1 < f) return false;
        if (To is { } u && e.Timestamp is { } t2 && t2 >= u) return false;
        if (Contains is { Length: > 0 } c && !(rawXml ?? e.Element.ToString(SaveOptions.DisableFormatting)).Contains(c, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}

/// <summary>Parses XE target data (ring_buffer XML, event_file rows) and deadlock graphs into JSON.</summary>
public static partial class XeEventParser
{
    /// <summary>Parses one &lt;event&gt; element (one event_file row or one child of RingBufferTarget).</summary>
    public static XeEvent? ParseEvent(XElement element)
    {
        if (element.Name.LocalName != "event") return null;
        var name = (string?)element.Attribute("name") ?? "";
        return new XeEvent(name, ParseTimestamp((string?)element.Attribute("timestamp")), element);
    }

    public static XeEvent? ParseEvent(string eventXml)
    {
        try
        {
            return ParseEvent(XElement.Parse(eventXml));
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>All events of a ring_buffer target_data document (&lt;RingBufferTarget&gt;&lt;event .../&gt;...).</summary>
    public static List<XeEvent> ParseRingBuffer(string targetData)
    {
        var root = XElement.Parse(targetData);
        return [.. root.Elements("event").Select(ParseEvent).OfType<XeEvent>()];
    }

    /// <summary>Applies the filter, sorts newest first and keeps at most <paramref name="top"/> events.</summary>
    public static (List<XeEvent> Events, int Matched) Select(IEnumerable<XeEvent> events, XeFilter filter, int top)
    {
        var matched = events.Where(e => filter.Matches(e)).OrderByDescending(e => e.Timestamp ?? DateTimeOffset.MinValue).ToList();
        return (top > 0 ? [.. matched.Take(top)] : matched, matched.Count);
    }

    /// <summary>UTC ISO-8601 with a Z suffix, e.g. 2026-11-28T01:00:00.123Z.</summary>
    public static string? FormatTimestamp(DateTimeOffset? t) =>
        t?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseTimestamp(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    /// <summary>
    /// <c>{name, package, timestamp, data:{field: value | {value, text}}, actions:{name: value}}</c>.
    /// Values holding XML (deadlock graphs, sp_server_diagnostics data) are returned as XML text.
    /// </summary>
    public static JsonObject ToJson(XeEvent e, Func<string, string>? truncate = null)
    {
        var o = new JsonObject
        {
            ["name"] = e.Name,
            ["package"] = (string?)e.Element.Attribute("package"),
            ["timestamp"] = FormatTimestamp(e.Timestamp),
        };
        var data = new JsonObject();
        foreach (var d in e.Element.Elements("data")) data[Key(data, d)] = FieldValue(d, truncate);
        o["data"] = data;
        var actions = new JsonObject();
        foreach (var a in e.Element.Elements("action")) actions[Key(actions, a)] = FieldValue(a, truncate);
        if (actions.Count > 0) o["actions"] = actions;
        return o;
    }

    private static string Key(JsonObject target, XElement field)
    {
        var name = (string?)field.Attribute("name") ?? "value";
        return target.ContainsKey(name) ? $"{name}_{target.Count}" : name;
    }

    /// <summary>The value of a &lt;data&gt;/&lt;action&gt; element: scalar, {value, text} for maps, or XML text.</summary>
    public static JsonNode? FieldValue(XElement field, Func<string, string>? truncate = null)
    {
        var valueEl = field.Element("value");
        var textEl = field.Element("text");
        JsonNode? value;
        if (valueEl is null) value = null;
        else if (valueEl.HasElements) value = JsonValue.Create(Cut(string.Concat(valueEl.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))), truncate));
        else value = IsTextType(field) ? JsonValue.Create(Cut(valueEl.Value, truncate)) : XmlJson.Scalar(valueEl.Value, truncate);

        var text = textEl?.Value;
        if (!string.IsNullOrEmpty(text) && text != valueEl?.Value)
        {
            return new JsonObject { ["value"] = value, ["text"] = Cut(text, truncate) };
        }
        return value;
    }

    // unicode_string / ansi_string values must stay strings even when they look numeric.
    private static bool IsTextType(XElement field) =>
        ((string?)field.Element("type")?.Attribute("name"))?.Contains("string", StringComparison.OrdinalIgnoreCase) == true;

    private static string Cut(string s, Func<string, string>? truncate) => truncate is null ? s : truncate(s);

    /// <summary>The XML text of a data field (e.g. xml_report of xml_deadlock_report) or null.</summary>
    public static XElement? DataXml(XeEvent e, string field) =>
        e.Element.Elements("data").FirstOrDefault(d => (string?)d.Attribute("name") == field)?.Element("value")?.Elements().FirstOrDefault();

    public static string? DataText(XeEvent e, string field)
    {
        var d = e.Element.Elements("data").FirstOrDefault(x => (string?)x.Attribute("name") == field);
        if (d is null) return null;
        var text = d.Element("text")?.Value;
        return string.IsNullOrEmpty(text) ? d.Element("value")?.Value : text;
    }

    /// <summary>
    /// Builds the fn_xe_file_target_read_file pattern from a target file name:
    /// "C:\x\system_health_0_1337.xel" or "C:\x\system_health.xel" → "C:\x\system_health*.xel".
    /// </summary>
    public static string FilePattern(string fileName)
    {
        var f = fileName.Trim();
        if (f.EndsWith(".xel", StringComparison.OrdinalIgnoreCase)) f = f[..^4];
        f = RolloverSuffix().Replace(f, "");
        return f.TrimEnd('*') + "*.xel";
    }

    [GeneratedRegex(@"_\d+_\d+$")]
    private static partial Regex RolloverSuffix();

    /// <summary>Structured summary of an xml_deadlock_report graph: victims, processes (with statements), resources (owners/waiters).</summary>
    public static JsonObject ParseDeadlock(XElement deadlock, Func<string, string>? truncate = null)
    {
        var victimIds = deadlock.Element("victim-list")?.Elements("victimProcess").Select(v => (string?)v.Attribute("id")).OfType<string>().ToHashSet()
            ?? [];
        // Older graphs carry the victim on the root: <deadlock victim="processXXXX">.
        if ((string?)deadlock.Attribute("victim") is { } legacyVictim) victimIds.Add(legacyVictim);

        var processes = deadlock.Element("process-list")?.Elements("process").ToList() ?? [];
        var spidOf = processes.ToDictionary(p => (string?)p.Attribute("id") ?? "", p => Int((string?)p.Attribute("spid")));

        var procJson = new JsonArray();
        foreach (var p in processes)
        {
            var id = (string?)p.Attribute("id") ?? "";
            procJson.Add(new JsonObject
            {
                ["id"] = id,
                ["spid"] = spidOf.GetValueOrDefault(id),
                ["isVictim"] = victimIds.Contains(id),
                ["login"] = (string?)p.Attribute("loginname"),
                ["host"] = (string?)p.Attribute("hostname"),
                ["application"] = (string?)p.Attribute("clientapp"),
                ["database"] = (string?)p.Attribute("currentdbname") ?? (string?)p.Attribute("currentdb"),
                ["isolationLevel"] = (string?)p.Attribute("isolationlevel"),
                ["lockMode"] = (string?)p.Attribute("lockMode"),
                ["waitResource"] = (string?)p.Attribute("waitresource"),
                ["waitTimeMs"] = Int((string?)p.Attribute("waittime")),
                ["transactionName"] = (string?)p.Attribute("transactionname"),
                ["tranCount"] = Int((string?)p.Attribute("trancount")),
                ["lastTranStarted"] = (string?)p.Attribute("lasttranstarted"),
                ["status"] = (string?)p.Attribute("status"),
                ["frames"] = Json.Array((p.Element("executionStack")?.Elements("frame") ?? []).Select(f => (JsonNode?)new JsonObject
                {
                    ["procedure"] = (string?)f.Attribute("procname"),
                    ["line"] = Int((string?)f.Attribute("line")),
                    ["text"] = NullIfEmpty(Cut(f.Value.Trim(), truncate)),
                })),
                ["inputBuffer"] = NullIfEmpty(Cut(p.Element("inputbuf")?.Value.Trim() ?? "", truncate)),
            });
        }

        var resJson = new JsonArray();
        foreach (var r in deadlock.Element("resource-list")?.Elements() ?? [])
        {
            resJson.Add(new JsonObject
            {
                ["type"] = r.Name.LocalName,
                ["object"] = (string?)r.Attribute("objectname"),
                ["index"] = (string?)r.Attribute("indexname"),
                ["mode"] = (string?)r.Attribute("mode"),
                ["database"] = Int((string?)r.Attribute("dbid")),
                ["detail"] = ResourceDetail(r),
                ["owners"] = Json.Array((r.Element("owner-list")?.Elements("owner") ?? []).Select(o => (JsonNode?)Party(o, spidOf))),
                ["waiters"] = Json.Array((r.Element("waiter-list")?.Elements("waiter") ?? []).Select(w => (JsonNode?)Party(w, spidOf))),
            });
        }

        return new JsonObject
        {
            ["victims"] = Json.Array(victimIds.Select(v => (JsonNode?)JsonValue.Create(spidOf.GetValueOrDefault(v)))),
            ["processes"] = procJson,
            ["resources"] = resJson,
        };
    }

    private static JsonObject Party(XElement e, Dictionary<string, int?> spidOf)
    {
        var id = (string?)e.Attribute("id") ?? "";
        var o = new JsonObject { ["spid"] = spidOf.GetValueOrDefault(id), ["mode"] = (string?)e.Attribute("mode") };
        if ((string?)e.Attribute("requestType") is { } rt) o["requestType"] = rt;
        return o;
    }

    private static string? ResourceDetail(XElement r) => r.Name.LocalName switch
    {
        "keylock" => $"hobtid={(string?)r.Attribute("hobtid")}",
        "pagelock" => $"fileid={(string?)r.Attribute("fileid")} pageid={(string?)r.Attribute("pageid")}",
        "ridlock" => $"fileid={(string?)r.Attribute("fileid")} pageid={(string?)r.Attribute("pageid")}",
        "objectlock" => $"lockPartition={(string?)r.Attribute("lockPartition")}",
        "exchangeEvent" => $"WaitType={(string?)r.Attribute("WaitType")}",
        _ => null,
    };

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
