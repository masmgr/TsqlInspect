using System.Text.Json.Nodes;
using System.Xml;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;

namespace TsqlInspect.Features.Tuning;

/// <summary>Plan-cache statement statistics and statement-level plans shared by `tune cache` and `tune proc`.</summary>
internal static class StatementSql
{
    /// <summary>Columns of sys.dm_exec_query_stats on this server (grant / spill columns exist on 2016 SP2+ / 2017+ only).</summary>
    public static async Task<HashSet<string>> QueryStatsColumnsAsync(SqlSession s, CancellationToken ct)
    {
        var rows = await s.RowsAsync("SELECT name FROM sys.all_columns WHERE object_id = OBJECT_ID(N'sys.dm_exec_query_stats')", null, ct);
        return new HashSet<string>(rows.Select(r => r.Str("name")!), StringComparer.OrdinalIgnoreCase);
    }

    private static string Col(HashSet<string> cols, string name, string expression) => cols.Contains(name) ? expression : "NULL";

    /// <summary>
    /// SELECT TOP (@top) statement statistics from sys.dm_exec_query_stats with the given WHERE filter and ORDER BY.
    /// Parameters: @top, @len plus whatever <paramref name="filter"/> uses.
    /// Set <paramref name="includeGlobalStats"/> to false when total server CPU share and per-hash plan count are not needed (avoids scanning the entire plan cache).
    /// </summary>
    public static string Stats(HashSet<string> cols, string filter, string orderBy, bool includeGlobalStats = true) => $"""
        SELECT TOP (@top)
               CONVERT(varchar(130), qs.plan_handle, 1) AS plan_handle,
               CONVERT(varchar(20), qs.query_hash, 1) AS query_hash,
               CONVERT(varchar(20), qs.query_plan_hash, 1) AS query_plan_hash,
               qs.statement_start_offset, qs.statement_end_offset,
               qs.execution_count,
               qs.total_worker_time / 1000.0 AS total_cpu_ms,
               qs.total_elapsed_time / 1000.0 AS total_duration_ms,
               qs.min_elapsed_time / 1000.0 AS min_duration_ms,
               qs.max_elapsed_time / 1000.0 AS max_duration_ms,
               qs.total_logical_reads, qs.total_logical_writes, qs.total_physical_reads, qs.total_rows,
               {Col(cols, "total_grant_kb", "qs.total_grant_kb")} AS total_grant_kb,
               {Col(cols, "total_used_grant_kb", "qs.total_used_grant_kb")} AS total_used_grant_kb,
               {Col(cols, "max_grant_kb", "qs.max_grant_kb")} AS max_grant_kb,
               {Col(cols, "total_spills", "qs.total_spills")} AS total_spills,
               qs.plan_generation_num, qs.creation_time, qs.last_execution_time,
               DATEDIFF(second, qs.creation_time, GETDATE()) AS age_seconds,
               DB_NAME(COALESCE(st.dbid, db.database_id)) AS database_name,
               OBJECT_SCHEMA_NAME(st.objectid, st.dbid) + '.' + OBJECT_NAME(st.objectid, st.dbid) AS object_name,
               {SqlText.StatementTextSql("st", "qs")} AS statement_text,
               {(includeGlobalStats ? "qs.total_worker_time * 100.0 / NULLIF(tot.cpu, 0)" : "CAST(NULL AS float)")} AS pct_of_total_cpu,
               {(includeGlobalStats ? "pc.plan_count" : "CAST(NULL AS int)")} AS plan_count
        FROM sys.dm_exec_query_stats qs
        CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
        OUTER APPLY (SELECT CONVERT(int, value) AS database_id FROM sys.dm_exec_plan_attributes(qs.plan_handle)
                     WHERE attribute = 'dbid' AND st.dbid IS NULL) db
        {(includeGlobalStats ? """
        CROSS JOIN (SELECT SUM(total_worker_time) AS cpu FROM sys.dm_exec_query_stats) tot
        LEFT JOIN (SELECT query_hash, COUNT(DISTINCT plan_handle) AS plan_count FROM sys.dm_exec_query_stats GROUP BY query_hash) pc
               ON pc.query_hash = qs.query_hash
        """ : "")}
        WHERE st.text NOT LIKE N'%/*tsqlinspect*/%' AND ({filter})
        ORDER BY {orderBy} DESC;
        """;

