using System.Globalization;

namespace TsqlInspect.Features.QueryStore;

/// <summary>A rankable Query Store metric.</summary>
/// <param name="RuntimeColumn">Per-execution average column in sys.query_store_runtime_stats.</param>
/// <param name="Stem">Stem of the total_*_raw / max_*_raw aggregates in <see cref="QueryStoreSql.Top"/>.</param>
/// <param name="Divisor">Divides the raw value into the output unit.</param>
/// <param name="Unit">Output unit reported by `querystore regressed`.</param>
internal sealed record Metric(string RuntimeColumn, string Stem, double Divisor, string Unit)
{
    public static readonly IReadOnlyDictionary<string, Metric> All = new Dictionary<string, Metric>
    {
        ["duration"] = new("avg_duration", "duration", 1000.0, "ms"),
        ["cpu"] = new("avg_cpu_time", "cpu", 1000.0, "ms"),
        ["reads"] = new("avg_logical_io_reads", "logical_reads", 1.0, "pages"),
        ["writes"] = new("avg_logical_io_writes", "logical_writes", 1.0, "pages"),
        ["physical-reads"] = new("avg_physical_io_reads", "physical_reads", 1.0, "pages"),
        ["memory"] = new("avg_query_max_used_memory", "memory", 1.0 / 8.0, "KB"),
        ["executions"] = new("count_executions", "executions", 1.0, "executions"),
    };
}

/// <summary>SQL text of the Query Store commands.</summary>
internal static class QueryStoreSql
{
    /// <summary>schema.name of the module a query belongs to (query alias <c>q</c>), NULL for ad-hoc queries.</summary>
    private const string ObjectName = "CASE WHEN q.object_id > 0 THEN OBJECT_SCHEMA_NAME(q.object_id) + '.' + OBJECT_NAME(q.object_id) END AS object_name";

    /// <summary>Joins the runtime stats alias <c>rs</c> to its interval <c>i</c>.</summary>
    private const string JoinInterval = "JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id";

    public const string StatusCounts = """
        SELECT (SELECT COUNT(*) FROM sys.query_store_query) AS queries,
               (SELECT COUNT(*) FROM sys.query_store_plan) AS plans,
               (SELECT COUNT(*) FROM sys.query_store_plan WHERE is_forced_plan = 1) AS forcedPlans,
               (SELECT MIN(start_time) FROM sys.query_store_runtime_stats_interval) AS firstInterval,
               (SELECT MAX(end_time) FROM sys.query_store_runtime_stats_interval) AS lastInterval
        """;

    /// <summary>ORDER BY expression of <see cref="Top"/> for a metric and aggregate (total / avg / max).</summary>
    public static string TopOrderBy(string metricName, string order)
    {
        if (metricName == "executions") return "agg.executions";
        var stem = Metric.All[metricName].Stem;
        return order switch
        {
            "avg" => $"agg.total_{stem}_raw / NULLIF(agg.executions, 0)",
            "max" => $"agg.max_{stem}_raw",
            _ => $"agg.total_{stem}_raw",
        };
    }

