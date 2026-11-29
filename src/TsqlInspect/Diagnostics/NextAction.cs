using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Output;

namespace TsqlInspect.Diagnostics;

/// <summary>Execution characteristics of a suggested follow-up command.</summary>
public sealed record NextExecution(string Mode, bool ExecutesUserSql, string CostClass)
{
    public static readonly NextExecution Metadata = new("metadata", false, "usuallyLow");
    public static readonly NextExecution ExistingData = new("existingData", false, "usuallyLow");
    public static readonly NextExecution Compile = new("compile", false, "lowToMedium");
    public static readonly NextExecution ExecuteUserSql = new("execute", true, "dependsOnQuery");
    public static readonly NextExecution PageScan = new("pageScan", false, "mediumToHigh");
    public static readonly NextExecution TimedSample = new("timedSample", false, "lowToMedium");

    public JsonObject ToJson() => new()
    {
        ["mode"] = Mode,
        ["executesUserSql"] = ExecutesUserSql,
        ["costClass"] = CostClass,
    };
}

/// <summary>
/// A structured follow-up action for an AI agent: stable id, purpose, argv array (shell-safe),
/// display command, expected evidence and execution characteristics.
/// </summary>
public sealed record NextAction(
    string Id,
    string Purpose,
    string[] Argv,
    string[] ExpectedEvidence,
    NextExecution Execution,
    string Executable = "tsqlinspect",
    string ConnectionRef = "current")
{
    public bool RequiresConnection { get; init; } = true;
    public string Command => NextActions.FormatCommand(Executable, Argv);

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["purpose"] = Purpose,
        ["executable"] = Executable,
        ["argv"] = Json.Strings(Argv),
        ["command"] = Command,
        ["requiresConnection"] = RequiresConnection,
        ["connectionRef"] = ConnectionRef,
        ["expectedEvidence"] = Json.Strings(ExpectedEvidence),
        ["execution"] = Execution.ToJson(),
    };
}

