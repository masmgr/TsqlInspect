using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;
using TsqlInspect.Output;

namespace TsqlInspect.Features.QueryStore;

public static class QueryStoreCommands
{
    public static Command Create()
    {
        var group = new Command("querystore", "Query Store (current database): status, top resource consumers, query details with plans and runtime history, regressions, forced plans and plan analysis.");
        group.Aliases.Add("qs");
        group.Add(CreateStatus());
        group.Add(CreateTop());
        group.Add(CreateQuery());
        group.Add(CreateRegressed());
        group.Add(CreatePlan());
        group.Add(CreateForced());
        return group;
    }

    private static DocumentedCommand CreateStatus()
    {
        var cmd = new DocumentedCommand("status", "Query Store configuration and state for the current database, plus captured data range and counts.");
        cmd.Doc(new CommandDoc
        {
            Output = "{options:{actualStateDesc, desiredStateDesc, readonlyReason, currentStorageSizeMb, maxStorageSizeMb, queryCaptureModeDesc, intervalLengthMinutes, ...}, data:{queries, plans, firstInterval, lastInterval}}",
            Examples = ["tsqlinspect querystore status -d Sales"],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var options = await QueryStoreGuard.ReadOptionsAsync(s, "*", ct);
            var result = new JsonObject { ["options"] = options is null ? null : ctx.RowToJson(options, camelCase: true) };
            if (options?.Str("actual_state_desc") is not (null or "OFF"))
            {
                var data = await s.FirstRowAsync(QueryStoreSql.StatusCounts, null, ct);
                result["data"] = data is null ? null : ctx.RowToJson(data, camelCase: true);
            }
            return result;
        });
        return cmd;
    }