    /// <summary>Parameters: @from, @to, @top, @min, @object, @text, @len.</summary>
    public static string Top(string orderBy) => $"""
        WITH rs AS (
            SELECT p.query_id, rs.plan_id, rs.count_executions,
                   rs.avg_duration, rs.max_duration, rs.avg_cpu_time, rs.max_cpu_time,
                   rs.avg_logical_io_reads, rs.max_logical_io_reads, rs.avg_logical_io_writes, rs.max_logical_io_writes,
                   rs.avg_physical_io_reads, rs.max_physical_io_reads, rs.avg_query_max_used_memory, rs.max_query_max_used_memory,
                   rs.last_execution_time
            FROM sys.query_store_runtime_stats rs
            {JoinInterval}
            JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
            WHERE i.end_time > @from AND i.start_time < @to
        ), agg AS (
            SELECT query_id,
                   SUM(count_executions) AS executions,
                   COUNT(DISTINCT plan_id) AS plan_count,
                   SUM(avg_duration * count_executions) AS total_duration_raw, MAX(max_duration) AS max_duration_raw,
                   SUM(avg_cpu_time * count_executions) AS total_cpu_raw, MAX(max_cpu_time) AS max_cpu_raw,
                   SUM(avg_logical_io_reads * count_executions) AS total_logical_reads_raw, MAX(max_logical_io_reads) AS max_logical_reads_raw,
                   SUM(avg_logical_io_writes * count_executions) AS total_logical_writes_raw, MAX(max_logical_io_writes) AS max_logical_writes_raw,
                   SUM(avg_physical_io_reads * count_executions) AS total_physical_reads_raw, MAX(max_physical_io_reads) AS max_physical_reads_raw,
                   SUM(avg_query_max_used_memory * count_executions) AS total_memory_raw, MAX(max_query_max_used_memory) AS max_memory_raw,
                   MAX(last_execution_time) AS last_execution_time
            FROM rs GROUP BY query_id
        )
        SELECT TOP (@top) q.query_id,
               {ObjectName},
               CONVERT(varchar(20), q.query_hash, 1) AS query_hash,
               agg.executions, agg.plan_count,
               CAST(agg.total_duration_raw / 1000.0 AS decimal(18,2)) AS total_duration_ms,
               CAST(agg.total_duration_raw / 1000.0 / NULLIF(agg.executions, 0) AS decimal(18,2)) AS avg_duration_ms,
               CAST(agg.max_duration_raw / 1000.0 AS decimal(18,2)) AS max_duration_ms,
               CAST(agg.total_cpu_raw / 1000.0 AS decimal(18,2)) AS total_cpu_ms,
               CAST(agg.total_cpu_raw / 1000.0 / NULLIF(agg.executions, 0) AS decimal(18,2)) AS avg_cpu_ms,
               CAST(agg.total_logical_reads_raw AS bigint) AS total_logical_reads,
               CAST(agg.total_logical_reads_raw / NULLIF(agg.executions, 0) AS bigint) AS avg_logical_reads,
               CAST(agg.total_logical_writes_raw AS bigint) AS total_logical_writes,
               CAST(agg.total_physical_reads_raw / NULLIF(agg.executions, 0) AS bigint) AS avg_physical_reads,
               CAST(agg.total_memory_raw * 8 / NULLIF(agg.executions, 0) AS bigint) AS avg_memory_kb,
               agg.last_execution_time,
               LEFT(qt.query_sql_text, @len) AS query_text
        FROM agg
        JOIN sys.query_store_query q ON q.query_id = agg.query_id
        JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
        WHERE agg.executions >= @min
          AND (@object IS NULL OR q.object_id = OBJECT_ID(@object))
          AND (@text IS NULL OR qt.query_sql_text LIKE @text)
        ORDER BY {orderBy} DESC;
        """;

    /// <summary>Parameters: @id.</summary>
    public const string QueryDetail = $"""
        SELECT q.query_id, {ObjectName},
               CONVERT(varchar(20), q.query_hash, 1) AS query_hash, q.query_parameterization_type_desc AS parameterization_type,
               q.is_internal_query, q.count_compiles, CAST(q.avg_compile_duration / 1000.0 AS decimal(18,2)) AS avg_compile_duration_ms,
               q.initial_compile_start_time, q.last_compile_start_time, q.last_execution_time,
               q.context_settings_id, qt.query_sql_text AS query_text
        FROM sys.query_store_query q JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
        WHERE q.query_id = @id
        """;

