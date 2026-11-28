using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.SystemViews;
using TsqlInspect.Output;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Tuning;

public sealed record CpuState
{
    public int CpuCount { get; init; }
    public int Schedulers { get; init; }
    public int MaxWorkers { get; init; }
    public int CurrentWorkers { get; init; }
    public int ActiveWorkers { get; init; }
    public double AvgRunnableTasks { get; init; }
    public int MaxRunnableTasks { get; init; }
    public int WorkQueue { get; init; }
    public int ThreadpoolWaiters { get; init; }
    public double? SignalWaitPctSinceStartup { get; init; }
    public double? AvgSqlCpuPct { get; init; }
    public double? MaxSqlCpuPct { get; init; }
    public double? AvgOtherCpuPct { get; init; }
    public int CpuSamples { get; init; }
}

public sealed record MemoryGrant(
    int SessionId,
    double RequestedKb,
    double? GrantedKb,
    double? UsedKb,
    double? IdealKb,
    long? WaitMs,
    string? PlanHandle,
    string? Text,
    double? MaxUsedKb = null,
    long? GrantElapsedMs = null);

public sealed record MemoryState
{
    public double? TotalPhysicalMb { get; init; }
    public double? AvailablePhysicalMb { get; init; }
    public bool SystemLowMemorySignal { get; init; }
    public string? SystemMemoryState { get; init; }
    public double? SqlMemoryMb { get; init; }
    public double? MaxServerMemoryMb { get; init; }
    public double? TargetMb { get; init; }
    public double? TotalMb { get; init; }
    public double? BufferPoolMb { get; init; }
    public double? PlanCacheMb { get; init; }
    public double? SingleUsePlanMb { get; init; }
    public double? PageLifeExpectancy { get; init; }
    public bool OptimizeForAdHoc { get; init; }
    public int GrantWaiters { get; init; }
    public int GrantTimeouts { get; init; }
    public int ForcedGrants { get; init; }
    public int LowMemoryEvents24h { get; init; }
    public List<MemoryGrant> Grants { get; init; } = [];
}

/// <summary>sp_PressureDetector-style rules (pure).</summary>
public static class PressureRules
{
    public static List<Finding> Cpu(CpuState c)
    {
        var list = new List<Finding>();
        if (c.ThreadpoolWaiters > 0)
            list.Add(new Finding("poison-waits").At("waitType", "THREADPOOL").Fact("scope", "point-in-time")
                .Metric("waitingTasks", c.ThreadpoolWaiters).Metric("workQueue", c.WorkQueue)
                .SkipRuleNext().Then("tsqlinspect sys run blocking-tree"));
        if (c.MaxWorkers > 0 && 100.0 * c.CurrentWorkers / c.MaxWorkers >= WorkerExhaustionPct)
            list.Add(new Finding("cpu-worker-exhaustion").Metric("currentWorkers", c.CurrentWorkers).Metric("maxWorkers", c.MaxWorkers)
                .Metric("pctUsed", 100.0 * c.CurrentWorkers / c.MaxWorkers));
        if (c.AvgRunnableTasks >= RunnableTasksPerScheduler)
            list.Add(new Finding("cpu-runnable-tasks").Fact("scope", "point-in-time").Metric("avgRunnableTasks", c.AvgRunnableTasks).Metric("maxRunnableTasks", c.MaxRunnableTasks)
                .Metric("schedulers", c.Schedulers));
        if (c.AvgSqlCpuPct >= HighCpuPct)
            list.Add(new Finding("cpu-high").Fact("scope", "history").Metric("avgSqlCpuPct", c.AvgSqlCpuPct).Metric("maxSqlCpuPct", c.MaxSqlCpuPct).Metric("minutes", c.CpuSamples));
        if (c.AvgOtherCpuPct >= 25)
            list.Add(new Finding("cpu-other-process").Metric("avgOtherCpuPct", c.AvgOtherCpuPct).Metric("minutes", c.CpuSamples));
        if (c.SignalWaitPctSinceStartup >= SignalWaitPct)
            list.Add(new Finding("signal-wait-pressure").Fact("scope", "since-startup").Metric("pct", c.SignalWaitPctSinceStartup)
                .SkipRuleNext().Then("tsqlinspect tune cache --sort cpu"));
        return list;
    }