    private static DocumentedCommand CreateTop()
    {
        var metric = new Option<string>("--metric") { Description = "Resource to rank by.", DefaultValueFactory = _ => "duration" }
            .AcceptOnlyFromAmong([.. Metric.All.Keys]);
        var aggregate = new Option<string>("--order") { Description = "total = sum over all executions (overall impact); avg = per execution; max = worst single execution (duration/cpu only use max_*).", DefaultValueFactory = _ => "total" }
            .AcceptOnlyFromAmong("total", "avg", "max");
        var top = new Option<int>("--top") { Description = "Number of queries.", DefaultValueFactory = _ => 20 }.Min(1);
        var obj = new Option<string?>("--object") { Description = "Only queries that belong to this module (schema.procedure)." };
        var search = new Option<string?>("--search") { Description = "Only queries whose text contains this (plain text or LIKE pattern)." };
        var textLength = new Option<int>("--text-length") { Description = "Characters of query text to return.", DefaultValueFactory = _ => 300 }.Min(50);
        var window = new TimeWindow();
        var cmd = new DocumentedCommand("top", "Top queries from Query Store by duration, CPU, reads, writes, physical reads, memory or executions in a time window.")
        {
            metric, aggregate, top, obj, search, textLength,
        };
        window.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{window:{since, until}, metric, order, queries:[{queryId, objectName, queryHash, executions, planCount, totalDurationMs, avgDurationMs, maxDurationMs, totalCpuMs, avgCpuMs, totalLogicalReads, avgLogicalReads, totalLogicalWrites, avgPhysicalReads, avgMemoryKb, lastExecutionTime, queryText}]}",
            Examples =
            [
                "tsqlinspect querystore top --metric cpu --since 6h",
                "tsqlinspect querystore top --metric duration --order avg --top 10 --since 2026-11-27T09:00 --until 2026-11-27T18:00",
                "tsqlinspect querystore top --object dbo.usp_GetOrders",
            ],
            Notes = ["Times are microseconds in Query Store and converted to ms here. memory is max used memory in KB.", "Use the queryId with `tsqlinspect querystore query <id>` for plans and history."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var (from, to) = window.Resolve(ctx);
            var m = ctx.Get(metric);
            var order = ctx.Get(aggregate);
            await using var s = await ctx.OpenAsync(ct);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);

            var sql = QueryStoreSql.Top(QueryStoreSql.TopOrderBy(m, order));
            var rs = await s.QueryAsync(sql, new Dictionary<string, object?>
            {
                ["@from"] = from,
                ["@to"] = to,
                ["@top"] = ctx.Get(top),
                ["@min"] = 1,
                ["@object"] = ctx.Get(obj),
                ["@text"] = SqlText.ToLikePattern(ctx.Get(search)),
                ["@len"] = ctx.Get(textLength),
            }, ct);
            ctx.RowCount = rs.Rows.Count;
            ctx.TotalCount = rs.TotalRows;
            return new JsonObject
            {
                ["window"] = TimeWindow.ToJson(ctx, from, to),
                ["metric"] = m,
                ["order"] = m == "executions" ? "total" : order,
                ["queries"] = ctx.RowsToJson(rs, "queries", camelCase: true),
            };
        });
        return cmd;
    }

    private static DocumentedCommand CreateQuery()
    {
        var id = new Argument<long>("query-id") { Description = "Query Store query_id (from `querystore top` or `querystore regressed`)." };
        var window = new TimeWindow("7d");
        var noRuntime = new Option<bool>("--no-runtime") { Description = "Omit the per-interval runtime statistics." };
        var cmd = new DocumentedCommand("query", "Details of one Query Store query: full text, plans (forced, failures, compile info), per-interval runtime statistics by plan, and wait categories.")
        {
            id, noRuntime,
        };
        window.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{query:{queryId, objectName, queryHash, parameterizationType, countCompiles, lastExecutionTime, queryText, ...}, plans:[{planId, isForcedPlan, forceFailureCount, lastForceFailureReason, isParallelPlan, compatibilityLevel, countCompiles, avgCompileDurationMs, initialCompileStartTime, lastExecutionTime, executions, avgDurationMs, avgCpuMs, avgLogicalReads}], runtime:[{planId, intervalStart, executions, avgDurationMs, maxDurationMs, avgCpuMs, avgLogicalReads, avgRowcount, executionType}], waits:[{planId, waitCategory, totalWaitMs, avgWaitMs}]}",
            Examples = ["tsqlinspect querystore query 1234", "tsqlinspect querystore query 1234 --since 7d"],
            Notes = ["Use `tsqlinspect querystore plan <plan_id>` to analyze a plan, and compare plans when planCount > 1 (possible plan regression)."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var (from, to) = window.Resolve(ctx);
            await using var s = await ctx.OpenAsync(ct);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);
            var p = new Dictionary<string, object?> { ["@id"] = ctx.Get(id), ["@from"] = from, ["@to"] = to };

            var q = await s.FirstRowAsync(QueryStoreSql.QueryDetail, p, ct) ?? throw CliException.NotFound($"query_id {ctx.Get(id)} is not in Query Store of '{s.Database}'.", "Use `tsqlinspect querystore top` to find query ids.");

            var plans = await s.QueryAsync(QueryStoreSql.QueryPlans, p, ct);

            var result = new JsonObject
            {
                ["window"] = TimeWindow.ToJson(ctx, from, to),
                ["query"] = ctx.RowToJson(q, camelCase: true),
                ["plans"] = ctx.RowsToJson(plans, "plans", camelCase: true),
            };

            if (!ctx.Get(noRuntime))
            {
                var runtime = await s.QueryAsync(QueryStoreSql.QueryRuntime, p, ct, ctx.RowLimit);
                result["runtime"] = ctx.RowsToJson(runtime, "runtime", camelCase: true);
            }

            if (s.MajorVersion >= 14)
            {
                try
                {
                    var waits = await s.QueryAsync(QueryStoreSql.QueryWaits, p, ct, ctx.RowLimit);
                    result["waits"] = ctx.RowsToJson(waits, "waits", camelCase: true);
                }
                catch (SqlException ex)
                {
                    ctx.Warn($"Wait statistics unavailable: {ex.Message}");
                }
            }
            ctx.RowCount = plans.Rows.Count;
            ctx.TotalCount = plans.TotalRows;
            return result;
        });
        return cmd;
    }

    private static DocumentedCommand CreateRegressed()
    {
        var metric = new Option<string>("--metric") { Description = "Metric to compare (per-execution average).", DefaultValueFactory = _ => "duration" }
            .AcceptOnlyFromAmong("duration", "cpu", "reads", "writes", "physical-reads", "memory");
        var recent = CliOptions.Time("--recent", "Recent window, relative (e.g. 1h, 24h).", "24h");
        var history = CliOptions.Time("--history", "History window before the recent window (e.g. 7d).", "7d");
        var minExecutions = new Option<int>("--min-executions") { Description = "Ignore queries with fewer executions in the recent window.", DefaultValueFactory = _ => 2 }.Min(1);
        var top = new Option<int>("--top") { Description = "Number of queries.", DefaultValueFactory = _ => 20 }.Min(1);
        var textLength = new Option<int>("--text-length") { Description = "Characters of query text to return.", DefaultValueFactory = _ => 300 }.Min(50);
        var cmd = new DocumentedCommand("regressed", "Queries whose per-execution metric got worse in the recent window compared with the preceding history window (like SSMS 'Regressed Queries').")
        {
            metric, recent, history, minExecutions, top, textLength,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{metric, recentWindow:{since, until}, historyWindow:{since, until}, queries:[{queryId, objectName, recentAvg, historyAvg, regressionRatio, additionalTotal (recent executions x increase), recentExecutions, historyExecutions, recentPlanCount, historyPlanCount, recentPlans, historyPlans, queryText, next[]}]}",
            Examples = ["tsqlinspect querystore regressed", "tsqlinspect querystore regressed --metric cpu --recent 1h --history 3d"],
            Notes = ["Units: duration/cpu ms, memory KB, others pages. A plan change (recentPlans differs from historyPlans) is a common cause; inspect with `querystore query <id>`."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var recentFrom = ctx.Get(recent)!.Resolve(now);
            var historyFrom = ctx.Get(history)!.Resolve(recentFrom);
            var m = ctx.Get(metric);
            var definition = Metric.All[m];
            await using var s = await ctx.OpenAsync(ct);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);

            var sql = QueryStoreSql.Regressed(definition);
            var rs = await s.QueryAsync(sql, new Dictionary<string, object?>
            {
                ["@recent"] = recentFrom,
                ["@history"] = historyFrom,
                ["@top"] = ctx.Get(top),
                ["@min"] = ctx.Get(minExecutions),
                ["@len"] = ctx.Get(textLength),
            }, ct);
            ctx.RowCount = rs.Rows.Count;
            ctx.TotalCount = rs.TotalRows;
            var queries = ctx.RowsToJson(rs, "queries", camelCase: true);
            foreach (var q in queries.OfType<JsonObject>())
            {
                var next = new List<NextAction>();
                if (q["queryId"]?.GetValue<long>() is { } qid)
                    next.Add(NextActions.QueryStoreQuery(qid, s.Database));
                var oldPlan = FirstPlanId(q["historyPlans"]?.GetValue<string>());
                var newPlan = FirstPlanId(q["recentPlans"]?.GetValue<string>());
                if (oldPlan is not null && newPlan is not null && oldPlan != newPlan)
                    next.Add(NextActions.PlanDiff($"qs:{oldPlan}", $"qs:{newPlan}", s.Database));
                if (next.Count > 0) q["next"] = Json.Array(next.Select(a => (JsonNode?)a.ToJson()));
            }
            return new JsonObject
            {
                ["metric"] = m,
                ["unit"] = definition.Unit,
                ["recentWindow"] = TimeWindow.ToJson(ctx, recentFrom, now),
                ["historyWindow"] = TimeWindow.ToJson(ctx, historyFrom, recentFrom),
                ["queries"] = queries,
            };
        });
        return cmd;
    }

    private static DocumentedCommand CreatePlan()
    {
        var id = new Argument<long>("plan-id") { Description = "Query Store plan_id (from `querystore query <query-id>`)." };
        var output = new PlanOutputOptions();
        var cmd = new DocumentedCommand("plan", "Analyze a plan stored in Query Store (estimated plan with operators, hotspots, warnings and missing indexes).")
        {
            id,
        };
        output.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{planId, queryId, isForcedPlan, ...analysis: " + PlanOutput.Shape + "}",
            Examples = ["tsqlinspect querystore plan 5678", "tsqlinspect querystore plan 5678 --save plan5678.sqlplan"],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);
            var row = await s.FirstRowAsync(QueryStoreSql.Plan,
                new Dictionary<string, object?> { ["@id"] = ctx.Get(id) }, ct)
                ?? throw CliException.NotFound($"plan_id {ctx.Get(id)} is not in Query Store of '{s.Database}'.");
            var xml = row.Str("query_plan") ?? throw CliException.NotFound("The plan XML is not available.");
            var data = await output.BuildAsync(ctx, [xml], ct);
            var result = new JsonObject
            {
                ["planId"] = row.LongN("plan_id"),
                ["queryId"] = row.LongN("query_id"),
                ["isForcedPlan"] = row.Bool("is_forced_plan"),
            };
            Json.Merge(result, data);
            return result;
        });
        return cmd;
    }

    private static DocumentedCommand CreateForced()
    {
        var cmd = new DocumentedCommand("forced", "Plans forced in Query Store, with failure counts and reasons.");
        cmd.Doc(new CommandDoc
        {
            Output = "{plans:[{planId, queryId, objectName, planForcingType, forceFailureCount, lastForceFailureReason, lastExecutionTime, queryText}]}",
            Examples = ["tsqlinspect querystore forced"],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            await QueryStoreGuard.EnsureEnabledAsync(s, ctx, ct);
            var rs = await s.QueryAsync(QueryStoreSql.Forced(s.MajorVersion), null, ct, ctx.RowLimit);
            ctx.RowCount = rs.Rows.Count;
            ctx.TotalCount = rs.TotalRows;
            return new JsonObject { ["plans"] = ctx.RowsToJson(rs, "plans", camelCase: true) };
        });
        return cmd;
    }

    private static string? FirstPlanId(string? planList) =>
        planList?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}