    public static StatementStats FromRow(Row r)
    {
        var execs = Math.Max(1, r.LongN("execution_count") ?? 1);
        var ageSeconds = r.LongN("age_seconds");
        double? Per(string col) => r.DblN(col) is { } v ? v / execs : null;
        return new StatementStats
        {
            Executions = execs,
            TotalCpuMs = r.DblN("total_cpu_ms") ?? 0,
            AvgCpuMs = (r.DblN("total_cpu_ms") ?? 0) / execs,
            TotalDurationMs = r.DblN("total_duration_ms") ?? 0,
            AvgDurationMs = (r.DblN("total_duration_ms") ?? 0) / execs,
            MinDurationMs = r.DblN("min_duration_ms"),
            MaxDurationMs = r.DblN("max_duration_ms"),
            AvgLogicalReads = Per("total_logical_reads") ?? 0,
            AvgLogicalWrites = Per("total_logical_writes"),
            AvgRows = Per("total_rows"),
            AvgGrantKb = Per("total_grant_kb"),
            AvgUsedGrantKb = Per("total_used_grant_kb"),
            MaxGrantKb = r.DblN("max_grant_kb"),
            Spills = r.LongN("total_spills"),
            PlanCount = r.IntN("plan_count"),
            PlanGeneration = r.LongN("plan_generation_num"),
            AgeHours = ageSeconds / 3600.0,
            ExecutionsPerMinute = ageSeconds is > 0 ? execs / Math.Max(1.0, ageSeconds.Value / 60.0) : null,
            PctOfTotalCpu = r.DblN("pct_of_total_cpu"),
        };
    }

    /// <summary>Combines multiple cached-plan rows for the same statement (e.g. different SET options) into one <see cref="StatementStats"/>.</summary>
    public static StatementStats Aggregate(IReadOnlyList<Row> rows)
    {
        if (rows.Count == 1) return FromRow(rows[0]);
        var execs = Math.Max(1, rows.Sum(r => r.LongN("execution_count") ?? 0));
        var totalCpu = rows.Sum(r => r.DblN("total_cpu_ms") ?? 0);
        var totalDuration = rows.Sum(r => r.DblN("total_duration_ms") ?? 0);

        double? SumDbl(string col)
        {
            double sum = 0;
            var any = false;
            foreach (var r in rows)
            {
                if (r.DblN(col) is { } v) { sum += v; any = true; }
            }
            return any ? sum : null;
        }
        double? Per(string col) => SumDbl(col) is { } sum ? sum / execs : null;
        double? MinDbl(string col) => rows.Select(r => r.DblN(col)).OfType<double>().DefaultIfEmpty(double.NaN).Min() is var m && !double.IsNaN(m) ? m : null;
        double? MaxDbl(string col) => rows.Select(r => r.DblN(col)).OfType<double>().DefaultIfEmpty(double.NaN).Max() is var m && !double.IsNaN(m) ? m : null;
        long? SumLong(string col)
        {
            long sum = 0;
            var any = false;
            foreach (var r in rows)
            {
                if (r.LongN(col) is { } v) { sum += v; any = true; }
            }
            return any ? sum : null;
        }
        long? MaxLong(string col)
        {
            long? max = null;
            foreach (var r in rows)
            {
                if (r.LongN(col) is { } v && (max is null || v > max.Value)) max = v;
            }
            return max;
        }

        var ageSeconds = MaxLong("age_seconds");
        var distinctPlans = rows.Select(r => r.Str("plan_handle")).Where(h => h is not null).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new StatementStats
        {
            Executions = execs,
            TotalCpuMs = totalCpu,
            AvgCpuMs = totalCpu / execs,
            TotalDurationMs = totalDuration,
            AvgDurationMs = totalDuration / execs,
            MinDurationMs = MinDbl("min_duration_ms"),
            MaxDurationMs = MaxDbl("max_duration_ms"),
            AvgLogicalReads = Per("total_logical_reads") ?? 0,
            AvgLogicalWrites = Per("total_logical_writes"),
            AvgRows = Per("total_rows"),
            AvgGrantKb = Per("total_grant_kb"),
            AvgUsedGrantKb = Per("total_used_grant_kb"),
            MaxGrantKb = MaxDbl("max_grant_kb"),
            Spills = SumLong("total_spills"),
            PlanCount = distinctPlans > 1 ? distinctPlans : null,
            PlanGeneration = MaxLong("plan_generation_num"),
            AgeHours = ageSeconds / 3600.0,
            ExecutionsPerMinute = ageSeconds is > 0 ? execs / Math.Max(1.0, ageSeconds.Value / 60.0) : null,
            PctOfTotalCpu = SumDbl("pct_of_total_cpu"),
        };
    }