/// <summary>Factories for building shell-safe structured <see cref="NextAction"/> entries with consistent -d scoping.</summary>
public static class NextActions
{
    private static readonly HashSet<string> DatabaseScopedGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "objects", "ddl", "deps", "querystore", "qs",
    };

    private static readonly HashSet<string> DatabaseScopedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "tune proc", "tune table", "tune query", "health check", "plan estimated", "plan actual", "query",
    };

    public static NextAction PlanGet(string planHandle, int? startOffset = null, int? endOffset = null, string? database = null, bool noOperators = true)
    {
        var argv = new List<string> { "plan", "get", planHandle };
        if (startOffset is > 0 || endOffset is >= 0)
        {
            argv.Add("--start-offset");
            argv.Add((startOffset ?? 0).ToString(CultureInfo.InvariantCulture));
            argv.Add("--end-offset");
            argv.Add((endOffset ?? -1).ToString(CultureInfo.InvariantCulture));
        }
        if (noOperators) argv.Add("--no-operators");
        AppendDatabase(argv, database);
        return Create(
            "inspect-cached-plan",
            "Fetch and analyze the cached execution plan for this statement.",
            [.. argv],
            ["executionPlan", "operators", "hotspots", "planFindings"]);
    }

    public static NextAction QueryStoreQuery(long queryId, string? database = null)
    {
        var argv = new List<string> { "querystore", "query", queryId.ToString(CultureInfo.InvariantCulture) };
        AppendDatabase(argv, database);
        return Create(
            "inspect-querystore-query",
            "Inspect Query Store plans, runtime history and wait categories for this query.",
            [.. argv],
            ["plans", "runtimeHistory", "waits"]);
    }

    public static NextAction QueryStorePlan(long planId, string? database = null, bool noOperators = true)
    {
        var argv = new List<string> { "querystore", "plan", planId.ToString(CultureInfo.InvariantCulture) };
        if (noOperators) argv.Add("--no-operators");
        AppendDatabase(argv, database);
        return Create(
            "inspect-querystore-plan",
            "Analyze the estimated execution plan stored in Query Store.",
            [.. argv],
            ["executionPlan", "hotspots", "planFindings"]);
    }

    public static NextAction PlanDiff(string beforeSpec, string afterSpec, string? database = null)
    {
        var argv = new List<string> { "plan", "diff", "--before", beforeSpec, "--after", afterSpec };
        AppendDatabase(argv, database);
        return Create(
            "diff-plans",
            "Compare the baseline and current execution plans for cost, runtime and finding changes.",
            [.. argv],
            ["planDiff", "resolvedFindings", "introducedFindings"]);
    }

    public static NextAction TuneTable(string tableName, string? database = null)
    {
        var argv = new List<string> { "tune", "table", tableName };
        AppendDatabase(argv, database);
        return Create(
            "inspect-table-tuning",
            $"Review indexes, missing-index candidates and statistics health for {tableName}.",
            [.. argv],
            ["indexes", "missingIndexes", "statistics", "tableFindings"]);
    }

    public static NextAction DdlGet(string objectName, int? startLine = null, int? endLine = null, string? database = null)
    {
        var argv = new List<string> { "ddl", "get", objectName };
        if (startLine is not null)
        {
            argv.Add("--lines");
            argv.Add(endLine is not null && endLine > startLine ? $"{startLine}-{endLine}" : $"{startLine}-{startLine + 20}");
            argv.Add("--line-numbers");
        }
        AppendDatabase(argv, database);
        return Create(
            "inspect-ddl",
            $"Read the T-SQL definition of {objectName}.",
            [.. argv],
            ["definition"]);
    }

    public static NextAction ObjectsDescribe(string objectName, string? database = null)
    {
        var argv = new List<string> { "objects", "describe", objectName };
        AppendDatabase(argv, database);
        return Create(
            "describe-object",
            $"Inspect columns, data types, keys and indexes of {objectName}.",
            [.. argv],
            ["columnTypes", "indexes"]);
    }

    /// <summary>Parses a `tsqlinspect ...` command string into a structured <see cref="NextAction"/>, attaching -d when appropriate.</summary>
    public static NextAction FromCommandString(string command, string? database = null) =>
        FromArgv(SplitArgs(command), database);

    /// <summary>Builds a structured <see cref="NextAction"/> directly from pre-split argv tokens (avoiding shell re-parsing).</summary>
    public static NextAction FromArgv(IReadOnlyList<string> tokens, string? database = null)
    {
        var startIdx = tokens.Count > 0 && tokens[0].Equals("tsqlinspect", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var argv = tokens.Skip(startIdx).ToList();
        var parsed = Commands.Value.Parse(argv.ToArray(), CommandTree.ParserConfig);
        var cmdPath = parsed.CommandResult.Command.PathOf();
        var group = cmdPath.Split(' ')[0];
        var (id, purpose, evidence) = InferMetadata(cmdPath, argv);
        var action = Create(id, purpose, [.. argv], evidence, parsed);
        if (action.RequiresConnection && !string.IsNullOrEmpty(database) && !HasDatabaseFlag(argv)
            && (DatabaseScopedGroups.Contains(group) || DatabaseScopedCommands.Contains(cmdPath) || cmdPath == "tune lint"))
        {
            AppendDatabase(argv, database);
            return action with { Argv = [.. argv] };
        }
        return action;
    }

    private static readonly Lazy<RootCommand> Commands = new(CommandTree.Build);

    private static NextAction Create(string id, string purpose, string[] argv, string[] evidence, ParseResult? parsed = null)
    {
        parsed ??= Commands.Value.Parse(argv, CommandTree.ParserConfig);
        var doc = parsed.CommandResult.Command.GetDoc();
        var variant = doc?.Variant;
        if (variant is not null && !variant.Matches(parsed)) variant = null;
        return new NextAction(id, purpose, argv, evidence, variant?.Execution ?? doc?.Execution ?? NextExecution.ExistingData)
        {
            RequiresConnection = variant?.RequiresConnection ?? doc?.RequiresConnection ?? true,
        };
    }

    public static void AppendDatabase(List<string> argv, string? database)
    {
        if (string.IsNullOrEmpty(database) || HasDatabaseFlag(argv)) return;
        argv.Add("-d");
        argv.Add(database);
    }

    private static bool HasDatabaseFlag(List<string> argv) =>
        argv.Any(a => a is "-d" or "--database");

    private static (string Id, string Purpose, string[] Evidence) InferMetadata(string cmdPath, List<string> argv) =>
        cmdPath.ToLowerInvariant() switch
        {
            "plan get" => ("inspect-cached-plan", "Fetch and analyze the cached execution plan.", ["executionPlan", "planFindings"]),
            "plan actual" => ("run-actual-plan", "Execute the SQL directly (no automatic rollback) to collect actual runtime metrics.", ["actualPlan", "runtimeMetrics"]),
            "plan estimated" => ("compile-estimated-plan", "Compile an estimated execution plan without executing the SQL.", ["estimatedPlan", "planFindings"]),
            "plan diff" => ("diff-plans", "Compare two execution plans.", ["planDiff"]),
            "querystore query" or "qs query" => ("inspect-querystore-query", "Inspect Query Store plans and runtime history.", ["plans", "runtimeHistory"]),
            "querystore plan" or "qs plan" => ("inspect-querystore-plan", "Analyze a Query Store execution plan.", ["executionPlan", "planFindings"]),
            "tune table" => ("inspect-table-tuning", "Inspect table indexes, missing indexes and statistics.", ["indexes", "statistics"]),
            "tune proc" => ("inspect-proc-tuning", "Analyze stored procedure statements, plans, tables and code.", ["statements", "findings"]),
            "tune cache" => ("inspect-plan-cache", "Inspect top resource-consuming cached statements.", ["statements", "findings"]),
            "tune snapshot" => ("capture-live-snapshot", "Capture a live wait/counter delta snapshot.", ["waitCategories", "findings"]),
            "objects describe" => ("describe-object", "Inspect object schema, columns and indexes.", ["columnTypes", "indexes"]),
            "ddl get" => ("inspect-ddl", "Read the object T-SQL definition.", ["definition"]),
            "deps get" => ("inspect-dependency-graph", "Inspect the object's dependency graph.", ["dependencyGraph"]),
            "deps check" => ("check-reference-resolution", "Check how SQL Server binds the module's references.", ["referenceFindings"]),
            "xe deadlocks" => ("inspect-deadlocks", "Inspect recent deadlock graphs from system_health.", ["deadlocks"]),
            "sys run" when argv.Count >= 3 && argv[2].Contains("delta", StringComparison.OrdinalIgnoreCase) =>
                ($"sys-run-{argv[2]}", $"Run DMV delta preset '{argv[2]}'.", ["dmvDelta"]),
            "sys run" when argv.Count >= 3 =>
                ($"sys-run-{argv[2]}", $"Run DMV preset '{argv[2]}'.", ["dmvRows"]),
            _ => (Slug(cmdPath), $"Run `tsqlinspect {cmdPath}` to gather follow-up evidence.", ["followUpData"]),
        };

    private static string Slug(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "follow-up";
        var sb = new StringBuilder();
        foreach (var ch in text.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return sb.ToString().Trim('-');
    }

    /// <summary>Splits a command string into argv tokens respecting double/single quotes.</summary>
    public static List<string> SplitArgs(string command)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var inToken = false;

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote is not null)
            {
                if (c == '\\' && quote == '"' && i + 1 < command.Length && command[i + 1] is '"' or '\\')
                {
                    current.Append(command[++i]);
                }
                else if (c == '\'' && quote == '\'' && i + 1 < command.Length && command[i + 1] == '\'')
                {
                    current.Append('\'');
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                inToken = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    list.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }
        if (inToken) list.Add(current.ToString());
        return list;
    }

    /// <summary>Formats executable + argv into a shell-safe display command (single-quoted when special chars exist).</summary>
    public static string FormatCommand(string executable, IReadOnlyList<string> argv)
    {
        var parts = new List<string>(argv.Count + 1) { executable };
        foreach (var arg in argv) parts.Add(QuoteArg(arg));
        return string.Join(' ', parts);
    }

    public static string QuoteArg(string arg)
    {
        if (arg.Length == 0) return "''";
        var needsQuote = false;
        foreach (var c in arg)
        {
            if (char.IsWhiteSpace(c) || c is '"' or '\'' or '$' or '`' or ';' or '|' or '&' or '<' or '>' or '(' or ')' or '{' or '}')
            {
                needsQuote = true;
                break;
            }
        }
        if (!needsQuote) return arg;
        // Single quotes prevent variable expansion ($var) in both PowerShell and POSIX shells; escape embedded ' as '' / '\''.
        return "'" + arg.Replace("'", "''") + "'";
    }
}
