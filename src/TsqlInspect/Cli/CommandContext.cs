using System.CommandLine;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Cli;

/// <summary>Per-invocation state: parsed options, output limits and the metadata that goes into <c>meta</c>.</summary>
public sealed class CommandContext(ParseResult parse, string commandPath)
{
    public ParseResult Parse { get; } = parse;
    public string CommandPath { get; } = commandPath;
    public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();

    public bool Pretty => Parse.GetValue(GlobalOptions.Pretty);
    public int MaxRows => Math.Max(0, Parse.GetValue(GlobalOptions.MaxRows));
    public int MaxChars => Math.Max(0, Parse.GetValue(GlobalOptions.MaxChars));
    /// <summary>Row limit for reading result sets (null = unlimited).</summary>
    public int? RowLimit => MaxRows == 0 ? null : MaxRows;

    public string? Server { get; private set; }
    public string? Database { get; private set; }
    public long? RowCount { get; set; }
    public long? TotalCount { get; set; }
    public string? RulesVersion { get; set; }
    public CoverageTracker Coverage { get; } = new();
    public List<string> Truncations { get; } = [];
    public List<string> Warnings { get; } = [];
    public JsonObject ExtraMeta { get; } = [];

    public T Get<T>(Option<T> option) => Parse.GetValue(option)!;
    public T Get<T>(Argument<T> argument) => Parse.GetValue(argument)!;

    public async Task<SqlSession> OpenAsync(CancellationToken ct, bool readOnlyIntent = false)
    {
        var session = await SqlSession.OpenAsync(ConnectionSettings.From(Parse, readOnlyIntent), ct);
        Server = session.ServerName;
        Database = session.Database;
        return session;
    }

    public void MarkTruncated(string reason)
    {
        if (!Truncations.Contains(reason)) Truncations.Add(reason);
    }

    public void Warn(string message)
    {
        if (!Warnings.Contains(message)) Warnings.Add(message);
    }

    /// <summary>Applies --max-chars to a string value.</summary>
    public string Truncate(string value) => Truncate(value, MaxChars);

    public string Truncate(string value, int limit)
    {
        if (limit <= 0 || value.Length <= limit) return value;
        MarkTruncated($"string values truncated to {limit} chars (use --max-chars 0 for full text)");
        return value[..limit] + $"…[+{value.Length - limit} chars]";
    }

    public JsonNode? Value(object? value) => Json.From(value, Truncate);

    public JsonObject RowToJson(Row row, bool camelCase = false)
    {
        var obj = new JsonObject();
        foreach (var (k, v) in row)
        {
            var key = camelCase ? RuleCatalog.MetricKey(k) : k;
            if (obj.ContainsKey(key)) key = k;
            obj[key] = Value(v);
        }
        return obj;
    }

    /// <summary>Converts a result set to a JSON array of row objects and records truncation in meta.</summary>
    public JsonArray RowsToJson(ResultSet rs, string? label = null, bool camelCase = false)
    {
        if (rs.Truncated)
        {
            MarkTruncated($"{label ?? "rows"}: returned {rs.Rows.Count} of {rs.TotalRows} (use --max-rows to change)");
        }
        return new JsonArray([.. rs.Rows.Select(r => (JsonNode?)RowToJson(r, camelCase))]);
    }

    /// <summary>Takes at most --max-rows items from a list, recording truncation.</summary>
    public List<T> Limit<T>(IReadOnlyCollection<T> items, string label)
    {
        if (RowLimit is { } max && items.Count > max)
        {
            MarkTruncated($"{label}: returned {max} of {items.Count} (use --max-rows to change)");
            return [.. items.Take(max)];
        }
        return [.. items];
    }
}