    /// <summary>Statement-level plan analysis (no operator list) or a reason it is unavailable.</summary>
    public static async Task<(JsonObject? Analysis, string? Error)> StatementPlanAsync(SqlSession s, CommandContext ctx, string planHandleHex,
        int startOffset, int endOffset, CancellationToken ct)
    {
        try
        {
            var xml = await s.ScalarAsync("SELECT query_plan FROM sys.dm_exec_text_query_plan(@h, @s, @e)", new Dictionary<string, object?>
            {
                ["@h"] = ValueParsers.ParseHex(planHandleHex, "plan_handle"),
                ["@s"] = startOffset,
                ["@e"] = endOffset,
            }, ct) as string;
            return string.IsNullOrEmpty(xml) ? (null, "plan not available (evicted, or too deeply nested)") : (Analyze(ctx, xml), null);
        }
        catch (SqlException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Fetches and analyzes multiple statement-level plans in batched SQL round-trips (falls back to per-statement queries on error).</summary>
    public static async Task<(JsonObject? Analysis, string? Error)[]> StatementPlansBatchAsync(
        SqlSession s,
        CommandContext ctx,
        IReadOnlyList<(string PlanHandleHex, int StartOffset, int EndOffset)> items,
        CancellationToken ct)
    {
        var results = new (JsonObject? Analysis, string? Error)[items.Count];
        if (items.Count == 0) return results;
        if (items.Count == 1)
        {
            var item = items[0];
            results[0] = await StatementPlanAsync(s, ctx, item.PlanHandleHex, item.StartOffset, item.EndOffset, ct);
            return results;
        }

        const int chunkSize = 100;
        for (var offset = 0; offset < items.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, items.Count - offset);
            var parameters = new Dictionary<string, object?>(count * 3);
            var values = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var item = items[offset + i];
                parameters[$"@h{i}"] = ValueParsers.ParseHex(item.PlanHandleHex, "plan_handle");
                parameters[$"@s{i}"] = item.StartOffset;
                parameters[$"@e{i}"] = item.EndOffset;
                values.Add($"({i}, @h{i}, @s{i}, @e{i})");
            }

            var sql = $"""
                SELECT v.idx, p.query_plan
                FROM (VALUES {string.Join(", ", values)}) AS v(idx, plan_handle, start_offset, end_offset)
                OUTER APPLY sys.dm_exec_text_query_plan(v.plan_handle, v.start_offset, v.end_offset) p;
                """;
            try
            {
                var rows = await s.RowsAsync(sql, parameters, ct);
                var xmlByIndex = new Dictionary<int, string?>(rows.Count);
                foreach (var r in rows) xmlByIndex[r.Int("idx")] = r.Str("query_plan");

                for (var i = 0; i < count; i++)
                {
                    var xml = xmlByIndex.GetValueOrDefault(i);
                    results[offset + i] = string.IsNullOrEmpty(xml)
                        ? (null, "plan not available (evicted, or too deeply nested)")
                        : (Analyze(ctx, xml), null);
                }
            }
            catch (SqlException)
            {
                // Fall back to individual queries so one bad plan handle does not hide the rest.
                for (var i = 0; i < count; i++)
                {
                    var item = items[offset + i];
                    results[offset + i] = await StatementPlanAsync(s, ctx, item.PlanHandleHex, item.StartOffset, item.EndOffset, ct);
                }
            }
        }
        return results;
    }

    public static JsonObject? Analyze(CommandContext ctx, string xml)
    {
        try
        {
            return ShowPlanAnalyzer.Analyze(xml, new AnalyzeOptions { IncludeOperators = false, StatementTextLimit = 200 });
        }
        catch (XmlException ex)
        {
            ctx.Warn($"A plan could not be parsed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Plan findings of an analysis, plus a few plan facts (cost, DOP, serial reason) for the statement.</summary>
    public static (List<Finding> Findings, JsonObject Facts) PlanFindings(JsonObject analysis, int? planIndex = null, string? database = null)
    {
        var facts = new JsonObject();
        if (analysis["statements"] is JsonArray { Count: > 0 } statements && statements[0] is JsonObject st)
        {
            facts.Num("estimatedCost", st["estimatedCost"]?.GetValue<double>());
            facts.Num("degreeOfParallelism", st["degreeOfParallelism"]?.GetValue<int>());
            if (st["nonParallelPlanReason"] is { } npr) facts["nonParallelPlanReason"] = npr.DeepClone();
            if (st["hotspots"] is JsonArray hs && hs.Count > 0)
                facts["hotspots"] = Output.Json.Strings(hs.OfType<JsonObject>().Take(3).Select(h =>
                    $"#{h["nodeId"]} {h["physicalOp"]}{(h["object"] is { } o ? $" [{o}]" : "")} {h["costPercent"]}%"));
        }
        return (ShowPlanAnalyzer.Findings(analysis, planIndex, database), facts);
    }
}
