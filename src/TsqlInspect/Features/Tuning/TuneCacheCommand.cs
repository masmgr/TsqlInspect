using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune cache`: the most expensive statements with warning codes (sp_BlitzCache / sp_QuickieStore).</summary>
internal static class TuneCacheCommand
{
    internal const string CacheFilter = """
        qs.execution_count >= @min
        AND (@search IS NULL OR st.text LIKE @search)
        AND (@object IS NULL OR (st.objectid = OBJECT_ID(@object) AND st.dbid = DB_ID()))
        AND (@qh IS NULL OR qs.query_hash = @qh)
        AND (@thisdb = 0 OR COALESCE(st.dbid, db.database_id) = DB_ID())
        """;

    private static readonly Dictionary<string, string> CacheOrder = new()
    {
        ["cpu"] = "qs.total_worker_time",
        ["duration"] = "qs.total_elapsed_time",
        ["reads"] = "qs.total_logical_reads",
        ["writes"] = "qs.total_logical_writes",
        ["executions"] = "qs.execution_count",
        ["memory-grant"] = "qs.max_grant_kb",
        ["spills"] = "qs.total_spills",
        ["avg-cpu"] = "qs.total_worker_time / qs.execution_count",
        ["avg-duration"] = "qs.total_elapsed_time / qs.execution_count",
        ["avg-reads"] = "qs.total_logical_reads / qs.execution_count",
    };

    /// <summary>--sort -> (Query Store metric, total|avg|max).</summary>
    private static readonly Dictionary<string, (string Metric, string Order)> StoreOrder = new()
    {
        ["cpu"] = ("cpu", "total"),
        ["duration"] = ("duration", "total"),
        ["reads"] = ("reads", "total"),
        ["writes"] = ("writes", "total"),
        ["executions"] = ("executions", "total"),
        ["memory-grant"] = ("memory", "max"),
        ["avg-cpu"] = ("cpu", "avg"),
        ["avg-duration"] = ("duration", "avg"),
        ["avg-reads"] = ("reads", "avg"),
    };

    public static Command Create()
    {
        var source = new Option<string>("--source") { Description = "cache = plan cache (sys.dm_exec_query_stats, since each plan was cached); querystore = Query Store of the current database over --since/--until.", DefaultValueFactory = _ => "cache" }
            .AcceptOnlyFromAmong("cache", "querystore");
        var sort = new Option<string>("--sort") { Description = "What to rank by (totals unless avg-*). spills is plan cache only.", DefaultValueFactory = _ => "cpu" }
            .AcceptOnlyFromAmong([.. CacheOrder.Keys]);
        var top = new Option<int>("--top") { Description = "Number of statements to analyze (1-200; each one's plan is fetched and analyzed).", DefaultValueFactory = _ => 10 }.Range(1, 200);
        var obj = new Option<string?>("--object") { Description = "Only statements of this module (schema.procedure) in the current database." };
        var search = new Option<string?>("--search") { Description = "Only statements whose batch/module text contains this (plain text or LIKE pattern)." };
        var queryHash = CliOptions.Hex("--query-hash", "Plan cache only: only statements with this query_hash (0x...).");
        var thisDb = new Option<bool>("--this-database") { Description = "Plan cache only: only statements whose text belongs to the current database (-d)." };
        var minExec = new Option<int>("--min-executions") { Description = "Ignore statements executed fewer times.", DefaultValueFactory = _ => 1 }.Min(1);
        var textLength = new Option<int>("--text-length") { Description = "Characters of statement text to return.", DefaultValueFactory = _ => 300 }.Min(50);
        var noPlans = new Option<bool>("--no-plans") { Description = "Skip plan analysis (runtime-statistics warnings only; faster)." };
        var window = new TimeWindow();
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("cache", "Most expensive statements (plan cache or Query Store) with sp_BlitzCache-style warnings per statement: parameter sensitivity, spills, unused grants, frequent execution, many plans, plus plan warnings (implicit conversion, key lookup, scan, missing index, scalar UDF, table variable, eager index spool ...).")
        {
            source, sort, top, obj, search, queryHash, thisDb, minExec, textLength, noPlans, noRules,
        };
        window.AddTo(cmd);
        cmd.AddConstraint("--since and --until apply only with --source querystore.")
            .AddConstraint("--this-database, --query-hash and --sort spills apply only with --source cache.");
        cmd.Validators.Add(result => ValidateOptions(result, source, sort, thisDb, queryHash, window));
        cmd.Doc(new CommandDoc
        {
            Output = "{source, sort, window?, findings:[" + FindingOutput.FindingShape + "], summary:{statements, total, bySeverity, byId:{id: count}}, statements:[{rank, queryHash, planHandle?, queryId?, planId?, database, object, statementText, metrics:{executions, totalCpuMs, avgCpuMs, totalDurationMs, avgDurationMs, minDurationMs, maxDurationMs, avgLogicalReads, avgRows, avgGrantKb, avgUsedGrantKb, spills, planCount, ageHours, executionsPerMinute, pctOfTotalCpu}, plan?:{estimatedCost, degreeOfParallelism, nonParallelPlanReason, hotspots[]}, findingIds[], next[]}], " + FindingOutput.RulesShape + "}",
            Examples =
            [
                "tsqlinspect tune cache",
                "tsqlinspect tune cache --sort avg-duration --top 5 --this-database -d Sales",
                "tsqlinspect tune cache --object dbo.usp_GetOrders",
                "tsqlinspect tune cache --source querystore --since 24h --sort duration -d Sales",
            ],
            Notes =
            [
                "Plan cache statistics are cumulative since each plan was cached (creationTime / ageHours) and disappear on eviction or restart; Query Store keeps history per database.",
                "Findings inside a statement refer to that statement (target.nodeId = plan operator). Rule explanations (title/why/fix) are in rules.<id>.",
                "Follow up with the statement's next commands: `plan get <plan-handle>` (full plan) or `querystore query <query-id>` (history and plans).",
                "Requires VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on 2022+).",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteAsync(
            ctx,
            new CacheQueryRequest(
                ctx.Get(source),
                ctx.Get(sort),
                ctx.Get(top),
                Math.Max(50, ctx.Get(textLength)),
                ctx.Get(obj),
                ctx.Get(search),
                ctx.Get(queryHash),
                ctx.Get(thisDb),
                Math.Max(1, ctx.Get(minExec)),
                ctx.Get(noPlans)),
            window,
            noRules,
            ct));
        return cmd;
    }

    private sealed record CacheQueryRequest(
        string Source,
        string SortBy,
        int Top,
        int TextLength,
        string? Obj,
        string? Search,
        byte[]? QueryHash,
        bool ThisDb,
        int MinExecutions,
        bool NoPlans);

    private static void ValidateOptions(
        System.CommandLine.Parsing.CommandResult result,
        Option<string> source,
        Option<string> sort,
        Option<bool> thisDb,
        Option<byte[]?> queryHash,
        TimeWindow window)
    {
        var srcVal = result.GetResult(source) is { Implicit: false } ? result.GetValue(source) : "cache";
        if (srcVal == "cache")
        {
            if (CliOptions.Given(result, window.Since) || CliOptions.Given(result, window.Until))
                result.AddError("--since and --until require --source querystore.");
            return;
        }
        if (srcVal != "querystore") return;
        if (CliOptions.Given(result, thisDb))
            result.AddError("--this-database is only supported with --source cache (Query Store is already scoped to the current database).");
        if (CliOptions.Given(result, queryHash))
            result.AddError("--query-hash is only supported with --source cache.");
        if (CliOptions.Given(result, sort) && string.Equals(result.GetValue(sort), "spills", StringComparison.OrdinalIgnoreCase))
            result.AddError("--sort spills is only supported with --source cache.");
    }

    private static async Task<JsonObject> ExecuteAsync(
        CommandContext ctx,
        CacheQueryRequest req,
        TimeWindow window,
        Option<bool> noRules,
        CancellationToken ct)
    {
        await using var s = await ctx.OpenAsync(ct);
        List<(JsonObject Json, List<Finding> Findings)> statements;
        JsonObject? windowJson = null;

        if (req.Source == "querystore")
        {
            if (!StoreOrder.TryGetValue(req.SortBy, out var order))
                throw CliException.InvalidArgument($"--sort {req.SortBy} is not available for Query Store.", $"Use one of: {string.Join(", ", StoreOrder.Keys)}.");
            var (from, to) = window.Resolve(ctx);
            windowJson = TimeWindow.ToJson(ctx, from, to);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);
            statements = await FromQueryStoreAsync(s, ctx, order.Metric, order.Order, from, to, req.Top, req.TextLength, req.Obj, req.Search, req.MinExecutions, req.NoPlans, ct);
        }
        else
        {
            statements = await FromCacheAsync(s, ctx, req, ct);
        }

        var result = new JsonObject
        {
            ["source"] = req.Source,
            ["sort"] = req.SortBy,
        };
        if (windowJson is not null) result["window"] = windowJson;
        var all = AddStatementResults(ctx, result, statements);
        FindingOutput.AddRules(ctx, noRules, result, all);
        return result;
    }

    private static async Task<List<(JsonObject Json, List<Finding> Findings)>> FromCacheAsync(
        SqlSession s,
        CommandContext ctx,
        CacheQueryRequest req,
        CancellationToken ct)
    {
        var cols = await StatementSql.QueryStatsColumnsAsync(s, ct);
        if (req.SortBy is "memory-grant" or "spills" && !cols.Contains(req.SortBy == "spills" ? "total_spills" : "max_grant_kb"))
            throw new CliException(ErrorCodes.NotSupported, $"--sort {req.SortBy} needs SQL Server 2016 SP2 / 2017 or later (sys.dm_exec_query_stats has no such column here).");
        var rs = await s.QueryAsync(StatementSql.Stats(cols, CacheFilter, CacheOrder[req.SortBy]), new Dictionary<string, object?>
        {
            ["@top"] = req.Top,
            ["@len"] = req.TextLength,
            ["@min"] = req.MinExecutions,
            ["@search"] = SqlText.ToLikePattern(req.Search),
            ["@object"] = req.Obj,
            ["@qh"] = (object?)req.QueryHash ?? System.Data.SqlTypes.SqlBinary.Null,
            ["@thisdb"] = req.ThisDb,
        }, ct);

        (JsonObject? Analysis, string? Error)[]? plans = null;
        if (!req.NoPlans && rs.Rows.Count > 0)
        {
            var planRequests = rs.Rows.Select(row => (
                row.Str("plan_handle")!,
                row.IntN("statement_start_offset") ?? 0,
                row.IntN("statement_end_offset") ?? -1)).ToList();
            plans = await StatementSql.StatementPlansBatchAsync(s, ctx, planRequests, ct);
        }

        var statements = new List<(JsonObject, List<Finding>)>(rs.Rows.Count);
        for (var i = 0; i < rs.Rows.Count; i++)
        {
            var plan = plans is not null ? plans[i] : ((JsonObject?)null, (string?)null);
            statements.Add(FromCacheRow(ctx, rs.Rows[i], i + 1, req.NoPlans, plan));
        }
        return statements;
    }

    internal static List<Finding> AddStatementResults(CommandContext ctx, JsonObject result, List<(JsonObject Json, List<Finding> Findings)> statements)
    {
        var all = new List<Finding>();
        foreach (var (statement, findings) in statements)
        {
            var rank = statement["rank"]!.GetValue<int>();
            foreach (var finding in findings) finding.At("rank", rank).SkipRuleNext();
            statement["findingIds"] = Json.Strings(findings.Select(f => f.Id).Distinct());
            all.AddRange(findings);
        }
        var summary = FindingOutput.Summary(all);
        summary["statements"] = statements.Count;
        result["summary"] = summary;
        result["findings"] = FindingOutput.Array(ctx, all);
        result["statements"] = Json.Array(statements.Select(x => (JsonNode?)x.Json));
        ctx.RowCount = statements.Count;
        return all;
    }

    private static (JsonObject, List<Finding>) FromCacheRow(CommandContext ctx, Row row, int rank, bool noPlans, (JsonObject? Analysis, string? Error) plan)
    {
        var stats = StatementSql.FromRow(row);
        var findings = CacheRules.Evaluate(stats);
        var handle = row.Str("plan_handle")!;
        var o = new JsonObject
        {
            ["rank"] = rank,
            ["queryHash"] = row.Str("query_hash"),
            ["planHandle"] = handle,
            ["database"] = row.Str("database_name"),
            ["object"] = row.Str("object_name"),
            ["statementText"] = ctx.Value(row.Str("statement_text")),
            ["metrics"] = CacheRules.MetricsJson(stats),
            ["facts"] = new JsonObject { ["creationTime"] = ctx.Value(row.Get("creation_time")), ["lastExecutionTime"] = ctx.Value(row.Get("last_execution_time")) },
        };
        var startOffset = row.IntN("statement_start_offset") ?? 0;
        var endOffset = row.IntN("statement_end_offset") ?? -1;
        if (!noPlans)
        {
            var (analysis, error) = plan;
            if (analysis is not null)
            {
                var (planFindings, facts) = StatementSql.PlanFindings(analysis);
                if (findings.Any(f => f.Id == "cache-unused-grant"))
                    planFindings.RemoveAll(f => f.Id == "plan-excessive-memory-grant");
                findings.AddRange(planFindings);
                o["plan"] = facts;
            }
            else if (error is not null) o["planError"] = error;
        }

        var planDb = row.Str("database_name") ?? ctx.Database;
        o["next"] = new JsonArray(NextActions.PlanGet(handle, startOffset, endOffset, planDb).ToJson());
        return (o, findings);
    }

    private static async Task<List<(JsonObject, List<Finding>)>> FromQueryStoreAsync(SqlSession s, CommandContext ctx, string metric, string order,
        DateTimeOffset from, DateTimeOffset to, int top, int len, string? obj, string? search, int minExec, bool noPlans, CancellationToken ct)
    {
        var rs = await s.QueryAsync(QueryStoreSql.Top(QueryStoreSql.TopOrderBy(metric, order)), new Dictionary<string, object?>
        {
            ["@from"] = from,
            ["@to"] = to,
            ["@top"] = top,
            ["@min"] = Math.Max(1, minExec),
            ["@object"] = obj,
            ["@text"] = SqlText.ToLikePattern(search),
            ["@len"] = len,
        }, ct);
        var minutes = Math.Max(1, (to - from).TotalMinutes);
        var latestPlans = new Dictionary<long, Row>();
        if (!noPlans && rs.Rows.Count > 0)
        {
            var ids = rs.Rows.Select(r => r.LongN("query_id")).OfType<long>().Distinct().ToList();
            var idParams = new Dictionary<string, object?>();
            var placeholders = new List<string>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                var name = $"@q{i}";
                idParams[name] = ids[i];
                placeholders.Add(name);
            }
            var planRows = await s.RowsAsync($"""
                WITH ranked AS (
                    SELECT query_id, plan_id, query_plan,
                           ROW_NUMBER() OVER (PARTITION BY query_id ORDER BY last_execution_time DESC, plan_id DESC) AS rn
                    FROM sys.query_store_plan
                    WHERE query_id IN ({string.Join(", ", placeholders)})
                )
                SELECT query_id, plan_id, query_plan FROM ranked WHERE rn = 1;
                """, idParams, ct);
            foreach (var pr in planRows)
                if (pr.LongN("query_id") is { } qid) latestPlans[qid] = pr;
        }
        var list = new List<(JsonObject, List<Finding>)>();
        foreach (var row in rs.Rows)
        {
            var execs = Math.Max(1, row.LongN("executions") ?? 1);
            var stats = new StatementStats
            {
                Executions = execs,
                TotalCpuMs = row.DblN("total_cpu_ms") ?? 0,
                AvgCpuMs = row.DblN("avg_cpu_ms") ?? 0,
                TotalDurationMs = row.DblN("total_duration_ms") ?? 0,
                AvgDurationMs = row.DblN("avg_duration_ms") ?? 0,
                MaxDurationMs = row.DblN("max_duration_ms"),
                AvgLogicalReads = row.DblN("avg_logical_reads") ?? 0,
                AvgMemoryKb = row.DblN("avg_memory_kb"),
                PlanCount = row.IntN("plan_count"),
                ExecutionsPerMinute = execs / minutes,
            };
            var findings = CacheRules.Evaluate(stats, queryStore: true);
            var queryId = row.LongN("query_id")!.Value;
            var o = new JsonObject
            {
                ["rank"] = list.Count + 1,
                ["queryId"] = queryId,
                ["queryHash"] = row.Str("query_hash"),
                ["object"] = row.Str("object_name"),
                ["statementText"] = ctx.Value(row.Str("query_text")),
                ["metrics"] = CacheRules.MetricsJson(stats),
                ["facts"] = new JsonObject { ["lastExecutionTime"] = ctx.Value(row.Get("last_execution_time")) },
            };
            var next = new List<NextAction> { NextActions.QueryStoreQuery(queryId, s.Database) };
            if (!noPlans && latestPlans.TryGetValue(queryId, out var plan)
                && plan.Str("query_plan") is { } xml && StatementSql.Analyze(ctx, xml) is { } analysis)
            {
                var (planFindings, facts) = StatementSql.PlanFindings(analysis, database: s.Database);
                findings.AddRange(planFindings);
                var pid = plan.LongN("plan_id");
                facts["planId"] = pid;
                o["plan"] = facts;
                if (pid is not null) next.Add(NextActions.QueryStorePlan(pid.Value, s.Database));
            }

            o["next"] = Json.Array(next.Select(a => (JsonNode?)a.ToJson()));
            list.Add((o, findings));
        }
        return list;
    }
}
