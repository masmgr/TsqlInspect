using System.CommandLine;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Objects;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Ddl;

public static class DdlCommands
{
    public static Command Create()
    {
        var group = new Command("ddl", "Get object DDL and search definitions / names / columns.")
        {
            CreateGet(),
            CreateSearch()
        };
        return group;
    }

    private static DocumentedCommand CreateGet()
    {
        var names = new Argument<string[]>("names")
        {
            Description = "One or more object names (name, schema.name, [schema].[name]).",
            Arity = ArgumentArity.OneOrMore,
        };
        var noIndexes = new Option<bool>("--no-indexes") { Description = "Tables: omit CREATE INDEX statements." };
        var noFks = new Option<bool>("--no-foreign-keys") { Description = "Tables: omit foreign keys." };
        var noTriggers = new Option<bool>("--no-triggers") { Description = "Tables: omit triggers." };
        var lineNumbers = new Option<bool>("--line-numbers") { Description = "Prefix each DDL line with its 1-based line number (matches target.line in `tune proc`)." };
        var lines = new Option<string?>("--lines") { Description = "Return only a 1-based line range of each DDL, e.g. 10-40, 25, 100-, -50." };

        var cmd = new DocumentedCommand("get", "Get the DDL of objects. Tables are scripted from catalog views (columns, defaults, identity, computed columns, PK/UNIQUE/CHECK, indexes, foreign keys, triggers). Views, procedures, functions and triggers return their stored definition. Also supports synonyms, sequences, user-defined (table) types and constraints.")
        {
            names, noIndexes, noFks, noTriggers, lineNumbers, lines,
        };
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.Metadata,
            Output = "{objects:[{input, ok:true, schema, name, fullName, type, typeCode, typeDesc, objectId, ddl, totalLines, lineRange?{start, end}, notes[]} | {input, ok:false, error:{code, message, hint, details}}]}",
            Examples =
            [
                "tsqlinspect ddl get dbo.Orders",
                "tsqlinspect ddl get dbo.usp_GetOrders dbo.vw_OrderSummary",
                "tsqlinspect ddl get dbo.usp_GetOrders --lines 10-40 --line-numbers",
                "tsqlinspect ddl get Orders --no-triggers --max-chars 4000",
            ],
            Notes =
            [
                "Statements are separated by GO lines.",
                "With a single name, a lookup failure is returned as the command error. With several names, each item has its own ok/error.",
                "Use --lines <start-end> --line-numbers to inspect a specific target.line from `tune proc` without fetching the entire definition.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var rangeText = ctx.Get(lines);
            (int? Start, int? End)? lineRange = rangeText is not null ? ParseLineRange(rangeText) : null;
            var withLineNumbers = ctx.Get(lineNumbers);

            await using var s = await ctx.OpenAsync(ct);
            var options = new ScriptOptions
            {
                Indexes = !ctx.Get(noIndexes),
                ForeignKeys = !ctx.Get(noFks),
                Triggers = !ctx.Get(noTriggers),
            };
            var inputs = ctx.Get(names);
            var items = new JsonArray();
            foreach (var input in inputs)
            {
                try
                {
                    var obj = await ObjectResolver.ResolveAsync(s, input, ct);
                    var result = await DdlScripter.ScriptAsync(s, obj, options, ct);
                    var o = new JsonObject { ["input"] = input, ["ok"] = true };
                    Json.Merge(o, obj.ToJson());
                    if (result.Ddl is null)
                    {
                        o["ddl"] = null;
                    }
                    else
                    {
                        var (formatted, totalLines, actualRange) = SliceDdl(result.Ddl, lineRange, withLineNumbers);
                        o["ddl"] = ctx.Truncate(formatted);
                        o["totalLines"] = totalLines;
                        if (actualRange is { } ar)
                            o["lineRange"] = new JsonObject { ["start"] = ar.Start, ["end"] = ar.End };
                    }
                    o["notes"] = Json.Strings(result.Notes);
                    items.Add(o);
                }
                catch (CliException ex) when (inputs.Length > 1)
                {
                    items.Add(new JsonObject { ["input"] = input, ["ok"] = false, ["error"] = Handler.ToError(ex) });
                }
            }
            ctx.RowCount = items.Count;
            return new JsonObject { ["objects"] = items };
        });
        return cmd;
    }

    private static DocumentedCommand CreateSearch()
    {
        var pattern = new Argument<string>("pattern") { Description = "Text to search for (literal, case-insensitive by default)." };
        var scope = new Option<string>("--in")
        {
            Description = "Where to search: definition (module source of views/procs/functions/triggers), name (object names), column (column names of tables/views), all.",
            DefaultValueFactory = _ => "all",
        }.AcceptOnlyFromAmong("all", "definition", "name", "column");
        var regex = new Option<bool>("--regex") { Description = "Treat the pattern as a .NET regular expression." };
        var caseSensitive = new Option<bool>("--case-sensitive") { Description = "Case-sensitive matching." };
        var wholeWord = new Option<bool>("--whole-word") { Description = "Match whole words only." };
        var type = ObjectsCommands.TypeOption();
        var schema = new Option<string?>("--schema") { Description = "Only objects in this schema." };
        var context = new Option<int>("--context") { Description = "Lines of context to include before/after each definition hit.", DefaultValueFactory = _ => 0 };
        var maxHits = new Option<int>("--max-hits") { Description = "Maximum hits (lines) reported per object.", DefaultValueFactory = _ => 10 };

        var cmd = new DocumentedCommand("search", "Search module definitions (with line numbers), object names and column names. Good for finding every place a table, column or string literal is used.")
        {
            pattern, scope, regex, caseSensitive, wholeWord, type, schema, context, maxHits,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{pattern, in, regex, summary:{definitionObjects, definitionHits, names, columns}, definitionMatches:[{schema, name, fullName, type, typeCode, matchCount, hits:[{line, text, context?[]}]}], nameMatches:[{schema, name, fullName, type, typeCode}], columnMatches:[{schema, table, tableType, column, dataType}]}",
            Examples =
            [
                "tsqlinspect ddl search CustomerId",
                "tsqlinspect ddl search \"dbo.Orders\" --in definition --type procedure",
                "tsqlinspect ddl search \"NOLOCK|READUNCOMMITTED\" --regex --in definition",
                "tsqlinspect ddl search Email --in column",
            ],
            Notes = ["Definition search is done client-side, so it is collation independent and supports regex. Encrypted modules cannot be searched."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var text = ctx.Get(pattern);
            var where = ctx.Get(scope);
            var options = RegexOptions.CultureInvariant | RegexOptions.Compiled | (ctx.Get(caseSensitive) ? RegexOptions.None : RegexOptions.IgnoreCase);
            var body = ctx.Get(regex) ? text : Regex.Escape(text);
            if (ctx.Get(wholeWord)) body = $@"(?<![\w@#$]){body}(?![\w@#$])";
            Regex re;
            try { re = new Regex(body, options, TimeSpan.FromSeconds(2)); }
            catch (ArgumentException ex) { throw CliException.InvalidArgument($"Invalid regular expression: {ex.Message}"); }

            await using var s = await ctx.OpenAsync(ct);
            var codes = ObjectKinds.Expand(ctx.Get(type));
            var schemaName = ctx.Get(schema);
            var result = new JsonObject { ["pattern"] = text, ["in"] = where, ["regex"] = ctx.Get(regex) };
            var summary = new JsonObject();
            result["summary"] = summary;
            long total = 0;

            if (where is "all" or "definition")
                total += await SearchDefinitionsAsync(s, ctx, re, schemaName, codes, ctx.Get(context), Math.Max(1, ctx.Get(maxHits)), summary, result, ct);

            if (where is "all" or "name")
                total += await SearchNamesAsync(s, ctx, re, schemaName, codes, summary, result, ct);

            if (where is "all" or "column")
                total += await SearchColumnsAsync(s, ctx, re, schemaName, summary, result, ct);

            ctx.TotalCount = total;
            ctx.RowCount = result.Select(p => p.Value).OfType<JsonArray>().Sum(a => (long)a.Count);
            return result;
        });
        return cmd;
    }

    private static async Task<int> SearchDefinitionsAsync(
        SqlSession s,
        CommandContext ctx,
        Regex re,
        string? schemaName,
        string[]? codes,
        int contextLines,
        int maxHits,
        JsonObject summary,
        JsonObject result,
        CancellationToken ct)
    {
        var p = new Dictionary<string, object?> { ["@schema"] = schemaName };
        var filter = ObjectKinds.SqlFilter(codes, "o.type", p);
        var rows = await s.RowsAsync($"""
            SELECT s.name AS schema_name, o.name, RTRIM(o.type) AS type_code, m.definition
            FROM sys.sql_modules m
            JOIN sys.objects o ON o.object_id = m.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE m.definition IS NOT NULL AND (@schema IS NULL OR s.name = @schema) {filter}
            ORDER BY s.name, o.name
            """, p, ct);
        var matches = new List<JsonObject>();
        var hitCount = 0;
        foreach (var r in rows)
        {
            var m = SearchDefinition(r.Str("definition")!, re, contextLines, maxHits, ctx);
            if (m is null) continue;
            hitCount += m["matchCount"]!.GetValue<int>();
            var o = new JsonObject
            {
                ["schema"] = r.Str("schema_name"),
                ["name"] = r.Str("name"),
                ["fullName"] = $"{r.Str("schema_name")}.{r.Str("name")}",
                ["type"] = ObjectKinds.KindOf(r.Str("type_code")!),
                ["typeCode"] = r.Str("type_code"),
            };
            Json.Merge(o, m);
            matches.Add(o);
        }
        summary["definitionObjects"] = matches.Count;
        summary["definitionHits"] = hitCount;
        result["definitionMatches"] = Json.Array(ctx.Limit(matches, "definitionMatches"));
        return matches.Count;
    }

    private static async Task<int> SearchNamesAsync(
        SqlSession s,
        CommandContext ctx,
        Regex re,
        string? schemaName,
        string[]? codes,
        JsonObject summary,
        JsonObject result,
        CancellationToken ct)
    {
        var p = new Dictionary<string, object?> { ["@schema"] = schemaName };
        var filter = ObjectKinds.SqlFilter(codes ?? [.. ObjectKinds.DefaultListCodes, "TT"], "o.type", p);
        var rows = (await s.RowsAsync($"""
            SELECT s.name AS schema_name, o.name, RTRIM(o.type) AS type_code
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND (@schema IS NULL OR s.name = @schema) {filter}
            ORDER BY s.name, o.name
            """, p, ct)).Where(r => re.IsMatch(r.Str("name")!)).ToList();
        summary["names"] = rows.Count;
        result["nameMatches"] = Json.Array(ctx.Limit(rows, "nameMatches").Select(r => (JsonNode?)new JsonObject
        {
            ["schema"] = r.Str("schema_name"),
            ["name"] = r.Str("name"),
            ["fullName"] = $"{r.Str("schema_name")}.{r.Str("name")}",
            ["type"] = ObjectKinds.KindOf(r.Str("type_code")!),
            ["typeCode"] = r.Str("type_code"),
        }));
        return rows.Count;
    }

    private static async Task<int> SearchColumnsAsync(
        SqlSession s,
        CommandContext ctx,
        Regex re,
        string? schemaName,
        JsonObject summary,
        JsonObject result,
        CancellationToken ct)
    {
        var rows = (await s.RowsAsync("""
            SELECT s.name AS schema_name, o.name AS table_name, RTRIM(o.type) AS type_code, c.name AS column_name,
                   t.name AS type_name, SCHEMA_NAME(t.schema_id) AS type_schema, t.is_user_defined, c.max_length, c.precision, c.scale
            FROM sys.columns c
            JOIN sys.objects o ON o.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'IF', 'TF') AND (@schema IS NULL OR s.name = @schema)
            ORDER BY s.name, o.name, c.column_id
            """, new Dictionary<string, object?> { ["@schema"] = schemaName }, ct)).Where(r => re.IsMatch(r.Str("column_name")!)).ToList();
        summary["columns"] = rows.Count;
        result["columnMatches"] = Json.Array(ctx.Limit(rows, "columnMatches").Select(r => (JsonNode?)new JsonObject
        {
            ["schema"] = r.Str("schema_name"),
            ["table"] = r.Str("table_name"),
            ["tableType"] = ObjectKinds.KindOf(r.Str("type_code")!),
            ["column"] = r.Str("column_name"),
            ["dataType"] = SqlText.FormatType(r.Str("type_name")!, r.Str("type_schema"), r.Bool("is_user_defined"), r.Int("max_length"), r.Int("precision"), r.Int("scale"), quote: false),
        }));
        return rows.Count;
    }

    /// <summary>Finds matching lines in a module definition. Returns null when there is no match.</summary>
    public static JsonObject? SearchDefinition(string definition, Regex re, int contextLines, int maxHits, CommandContext? ctx = null)
    {
        var span = definition.AsSpan();
        var hits = new JsonArray();
        var count = 0;
        List<(int Start, int Length)>? lineRanges = null;
        var lineIndex = 0;
        var pos = 0;

        while (true)
        {
            var nl = span[pos..].IndexOf('\n');
            var lineEnd = nl >= 0 ? pos + nl : span.Length;
            var contentEnd = lineEnd > pos && span[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            var lineSpan = span[pos..contentEnd];

            if (re.IsMatch(lineSpan))
            {
                var lineText = lineSpan.ToString();
                var matches = re.Matches(lineText);
                if (matches.Count > 0)
                {
                    count += matches.Count;
                    if (hits.Count < maxHits)
                    {
                        var hit = new JsonObject
                        {
                            ["line"] = lineIndex + 1,
                            ["text"] = Snippet(lineText, matches[0].Index),
                        };
                        if (contextLines > 0)
                        {
                            lineRanges ??= BuildLineRanges(definition);
                            var from = Math.Max(0, lineIndex - contextLines);
                            var to = Math.Min(lineRanges.Count - 1, lineIndex + contextLines);
                            var ctxArr = new JsonArray();
                            for (var n = from; n <= to; n++)
                            {
                                var (s, len) = lineRanges[n];
                                ctxArr.Add($"{n + 1}: {Snippet(definition.Substring(s, len), 0)}");
                            }
                            hit["context"] = ctxArr;
                        }
                        hits.Add(hit);
                    }
                }
            }

            if (nl < 0) break;
            pos = lineEnd + 1;
            lineIndex++;
        }

        if (count == 0) return null;
        if (count > hits.Count) ctx?.MarkTruncated("definition hits per object limited by --max-hits");
        return new JsonObject { ["matchCount"] = count, ["hits"] = hits };
    }

    /// <summary>Parses a 1-based line range: "10-40", "25", "10-", "-40".</summary>
    public static (int? Start, int? End) ParseLineRange(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            throw CliException.InvalidArgument("Empty --lines range.", "Use start-end (e.g. 10-40), a single line (25), start- (100-) or -end (-50).");

        var dash = trimmed.IndexOf('-');
        if (dash < 0)
        {
            if (!int.TryParse(trimmed, out var single) || single < 1)
                throw CliException.InvalidArgument($"Invalid --lines value '{text}'.", "Line numbers must be positive integers (1-based).");
            return (single, single);
        }

        var left = trimmed[..dash].Trim();
        var right = trimmed[(dash + 1)..].Trim();
        if (left.Length == 0 && right.Length == 0)
            throw CliException.InvalidArgument($"Invalid --lines range '{text}'.", "Specify at least a start or end line, e.g. 10-40, 10-, -40.");

        int? start = null;
        int? end = null;
        if (left.Length > 0)
        {
            if (!int.TryParse(left, out var s) || s < 1)
                throw CliException.InvalidArgument($"Invalid start line '{left}' in --lines '{text}'.");
            start = s;
        }
        if (right.Length > 0)
        {
            if (!int.TryParse(right, out var e) || e < 1)
                throw CliException.InvalidArgument($"Invalid end line '{right}' in --lines '{text}'.");
            end = e;
        }
        if (start is not null && end is not null && start > end)
            throw CliException.InvalidArgument($"Invalid --lines range '{text}': start ({start}) > end ({end}).");
        return (start, end);
    }

    /// <summary>Slices DDL text by 1-based line range and optionally prefixes each line with its line number.</summary>
    public static (string Text, int TotalLines, (int Start, int End)? AppliedRange) SliceDdl(
        string ddl,
        (int? Start, int? End)? range,
        bool lineNumbers)
    {
        var ranges = BuildLineRanges(ddl);
        var total = ranges.Count;
        if (range is null && !lineNumbers)
            return (ddl, total, null);

        var startLine = Math.Clamp(range?.Start ?? 1, 1, Math.Max(1, total));
        var endLine = Math.Clamp(range?.End ?? total, 0, total);
        var sb = new System.Text.StringBuilder();
        if (total > 0 && startLine <= endLine)
        {
            for (var line = startLine; line <= endLine; line++)
            {
                if (line > startLine) sb.Append('\n');
                var (offset, len) = ranges[line - 1];
                if (lineNumbers) sb.Append(line).Append(": ");
                sb.Append(ddl, offset, len);
            }
        }
        return (sb.ToString(), total, range is not null ? (startLine, endLine) : null);
    }

    private static List<(int Start, int Length)> BuildLineRanges(string text)
    {
        var ranges = new List<(int, int)>();
        var span = text.AsSpan();
        var pos = 0;
        while (true)
        {
            var nl = span[pos..].IndexOf('\n');
            var lineEnd = nl >= 0 ? pos + nl : span.Length;
            var contentEnd = lineEnd > pos && span[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            ranges.Add((pos, contentEnd - pos));
            if (nl < 0) break;
            pos = lineEnd + 1;
        }
        return ranges;
    }

    private static string Snippet(string line, int matchIndex)
    {
        const int max = 300;
        var trimmed = line.TrimEnd();
        if (trimmed.Length <= max) return trimmed.Trim();
        var start = Math.Max(0, Math.Min(matchIndex - 100, trimmed.Length - max));
        return (start > 0 ? "…" : "") + trimmed.Substring(start, max).Trim() + (start + max < trimmed.Length ? "…" : "");
    }
}
