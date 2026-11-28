using System.Text;
using System.Text.Json.Nodes;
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
    public string Command => NextActions.FormatCommand(Executable, Argv);

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["purpose"] = Purpose,
        ["executable"] = Executable,
        ["argv"] = Json.Strings(Argv),
        ["command"] = Command,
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
            argv.Add((startOffset ?? 0).ToString());
            argv.Add("--end-offset");
            argv.Add((endOffset ?? -1).ToString());
        }
        if (noOperators) argv.Add("--no-operators");
        AppendDatabase(argv, database);
        return new NextAction(
            "inspect-cached-plan",
            "Fetch and analyze the cached execution plan for this statement.",
            [.. argv],
            ["executionPlan", "operators", "hotspots", "planFindings"],
            NextExecution.ExistingData);
    }

    public static NextAction QueryStoreQuery(long queryId, string? database = null)
    {
        var argv = new List<string> { "querystore", "query", queryId.ToString() };
        AppendDatabase(argv, database);
        return new NextAction(
            "inspect-querystore-query",
            "Inspect Query Store plans, runtime history and wait categories for this query.",
            [.. argv],
            ["plans", "runtimeHistory", "waits"],
            NextExecution.ExistingData);
    }

    public static NextAction QueryStorePlan(long planId, string? database = null, bool noOperators = true)
    {
        var argv = new List<string> { "querystore", "plan", planId.ToString() };
        if (noOperators) argv.Add("--no-operators");
        AppendDatabase(argv, database);
        return new NextAction(
            "inspect-querystore-plan",
            "Analyze the estimated execution plan stored in Query Store.",
            [.. argv],
            ["executionPlan", "hotspots", "planFindings"],
            NextExecution.ExistingData);
    }

    public static NextAction PlanDiff(string beforeSpec, string afterSpec, string? database = null)
    {
        var argv = new List<string> { "plan", "diff", "--before", beforeSpec, "--after", afterSpec };
        AppendDatabase(argv, database);
        return new NextAction(
            "diff-plans",
            "Compare the baseline and current execution plans for cost, runtime and finding changes.",
            [.. argv],
            ["planDiff", "resolvedFindings", "introducedFindings"],
            NextExecution.ExistingData);
    }

    public static NextAction TuneTable(string tableName, string? database = null)
    {
        var argv = new List<string> { "tune", "table", tableName };
        AppendDatabase(argv, database);
        return new NextAction(
            "inspect-table-tuning",
            $"Review indexes, missing-index candidates and statistics health for {tableName}.",
            [.. argv],
            ["indexes", "missingIndexes", "statistics", "tableFindings"],
            NextExecution.Metadata);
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
        return new NextAction(
            "inspect-ddl",
            $"Read the T-SQL definition of {objectName}.",
            [.. argv],
            ["definition"],
            NextExecution.Metadata);
    }

    public static NextAction ObjectsDescribe(string objectName, string? database = null)
    {
        var argv = new List<string> { "objects", "describe", objectName };
        AppendDatabase(argv, database);
        return new NextAction(
            "describe-object",
            $"Inspect columns, data types, keys and indexes of {objectName}.",
            [.. argv],
            ["columnTypes", "indexes"],
            NextExecution.Metadata);
    }

    /// <summary>Parses a `tsqlinspect ...` command string into a structured <see cref="NextAction"/>, attaching -d when appropriate.</summary>
    public static NextAction FromCommandString(string command, string? database = null) =>
        FromArgv(SplitArgs(command), database);

    /// <summary>Builds a structured <see cref="NextAction"/> directly from pre-split argv tokens (avoiding shell re-parsing).</summary>
    public static NextAction FromArgv(IReadOnlyList<string> tokens, string? database = null)
    {
        var executable = "tsqlinspect";
        var startIdx = tokens.Count > 0 && tokens[0].Equals("tsqlinspect", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        var argv = tokens.Skip(startIdx).ToList();
        var cmdPath = argv.Count >= 2 ? $"{argv[0]} {argv[1]}" : argv.Count == 1 ? argv[0] : "";
        var group = argv.Count >= 1 ? argv[0] : "";

        if (!string.IsNullOrEmpty(database)
            && !HasDatabaseFlag(argv)
            && (DatabaseScopedGroups.Contains(group) || DatabaseScopedCommands.Contains(cmdPath)))
        {
            AppendDatabase(argv, database);
        }

        var (id, purpose, evidence, execution) = InferMetadata(cmdPath, argv);
        return new NextAction(id, purpose, [.. argv], evidence, execution, executable);
    }

    public static void AppendDatabase(List<string> argv, string? database)
    {
        if (string.IsNullOrEmpty(database) || HasDatabaseFlag(argv)) return;
        argv.Add("-d");
        argv.Add(database);
    }

    private static bool HasDatabaseFlag(List<string> argv) =>
        argv.Any(a => a is "-d" or "--database");

    private static (string Id, string Purpose, string[] Evidence, NextExecution Execution) InferMetadata(string cmdPath, List<string> argv) =>
        cmdPath.ToLowerInvariant() switch
        {
            "plan get" => ("inspect-cached-plan", "Fetch and analyze the cached execution plan.", ["executionPlan", "planFindings"], NextExecution.ExistingData),
            "plan actual" => ("run-actual-plan", "Execute the SQL directly (no automatic rollback) to collect actual runtime metrics.", ["actualPlan", "runtimeMetrics"], NextExecution.ExecuteUserSql),
            "plan estimated" => ("compile-estimated-plan", "Compile an estimated execution plan without executing the SQL.", ["estimatedPlan", "planFindings"], NextExecution.Compile),
            "plan diff" => ("diff-plans", "Compare two execution plans.", ["planDiff"], NextExecution.ExistingData),
            "querystore query" or "qs query" => ("inspect-querystore-query", "Inspect Query Store plans and runtime history.", ["plans", "runtimeHistory"], NextExecution.ExistingData),
            "querystore plan" or "qs plan" => ("inspect-querystore-plan", "Analyze a Query Store execution plan.", ["executionPlan", "planFindings"], NextExecution.ExistingData),
            "tune table" => ("inspect-table-tuning", "Inspect table indexes, missing indexes and statistics.", ["indexes", "statistics"], NextExecution.Metadata),
            "tune proc" => ("inspect-proc-tuning", "Analyze stored procedure statements, plans, tables and code.", ["statements", "findings"], NextExecution.ExistingData),
            "tune cache" => ("inspect-plan-cache", "Inspect top resource-consuming cached statements.", ["statements", "findings"], NextExecution.ExistingData),
            "tune snapshot" => ("capture-live-snapshot", "Capture a live wait/counter delta snapshot.", ["waitCategories", "findings"], NextExecution.TimedSample),
            "objects describe" => ("describe-object", "Inspect object schema, columns and indexes.", ["columnTypes", "indexes"], NextExecution.Metadata),
            "ddl get" => ("inspect-ddl", "Read the object T-SQL definition.", ["definition"], NextExecution.Metadata),
            "xe deadlocks" => ("inspect-deadlocks", "Inspect recent deadlock graphs from system_health.", ["deadlocks"], NextExecution.ExistingData),
            "sys run" when argv.Count >= 3 && argv[2].Contains("delta", StringComparison.OrdinalIgnoreCase) =>
                ($"sys-run-{argv[2]}", $"Run DMV delta preset '{argv[2]}'.", ["dmvDelta"], NextExecution.TimedSample),
            "sys run" when argv.Count >= 3 =>
                ($"sys-run-{argv[2]}", $"Run DMV preset '{argv[2]}'.", ["dmvRows"], NextExecution.ExistingData),
            _ => (Slug(cmdPath), $"Run `tsqlinspect {cmdPath}` to gather follow-up evidence.", ["followUpData"], NextExecution.ExistingData),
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