    /// <summary>Parameters: @id, @from, @to.</summary>
    public const string QueryPlans = $"""
        SELECT pl.plan_id, pl.is_forced_plan, pl.force_failure_count, pl.last_force_failure_reason_desc AS last_force_failure_reason,
               pl.is_parallel_plan, pl.is_trivial_plan, pl.compatibility_level, pl.engine_version,
               pl.count_compiles, CAST(pl.avg_compile_duration / 1000.0 AS decimal(18,2)) AS avg_compile_duration_ms,
               pl.initial_compile_start_time, pl.last_execution_time,
               st.executions, st.avg_duration_ms, st.avg_cpu_ms, st.avg_logical_reads
        FROM sys.query_store_plan pl
        OUTER APPLY (
            SELECT SUM(rs.count_executions) AS executions,
                   CAST(SUM(rs.avg_duration * rs.count_executions) / 1000.0 / NULLIF(SUM(rs.count_executions), 0) AS decimal(18,2)) AS avg_duration_ms,
                   CAST(SUM(rs.avg_cpu_time * rs.count_executions) / 1000.0 / NULLIF(SUM(rs.count_executions), 0) AS decimal(18,2)) AS avg_cpu_ms,
                   CAST(SUM(rs.avg_logical_io_reads * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS bigint) AS avg_logical_reads
            FROM sys.query_store_runtime_stats rs
            {JoinInterval}
            WHERE rs.plan_id = pl.plan_id AND i.end_time > @from AND i.start_time < @to
        ) st
        WHERE pl.query_id = @id
        ORDER BY pl.last_execution_time DESC
        """;

    /// <summary>Parameters: @id, @from, @to.</summary>
    public const string QueryRuntime = $"""
        SELECT rs.plan_id, i.start_time AS interval_start, rs.execution_type_desc AS execution_type, rs.count_executions AS executions,
               CAST(rs.avg_duration / 1000.0 AS decimal(18,2)) AS avg_duration_ms, CAST(rs.max_duration / 1000.0 AS decimal(18,2)) AS max_duration_ms,
               CAST(rs.avg_cpu_time / 1000.0 AS decimal(18,2)) AS avg_cpu_ms,
               CAST(rs.avg_logical_io_reads AS bigint) AS avg_logical_reads, CAST(rs.avg_physical_io_reads AS bigint) AS avg_physical_reads,
               CAST(rs.avg_rowcount AS bigint) AS avg_rowcount, CAST(rs.avg_query_max_used_memory * 8 AS bigint) AS avg_memory_kb, rs.avg_dop
        FROM sys.query_store_runtime_stats rs
        {JoinInterval}
        JOIN sys.query_store_plan pl ON pl.plan_id = rs.plan_id
        WHERE pl.query_id = @id AND i.end_time > @from AND i.start_time < @to
        ORDER BY i.start_time DESC, rs.plan_id
        """;

    /// <summary>Parameters: @id, @from, @to. SQL Server 2017+.</summary>
    public const string QueryWaits = """
        WITH intervals AS (
            SELECT runtime_stats_interval_id FROM sys.query_store_runtime_stats_interval
            WHERE end_time > @from AND start_time < @to
        ), plans AS (
            SELECT plan_id FROM sys.query_store_plan WHERE query_id = @id
        ), executions AS (
            SELECT rs.plan_id, SUM(rs.count_executions) AS execution_count
            FROM sys.query_store_runtime_stats rs
            JOIN intervals i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
            JOIN plans p ON p.plan_id = rs.plan_id
            GROUP BY rs.plan_id
        ), waits AS (
            SELECT ws.plan_id, ws.wait_category_desc AS wait_category, SUM(ws.total_query_wait_time_ms) AS total_wait_ms
            FROM sys.query_store_wait_stats ws
            JOIN intervals i ON i.runtime_stats_interval_id = ws.runtime_stats_interval_id
            JOIN plans p ON p.plan_id = ws.plan_id
            GROUP BY ws.plan_id, ws.wait_category_desc
        )
        SELECT w.plan_id, w.wait_category, w.total_wait_ms,
               CAST(1.0 * w.total_wait_ms / NULLIF(e.execution_count, 0) AS decimal(18,2)) AS avg_wait_ms
        FROM waits w LEFT JOIN executions e ON e.plan_id = w.plan_id
        ORDER BY w.total_wait_ms DESC
        """;

