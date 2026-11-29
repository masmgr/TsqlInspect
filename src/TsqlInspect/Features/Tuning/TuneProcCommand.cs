using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Output;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune proc`: everything needed to speed up one stored procedure, with findings mapped to definition line numbers.</summary>
internal static class TuneProcCommand
{
    private const string ProcStatsSql = """
        SELECT SUM(execution_count) AS execution_count, COUNT(*) AS cached_plans,
               SUM(total_worker_time) / 1000.0 AS total_cpu_ms, SUM(total_elapsed_time) / 1000.0 AS total_duration_ms,
               MIN(min_elapsed_time) / 1000.0 AS min_duration_ms, MAX(max_elapsed_time) / 1000.0 AS max_duration_ms,
               SUM(total_logical_reads) AS total_logical_reads, SUM(total_logical_writes) AS total_logical_writes,
               MIN(cached_time) AS cached_time, MAX(last_execution_time) AS last_execution_time
        FROM sys.dm_exec_procedure_stats
        WHERE database_id = DB_ID() AND object_id = @id
        HAVING COUNT(*) > 0;
        """;

    private const string ParametersSql = """
        SELECT p.name, TYPE_NAME(p.user_type_id) AS type_name, p.max_length, p.precision, p.scale, p.is_output, p.has_default_value, p.is_readonly
        FROM sys.parameters p WHERE p.object_id = @id ORDER BY p.parameter_id;
        """;

    internal const string QueryStoreSql = """
        WITH rs AS (
            SELECT p.query_id, rs.plan_id, rs.count_executions, rs.avg_duration, rs.avg_cpu_time, rs.avg_logical_io_reads, rs.max_duration, i.start_time
            FROM sys.query_store_runtime_stats rs
            JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
            JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
            JOIN sys.query_store_query q ON q.query_id = p.query_id
            WHERE q.object_id = @id AND i.end_time > @from AND i.start_time < @to
        )
        SELECT q.query_id, q.last_compile_batch_offset_start AS offset_start, q.last_compile_batch_offset_end AS offset_end,
               COUNT(DISTINCT rs.plan_id) AS plan_count, SUM(rs.count_executions) AS executions,
               SUM(rs.avg_duration * rs.count_executions) / 1000.0 AS total_duration_ms,
               SUM(rs.avg_duration * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000.0 AS avg_duration_ms,
               SUM(rs.avg_cpu_time * rs.count_executions) / 1000.0 AS total_cpu_ms,
               SUM(rs.avg_cpu_time * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000.0 AS avg_cpu_ms,
               SUM(rs.avg_logical_io_reads * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS avg_logical_reads,
               MAX(rs.max_duration) / 1000.0 AS max_duration_ms,
               SUM(CASE WHEN rs.start_time >= @recent THEN rs.count_executions END) AS recent_executions,
               SUM(CASE WHEN rs.start_time >= @recent THEN rs.avg_duration * rs.count_executions END)
                   / NULLIF(SUM(CASE WHEN rs.start_time >= @recent THEN rs.count_executions END), 0) / 1000.0 AS recent_avg_duration_ms,
               SUM(CASE WHEN rs.start_time < @recent THEN rs.count_executions END) AS history_executions,
               SUM(CASE WHEN rs.start_time < @recent THEN rs.avg_duration * rs.count_executions END)
                   / NULLIF(SUM(CASE WHEN rs.start_time < @recent THEN rs.count_executions END), 0) / 1000.0 AS history_avg_duration_ms,
               (SELECT COUNT(*) FROM sys.query_store_plan fp WHERE fp.query_id = q.query_id AND fp.is_forced_plan = 1) AS forced_plans
        FROM sys.query_store_query q JOIN rs ON rs.query_id = q.query_id
        GROUP BY q.query_id, q.last_compile_batch_offset_start, q.last_compile_batch_offset_end
        ORDER BY SUM(rs.avg_duration * rs.count_executions) DESC;
        """;

    internal const string TablesSql = """
        WITH t AS (
            SELECT DISTINCT o.object_id, OBJECT_SCHEMA_NAME(o.object_id) + '.' + o.name AS table_name
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referenced_id AND o.type = 'U'
            WHERE d.referencing_id = @id
        )
        SELECT t.table_name,
               (SELECT SUM(row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = t.object_id AND ps.index_id IN (0, 1)) AS row_count,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.index_id = 0) THEN 1 ELSE 0 END AS bit) AS is_heap,
               (SELECT COUNT(*) FROM sys.indexes i WHERE i.object_id = t.object_id AND i.type = 2) AS nonclustered_indexes,
               (SELECT COUNT(*) FROM sys.dm_db_missing_index_details mid WHERE mid.database_id = DB_ID() AND mid.object_id = t.object_id) AS missing_indexes,
               (SELECT MAX(CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,0)))
                FROM sys.dm_db_missing_index_details mid
                JOIN sys.dm_db_missing_index_groups mig ON mig.index_handle = mid.index_handle
                JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
                WHERE mid.database_id = DB_ID() AND mid.object_id = t.object_id) AS best_missing_improvement,
               (SELECT COUNT(*) FROM sys.stats s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
                WHERE s.object_id = t.object_id AND sp.rows >= 1000
                  AND sp.modification_counter > CASE WHEN 500 + 0.2 * sp.rows < SQRT(1000.0 * sp.rows) THEN 500 + 0.2 * sp.rows ELSE SQRT(1000.0 * sp.rows) END) AS stale_statistics
        FROM t ORDER BY t.table_name;
        """;

    public static Command Create()
    {
        var proc = new Argument<string>("procedure") { Description = "Stored procedure (schema.name) in the current database." };
        var topStatements = new Option<int>("--top-statements") { Description = "Statements whose plans are analyzed (most expensive first).", DefaultValueFactory = _ => 10 };
        var noTables = new Option<bool>("--no-tables") { Description = "Skip the summary of referenced tables." };
        var noCode = new Option<bool>("--no-code") { Description = "Skip the static code checks of the definition." };
        var window = new TimeWindow();
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("proc", "Everything to speed up one stored procedure: execution statistics, its statements ranked by cost (plan cache and Query Store, with plan warnings), Query Store history and regressions, parameters, referenced tables (heaps, missing indexes, stale statistics), static code checks and per-source coverage — every finding carries the definition line number and evidence level.")
        {
            proc, topStatements, noTables, noCode, noRules,
        };
        window.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{procedure:{schema, name, fullName, objectId}, definitionLines, parameters:[{name, type, output, hasDefault}], stats?:{executions, cachedPlans, avgCpuMs, avgDurationMs, minDurationMs, maxDurationMs, avgLogicalReads, cachedTime, lastExecutionTime}, coverage:{definition, procStats, planCache, queryStore, tables, codeChecks}, statements:[{rank, statementKey, startOffset, endOffset, line, endLine, source:cache|querystore|both, planHandle?, text, metrics?{..., pctOfProcCpu, pctOfProcDuration}, queryStore?{queryId, planCount, executions, avgDurationMs, recentAvgDurationMs, historyAvgDurationMs, regressionRatio, forcedPlans}, plan?{source:cache|querystore, planId?, estimatedCost, hotspots[]}, findingIds[], next[]}], tables:[{table, rows, heap, nonclusteredIndexes, missingIndexes, bestMissingImprovement, staleStatistics, next[]}], summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + " (target.line = line in the definition)], " + FindingOutput.RulesShape + "}",
            Examples =
            [
                "tsqlinspect tune proc sales.usp_GetOrders",
                "tsqlinspect tune proc dbo.usp_Report --since 3d --top-statements 5 -d Sales",
                "tsqlinspect tune proc dbo.usp_Report --no-tables --no-rules",
            ],
            Notes =
            [
                "Workflow: fix the highest-priority findings at target.line (rules.<id>.fix says how), then verify with `tsqlinspect plan actual --sql \"EXEC ...\"` (executes directly without automatic rollback).",
                "Statement statistics come from the plan cache (since cachedTime) and Query Store (--since, default 7d; regressions compare the last 24 h with the rest of the window). Both sources are kept separate and never double-counted.",
                "When a statement is only in Query Store (evicted from plan cache), its latest Query Store plan is fetched and analyzed automatically.",
                "Check `coverage` and `meta.completeness` to distinguish '0 rows matched' from 'source disabled or unavailable'.",
                "Code checks (`code-*`) use T-SQL ScriptDom AST analysis over the full definition (including unexecuted branches); plan checks (`plan-*`) confirm patterns in the execution plan. When a `code-*` finding matches a `plan-*` finding in the same statement, it carries `target.statementKey`, `target.rank`, `facts.confirmedInPlan` and `causalStatus: corroborated`.",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteAsync(
            ctx,
            ctx.Get(proc),
            Math.Max(0, ctx.Get(topStatements)),
            ctx.Get(noTables),
            ctx.Get(noCode),
            noRules,
            window,
            ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteAsync(
        CommandContext ctx,
        string procInput,
        int topStatementsCount,
        bool skipTables,
        bool skipCode,
        Option<bool> noRules,
        TimeWindow window,
        CancellationToken ct)
    {
        var (from, to) = window.Resolve(ctx, "7d");
        await using var s = await ctx.OpenAsync(ct);
        var obj = await ObjectResolver.ResolveAsync(s, procInput, ct);
        if (obj.TypeCode is not "P")
        {
            throw CliException.InvalidArgument($"'{obj.FullName}' is a {obj.Kind}, not a T-SQL stored procedure.",
                obj.TypeCode is "U" or "V" ? "Use `tsqlinspect tune table` for tables." : "Use `tsqlinspect tune cache --object <name>` for other modules.");
        }

        var p = new Dictionary<string, object?> { ["@id"] = obj.ObjectId };
        var metaSets = await s.QueryAllAsync($"""
            SELECT OBJECT_DEFINITION(@id) AS definition;
            {ParametersSql}
            {ProcStatsSql}
            SELECT name FROM sys.all_columns WHERE object_id = OBJECT_ID(N'sys.dm_exec_query_stats');
            """, p, ct);

        var (definition, lineStarts) = ExtractDefinitionAndCoverage(ctx, metaSets[0].Rows);
        var findings = new List<Finding>();
        var result = new JsonObject
        {
            ["procedure"] = obj.ToJson(),
            ["definitionLines"] = lineStarts?.Count,
            ["parameters"] = BuildParametersJson(metaSets[1].Rows),
        };
        PopulateProcStatsAndCoverage(ctx, result, metaSets[2].Rows.FirstOrDefault());

        var cols = new HashSet<string>(metaSets[3].Rows.Select(r => r.Str("name")!), StringComparer.OrdinalIgnoreCase);
        var rs = await s.QueryAsync(StatementSql.Stats(cols,
            "qs.plan_handle IN (SELECT plan_handle FROM sys.dm_exec_procedure_stats WHERE database_id = DB_ID() AND object_id = @procId)",
            "qs.total_worker_time", includeGlobalStats: false), new Dictionary<string, object?> { ["@top"] = 1000, ["@len"] = 300, ["@procId"] = obj.ObjectId }, ct);
        ctx.Coverage.Collected("planCache", rowCount: rs.Rows.Count, absenceMeaning: "NO_MATCH_IN_CURRENT_CACHE",
            note: "Cumulative statistics for statements currently in the plan cache.");

        var qsRows = await LoadQueryStoreStatementsAsync(s, ctx, obj.ObjectId, from, to, ct);
        var statements = BuildStatements(rs.Rows, qsRows, definition, v => ctx.Value(v));
        await AttachStatementPlansAsync(s, ctx, statements, topStatementsCount, ct);
        if (statements.Count == 0)
            ctx.Warn($"No runtime statistics for {obj.FullName} in the plan cache or Query Store. Run it once, or get a plan with `tsqlinspect plan estimated --sql \"EXEC {obj.FullName} ...\"`.");

        result["statements"] = FinalizeStatements(statements, obj.FullName, s.Database, findings);
        await PopulateTablesSectionAsync(s, ctx, p, skipTables, result, findings, ct);
        EvaluateCodeChecks(ctx, s.Database, obj.FullName, definition, skipCode, statements, findings);

        result["coverage"] = ctx.Coverage.ToJson();
        ctx.RowCount = statements.Count;
        result["summary"] = FindingOutput.Summary(findings);
        result["findings"] = FindingOutput.Array(ctx, findings);
        FindingOutput.AddRules(ctx, noRules, result, findings);
        return result;
    }

    private static (string? Definition, List<int>? LineStarts) ExtractDefinitionAndCoverage(CommandContext ctx, List<Row> rows)
    {
        var definition = rows.Count > 0 ? rows[0].Str("definition") : null;
        if (definition is null)
        {
            ctx.Warn("The definition is not readable (encrypted or no VIEW DEFINITION): line numbers and code checks are unavailable.");
            ctx.Coverage.Unavailable("definition", CoverageStatus.Unavailable, "ENCRYPTED_OR_NO_VIEW_DEFINITION", "VIEW DEFINITION");
            return (null, null);
        }
        ctx.Coverage.Collected("definition", rowCount: 1);
        return (definition, CodeSmells.LineStarts(definition));
    }

    private static void PopulateProcStatsAndCoverage(CommandContext ctx, JsonObject result, Row? procStats)
    {
        if (procStats is not null)
        {
            result["stats"] = BuildProcStatsJson(ctx, procStats);
            ctx.Coverage.Collected("procStats", rowCount: 1, note: "Cumulative since plan was cached.",
                extra: new JsonObject { ["cachedTime"] = ctx.Value(procStats.Get("cached_time")), ["lastExecutionTime"] = ctx.Value(procStats.Get("last_execution_time")) });
        }
        else
        {
            ctx.Coverage.Collected("procStats", rowCount: 0, absenceMeaning: "NO_MATCH_IN_CURRENT_CACHE", note: "Procedure currently has no cached plan in sys.dm_exec_procedure_stats.");
        }
    }

    private static async Task PopulateTablesSectionAsync(
        SqlSession s,
        CommandContext ctx,
        Dictionary<string, object?> p,
        bool skipTables,
        JsonObject result,
        List<Finding> findings,
        CancellationToken ct)
    {
        if (skipTables)
        {
            ctx.Coverage.NotRequested("tables", "Skipped via --no-tables.");
            return;
        }
        var tables = await BuildReferencedTablesAsync(s, p, findings, ct);
        result["tables"] = tables;
        ctx.Coverage.Collected("tables", rowCount: tables.Count, absenceMeaning: "NO_REFERENCED_USER_TABLES");
    }

    private static void EvaluateCodeChecks(
        CommandContext ctx,
        string? database,
        string fullName,
        string? definition,
        bool skipCode,
        List<ProcStatement> statements,
        List<Finding> findings)
    {
        if (skipCode)
        {
            ctx.Coverage.NotRequested("codeChecks", "Skipped via --no-code.");
            return;
        }
        if (definition is null)
        {
            ctx.Coverage.Unavailable("codeChecks", CoverageStatus.Unavailable, "DEFINITION_UNAVAILABLE", "VIEW DEFINITION");
            return;
        }
        var codeFindings = CodeSmells.Analyze(definition, database, fullName);
        CorrelateCodeFindings(codeFindings, statements);
        findings.AddRange(codeFindings);
        ctx.Coverage.Collected("codeChecks", rowCount: codeFindings.Count);
    }

    private static JsonArray BuildParametersJson(IReadOnlyList<Row> rows) =>
        Json.Array(rows.Select(r => (JsonNode?)new JsonObject
        {
            ["name"] = r.Str("name"),
            ["type"] = SqlText.FormatType(r.Str("type_name") ?? "", null, false, r.Int("max_length"), r.Int("precision"), r.Int("scale"), quote: false),
            ["output"] = r.Bool("is_output"),
            ["hasDefault"] = r.Bool("has_default_value"),
        }));

    private static JsonObject BuildProcStatsJson(CommandContext ctx, Row procStats)
    {
        var execs = Math.Max(1, procStats.LongN("execution_count") ?? 1);
        var stats = new JsonObject()
            .Num("executions", execs).Num("cachedPlans", procStats.IntN("cached_plans"))
            .Num("avgCpuMs", (procStats.DblN("total_cpu_ms") ?? 0) / execs)
            .Num("avgDurationMs", (procStats.DblN("total_duration_ms") ?? 0) / execs)
            .Num("minDurationMs", procStats.DblN("min_duration_ms")).Num("maxDurationMs", procStats.DblN("max_duration_ms"))
            .Num("avgLogicalReads", (procStats.DblN("total_logical_reads") ?? 0) / (double)execs)
            .Num("avgLogicalWrites", (procStats.DblN("total_logical_writes") ?? 0) / (double)execs);
        stats["cachedTime"] = ctx.Value(procStats.Get("cached_time"));
        stats["lastExecutionTime"] = ctx.Value(procStats.Get("last_execution_time"));
        return stats;
    }

    internal static async Task<List<Row>> LoadQueryStoreStatementsAsync(
        SqlSession s,
        CommandContext ctx,
        int objectId,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct)
    {
        if (s.MajorVersion > 0 && s.MajorVersion < 13)
        {
            ctx.Coverage.Unavailable("queryStore", CoverageStatus.Unsupported, "REQUIRES_SQL_SERVER_2016");
            return [];
        }
        try
        {
            if (!await QueryStoreGuard.IsEnabledAsync(s, ct))
            {
                ctx.Coverage.Unavailable("queryStore", CoverageStatus.Disabled, "QUERY_STORE_DISABLED");
                return [];
            }

            var rows = await s.RowsAsync(QueryStoreSql, new Dictionary<string, object?>
            {
                ["@id"] = objectId,
                ["@from"] = from,
                ["@to"] = to,
                ["@recent"] = to.AddHours(-24),
            }, ct);
            ctx.Coverage.Collected("queryStore", rowCount: rows.Count, absenceMeaning: "NO_EXECUTIONS_IN_WINDOW",
                window: TimeWindow.ToJson(ctx, from, to),
                note: "Weighted averages across Query Store intervals intersecting the requested window (all execution types). Stored plans are estimated plans.");
            return rows;
        }
        catch (SqlException ex)
        {
            ctx.Warn($"Query Store data unavailable: {ex.Message}");
            var status = ex.Number is 229 or 297 or 300 ? CoverageStatus.PermissionDenied : CoverageStatus.Error;
            ctx.Coverage.Unavailable("queryStore", status, ex.Message, status == CoverageStatus.PermissionDenied ? "VIEW DATABASE STATE" : null);
            return [];
        }
    }

    private static async Task AttachStatementPlansAsync(
        SqlSession s,
        CommandContext ctx,
        List<ProcStatement> statements,
        int analyzeBudget,
        CancellationToken ct)
    {
        if (analyzeBudget <= 0 || statements.Count == 0) return;

        var candidates = statements.Take(analyzeBudget).ToList();
        var cacheTargets = candidates.Where(st => st.PlanHandle is not null).ToList();
        if (cacheTargets.Count > 0)
        {
            var planRequests = cacheTargets.Select(st => (st.PlanHandle!, st.StartOffset, st.EndOffset)).ToList();
            var planResults = await StatementSql.StatementPlansBatchAsync(s, ctx, planRequests, ct);
            for (var i = 0; i < cacheTargets.Count; i++)
            {
                var st = cacheTargets[i];
                var (analysis, error) = planResults[i];
                if (analysis is not null)
                {
                    var (planFindings, facts) = StatementSql.PlanFindings(analysis, database: s.Database);
                    foreach (var f in planFindings)
                        f.WithEvidenceLevel(EvidenceLevels.PlanObserved).WithRuntimeImpact(RuntimeImpacts.EstimatedOnly).WithEvidenceRef($"cache:plan:{st.PlanHandle}");
                    st.Findings.AddRange(planFindings);
                    facts.Insert(0, "source", "cache");
                    st.Json["plan"] = facts;
                }
                else if (error is not null)
                {
                    st.CachePlanFailed = true;
                    st.Json["planError"] = error;
                }
            }
        }

        // Fall back to latest Query Store plan for statements not in the plan cache (or whose cached plan was evicted).
        var qsTargets = candidates.Where(st => st.Json["plan"] is null && st.QueryId is not null).ToList();
        if (qsTargets.Count == 0) return;

        var ids = qsTargets.Select(st => st.QueryId!.Value).Distinct().ToList();
        var idParams = new Dictionary<string, object?>(ids.Count);
        var placeholders = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var paramName = $"@q{i}";
            idParams[paramName] = ids[i];
            placeholders.Add(paramName);
        }

        try
        {
            var planRows = await s.RowsAsync($"""
                WITH ranked AS (
                    SELECT query_id, plan_id, query_plan,
                           ROW_NUMBER() OVER (PARTITION BY query_id ORDER BY last_execution_time DESC, plan_id DESC) AS rn
                    FROM sys.query_store_plan
                    WHERE query_id IN ({string.Join(", ", placeholders)})
                )
                SELECT query_id, plan_id, query_plan FROM ranked WHERE rn = 1;
                """, idParams, ct);
            var byQueryId = new Dictionary<long, Row>();
            foreach (var pr in planRows)
                if (pr.LongN("query_id") is { } qid) byQueryId[qid] = pr;

            foreach (var st in qsTargets)
            {
                if (!byQueryId.TryGetValue(st.QueryId!.Value, out var pr)) continue;
                var planId = pr.LongN("plan_id");
                st.QueryStorePlanId = planId;
                if (pr.Str("query_plan") is { Length: > 0 } xml && StatementSql.Analyze(ctx, xml) is { } analysis)
                {
                    var (planFindings, facts) = StatementSql.PlanFindings(analysis, database: s.Database);
                    foreach (var f in planFindings)
                        f.WithEvidenceLevel(EvidenceLevels.PlanObserved).WithRuntimeImpact(RuntimeImpacts.EstimatedOnly).WithEvidenceRef(planId is not null ? $"qs:plan:{planId}" : null);
                    st.Findings.AddRange(planFindings);
                    facts.Insert(0, "source", "querystore");
                    if (planId is not null) facts["planId"] = planId.Value;
                    st.Json["plan"] = facts;
                    st.Json.Remove("planError");
                }
            }
        }
        catch (SqlException ex)
        {
            ctx.Warn($"Query Store plans unavailable: {ex.Message}");
        }
    }

    internal static JsonArray FinalizeStatements(List<ProcStatement> statements, string procFullName, string? database, List<Finding> findings)
    {
        var stmtArray = new JsonArray();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var rank = 0;
        foreach (var st in statements)
        {
            rank++;
            st.Rank = rank;
            EnsureUniqueStatementKey(st, rank, seenKeys);
            st.Json.Insert(0, "statementKey", st.StatementKey);
            st.Json.Insert(0, "rank", rank);

            var stmtNext = BuildStatementNextActions(st, database);
            FinalizeStatementFindings(st, rank, procFullName, database);
            st.Json["findingIds"] = Json.Strings(st.Findings.Select(f => f.Id).Distinct());
            if (stmtNext.Count > 0) st.Json["next"] = Json.Array(stmtNext.Select(a => (JsonNode?)a.ToJson()));
            findings.AddRange(st.Findings);
            stmtArray.Add(st.Json);
        }
        return stmtArray;
    }

    private static void EnsureUniqueStatementKey(ProcStatement st, int rank, HashSet<string> seenKeys)
    {
        if (seenKeys.Add(st.StatementKey)) return;
        st.StatementKey = st.QueryId is { } dupQid
            ? $"{st.StatementKey}:q{dupQid}"
            : $"{st.StatementKey}:r{rank}";
        seenKeys.Add(st.StatementKey);
    }

    private static List<NextAction> BuildStatementNextActions(ProcStatement st, string? database)
    {
        var next = new List<NextAction>();
        if (st.PlanHandle is not null && !st.CachePlanFailed)
            next.Add(NextActions.PlanGet(st.PlanHandle, st.StartOffset, st.EndOffset, database));
        if (st.QueryId is { } qid)
            next.Add(NextActions.QueryStoreQuery(qid, database));
        if (st.QueryStorePlanId is { } pid)
            next.Add(NextActions.QueryStorePlan(pid, database));
        return next;
    }

    private static void FinalizeStatementFindings(ProcStatement st, int rank, string procFullName, string? database)
    {
        var line = st.Json["line"]?.GetValue<int>();
        var usedQsPlan = string.Equals(st.Json["plan"]?["source"]?.GetValue<string>(), "querystore", StringComparison.Ordinal);

        // Plan age is reported once for the procedure (stats.cachedTime), not per statement.
        st.Findings.RemoveAll(f => f.Id == "cache-plan-recently-created");
        foreach (var f in st.Findings)
        {
            if (f.Target["database"] is null) f.At("database", database);
            if (f.Target["object"] is null) f.At("object", procFullName);
            // Keep ShowPlan statementId out of target so it is never confused with rank/statementKey (it is already in evidenceRefs).
            f.Target.Remove("statementId");
            f.At("line", line).At("statementKey", st.StatementKey).At("rank", rank).SkipRuleNext();
            f.WithEvidenceRef($"statement:{st.StatementKey}");

            if (ResolveFindingNextAction(st, f, usedQsPlan, database) is { } action)
                f.Then(action);
        }
    }

    private static NextAction? ResolveFindingNextAction(ProcStatement st, Finding f, bool usedQsPlan, string? database)
    {
        if (st.QueryId is { } fQid && f.Id.StartsWith("qs-", StringComparison.Ordinal))
            return NextActions.QueryStoreQuery(fQid, database);
        if (usedQsPlan && st.QueryStorePlanId is { } qsPid && f.Id.StartsWith("plan-", StringComparison.Ordinal))
            return NextActions.QueryStorePlan(qsPid, database);
        if (st.PlanHandle is not null && !st.CachePlanFailed && (f.Id.StartsWith("plan-", StringComparison.Ordinal) || f.Id.StartsWith("cache-", StringComparison.Ordinal)))
            return NextActions.PlanGet(st.PlanHandle, st.StartOffset, st.EndOffset, database);
        if (st.QueryStorePlanId is { } fPid && f.Id.StartsWith("plan-", StringComparison.Ordinal))
            return NextActions.QueryStorePlan(fPid, database);
        return null;
    }

    private static readonly Dictionary<string, string[]> MatchingPlanRules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["code-scalar-udf"] = ["plan-scalar-udf", "plan-udf-execution"],
        ["code-table-variable"] = ["plan-table-variable"],
        ["code-non-sargable"] = ["plan-non-sargable-predicate"],
        ["code-leading-wildcard"] = ["plan-non-sargable-predicate"],
        ["code-cursor"] = ["plan-dynamic-cursor", "plan-cursor", "plan-cursor-missing-local"],
    };

    /// <summary>Links static <c>code-*</c> findings to the enclosing statement (by line range) and flags when a matching <c>plan-*</c> finding confirms it.</summary>
    internal static void CorrelateCodeFindings(IReadOnlyList<Finding> codeFindings, IReadOnlyList<ProcStatement> statements)
    {
        if (codeFindings.Count == 0 || statements.Count == 0) return;

        var ranges = new List<(int Rank, string StatementKey, int StartLine, int EndLine, HashSet<string> PlanRuleIds)>();
        foreach (var st in statements)
        {
            var rank = st.Rank > 0 ? st.Rank : st.Json["rank"]?.GetValue<int>() ?? 0;
            var key = st.Json["statementKey"]?.GetValue<string>() ?? st.StatementKey;
            var start = st.Json["line"]?.GetValue<int>();
            var end = st.Json["endLine"]?.GetValue<int>() ?? start;
            if (rank == 0 || start is null || end is null) continue;
            var planIds = st.Findings.Where(f => f.Id.StartsWith("plan-", StringComparison.Ordinal))
                .Select(f => f.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            ranges.Add((rank, key, start.Value, Math.Max(start.Value, end.Value), planIds));
        }
        if (ranges.Count == 0) return;

        foreach (var f in codeFindings)
        {
            if (f.Id == "code-missing-set-nocount") continue;
            var line = f.Target["line"]?.GetValue<int>();
            if (line is null) continue;

            // Prefer the narrowest enclosing statement when line ranges overlap.
            var match = ranges
                .Where(r => line.Value >= r.StartLine && line.Value <= r.EndLine)
                .OrderBy(r => r.EndLine - r.StartLine)
                .FirstOrDefault();
            if (match.Rank == 0) continue;

            f.At("statementKey", match.StatementKey).At("rank", match.Rank).WithEvidenceRef($"statement:{match.StatementKey}");
            if (MatchingPlanRules.TryGetValue(f.Id, out var planCandidates))
            {
                var confirmed = planCandidates.FirstOrDefault(match.PlanRuleIds.Contains);
                if (confirmed is not null)
                    f.Fact("confirmedInPlan", confirmed).WithCausalStatus(CausalStatuses.Corroborated);
            }
        }
    }

    private static async Task<JsonArray> BuildReferencedTablesAsync(
        SqlSession s,
        Dictionary<string, object?> parameters,
        List<Finding> findings,
        CancellationToken ct)
    {
        var tables = new JsonArray();
        foreach (var t in await s.RowsAsync(TablesSql, parameters, ct))
        {
            var name = t.Str("table_name")!;
            var tableNext = NextActions.TuneTable(name, s.Database);
            tables.Add(new JsonObject
            {
                ["table"] = name,
                ["rows"] = t.LongN("row_count"),
                ["heap"] = t.Bool("is_heap"),
                ["nonclusteredIndexes"] = t.IntN("nonclustered_indexes"),
                ["missingIndexes"] = t.IntN("missing_indexes"),
                ["bestMissingImprovement"] = t.DblN("best_missing_improvement"),
                ["staleStatistics"] = t.IntN("stale_statistics"),
                ["next"] = new JsonArray(tableNext.ToJson()),
            });
            Finding T(string id) => new Finding(id).At("database", s.Database).At("object", name).SkipRuleNext().Then(tableNext);
            if (t.Bool("is_heap") && t.LongN("row_count") >= HeapMinRows) findings.Add(T("index-heap").Metric("rows", t.LongN("row_count")));
            if (t.IntN("missing_indexes") is > 0 && t.DblN("best_missing_improvement") >= MissingIndexMinImprovement)
            {
                var f = T("index-missing").Metric("missingIndexes", t.IntN("missing_indexes")).Metric("bestImprovement", t.DblN("best_missing_improvement"));
                if (t.DblN("best_missing_improvement") < MissingIndexHighImprovement) f.WithPriority(150);
                findings.Add(f);
            }
            if (t.IntN("stale_statistics") is > 0) findings.Add(T("stale-statistics").Metric("staleStatistics", t.IntN("stale_statistics")));
        }
        return tables;
    }

    internal sealed class ProcStatement(int startOffset, int endOffset, string? planHandle, long? queryId, JsonObject json, List<Finding> findings, double sortCpuMs, double sortDurationMs)
    {
        public int StartOffset { get; } = startOffset;
        public int EndOffset { get; } = endOffset;
        public string StatementKey { get; set; } = $"offset:{startOffset}:{endOffset}";
        public int Rank { get; set; }
        public string? PlanHandle { get; } = planHandle;
        public bool CachePlanFailed { get; set; }
        public long? QueryId { get; set; } = queryId;
        public long? QueryStorePlanId { get; set; }
        public JsonObject Json { get; } = json;
        public List<Finding> Findings { get; } = findings;
        public double SortCpuMs { get; } = sortCpuMs;
        public double SortDurationMs { get; } = sortDurationMs;
    }

    /// <summary>Aggregates plan-cache rows by statement offset, merges Query Store history without overwriting duplicate offsets, and ranks statements by cost.</summary>
    internal static List<ProcStatement> BuildStatements(IReadOnlyList<Row> cacheRows, IReadOnlyList<Row> qsRows, string? definition, Func<object?, JsonNode?> formatValue)
    {
        var lineStarts = definition is null ? null : CodeSmells.LineStarts(definition);
        var list = new List<ProcStatement>();
        var cachedByOffset = AddCacheStatements(cacheRows, definition, lineStarts, formatValue, list);
        MergeQueryStoreStatements(qsRows, definition, lineStarts, formatValue, list, cachedByOffset);
        return [.. list.OrderByDescending(x => x.SortCpuMs).ThenByDescending(x => x.SortDurationMs).ThenBy(x => x.StartOffset)];
    }

    private static int? LineAt(string? definition, List<int>? lineStarts, int? byteOffset) =>
        lineStarts is null || byteOffset is null ? null
            : CodeSmells.LineOf(lineStarts, Math.Clamp(byteOffset.Value / 2, 0, definition!.Length));

    private static Dictionary<int, ProcStatement> AddCacheStatements(
        IReadOnlyList<Row> cacheRows,
        string? definition,
        List<int>? lineStarts,
        Func<object?, JsonNode?> formatValue,
        List<ProcStatement> list)
    {
        var totalCpu = cacheRows.Sum(r => r.DblN("total_cpu_ms") ?? 0);
        var totalDuration = cacheRows.Sum(r => r.DblN("total_duration_ms") ?? 0);
        var cachedByOffset = new Dictionary<int, ProcStatement>();

        foreach (var group in cacheRows.GroupBy(r => r.IntN("statement_start_offset") ?? 0))
        {
            var rows = group.OrderByDescending(r => r.DblN("total_cpu_ms") ?? 0).ToList();
            var primary = rows[0];
            var start = group.Key;
            var end = primary.IntN("statement_end_offset") ?? -1;
            var handle = primary.Str("plan_handle");
            var stats = StatementSql.Aggregate(rows) with { PctOfTotalCpu = null };
            var stmtFindings = CacheRules.Evaluate(stats);
            var metrics = CacheRules.MetricsJson(stats)
                .Num("pctOfProcCpu", totalCpu > 0 ? 100 * stats.TotalCpuMs / totalCpu : null)
                .Num("pctOfProcDuration", totalDuration > 0 ? 100 * stats.TotalDurationMs / totalDuration : null);
            var o = new JsonObject
            {
                ["startOffset"] = start,
                ["endOffset"] = end,
                ["line"] = LineAt(definition, lineStarts, start),
                ["endLine"] = end < 0 ? lineStarts?.Count : LineAt(definition, lineStarts, end),
                ["source"] = "cache",
            };
            if (handle is not null) o["planHandle"] = handle;
            o["text"] = formatValue(primary.Str("statement_text"));
            o["metrics"] = metrics;
            var st = new ProcStatement(start, end, handle, null, o, stmtFindings, stats.TotalCpuMs, stats.TotalDurationMs);
            list.Add(st);
            cachedByOffset[start] = st;
        }
        return cachedByOffset;
    }

    private static void MergeQueryStoreStatements(
        IReadOnlyList<Row> qsRows,
        string? definition,
        List<int>? lineStarts,
        Func<object?, JsonNode?> formatValue,
        List<ProcStatement> list,
        Dictionary<int, ProcStatement> cachedByOffset)
    {
        foreach (var q in qsRows)
        {
            var start = q.IntN("offset_start") ?? 0;
            var end = q.IntN("offset_end") ?? -1;
            var queryId = q.LongN("query_id")!.Value;
            var (qsJson, qsFindings, totalQsCpu, totalQsDuration) = BuildQueryStoreStatementDetails(q, queryId);

            if (cachedByOffset.TryGetValue(start, out var st) && st.Json["queryStore"] is null)
            {
                st.QueryId = queryId;
                st.Json["source"] = "both";
                st.Json["queryStore"] = qsJson;
                st.Findings.AddRange(qsFindings);
            }
            else
            {
                var o = new JsonObject
                {
                    ["startOffset"] = start,
                    ["endOffset"] = end,
                    ["line"] = LineAt(definition, lineStarts, start),
                    ["endLine"] = end >= 0 ? LineAt(definition, lineStarts, end) : lineStarts?.Count,
                    ["source"] = "querystore",
                    ["text"] = formatValue(definition is null ? null : StatementText(definition, start, end)),
                    ["queryStore"] = qsJson,
                };
                list.Add(new ProcStatement(start, end, null, queryId, o, qsFindings, totalQsCpu, totalQsDuration));
            }
        }
    }

    private static (JsonObject Json, List<Finding> Findings, double TotalCpu, double TotalDuration) BuildQueryStoreStatementDetails(
        Row q,
        long queryId)
    {
        var recent = q.DblN("recent_avg_duration_ms");
        var history = q.DblN("history_avg_duration_ms");
        double? ratio = recent is not null && history is > 0 ? recent / history : null;
        var executions = q.LongN("executions") ?? 0;
        var totalQsCpu = q.DblN("total_cpu_ms") ?? (q.DblN("avg_cpu_ms") ?? 0) * executions;
        var totalQsDuration = q.DblN("total_duration_ms") ?? (q.DblN("avg_duration_ms") ?? 0) * executions;

        var qsJson = new JsonObject { ["queryId"] = queryId }
            .Num("planCount", q.IntN("plan_count")).Num("executions", q.LongN("executions"))
            .Num("avgDurationMs", q.DblN("avg_duration_ms")).Num("maxDurationMs", q.DblN("max_duration_ms"))
            .Num("avgCpuMs", q.DblN("avg_cpu_ms")).Num("avgLogicalReads", q.DblN("avg_logical_reads"))
            .Num("recentAvgDurationMs", recent).Num("historyAvgDurationMs", history).Num("regressionRatio", ratio)
            .Num("forcedPlans", q.IntN("forced_plans"));
        var qsFindings = new List<Finding>();
        if (q.IntN("plan_count") is > 1)
            qsFindings.Add(new Finding("qs-plan-variation").At("queryId", queryId).Metric("planCount", q.IntN("plan_count")));
        if (ratio >= 2 && q.LongN("recent_executions") >= 2 && q.LongN("history_executions") >= 2)
        {
            qsFindings.Add(new Finding("qs-regressed").At("queryId", queryId).Metric("recentAvgDurationMs", recent)
                .Metric("historyAvgDurationMs", history).Metric("regressionRatio", ratio));
        }
        return (qsJson, qsFindings, totalQsCpu, totalQsDuration);
    }

    /// <summary>Statement text from byte offsets (statement_end_offset -1 = to the end).</summary>
    internal static string StatementText(string text, int startByte, int endByte)
    {
        var start = Math.Clamp(startByte / 2, 0, text.Length);
        var end = endByte < 0 ? text.Length : Math.Clamp(endByte / 2 + 1, start, text.Length);
        var stmt = text[start..end].Trim();
        return stmt.Length > 300 ? stmt[..300] + "…" : stmt;
    }
}