    public static List<Finding> Memory(MemoryState m)
    {
        var list = new List<Finding>();
        if (m.GrantWaiters > 0)
            list.Add(new Finding("memory-grants-pending").Fact("scope", "point-in-time").Metric("waiters", m.GrantWaiters)
                .SkipRuleNext().Then("tsqlinspect sys run memory-grants"));
        if (m.GrantTimeouts > 0 || m.ForcedGrants > 0)
        {
            var f = new Finding("memory-grant-timeouts").Metric("timeoutErrors", m.GrantTimeouts).Metric("forcedGrants", m.ForcedGrants)
                .Fact("scope", "since-startup");
            if (m.GrantWaiters == 0) f.WithPriority(150);
            list.Add(f);
        }
        foreach (var g in m.Grants.Where(g => g.GrantedKb >= UnusedGrantMinKb
                                              && (g.MaxUsedKb ?? g.UsedKb) is { } peak && peak < g.GrantedKb * UnusedGrantUsedPct / 100
                                              && (g.GrantElapsedMs is null || g.GrantElapsedMs >= OversizedGrantMinElapsedMs)))
            list.Add(new Finding("memory-oversized-grants").At("sessionId", g.SessionId).At("planHandle", g.PlanHandle)
                .Metric("grantedKb", g.GrantedKb).Metric("usedKb", g.UsedKb).Metric("maxUsedKb", g.MaxUsedKb)
                .Metric("idealKb", g.IdealKb).Metric("grantElapsedMs", g.GrantElapsedMs).WithEvidence(g.Text));
        if (m.LowMemoryEvents24h > 0) list.Add(new Finding("memory-low-notification").Metric("events24h", m.LowMemoryEvents24h));
        if (m.PageLifeExpectancy is { } ple && m.BufferPoolMb is { } bp && ple < MinPageLifeExpectancy(bp))
            list.Add(new Finding("low-page-life-expectancy").Metric("pageLifeExpectancy", ple).Metric("expectedMin", MinPageLifeExpectancy(bp)).Metric("bufferPoolMb", bp)
                .SkipRuleNext().Then("tsqlinspect tune cache --sort reads"));
        if (m.SystemLowMemorySignal || (m.TotalPhysicalMb is > 0 && m.AvailablePhysicalMb is { } avail && 100 * avail / m.TotalPhysicalMb.Value < LowOsMemoryPct))
            list.Add(new Finding("memory-os-low").Metric("availablePhysicalMb", m.AvailablePhysicalMb).Metric("totalPhysicalMb", m.TotalPhysicalMb)
                .Fact("systemMemoryState", m.SystemMemoryState));
        if (!m.OptimizeForAdHoc && m.SingleUsePlanMb is { } single && m.PlanCacheMb is { } cache && single > 100 && single > 0.25 * cache)
            list.Add(new Finding("ad-hoc-plan-bloat").Metric("singleUsePlanMb", single).Metric("planCacheMb", cache));
        return list;
    }
}

/// <summary>`tune pressure`: CPU and memory pressure right now (sp_PressureDetector).</summary>
internal static class TunePressureCommand
{
    private const string MsTicks = "DECLARE @ms_ticks bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);";

