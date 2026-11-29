using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.Query;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune query`: one-shot tuning diagnosis for an ad-hoc query (execution plan + referenced tables + static code smells).</summary>
internal static class TuneQueryCommand
{
    private const string TablesByNameSql = """
        SELECT OBJECT_SCHEMA_NAME(o.object_id) + '.' + o.name AS table_name,
               (SELECT SUM(row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = o.object_id AND ps.index_id IN (0, 1)) AS row_count,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = o.object_id AND i.index_id = 0) THEN 1 ELSE 0 END AS bit) AS is_heap,
               (SELECT COUNT(*) FROM sys.indexes i WHERE i.object_id = o.object_id AND i.type = 2) AS nonclustered_indexes,
               (SELECT COUNT(*) FROM sys.dm_db_missing_index_details mid WHERE mid.database_id = DB_ID() AND mid.object_id = o.object_id) AS missing_indexes,
               (SELECT MAX(CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,0)))
                FROM sys.dm_db_missing_index_details mid
                JOIN sys.dm_db_missing_index_groups mig ON mig.index_handle = mid.index_handle
                JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
                WHERE mid.database_id = DB_ID() AND mid.object_id = o.object_id) AS best_missing_improvement,
               (SELECT COUNT(*) FROM sys.stats s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
                WHERE s.object_id = o.object_id AND sp.rows >= 1000
                  AND sp.modification_counter > CASE WHEN 500 + 0.2 * sp.rows < SQRT(1000.0 * sp.rows) THEN 500 + 0.2 * sp.rows ELSE SQRT(1000.0 * sp.rows) END) AS stale_statistics
        FROM sys.objects o
        WHERE o.object_id IN ({IDS}) AND o.type = 'U'
        ORDER BY table_name;
        """;

    public static Command Create()
    {
        var input = new SqlInputOptions();
        var mode = new Option<string>("--mode")
        {
            Description = "Plan collection mode: estimated (default, compiles without running) or actual (executes the SQL directly without automatic rollback).",
            DefaultValueFactory = _ => "estimated",
        }.AcceptOnlyFromAmong("estimated", "actual");
        var save = new Option<string?>("--save") { Description = "Save the collected ShowPlan XML to this .sqlplan path (for later `plan diff`)." };
        var noTables = new Option<bool>("--no-tables") { Description = "Skip referenced table summaries (heaps, missing indexes, stale statistics)." };
        var noCode = new Option<bool>("--no-code") { Description = "Skip static ScriptDom code checks." };
        var includeOperators = new Option<bool>("--include-operators") { Description = "Include full per-operator details in the plan output." };
        var noRules = FindingOutput.NoRulesOption();

        var cmd = new DocumentedCommand("query", "One-shot tuning diagnosis of an ad-hoc query or SQL file: execution plan (estimated or actual) + referenced tables (heaps, missing indexes, stale statistics) + static code checks, unified into prioritized findings.")
        {
            mode, save, noTables, noCode, includeOperators, noRules,
        };
        input.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.Compile,
            Variant = new("--mode actual", p => p.GetValue(mode) == "actual", true, NextExecution.ExecuteUserSql),
            Output = "{mode:estimated|actual, coverage:{tables:{status, rowCount?, absenceMeaning?, reason?}}, plan:" + PlanOutput.Shape + ", tables?:[{table, rows, heap, nonclusteredIndexes, missingIndexes, bestMissingImprovement, staleStatistics, next}], summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + ", messages?[]}",
            Examples =
            [
                "tsqlinspect tune query --sql \"SELECT * FROM dbo.Orders WHERE CustomerId = @id\" --param id:int=42",
                "tsqlinspect tune query --sql \"SELECT * FROM dbo.Orders WHERE YEAR(OrderDate) = 2026\" --mode actual --save before.sqlplan",
                "tsqlinspect tune query --file report.sql --no-tables",
            ],
            Notes =
            [
                "Defaults to --mode estimated (safe: does not execute). Pass --mode actual for runtime rows, reads, spills, waits and self CPU/elapsed (executes directly without automatic rollback; use a read-only login on production).",
                "Use typed --param name:type=value (e.g. --param id:int=42) to avoid introducing artificial implicit conversions.",
                PlanCollector.EstimatedParameterNote,
                "Combines plan findings, static code findings and referenced-table health into one prioritized findings[] list.",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteAsync(
            ctx,
            input,
            ctx.Get(mode),
            ctx.Get(save),
            ctx.Get(noTables),
            ctx.Get(noCode),
            ctx.Get(includeOperators),
            noRules,
            ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteAsync(
        CommandContext ctx,
        SqlInputOptions input,
        string runMode,
        string? savePath,
        bool skipTables,
        bool skipCode,
        bool includeOperators,
        Option<bool> noRules,
        CancellationToken ct)
    {
        var sql = await input.ReadSqlAsync(ctx, ct);
        var parameters = input.ReadParams(ctx);
        var findings = new List<Finding>();

        if (!skipCode)
            findings.AddRange(CodeSmells.Analyze(sql));

        await using var s = await ctx.OpenAsync(ct, readOnlyIntent: true);
        var actual = runMode == "actual";
        var collected = await PlanCollector.CollectAsync(s, sql, parameters, actual, resultRows: 0, ct);
        var (analyses, saved) = await AnalyzeCollectedPlansAsync(s, ctx, collected.Plans, savePath, includeOperators, findings, ct);

        var planCombined = PlanOutput.Combine(analyses, ctx, includeRules: false, database: s.Database);
        // Plan findings are already unified into the top-level findings[] list.
        planCombined.Remove("findings");
        planCombined.Remove("summary");
        if (saved.Count > 0) planCombined["savedFiles"] = saved;

        var result = new JsonObject
        {
            ["mode"] = runMode,
            ["plan"] = planCombined,
        };
        await PopulateTablesSectionAsync(s, ctx, sql, analyses, skipTables, result, findings, ct);
        result["coverage"] = ctx.Coverage.ToJson();
        if (actual && s.Messages.Count > 0) result["messages"] = Json.Strings(s.Messages);

        ctx.RowCount = findings.Count;
        result["summary"] = FindingOutput.Summary(findings);
        result["findings"] = FindingOutput.Array(ctx, findings);
        FindingOutput.AddRules(ctx, noRules, result, findings);
        return result;
    }

    private static async Task<(List<JsonObject> Analyses, JsonArray Saved)> AnalyzeCollectedPlansAsync(
        SqlSession s,
        CommandContext ctx,
        List<string> plans,
        string? savePath,
        bool includeOperators,
        List<Finding> findings,
        CancellationToken ct)
    {
        var analyzeOptions = PlanOutput.AnalyzeOptionsFor(ctx, includeOperators: includeOperators);
        var analyses = new List<JsonObject>(plans.Count);
        var saved = new JsonArray();
        for (var i = 0; i < plans.Count; i++)
        {
            var analysis = ShowPlanAnalyzer.Analyze(plans[i], analyzeOptions);
            var (planFindings, _) = StatementSql.PlanFindings(analysis, plans.Count > 1 ? i : null, s.Database);
            findings.AddRange(planFindings);
            analyses.Add(analysis);
            if (savePath is not null)
            {
                var path = PlanOutput.SavePathFor(savePath, i, plans.Count);
                await File.WriteAllTextAsync(path, plans[i], ct);
                saved.Add(Path.GetFullPath(path));
            }
        }
        return (analyses, saved);
    }

    private static async Task PopulateTablesSectionAsync(
        SqlSession s,
        CommandContext ctx,
        string sql,
        List<JsonObject> analyses,
        bool skipTables,
        JsonObject result,
        List<Finding> findings,
        CancellationToken ct)
    {
        if (skipTables)
        {
            ctx.Coverage.NotRequested("tables", "--no-tables");
            return;
        }
        try
        {
            result["tables"] = await BuildTablesAsync(s, ctx, sql, analyses, findings, ct);
        }
        catch (SqlException ex)
        {
            RecordTableError(ctx, ex.Number, ex.Message);
            result["tables"] = new JsonArray();
        }
    }

    private static async Task<JsonArray> BuildTablesAsync(
        SqlSession s,
        CommandContext ctx,
        string sql,
        List<JsonObject> analyses,
        List<Finding> findings,
        CancellationToken ct)
    {
        var names = new HashSet<string>(CodeSmells.ExtractReferencedTables(sql), StringComparer.OrdinalIgnoreCase);
        foreach (var analysis in analyses)
        {
            if (analysis["statements"] is not JsonArray stmts) continue;
            foreach (var stmt in stmts.OfType<JsonObject>())
            {
                if (stmt["missingIndexes"] is JsonArray mis)
                {
                    foreach (var mi in mis.OfType<JsonObject>())
                    {
                        if (mi["table"]?.GetValue<string>() is { Length: > 0 } t) names.Add(QualifiedPlanTable(mi, t));
                    }
                }
                if (stmt["statsUsage"] is JsonArray su)
                {
                    foreach (var stat in su.OfType<JsonObject>())
                    {
                        if (stat["table"]?.GetValue<string>() is { Length: > 0 } t) names.Add(QualifiedPlanTable(stat, t));
                    }
                }
            }
        }

        var partial = names.Count > 25;

        var objectIds = new HashSet<int>();
        foreach (var name in names.Take(25))
        {
            try
            {
                var obj = await ObjectResolver.ResolveAsync(s, name, ct);
                if (obj.TypeCode == "U") objectIds.Add(obj.ObjectId);
            }
            catch (CliException)
            {
                partial = true;
            }
        }
        if (objectIds.Count == 0)
        {
            RecordTableCoverage(ctx, 0, partial);
            return [];
        }

        var p = new Dictionary<string, object?>();
        var placeholders = new List<string>(objectIds.Count);
        var idx = 0;
        foreach (var id in objectIds)
        {
            var key = $"@id{idx++}";
            p[key] = id;
            placeholders.Add(key);
        }
        var rows = await s.RowsAsync(TablesByNameSql.Replace("{IDS}", string.Join(", ", placeholders)), p, ct);
        var arr = new JsonArray();
        foreach (var r in rows)
        {
            var table = r.Str("table_name")!;
            var rowCount = r.LongN("row_count") ?? 0;
            var isHeap = r.Bool("is_heap");
            var missing = r.Int("missing_indexes");
            var stale = r.Int("stale_statistics");
            var best = r.DblN("best_missing_improvement");

            var tableNext = NextActions.TuneTable(table, s.Database);
            var item = new JsonObject
            {
                ["table"] = table,
                ["rows"] = rowCount,
                ["heap"] = isHeap,
                ["nonclusteredIndexes"] = r.Int("nonclustered_indexes"),
                ["missingIndexes"] = missing,
                ["staleStatistics"] = stale,
                ["next"] = new JsonArray(tableNext.ToJson()),
            };
            if (best is not null) item["bestMissingImprovement"] = Math.Round(best.Value, 0);
            arr.Add(item);

            if (isHeap && rowCount >= 1000)
                findings.Add(new Finding("heaps").At("database", s.Database).At("object", table).Metric("rows", rowCount).SkipRuleNext().Then(tableNext));
            if (stale > 0)
                findings.Add(new Finding("stale-statistics").At("database", s.Database).At("object", table).Metric("staleStatistics", stale).SkipRuleNext().Then(tableNext));
        }
        RecordTableCoverage(ctx, arr.Count, partial || arr.Count < objectIds.Count);
        return arr;
    }

    private static void RecordTableCoverage(CommandContext ctx, int count, bool partial)
    {
        if (partial)
            ctx.Coverage.Set("tables", new CoverageEntry
            {
                Status = CoverageStatus.Omitted,
                RowCount = count,
                Reason = "Some references could not be resolved or exceeded the 25-reference limit.",
                CollectedAtUtc = DateTimeOffset.UtcNow,
            });
        else
            ctx.Coverage.Collected("tables", count, absenceMeaning: "NO_REFERENCED_USER_TABLES");
    }

    internal static void RecordTableError(CommandContext ctx, int number, string message)
    {
        var status = number switch
        {
            229 or 297 or 300 => CoverageStatus.PermissionDenied,
            -2 => CoverageStatus.Timeout,
            _ => CoverageStatus.Error,
        };
        ctx.Coverage.Unavailable("tables", status, message);
        ctx.Warn($"Referenced table summary unavailable: {message}");
    }

    private static string QualifiedPlanTable(JsonObject entry, string table) =>
        entry["database"]?.GetValue<string>() is { Length: > 0 } db ? $"{db}.{table}" : table;
}
