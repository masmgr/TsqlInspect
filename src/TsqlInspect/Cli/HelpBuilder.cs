using System.CommandLine;
using System.CommandLine.Completions;
using System.Text.Json.Nodes;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;
using TsqlInspect.Output;

namespace TsqlInspect.Cli;

/// <summary>Builds machine-readable help by walking the System.CommandLine tree plus <see cref="CommandDoc"/>.</summary>
public static class HelpBuilder
{
    public const string ToolDescription =
        "tsqlinspect: AI-friendly SQL Server CLI. Inspect DDL, dependencies, system views & DMVs, Extended Events, ring buffers, health checks, tuning diagnostics, Query Store, execution plans and ad-hoc queries. Every command prints exactly one JSON document to stdout.";

    public static JsonObject Overview(RootCommand root) => new()
    {
        ["tool"] = "tsqlinspect",
        ["version"] = Handler.Version,
        ["description"] = ToolDescription,
        ["usage"] = "tsqlinspect <command> [<subcommand>] [arguments] [options]",
        ["next"] = "Run `tsqlinspect help` for conventions, global options and command usage, `tsqlinspect help <group|command>` for full details of a command, or `tsqlinspect help --all` for everything.",
        ["groups"] = GroupsJson(root),
        ["commands"] = Json.Array(LeafCommands(root).Select(c =>
        {
            var o = new JsonObject
            {
                ["command"] = c.PathOf(),
                ["description"] = c.Description,
            };
            var aliases = CommandAliases(c);
            if (aliases.Count > 0) o["aliases"] = Json.Strings(aliases);
            return (JsonNode?)o;
        })),
    };