    private static readonly string CpuSql = $"""
        {MsTicks}
        SELECT i.cpu_count, i.hyperthread_ratio, i.scheduler_count, i.max_workers_count,
               s.schedulers, s.current_workers, s.active_workers, s.runnable_tasks, s.work_queue, s.avg_runnable, s.max_runnable,
               (SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE wait_type = N'THREADPOOL') AS threadpool_waiters,
               (SELECT CAST(100.0 * SUM(signal_wait_time_ms) / NULLIF(SUM(wait_time_ms), 0) AS decimal(5,1)) FROM sys.dm_os_wait_stats
                WHERE wait_time_ms > 0 AND wait_type NOT IN ({Presets.BenignWaits}) AND wait_type NOT LIKE N'SLEEP%') AS signal_wait_pct
        FROM sys.dm_os_sys_info i
        CROSS JOIN (SELECT COUNT(*) AS schedulers, SUM(current_workers_count) AS current_workers, SUM(active_workers_count) AS active_workers,
                           SUM(runnable_tasks_count) AS runnable_tasks, SUM(work_queue_count) AS work_queue,
                           CAST(AVG(runnable_tasks_count * 1.0) AS decimal(9,2)) AS avg_runnable, MAX(runnable_tasks_count) AS max_runnable
                    FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') s;
        SELECT TOP (@minutes) DATEADD(second, -CAST((@ms_ticks - rb.[timestamp]) / 1000 AS int), SYSDATETIME()) AS event_time,
               x.sql_cpu_pct, 100 - x.sql_cpu_pct - x.idle_pct AS other_cpu_pct
        FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
              WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') rb
        CROSS APPLY (SELECT rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS sql_cpu_pct,
                            rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int') AS idle_pct) x
        ORDER BY rb.[timestamp] DESC;
        SELECT TOP (@top) r.session_id, r.cpu_time, r.total_elapsed_time, __DOP__ AS dop, r.wait_type, DB_NAME(r.database_id) AS database_name,
               CONVERT(varchar(130), r.plan_handle, 1) AS plan_handle,
               {SqlText.StatementTextSql("t", "r")} AS statement_text
        FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
        WHERE r.session_id <> @@SPID AND s.is_user_process = 1
        ORDER BY r.cpu_time DESC;
        """;

    internal static readonly string MemorySql = $"""
        {MsTicks}
        SELECT m.total_physical_memory_kb / 1024 AS total_physical_mb, m.available_physical_memory_kb / 1024 AS available_physical_mb,
               m.system_memory_state_desc, m.system_low_memory_signal_state,
               pm.physical_memory_in_use_kb / 1024 AS sql_memory_mb,
               (SELECT CAST(value_in_use AS bigint) FROM sys.configurations WHERE name = N'max server memory (MB)') AS max_server_memory_mb,
               (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'optimize for ad hoc workloads') AS optimize_for_ad_hoc,
               (SELECT MAX(cntr_value) / 1024 FROM sys.dm_os_performance_counters WHERE counter_name = N'Target Server Memory (KB)') AS target_mb,
               (SELECT MAX(cntr_value) / 1024 FROM sys.dm_os_performance_counters WHERE counter_name = N'Total Server Memory (KB)') AS total_mb,
               (SELECT SUM(pages_kb) / 1024 FROM sys.dm_os_memory_clerks WHERE type = N'MEMORYCLERK_SQLBUFFERPOOL') AS buffer_pool_mb,
               cp.plan_cache_mb, cp.single_use_plan_mb,
               (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Page life expectancy' AND object_name LIKE N'%Buffer Manager%') AS ple
        FROM sys.dm_os_sys_memory m
        CROSS JOIN sys.dm_os_process_memory pm
        CROSS JOIN (SELECT CAST(SUM(CAST(size_in_bytes AS bigint)) / 1048576.0 AS decimal(18,1)) AS plan_cache_mb,
                           CAST(SUM(CASE WHEN usecounts = 1 AND objtype = N'Adhoc' THEN CAST(size_in_bytes AS bigint) ELSE 0 END) / 1048576.0 AS decimal(18,1)) AS single_use_plan_mb
                    FROM sys.dm_exec_cached_plans) cp;
        SELECT TOP (10) type AS clerk, SUM(pages_kb) / 1024 AS mb FROM sys.dm_os_memory_clerks GROUP BY type HAVING SUM(pages_kb) >= 1024 ORDER BY SUM(pages_kb) DESC;
        SELECT RTRIM(instance_name) AS node, cntr_value AS ple FROM sys.dm_os_performance_counters
        WHERE counter_name = N'Page life expectancy' AND object_name LIKE N'%Buffer Node%';
        SELECT resource_semaphore_id, pool_id, target_memory_kb / 1024 AS target_mb, total_memory_kb / 1024 AS total_mb, available_memory_kb / 1024 AS available_mb,
               granted_memory_kb / 1024 AS granted_mb, used_memory_kb / 1024 AS used_mb, grantee_count, waiter_count, timeout_error_count, forced_grant_count
        FROM sys.dm_exec_query_resource_semaphores;
        SELECT TOP (@top) g.session_id, g.requested_memory_kb, g.granted_memory_kb, g.used_memory_kb, g.max_used_memory_kb, g.ideal_memory_kb, g.wait_time_ms, g.dop,
               g.grant_time, CASE WHEN g.grant_time IS NOT NULL THEN DATEDIFF(millisecond, g.grant_time, SYSDATETIME()) END AS grant_elapsed_ms,
               CONVERT(varchar(130), g.plan_handle, 1) AS plan_handle,
               CASE WHEN r.statement_start_offset IS NOT NULL THEN
                    {SqlText.StatementTextSql("t", "r")}
                    ELSE LEFT(t.text, @len) END AS statement_text
        FROM sys.dm_exec_query_memory_grants g
        LEFT JOIN sys.dm_exec_requests r ON r.session_id = g.session_id AND r.request_id = g.request_id
        OUTER APPLY sys.dm_exec_sql_text(g.sql_handle) t
        WHERE g.session_id <> @@SPID
        ORDER BY g.requested_memory_kb DESC;
        SELECT COUNT(*) AS events, MAX(event_time) AS last_event
        FROM (SELECT DATEADD(second, -CAST((@ms_ticks - [timestamp]) / 1000 AS int), SYSDATETIME()) AS event_time,
                     CONVERT(xml, record).value('(./Record/ResourceMonitor/Notification)[1]', 'nvarchar(100)') AS notification
              FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_RESOURCE_MONITOR') x
        WHERE x.notification = N'RESOURCE_MEMPHYSICAL_LOW' AND x.event_time > DATEADD(hour, -24, SYSDATETIME());
        """;

