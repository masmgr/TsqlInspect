using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.SystemViews;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune snapshot`: what the server is doing right now, measured over a short sample (sp_BlitzFirst).</summary>
internal static class TuneSnapshotCommand
{
    private const string CounterFilter = """
        (
            (RTRIM(object_name) LIKE N'%:SQL Statistics' AND RTRIM(counter_name) IN (N'Batch Requests/sec', N'SQL Compilations/sec', N'SQL Re-Compilations/sec'))
            OR (RTRIM(object_name) LIKE N'%:Access Methods' AND RTRIM(counter_name) IN (N'Page Splits/sec', N'Full Scans/sec', N'Index Searches/sec', N'Forwarded Records/sec', N'Workfiles Created/sec', N'Worktables Created/sec'))
            OR (RTRIM(object_name) LIKE N'%:Locks' AND RTRIM(counter_name) IN (N'Lock Waits/sec', N'Number of Deadlocks/sec'))
            OR (RTRIM(object_name) LIKE N'%:Buffer Manager' AND RTRIM(counter_name) IN (N'Page reads/sec', N'Page writes/sec', N'Lazy writes/sec', N'Page life expectancy'))
            OR (RTRIM(object_name) LIKE N'%:Databases' AND RTRIM(counter_name) IN (N'Transactions/sec', N'Log Flushes/sec'))
            OR (RTRIM(object_name) LIKE N'%:General Statistics' AND RTRIM(counter_name) IN (N'Logins/sec', N'User Connections', N'Processes blocked'))
            OR (RTRIM(object_name) LIKE N'%:Memory Manager' AND RTRIM(counter_name) IN (N'Memory Grants Pending', N'Memory Grants Outstanding'))
        )
        """;

    internal static readonly string Sql = $"""
        SET NOCOUNT ON;
        SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms INTO #w
        FROM sys.dm_os_wait_stats WHERE wait_type NOT IN ({Presets.BenignWaits}) AND wait_type NOT LIKE N'SLEEP%';
        SELECT RTRIM(object_name) AS object_name, RTRIM(counter_name) AS counter_name, RTRIM(instance_name) AS instance_name, cntr_type, cntr_value INTO #c
        FROM sys.dm_os_performance_counters
        WHERE {CounterFilter} AND RTRIM(instance_name) IN (N'', N'_Total') AND cntr_type IN (272696576, 65792);
        SELECT database_id, file_id, num_of_reads, num_of_bytes_read, io_stall_read_ms, num_of_writes, num_of_bytes_written, io_stall_write_ms INTO #f
        FROM sys.dm_io_virtual_file_stats(NULL, NULL);
        SELECT session_id, request_id, start_time, cpu_time, logical_reads INTO #r FROM sys.dm_exec_requests WHERE session_id <> @@SPID;

        DECLARE @delay varchar(8) = CONVERT(varchar(8), DATEADD(second, @seconds, 0), 108);
        WAITFOR DELAY @delay;

        SELECT w2.wait_type,
               w2.waiting_tasks_count - ISNULL(w.waiting_tasks_count, 0) AS tasks,
               w2.wait_time_ms - ISNULL(w.wait_time_ms, 0) AS wait_ms,
               w2.signal_wait_time_ms - ISNULL(w.signal_wait_time_ms, 0) AS signal_ms
        FROM sys.dm_os_wait_stats w2
        LEFT JOIN #w w ON w.wait_type = w2.wait_type
        WHERE w2.wait_type NOT IN ({Presets.BenignWaits}) AND w2.wait_type NOT LIKE N'SLEEP%'
          AND w2.wait_time_ms > ISNULL(w.wait_time_ms, 0);

        SELECT MIN(c.counter_name) AS counter_name, MIN(c.cntr_type) AS cntr_type, SUM(c.cntr_value) AS before_value, SUM(pc.cntr_value) AS after_value
        FROM #c c
        JOIN sys.dm_os_performance_counters pc ON RTRIM(pc.object_name) = c.object_name AND RTRIM(pc.counter_name) = c.counter_name
             AND RTRIM(pc.instance_name) = c.instance_name
        GROUP BY c.counter_name;

        SELECT DB_NAME(f.database_id) AS database_name, mf.name AS file_name, mf.type_desc,
               v.num_of_reads - f.num_of_reads AS reads, v.num_of_bytes_read - f.num_of_bytes_read AS read_bytes, v.io_stall_read_ms - f.io_stall_read_ms AS read_stall_ms,
               v.num_of_writes - f.num_of_writes AS writes, v.num_of_bytes_written - f.num_of_bytes_written AS write_bytes, v.io_stall_write_ms - f.io_stall_write_ms AS write_stall_ms
        FROM #f f
        JOIN sys.dm_io_virtual_file_stats(NULL, NULL) v ON v.database_id = f.database_id AND v.file_id = f.file_id
        JOIN sys.master_files mf ON mf.database_id = f.database_id AND mf.file_id = f.file_id
        WHERE v.num_of_reads > f.num_of_reads OR v.num_of_writes > f.num_of_writes;

        SELECT r.session_id, r.status, r.command, r.wait_type, r.wait_time, r.blocking_session_id, r.total_elapsed_time,
               r.cpu_time - ISNULL(r0.cpu_time, 0) AS cpu_in_sample, r.logical_reads - ISNULL(r0.logical_reads, 0) AS reads_in_sample,
               DB_NAME(r.database_id) AS database_name,
               {SqlText.StatementTextSql("t", "r")} AS statement_text,
               CONVERT(varchar(130), r.plan_handle, 1) AS plan_handle, r.percent_complete, s.login_name, s.program_name
        FROM sys.dm_exec_requests r
        JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
        LEFT JOIN #r r0 ON r0.session_id = r.session_id AND r0.request_id = r.request_id AND r0.start_time = r.start_time
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
        WHERE r.session_id <> @@SPID AND s.is_user_process = 1;

        SELECT x.sql_cpu_pct, x.idle_pct,
               (SELECT CAST(AVG(runnable_tasks_count * 1.0) AS decimal(9,2)) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS avg_runnable,
               (SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS schedulers,
               (SELECT SUM(current_workers_count) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS current_workers,
               (SELECT max_workers_count FROM sys.dm_os_sys_info) AS max_workers,
               (SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE wait_type = N'THREADPOOL') AS threadpool_waiters,
               (SELECT COUNT(*) FROM sys.dm_exec_query_memory_grants WHERE grant_time IS NULL) AS grants_waiting,
               (SELECT COUNT(*) FROM sys.dm_exec_query_memory_grants WHERE grant_time IS NOT NULL) AS grants_granted
        FROM (SELECT 1 AS one) d
        OUTER APPLY (SELECT TOP (1) rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS sql_cpu_pct,
                                    rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int') AS idle_pct
                     FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
                           WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') rb
                     ORDER BY rb.[timestamp] DESC) x;
        DROP TABLE #w, #c, #f, #r;
        """;

    public static Command Create()
    {
        var seconds = new Option<int>("--seconds") { Description = "Sampling window in seconds (1-60).", DefaultValueFactory = _ => 5 }.Range(1, 60);
        var top = new Option<int>("--top") { Description = "Rows of waits / files / requests to list.", DefaultValueFactory = _ => 10 }.Min(0);
        var textLength = new Option<int>("--text-length") { Description = "Characters of statement text.", DefaultValueFactory = _ => 300 };
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("snapshot", "What the server is doing right now (sp_BlitzFirst style): samples waits, performance counters, file I/O and running requests over a short window and reports findings (blocking, poison waits, CPU pressure, compilations, slow I/O, maintenance running, long queries) plus the top wait categories.")
        {
            seconds, top, textLength, noRules,
        };
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.TimedSample,
            Output = "{sampleSeconds, summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], waitCategories:[{category, topWaitType, waitMsPerSec, pct}], waits:[{waitType, category, waitMsPerSec, waitingTasks, avgWaitMs, signalPct}], counters:{batchRequestsPerSec, sqlCompilationsPerSec, sqlReCompilationsPerSec, pageSplitsPerSec, ..., pageLifeExpectancy, memoryGrantsPending, processesBlocked}, server:{sqlCpuPct, idlePct, avgRunnableTasks, schedulers, currentWorkers, maxWorkers, threadpoolWaiters, grantsWaiting, grantsGranted}, fileIo:[{database, file, type, readMbPerSec, writeMbPerSec, avgReadMs, avgWriteMs}], requests:[{sessionId, status, command, waitType, waitMs, blockingSessionId, elapsedMs, cpuMsInSample, readsInSample, database, login, program, text, planHandle}], " + FindingOutput.RulesShape + "}",
            Examples = ["tsqlinspect tune snapshot", "tsqlinspect tune snapshot --seconds 15 --top 5"],
            Notes =
            [
                "The command waits --seconds on the server (WAITFOR) between the two readings; the command timeout is raised accordingly.",
                "waitCategories maps wait types to categories (cpu, lock, buffer-io, parallelism, memory, tran-log-io, ...); the snapshot-top-wait finding carries the category meaning and next commands.",
                "sqlCpuPct is the latest one-minute ring buffer sample. Performance counters are empty on some editions (e.g. LocalDB).",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var secs = ctx.Get(seconds);
            var n = Math.Max(1, ctx.Get(top));
            await using var s = await ctx.OpenAsync(ct);
            if (s.CommandTimeout != 0) s.CommandTimeout = Math.Max(s.CommandTimeout, secs + 30);
            var sets = await s.QueryAllAsync(Sql, new Dictionary<string, object?> { ["@seconds"] = secs, ["@len"] = Math.Max(50, ctx.Get(textLength)) }, ct);
            var input = Build(sets, secs);
            var findings = SnapshotAnalyzer.Analyze(input);

            var result = new JsonObject
            {
                ["sampleSeconds"] = secs,
                ["summary"] = FindingOutput.Summary(findings),
                ["findings"] = FindingOutput.Array(ctx, findings),
                ["waitCategories"] = SnapshotAnalyzer.CategoriesJson(input),
                ["waits"] = SnapshotAnalyzer.WaitsJson(input, n),
                ["counters"] = SnapshotAnalyzer.CountersJson(input),
                ["server"] = new JsonObject()
                    .Num("sqlCpuPct", input.Server.SqlCpuPct).Num("idlePct", input.Server.IdlePct).Num("avgRunnableTasks", input.Server.AvgRunnableTasks)
                    .Num("schedulers", input.Server.Schedulers).Num("currentWorkers", input.Server.CurrentWorkers).Num("maxWorkers", input.Server.MaxWorkers)
                    .Num("threadpoolWaiters", input.Server.ThreadpoolWaiters).Num("grantsWaiting", input.Server.GrantsWaiting).Num("grantsGranted", input.Server.GrantsGranted),
                ["fileIo"] = Json.Array(input.Files.OrderByDescending(f => f.ReadStallMs + f.WriteStallMs).Take(n).Select(f => (JsonNode?)new JsonObject
                {
                    ["database"] = f.Database,
                    ["file"] = f.File,
                    ["type"] = f.Type,
                }.Num("readMbPerSec", f.ReadBytes / 1048576.0 / secs).Num("writeMbPerSec", f.WriteBytes / 1048576.0 / secs)
                 .Num("avgReadMs", f.Reads > 0 ? f.ReadStallMs / (double)f.Reads : null).Num("avgWriteMs", f.Writes > 0 ? f.WriteStallMs / (double)f.Writes : null)
                 .Num("reads", f.Reads).Num("writes", f.Writes))),
                ["requests"] = Json.Array(input.Requests.OrderByDescending(r => r.BlockingSessionId > 0).ThenByDescending(r => r.CpuMsInSample).ThenByDescending(r => r.ElapsedMs)
                    .Take(n).Select(r => (JsonNode?)new JsonObject
                    {
                        ["sessionId"] = r.SessionId,
                        ["status"] = r.Status,
                        ["command"] = r.Command,
                        ["waitType"] = r.WaitType,
                        ["waitMs"] = r.WaitMs,
                        ["blockingSessionId"] = r.BlockingSessionId,
                        ["elapsedMs"] = r.ElapsedMs,
                        ["cpuMsInSample"] = r.CpuMsInSample,
                        ["readsInSample"] = r.ReadsInSample,
                        ["database"] = r.Database,
                        ["login"] = r.Login,
                        ["program"] = r.Program,
                        ["text"] = ctx.Value(r.Text),
                        ["planHandle"] = r.PlanHandle,
                    })),
            };
            ctx.RowCount = findings.Count;
            FindingOutput.AddRules(ctx, noRules, result, findings);
            return result;
        });
        return cmd;
    }

    internal static SnapshotInput Build(List<ResultSet> sets, int seconds)
    {
        // Result sets: waits, counters, files, requests, server.
        ResultSet Set(int i) => i < sets.Count ? sets[i] : new ResultSet();
        var server = Set(4).Rows.FirstOrDefault();
        return new SnapshotInput
        {
            Seconds = seconds,
            Waits = [.. Set(0).Rows.Select(r => new WaitDelta(r.Str("wait_type")!, r.LongN("tasks") ?? 0, r.LongN("wait_ms") ?? 0, r.LongN("signal_ms") ?? 0))],
            Counters = [.. Set(1).Rows.Select(r => new CounterSample(r.Str("counter_name")!, r.LongN("before_value") ?? 0, r.LongN("after_value") ?? 0, r.LongN("cntr_type") == 272696576))],
            Files = [.. Set(2).Rows.Select(r => new FileIoDelta(r.Str("database_name") ?? "", r.Str("file_name") ?? "", r.Str("type_desc") ?? "",
                r.LongN("reads") ?? 0, r.LongN("read_bytes") ?? 0, r.LongN("read_stall_ms") ?? 0, r.LongN("writes") ?? 0, r.LongN("write_bytes") ?? 0, r.LongN("write_stall_ms") ?? 0))],
            Requests = [.. Set(3).Rows.Select(r => new RequestSample
            {
                SessionId = r.Int("session_id"),
                Status = r.Str("status"),
                Command = r.Str("command"),
                WaitType = r.Str("wait_type"),
                WaitMs = r.LongN("wait_time") ?? 0,
                BlockingSessionId = r.Int("blocking_session_id"),
                ElapsedMs = r.LongN("total_elapsed_time") ?? 0,
                CpuMsInSample = r.LongN("cpu_in_sample") ?? 0,
                ReadsInSample = r.LongN("reads_in_sample") ?? 0,
                Database = r.Str("database_name"),
                Text = r.Str("statement_text"),
                PlanHandle = r.Str("plan_handle"),
                PercentComplete = r.DblN("percent_complete") is > 0 and var pc ? pc : null,
                Login = r.Str("login_name"),
                Program = r.Str("program_name"),
            })],
            Server = server is null ? new ServerSample() : new ServerSample
            {
                SqlCpuPct = server.DblN("sql_cpu_pct"),
                IdlePct = server.DblN("idle_pct"),
                AvgRunnableTasks = server.DblN("avg_runnable"),
                Schedulers = server.Int("schedulers"),
                CurrentWorkers = server.Int("current_workers"),
                MaxWorkers = server.Int("max_workers"),
                ThreadpoolWaiters = server.Int("threadpool_waiters"),
                GrantsWaiting = server.Int("grants_waiting"),
                GrantsGranted = server.Int("grants_granted"),
            },
        };
    }
}