    public static JsonObject Full(RootCommand root, IReadOnlyList<string> path, bool all = false)
    {
        Command target = root;
        foreach (var part in path)
        {
            var next = target.Subcommands.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase) || c.Aliases.Contains(part));
            if (next is null)
            {
                throw new CliException(ErrorCodes.InvalidArgument, $"Unknown command '{string.Join(' ', path)}'.",
                    "Run `tsqlinspect help` to list all commands.",
                    Json.Strings(LeafCommands(root).Select(CommandExtensions.PathOf)));
            }
            target = next;
        }

        var result = new JsonObject
        {
            ["tool"] = "tsqlinspect",
            ["version"] = Handler.Version,
        };
        if (path.Count == 0)
        {
            result["description"] = ToolDescription;
            if (!all)
                result["next"] = "Run `tsqlinspect help <group|command>` (e.g. `tsqlinspect help ddl`, `tsqlinspect help querystore top`) for full arguments, options, constraints, output shape and examples, or `tsqlinspect help --all` for every command.";
            result["conventions"] = Conventions(includeShapes: all);
            result["globalOptions"] = Json.Array(GlobalOptions.All.Select(o => (JsonNode?)DescribeOption(o)));
            if (!all)
            {
                result["groups"] = GroupsJson(root);
                result["commands"] = Json.Array(LeafCommands(root).Select(c => (JsonNode?)SummarizeCommand(c)));
                return result;
            }
        }
        else
        {
            result["globalOptionsNote"] = "Connection and output options (--server, --database, --user, --password, --integrated, --trust-server-certificate, --max-rows, --max-chars, --pretty, --timeout ...) apply to every command; see `tsqlinspect help`.";
        }
        result["commands"] = Json.Array(LeafCommands(target).Select(c => (JsonNode?)DescribeCommand(c, compactShapes: path.Count == 0)));
        return result;
    }

    private static JsonArray GroupsJson(RootCommand root) => Json.Array(root.Subcommands.Where(c => c.Subcommands.Count > 0).Select(g =>
    {
        var o = new JsonObject { ["name"] = g.Name };
        if (g.Aliases.Count > 0) o["aliases"] = Json.Strings(g.Aliases);
        o["description"] = g.Description;
        o["commands"] = Json.Strings(LeafCommands(g).Select(c => c.PathOf()));
        return (JsonNode?)o;
    }));

    private static JsonObject SummarizeCommand(Command c)
    {
        var doc = c.GetDoc();
        var o = new JsonObject { ["command"] = c.PathOf() };
        var aliases = CommandAliases(c);
        if (aliases.Count > 0) o["aliases"] = Json.Strings(aliases);
        o["usage"] = Usage(c);
        AddExecutionInfo(o, doc, detailed: false);
        o["description"] = c.Description;
        return o;
    }

    public static IEnumerable<Command> LeafCommands(Command command)
    {
        if (command.Action is not null && command is not RootCommand) yield return command;
        foreach (var sub in command.Subcommands)
        {
            foreach (var leaf in LeafCommands(sub)) yield return leaf;
        }
    }

    private static JsonObject Conventions(bool includeShapes)
    {
        var c = new JsonObject
        {
            ["output"] = "stdout always receives exactly one JSON object (compact; add --pretty to indent). Nothing else is written to stdout. (Note: --help / -h / --version emit plain text; use `tsqlinspect help` for JSON documentation.)",
            ["successEnvelope"] = JsonNode.Parse("""{"ok":true,"command":"<command path>","data":"<command specific, see each command's output>","meta":{"tool":"tsqlinspect","version":"x","schemaVersion":"3","rulesVersion":"...","completeness":"complete|partial","server":"...","database":"...","elapsedMs":12,"rowCount":3,"returnedCount":3,"totalCount":5,"truncated":true,"truncation":["why/what was cut"],"warnings":["non fatal problems"]}}"""),
            ["errorEnvelope"] = JsonNode.Parse("""{"ok":false,"command":"<command path>","error":{"code":"SQL_ERROR","retryable":false,"message":"...","hint":"how to fix","details":{},"sqlErrors":[{"number":208,"severity":16,"state":1,"line":1,"message":"..."}]}}"""),
            ["exitCodes"] = Json.Array(ErrorCodes.All.Select(e => (JsonNode?)new JsonObject { ["code"] = e.Code, ["exitCode"] = e.Exit, ["meaning"] = e.Meaning })
                .Prepend(new JsonObject { ["code"] = "OK", ["exitCode"] = 0, ["meaning"] = "Success." })),
            ["objectNames"] = "Objects are given as name, schema.name or [schema].[name]. Without a schema, a unique match in any schema is used; otherwise AMBIGUOUS_NAME lists the candidates.",
            ["truncation"] = "Lists are limited by --max-rows (default 200) and long strings by --max-chars (default unlimited). When anything is cut, meta.truncated=true and meta.truncation explains it.",
            ["readOnly"] = "`query`, `sys view`, `plan estimated|actual`, and `tune query` connect with ApplicationIntent=ReadOnly. SQL is executed directly without an automatic rollback transaction, so use a read-only login on production servers.",
            ["values"] = "Output: dates are ISO-8601 strings, binary values are 0x-prefixed hex strings, SQL NULL is JSON null, durations are ms unless named otherwise. Input types: time = ISO-8601 or relative (30m, 6h, 7d, 2w); hex = 0x-prefixed or raw hex; name=value = repeatable key=value pairs (leading @ optional).",
        };
        if (includeShapes)
        {
            c["defaultExecution"] = NextExecution.ExistingData.ToJson();
            c["shapes"] = new JsonObject
            {
                ["$PlanAnalysis"] = PlanOutput.Shape,
                ["$Finding"] = FindingOutput.FindingShape,
                ["$Rules"] = FindingOutput.RulesShape,
            };
        }
        return c;
    }

    public static JsonObject DescribeCommand(Command c, bool compactShapes = false)
    {
        var doc = c.GetDoc();
        var o = new JsonObject
        {
            ["command"] = c.PathOf(),
        };
        var aliases = CommandAliases(c);
        if (aliases.Count > 0) o["aliases"] = Json.Strings(aliases);
        o["description"] = c.Description;
        o["usage"] = Usage(c);
        AddExecutionInfo(o, doc, detailed: !compactShapes || doc?.Execution != NextExecution.ExistingData || doc.Variant is not null);
        if (c.Arguments.Count > 0)
            o["arguments"] = Json.Array(c.Arguments.Select(a => (JsonNode?)DescribeArgument(a)));
        var options = c.Options.Where(x => !x.Recursive && !IsBuiltIn(x)).ToList();
        if (options.Count > 0)
            o["options"] = Json.Array(options.Select(x => (JsonNode?)DescribeOption(x)));
        var constraints = CliOptions.GetConstraints(c);
        if (constraints.Count > 0)
            o["constraints"] = Json.Strings(constraints);
        if (doc?.Output is not null)
            o["output"] = compactShapes ? CompactOutput(doc.Output) : doc.Output;
        if (doc?.Examples.Length > 0) o["examples"] = Json.Strings(doc.Examples);
        if (doc?.Notes.Length > 0) o["notes"] = Json.Strings(doc.Notes);
        return o;
    }

    private static void AddExecutionInfo(JsonObject command, CommandDoc? doc, bool detailed)
    {
        command["requiresConnection"] = doc?.RequiresConnection ?? true;
        if (detailed) command["execution"] = (doc?.Execution ?? NextExecution.ExistingData).ToJson();
        if (doc?.Variant is { } variant)
            command["executionOverride"] = new JsonObject
            {
                ["when"] = variant.When,
                ["requiresConnection"] = variant.RequiresConnection,
                ["execution"] = variant.Execution.ToJson(),
            };
    }

    private static string CompactOutput(string output) => output
        .Replace(PlanOutput.Shape, "$PlanAnalysis", StringComparison.Ordinal)
        .Replace(PlanOutput.Shape.TrimEnd('}'), "$PlanAnalysis", StringComparison.Ordinal)
        .Replace(FindingOutput.FindingShape, "$Finding", StringComparison.Ordinal)
        .Replace(FindingOutput.RulesShape, "$Rules", StringComparison.Ordinal);

    private static List<string> CommandAliases(Command c)
    {
        var chain = new List<Command>();
        var current = c;
        while (current is not null and not RootCommand)
        {
            chain.Insert(0, current);
            current = current.Parents.OfType<Command>().FirstOrDefault();
        }
        if (!chain.Any(x => x.Aliases.Count > 0)) return [];

        IEnumerable<string> paths = [""];
        foreach (var node in chain)
        {
            var names = node.Aliases.Prepend(node.Name).Distinct(StringComparer.Ordinal).ToList();
            paths = paths.SelectMany(prefix => names.Select(n => prefix.Length == 0 ? n : $"{prefix} {n}"));
        }
        var canonical = c.PathOf();
        return [.. paths.Where(p => !p.Equals(canonical, StringComparison.Ordinal))];
    }

    private static string Usage(Command c)
    {
        var parts = new List<string> { "tsqlinspect", c.PathOf() };
        foreach (var a in c.Arguments)
        {
            var many = a.Arity.MaximumNumberOfValues > 1 ? "..." : "";
            parts.Add(a.Arity.MinimumNumberOfValues > 0 ? $"<{a.Name}{many}>" : $"[<{a.Name}{many}>]");
        }
        foreach (var o in c.Options.Where(x => !x.Recursive && !IsBuiltIn(x)))
        {
            var value = o.ValueType == typeof(bool) ? "" : $" <{o.HelpName ?? TypeName(o.ValueType)}>";
            parts.Add(o.Required ? $"{o.Name}{value}" : $"[{o.Name}{value}]");
        }
        return string.Join(' ', parts);
    }

    private static bool IsBuiltIn(Option o) => o.Name is "--help" or "--version" || o.GetType().Name is "HelpOption" or "VersionOption";

    private static JsonObject DescribeArgument(Argument a)
    {
        var o = new JsonObject
        {
            ["name"] = a.Name,
            ["type"] = TypeName(a.ValueType),
            ["required"] = a.Arity.MinimumNumberOfValues > 0,
            ["multiple"] = a.Arity.MaximumNumberOfValues > 1,
            ["description"] = a.Description,
        };
        if (AllowedValues(a) is { } choices) o["allowedValues"] = Json.Strings(choices);
        if (a.HasDefaultValue) o["default"] = Json.From(a.GetDefaultValue());
        return o;
    }

    public static JsonObject DescribeOption(Option opt)
    {
        var o = new JsonObject
        {
            ["name"] = opt.Name,
        };
        if (opt.Aliases.Count > 0) o["aliases"] = Json.Strings(opt.Aliases);
        o["type"] = TypeName(opt.ValueType);
        o["required"] = opt.Required;
        if (opt.ValueType.IsArray && opt.ValueType != typeof(byte[])) o["repeatable"] = true;
        if (opt.HasDefaultValue && opt.ValueType != typeof(bool))
        {
            var def = opt.GetDefaultValue();
            if (def is not null) o["default"] = Json.From(def);
        }
        if (AllowedValues(opt) is { } choices) o["allowedValues"] = Json.Strings(choices);
        if (CliOptions.GetRange(opt) is { } range)
        {
            o["min"] = range.Min;
            if (range.Max is { } max) o["max"] = max;
        }
        o["description"] = opt.Description;
        return o;
    }

    /// <summary>Allowed values registered with AcceptOnlyFromAmong / CompletionSources (string-typed symbols only).</summary>
    private static string[]? AllowedValues(Symbol symbol)
    {
        var type = symbol switch { Option o => o.ValueType, Argument a => a.ValueType, _ => typeof(object) };
        if (type != typeof(string) && type != typeof(string[])) return null;
        var items = symbol switch
        {
            Option o => o.GetCompletions(CompletionContext.Empty),
            Argument a => a.GetCompletions(CompletionContext.Empty),
            _ => [],
        };
        var values = items.Select(i => i.Label).ToArray();
        return values.Length > 0 ? values : null;
    }

    private static string TypeName(Type t)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (u == typeof(byte[])) return "hex";
        if (u.IsArray) return TypeName(u.GetElementType()!) + "[]";
        return u switch
        {
            _ when u == typeof(string) => "string",
            _ when u == typeof(int) || u == typeof(long) => "integer",
            _ when u == typeof(bool) => "boolean",
            _ when u == typeof(double) || u == typeof(decimal) => "number",
            _ when u == typeof(DateTimeOffset) || u == typeof(DateTime) => "datetime",
            _ when u == typeof(FileInfo) => "path",
            _ when u == typeof(TimeSpec) => "time",
            _ when u == typeof(KeyValuePair<string, string>) => "name=value",
            _ => u.Name,
        };
    }
}