    public static Command Create()
    {
        var what = new Option<string>("--what") { Description = "Which resource to check.", DefaultValueFactory = _ => "all" }.AcceptOnlyFromAmong("all", "cpu", "memory");
        var minutes = new Option<int>("--minutes") { Description = "Minutes of CPU history (1-256; ring buffer, one sample per minute).", DefaultValueFactory = _ => 10 }.Range(1, 256);
        var top = new Option<int>("--top") { Description = "Rows of top CPU requests / memory grants.", DefaultValueFactory = _ => 5 }.Min(1);
        var textLength = new Option<int>("--text-length") { Description = "Characters of statement text.", DefaultValueFactory = _ => 200 }.Min(50);
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("pressure", "CPU and memory pressure right now (sp_PressureDetector style): schedulers, runnable queues, worker threads, THREADPOOL waits and recent CPU; memory configuration, buffer pool / plan cache, page life expectancy, memory grants and resource semaphores, low-memory notifications — with findings.")
        {
            what, minutes, top, textLength, noRules,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{cpu?:{cpuCount, schedulers, maxWorkers, currentWorkers, activeWorkers, avgRunnableTasks, maxRunnableTasks, workQueue, threadpoolWaiters, signalWaitPctSinceStartup, avgSqlCpuPct, maxSqlCpuPct, avgOtherCpuPct, history:[{time, sqlCpuPct, otherCpuPct}], topRequests:[{sessionId, cpuMs, elapsedMs, dop, waitType, database, text, planHandle}]}, memory?:{totalPhysicalMb, availablePhysicalMb, systemMemoryState, sqlMemoryMb, maxServerMemoryMb, targetMb, totalMb, bufferPoolMb, planCacheMb, singleUsePlanMb, pageLifeExpectancy, pleByNode[], clerks[], semaphores[], grants[], lowMemoryEvents24h}, summary, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + "}",
            Examples = ["tsqlinspect tune pressure", "tsqlinspect tune pressure --what memory", "tsqlinspect tune pressure --what cpu --minutes 60"],
            Notes = ["Point-in-time: run it while the problem happens. CPU history and low-memory notifications come from the ring buffers (empty on some editions, e.g. LocalDB)."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var w = ctx.Get(what);
            var p = new Dictionary<string, object?>
            {
                ["@minutes"] = Math.Clamp(ctx.Get(minutes), 1, 256),
                ["@top"] = Math.Max(1, ctx.Get(top)),
                ["@len"] = Math.Max(50, ctx.Get(textLength)),
            };
            await using var s = await ctx.OpenAsync(ct);
            var findings = new List<Finding>();
            var result = new JsonObject();
            if (w is "all" or "cpu")
            {
                var sets = await s.QueryAllAsync(CpuSql.Replace("__DOP__", s.MajorVersion >= 13 ? "r.dop" : "NULL"), p, ct);
                var (state, json) = Cpu(ctx, sets);
                findings.AddRange(PressureRules.Cpu(state));
                result["cpu"] = json;
            }
            if (w is "all" or "memory")
            {
                var sets = await s.QueryAllAsync(MemorySql, p, ct);
                var (state, json) = Memory(ctx, sets);
                findings.AddRange(PressureRules.Memory(state));
                result["memory"] = json;
            }
            ctx.RowCount = findings.Count;
            result["summary"] = FindingOutput.Summary(findings);
            result["findings"] = FindingOutput.Array(ctx, findings);
            FindingOutput.AddRules(ctx, noRules, result, findings);
            return result;
        });
        return cmd;
    }

    private static (CpuState, JsonObject) Cpu(CommandContext ctx, List<ResultSet> sets)
    {
        var r = sets[0].Rows.FirstOrDefault() ?? new Row();
        var history = sets.Count > 1 ? sets[1].Rows : [];
        var sql = history.Select(h => h.DblN("sql_cpu_pct")).OfType<double>().ToList();
        var other = history.Select(h => h.DblN("other_cpu_pct")).OfType<double>().ToList();
        var state = new CpuState
        {
            CpuCount = r.Int("cpu_count"),
            Schedulers = r.Int("schedulers"),
            MaxWorkers = r.Int("max_workers_count"),
            CurrentWorkers = r.Int("current_workers"),
            ActiveWorkers = r.Int("active_workers"),
            AvgRunnableTasks = r.DblN("avg_runnable") ?? 0,
            MaxRunnableTasks = r.Int("max_runnable"),
            WorkQueue = r.Int("work_queue"),
            ThreadpoolWaiters = r.Int("threadpool_waiters"),
            SignalWaitPctSinceStartup = r.DblN("signal_wait_pct"),
            AvgSqlCpuPct = sql.Count > 0 ? sql.Average() : null,
            MaxSqlCpuPct = sql.Count > 0 ? sql.Max() : null,
            AvgOtherCpuPct = other.Count > 0 ? other.Average() : null,
            CpuSamples = sql.Count,
        };
        var json = new JsonObject()
            .Num("cpuCount", state.CpuCount).Num("schedulers", state.Schedulers).Num("maxWorkers", state.MaxWorkers)
            .Num("currentWorkers", state.CurrentWorkers).Num("activeWorkers", state.ActiveWorkers)
            .Num("avgRunnableTasks", state.AvgRunnableTasks).Num("maxRunnableTasks", state.MaxRunnableTasks).Num("workQueue", state.WorkQueue)
            .Num("threadpoolWaiters", state.ThreadpoolWaiters).Num("signalWaitPctSinceStartup", state.SignalWaitPctSinceStartup)
            .Num("avgSqlCpuPct", state.AvgSqlCpuPct).Num("maxSqlCpuPct", state.MaxSqlCpuPct).Num("avgOtherCpuPct", state.AvgOtherCpuPct);
        json["history"] = Json.Array(history.Select(h => (JsonNode?)new JsonObject { ["time"] = ctx.Value(h.Get("event_time")) }
            .Num("sqlCpuPct", h.DblN("sql_cpu_pct")).Num("otherCpuPct", h.DblN("other_cpu_pct"))));
        json["topRequests"] = Json.Array((sets.Count > 2 ? sets[2].Rows : []).Select(q => (JsonNode?)new JsonObject
        {
            ["sessionId"] = q.IntN("session_id"),
            ["cpuMs"] = q.LongN("cpu_time"),
            ["elapsedMs"] = q.LongN("total_elapsed_time"),
            ["dop"] = q.IntN("dop"),
            ["waitType"] = q.Str("wait_type"),
            ["database"] = q.Str("database_name"),
            ["text"] = ctx.Value(q.Str("statement_text")),
            ["planHandle"] = q.Str("plan_handle"),
        }));
        return (state, json);
    }

    private static (MemoryState, JsonObject) Memory(CommandContext ctx, List<ResultSet> sets)
    {
        ResultSet Set(int i) => i < sets.Count ? sets[i] : new ResultSet();
        var r = Set(0).Rows.FirstOrDefault() ?? new Row();
        var semaphores = Set(3).Rows;
        var grants = Set(4).Rows.Select(g => new MemoryGrant(g.Int("session_id"), g.DblN("requested_memory_kb") ?? 0, g.DblN("granted_memory_kb"),
            g.DblN("used_memory_kb"), g.DblN("ideal_memory_kb"), g.LongN("wait_time_ms"), g.Str("plan_handle"), g.Str("statement_text"),
            g.DblN("max_used_memory_kb"), g.LongN("grant_elapsed_ms"))).ToList();
        var low = Set(5).Rows.FirstOrDefault();
        var state = new MemoryState
        {
            TotalPhysicalMb = r.DblN("total_physical_mb"),
            AvailablePhysicalMb = r.DblN("available_physical_mb"),
            SystemMemoryState = r.Str("system_memory_state_desc"),
            SystemLowMemorySignal = r.Bool("system_low_memory_signal_state"),
            SqlMemoryMb = r.DblN("sql_memory_mb"),
            MaxServerMemoryMb = r.DblN("max_server_memory_mb"),
            TargetMb = r.DblN("target_mb"),
            TotalMb = r.DblN("total_mb"),
            BufferPoolMb = r.DblN("buffer_pool_mb"),
            PlanCacheMb = r.DblN("plan_cache_mb"),
            SingleUsePlanMb = r.DblN("single_use_plan_mb"),
            PageLifeExpectancy = r.DblN("ple"),
            OptimizeForAdHoc = r.IntN("optimize_for_ad_hoc") == 1,
            GrantWaiters = (int)semaphores.Sum(x => x.LongN("waiter_count") ?? 0),
            GrantTimeouts = (int)semaphores.Sum(x => x.LongN("timeout_error_count") ?? 0),
            ForcedGrants = (int)semaphores.Sum(x => x.LongN("forced_grant_count") ?? 0),
            LowMemoryEvents24h = low?.Int("events") ?? 0,
            Grants = grants,
        };
        var json = new JsonObject()
            .Num("totalPhysicalMb", state.TotalPhysicalMb).Num("availablePhysicalMb", state.AvailablePhysicalMb);
        json["systemMemoryState"] = state.SystemMemoryState;
        json.Num("sqlMemoryMb", state.SqlMemoryMb).Num("maxServerMemoryMb", state.MaxServerMemoryMb).Num("targetMb", state.TargetMb).Num("totalMb", state.TotalMb)
            .Num("bufferPoolMb", state.BufferPoolMb).Num("planCacheMb", state.PlanCacheMb).Num("singleUsePlanMb", state.SingleUsePlanMb)
            .Num("pageLifeExpectancy", state.PageLifeExpectancy).Num("lowMemoryEvents24h", state.LowMemoryEvents24h);
        json["optimizeForAdHocWorkloads"] = state.OptimizeForAdHoc;
        json["pleByNode"] = Json.Array(Set(2).Rows.Select(n => (JsonNode?)new JsonObject { ["node"] = n.Str("node") }.Num("ple", n.LongN("ple"))));
        json["clerks"] = Json.Array(Set(1).Rows.Select(c => (JsonNode?)new JsonObject { ["clerk"] = c.Str("clerk") }.Num("mb", c.LongN("mb"))));
        json["semaphores"] = ctx.RowsToJson(Set(3), "semaphores");
        json["grants"] = Json.Array(Set(4).Rows.Select(g => (JsonNode?)new JsonObject
        {
            ["sessionId"] = g.IntN("session_id"),
            ["requestedKb"] = g.LongN("requested_memory_kb"),
            ["grantedKb"] = g.LongN("granted_memory_kb"),
            ["usedKb"] = g.LongN("used_memory_kb"),
            ["maxUsedKb"] = g.LongN("max_used_memory_kb"),
            ["idealKb"] = g.LongN("ideal_memory_kb"),
            ["waitMs"] = g.LongN("wait_time_ms"),
            ["grantElapsedMs"] = g.LongN("grant_elapsed_ms"),
            ["dop"] = g.IntN("dop"),
            ["waiting"] = g.Get("grant_time") is null,
            ["text"] = ctx.Value(g.Str("statement_text")),
            ["planHandle"] = g.Str("plan_handle"),
        }));
        if (low?.Get("last_event") is { } last) json["lastLowMemoryEvent"] = ctx.Value(last);
        return (state, json);
    }
}