    /// <summary>Parameters: @recent, @history, @top, @min, @len.</summary>
    public static string Regressed(Metric metric)
    {
        var scale = metric.Divisor.ToString(CultureInfo.InvariantCulture);
        return $"""
            WITH rs AS (
                SELECT p.query_id, rs.plan_id, rs.count_executions, rs.{metric.RuntimeColumn} AS metric,
                       CASE WHEN i.start_time >= @recent THEN 1 ELSE 0 END AS is_recent
                FROM sys.query_store_runtime_stats rs
                {JoinInterval}
                JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
                WHERE i.start_time >= @history
            ), agg AS (
                SELECT query_id,
                       SUM(CASE WHEN is_recent = 1 THEN count_executions END) AS recent_executions,
                       SUM(CASE WHEN is_recent = 0 THEN count_executions END) AS history_executions,
                       SUM(CASE WHEN is_recent = 1 THEN metric * count_executions END) / NULLIF(SUM(CASE WHEN is_recent = 1 THEN count_executions END), 0) AS recent_avg,
                       SUM(CASE WHEN is_recent = 0 THEN metric * count_executions END) / NULLIF(SUM(CASE WHEN is_recent = 0 THEN count_executions END), 0) AS history_avg,
                       COUNT(DISTINCT CASE WHEN is_recent = 1 THEN plan_id END) AS recent_plan_count,
                       COUNT(DISTINCT CASE WHEN is_recent = 0 THEN plan_id END) AS history_plan_count
                FROM rs GROUP BY query_id
            )
            SELECT TOP (@top) agg.query_id,
                   {ObjectName},
                   CAST(agg.recent_avg / {scale} AS decimal(18,2)) AS recent_avg,
                   CAST(agg.history_avg / {scale} AS decimal(18,2)) AS history_avg,
                   CAST(agg.recent_avg / NULLIF(agg.history_avg, 0) AS decimal(18,2)) AS regression_ratio,
                   CAST((agg.recent_avg - agg.history_avg) * agg.recent_executions / {scale} AS decimal(18,2)) AS additional_total,
                   agg.recent_executions, agg.history_executions, agg.recent_plan_count, agg.history_plan_count,
                   STUFF((SELECT DISTINCT ',' + CAST(r2.plan_id AS varchar(20)) FROM rs r2 WHERE r2.query_id = agg.query_id AND r2.is_recent = 1 FOR XML PATH('')), 1, 1, '') AS recent_plans,
                   STUFF((SELECT DISTINCT ',' + CAST(r2.plan_id AS varchar(20)) FROM rs r2 WHERE r2.query_id = agg.query_id AND r2.is_recent = 0 FOR XML PATH('')), 1, 1, '') AS history_plans,
                   LEFT(qt.query_sql_text, @len) AS query_text
            FROM agg
            JOIN sys.query_store_query q ON q.query_id = agg.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            WHERE agg.recent_executions >= @min AND agg.history_executions > 0 AND agg.recent_avg > agg.history_avg
            ORDER BY additional_total DESC;
            """;
    }

    /// <summary>Parameters: @id.</summary>
    public const string Plan = "SELECT plan_id, query_id, is_forced_plan, query_plan FROM sys.query_store_plan WHERE plan_id = @id";

    /// <summary>plan_forcing_type_desc exists from SQL Server 2017 (major version 14).</summary>
    public static string Forced(int majorVersion)
    {
        var forcingType = majorVersion >= 14 ? "p.plan_forcing_type_desc" : "CAST(NULL AS nvarchar(60))";
        return $"""
            SELECT p.plan_id, p.query_id,
                   {ObjectName},
                   {forcingType} AS plan_forcing_type,
                   p.force_failure_count, p.last_force_failure_reason_desc AS last_force_failure_reason, p.last_execution_time,
                   LEFT(qt.query_sql_text, 300) AS query_text
            FROM sys.query_store_plan p
            JOIN sys.query_store_query q ON q.query_id = p.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            WHERE p.is_forced_plan = 1
            ORDER BY p.last_execution_time DESC
            """;
    }
}
