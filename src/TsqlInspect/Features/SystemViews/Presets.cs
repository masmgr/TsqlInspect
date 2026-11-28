namespace TsqlInspect.Features.SystemViews;

public sealed record PresetParam(string Name, string Type, object? Default, string Description, string[]? Allowed = null, bool Required = false);

public sealed record Preset(string Name, string Category, string Description, string Sql, PresetParam[] Params, string[]? ResultNames = null, string? Notes = null);

/// <summary>Curated DMV / catalog queries. Parameters are bound as @name.</summary>
public static class Presets
{
    private static readonly PresetParam Top = PresetParts.Top;
    private static readonly PresetParam TextLength = PresetParts.TextLength;
    private static readonly PresetParam Table = PresetParts.Table;

    /// <summary>Wait types that are idle/background noise (based on the widely used community list).</summary>
    public const string BenignWaits = """
        N'BROKER_EVENTHANDLER', N'BROKER_RECEIVE_WAITFOR', N'BROKER_TASK_STOP', N'BROKER_TO_FLUSH', N'BROKER_TRANSMITTER',
        N'CHECKPOINT_QUEUE', N'CHKPT', N'CLR_AUTO_EVENT', N'CLR_MANUAL_EVENT', N'CLR_SEMAPHORE', N'CXCONSUMER',
        N'DBMIRROR_DBM_EVENT', N'DBMIRROR_EVENTS_QUEUE', N'DBMIRROR_WORKER_QUEUE', N'DBMIRRORING_CMD', N'DIRTY_PAGE_POLL',
        N'DISPATCHER_QUEUE_SEMAPHORE', N'EXECSYNC', N'FSAGENT', N'FT_IFTS_SCHEDULER_IDLE_WAIT', N'FT_IFTSHC_MUTEX',
        N'HADR_CLUSAPI_CALL', N'HADR_FILESTREAM_IOMGR_IOCOMPLETION', N'HADR_LOGCAPTURE_WAIT', N'HADR_NOTIFICATION_DEQUEUE',
        N'HADR_TIMER_TASK', N'HADR_WORK_QUEUE', N'KSOURCE_WAKEUP', N'LAZYWRITER_SLEEP', N'LOGMGR_QUEUE', N'MEMORY_ALLOCATION_EXT',
        N'ONDEMAND_TASK_QUEUE', N'PARALLEL_REDO_DRAIN_WORKER', N'PARALLEL_REDO_LOG_CACHE', N'PARALLEL_REDO_TRAN_LIST',
        N'PARALLEL_REDO_WORKER_SYNC', N'PARALLEL_REDO_WORKER_WAIT_WORK', N'PREEMPTIVE_OS_FLUSHFILEBUFFERS',
        N'PREEMPTIVE_XE_GETTARGETSTATE', N'PVS_PREALLOCATE', N'PWAIT_ALL_COMPONENTS_INITIALIZED', N'PWAIT_DIRECTLOGCONSUMER_GETNEXT',
        N'PWAIT_EXTENSIBILITY_CLEANUP_TASK', N'QDS_PERSIST_TASK_MAIN_LOOP_SLEEP', N'QDS_ASYNC_QUEUE',
        N'QDS_CLEANUP_STALE_QUERIES_TASK_MAIN_LOOP_SLEEP', N'QDS_SHUTDOWN_QUEUE', N'REDO_THREAD_PENDING_WORK', N'REQUEST_FOR_DEADLOCK_SEARCH',
        N'RESOURCE_QUEUE', N'SERVER_IDLE_CHECK', N'SLEEP_BPOOL_FLUSH', N'SLEEP_DBSTARTUP', N'SLEEP_DCOMSTARTUP',
        N'SLEEP_MASTERDBREADY', N'SLEEP_MASTERMDREADY', N'SLEEP_MASTERUPGRADED', N'SLEEP_MSDBSTARTUP', N'SLEEP_SYSTEMTASK',
        N'SLEEP_TASK', N'SLEEP_TEMPDBSTARTUP', N'SNI_HTTP_ACCEPT', N'SOS_WORK_DISPATCHER', N'SP_SERVER_DIAGNOSTICS_SLEEP',
        N'SQLTRACE_BUFFER_FLUSH', N'SQLTRACE_INCREMENTAL_FLUSH_SLEEP', N'SQLTRACE_WAIT_ENTRIES', N'UCS_SESSION_REGISTRATION',
        N'VDI_CLIENT_OTHER', N'WAIT_FOR_RESULTS', N'WAITFOR', N'WAITFOR_TASKSHUTDOWN', N'WAIT_XTP_RECOVERY',
        N'WAIT_XTP_HOST_WAIT', N'WAIT_XTP_OFFLINE_CKPT_NEW_LOG', N'WAIT_XTP_CKPT_CLOSE', N'XE_DISPATCHER_JOIN',
        N'XE_DISPATCHER_WAIT', N'XE_TIMER_EVENT', N'XE_LIVE_TARGET_TVF'
        """;

    internal static readonly string StatementText = Data.SqlText.StatementTextSql("t", "r", "@text_length");

    private static readonly Preset[] Core =
    [
        new("server-info", "server", "Version, edition, CPU/memory, start time and uptime.", """
            SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS server_name,
                   CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS product_version,
                   CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(128)) AS product_level,
                   CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(128)) AS product_update_level,
                   CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition,
                   CAST(SERVERPROPERTY('EngineEdition') AS int) AS engine_edition,
                   CAST(SERVERPROPERTY('Collation') AS nvarchar(128)) AS server_collation,
                   CAST(SERVERPROPERTY('IsHadrEnabled') AS int) AS is_hadr_enabled,
                   CAST(SERVERPROPERTY('IsClustered') AS int) AS is_clustered,
                   i.cpu_count, i.hyperthread_ratio,
                   i.physical_memory_kb / 1024 AS physical_memory_mb,
                   i.committed_kb / 1024 AS committed_mb, i.committed_target_kb / 1024 AS committed_target_mb,
                   i.sqlserver_start_time, DATEDIFF(minute, i.sqlserver_start_time, SYSDATETIME()) AS uptime_minutes,
                   i.virtual_machine_type_desc
            FROM sys.dm_os_sys_info i;
            """, []),

        new("databases", "server", "All databases with state, recovery model, compatibility level, log reuse wait, Query Store flag and size.", """
            SELECT d.database_id, d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level, d.collation_name,
                   d.user_access_desc, d.is_read_only, d.snapshot_isolation_state_desc, d.is_read_committed_snapshot_on,
                   d.log_reuse_wait_desc, d.is_query_store_on, d.page_verify_option_desc, d.create_date,
                   f.data_size_mb, f.log_size_mb
            FROM sys.databases d
            OUTER APPLY (SELECT CAST(SUM(CASE WHEN mf.type = 0 THEN CAST(mf.size AS bigint) END) * 8 / 1024.0 AS decimal(18,2)) AS data_size_mb,
                                CAST(SUM(CASE WHEN mf.type = 1 THEN CAST(mf.size AS bigint) END) * 8 / 1024.0 AS decimal(18,2)) AS log_size_mb
                         FROM sys.master_files mf WHERE mf.database_id = d.database_id) f
            ORDER BY d.name;
            """, []),

        new("config", "server", "sp_configure settings (sys.configurations).", """
            SELECT name, value, value_in_use, minimum, maximum, is_dynamic, is_advanced, description
            FROM sys.configurations
            WHERE (@name_like IS NULL OR name LIKE @name_like)
            ORDER BY name;
            """, [new("name_like", "string", null, "LIKE filter on the setting name, e.g. %parallel%.")]),

        new("sessions", "activity", "User sessions with login, host, program, database, resource usage and open transactions.", """
            SELECT s.session_id, s.login_name, s.host_name, s.program_name, s.status, DB_NAME(s.database_id) AS database_name,
                   s.cpu_time AS cpu_ms, s.reads, s.writes, s.logical_reads, s.memory_usage * 8 AS memory_kb,
                   s.open_transaction_count, s.transaction_isolation_level, s.login_time,
                   s.last_request_start_time, s.last_request_end_time, c.client_net_address
            FROM sys.dm_exec_sessions s
            OUTER APPLY (SELECT TOP (1) client_net_address FROM sys.dm_exec_connections WHERE session_id = s.session_id) c
            WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
              AND (@login IS NULL OR s.login_name = @login)
              AND (@database IS NULL OR DB_NAME(s.database_id) = @database)
            ORDER BY s.cpu_time DESC;
            """, [new("login", "string", null, "Only this login."), new("database", "string", null, "Only sessions in this database.")]),

        new("requests", "activity", "Currently executing requests: statement text, waits, blocking, CPU/elapsed/reads, plan_handle (pass to `plan get <plan-handle>`).", $"""
            SELECT r.session_id, r.status, r.command, DB_NAME(r.database_id) AS database_name, r.blocking_session_id,
                   r.wait_type, r.wait_time AS wait_time_ms, r.last_wait_type, r.wait_resource,
                   r.cpu_time AS cpu_ms, r.total_elapsed_time AS elapsed_ms, r.reads, r.writes, r.logical_reads,
                   r.granted_query_memory * 8 AS granted_memory_kb, r.percent_complete, r.open_transaction_count,
                   s.login_name, s.host_name, s.program_name,
                   OBJECT_SCHEMA_NAME(t.objectid, t.dbid) + '.' + OBJECT_NAME(t.objectid, t.dbid) AS object_name,
                   {StatementText} AS statement_text,
                   CONVERT(varchar(130), r.plan_handle, 1) AS plan_handle,
                   CONVERT(varchar(20), r.query_hash, 1) AS query_hash
            FROM sys.dm_exec_requests r
            JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE s.is_user_process = 1 AND r.session_id <> @@SPID
            ORDER BY r.total_elapsed_time DESC;
            """, [TextLength], Notes: "Works on all SQL Server versions. On SQL Server 2016+, prefer `sys run active` (includes sleeping sessions holding open transactions, input buffer, tempdb and memory grants)."),

        new("locks", "activity", "Locks held/requested, aggregated by session, resource type, mode and object.", """
            SELECT session_id, database_name, resource_type, request_mode, request_status, object_name, COUNT(*) AS lock_count
            FROM (
                SELECT l.request_session_id AS session_id, DB_NAME(l.resource_database_id) AS database_name,
                       l.resource_type, l.request_mode, l.request_status,
                       CASE WHEN l.resource_type = 'OBJECT'
                                THEN OBJECT_SCHEMA_NAME(l.resource_associated_entity_id, l.resource_database_id) + '.' + OBJECT_NAME(l.resource_associated_entity_id, l.resource_database_id)
                            WHEN p.object_id IS NOT NULL THEN OBJECT_SCHEMA_NAME(p.object_id) + '.' + OBJECT_NAME(p.object_id)
                       END AS object_name
                FROM sys.dm_tran_locks l
                LEFT JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
                     AND l.resource_type IN ('KEY', 'PAGE', 'RID', 'HOBT') AND l.resource_database_id = DB_ID()
                WHERE l.request_session_id <> @@SPID AND l.resource_type <> 'DATABASE'
                  AND (@session_id IS NULL OR l.request_session_id = @session_id)
            ) x
            GROUP BY session_id, database_name, resource_type, request_mode, request_status, object_name
            ORDER BY lock_count DESC;
            """, [new("session_id", "int", null, "Only this session.")], Notes: "Object names for KEY/PAGE/RID locks are resolved only for the current database."),

        new("transactions", "activity", "Open transactions with age, state, session and log usage.", """
            SELECT st.session_id, at.transaction_id, at.name, at.transaction_begin_time,
                   DATEDIFF(second, at.transaction_begin_time, SYSDATETIME()) AS duration_sec,
                   CASE at.transaction_type WHEN 1 THEN 'read/write' WHEN 2 THEN 'read-only' WHEN 3 THEN 'system' WHEN 4 THEN 'distributed' END AS transaction_type,
                   CASE at.transaction_state WHEN 0 THEN 'initializing' WHEN 1 THEN 'initialized' WHEN 2 THEN 'active' WHEN 3 THEN 'ended'
                        WHEN 4 THEN 'commit started' WHEN 5 THEN 'prepared' WHEN 6 THEN 'committed' WHEN 7 THEN 'rolling back' WHEN 8 THEN 'rolled back' END AS transaction_state,
                   s.login_name, s.host_name, s.program_name, s.status AS session_status,
                   dt.log_bytes_used, dt.log_record_count
            FROM sys.dm_tran_active_transactions at
            JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id
            JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
            OUTER APPLY (SELECT SUM(database_transaction_log_bytes_used) AS log_bytes_used, SUM(database_transaction_log_record_count) AS log_record_count
                         FROM sys.dm_tran_database_transactions WHERE transaction_id = at.transaction_id) dt
            WHERE st.session_id <> @@SPID
            ORDER BY at.transaction_begin_time;
            """, []),

        new("waits", "performance", "Cumulative wait statistics since startup (benign waits excluded) with percentage and average wait.", $"""
            WITH w AS (
                SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms, max_wait_time_ms
                FROM sys.dm_os_wait_stats
                WHERE wait_time_ms > 0 AND wait_type NOT IN ({BenignWaits})
                  AND wait_type NOT LIKE N'SLEEP%' AND wait_type NOT LIKE N'PREEMPTIVE_XE%'
            )
            SELECT TOP (@top) wait_type, wait_time_ms,
                   CAST(100.0 * wait_time_ms / SUM(wait_time_ms) OVER () AS decimal(5,2)) AS pct,
                   waiting_tasks_count, signal_wait_time_ms, wait_time_ms - signal_wait_time_ms AS resource_wait_ms,
                   CAST(wait_time_ms * 1.0 / NULLIF(waiting_tasks_count, 0) AS decimal(18,2)) AS avg_wait_ms, max_wait_time_ms
            FROM w ORDER BY wait_time_ms DESC;
            """, [Top]),

        new("wait-stats-delta", "performance", "Waits that happened during a short sampling window (what the server is waiting on right now).", $"""
            SET NOCOUNT ON;
            SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms INTO #w1 FROM sys.dm_os_wait_stats;
            DECLARE @delay varchar(8) = CONVERT(varchar(8), DATEADD(second, @seconds, 0), 108);
            WAITFOR DELAY @delay;
            SELECT TOP (@top) w2.wait_type,
                   w2.wait_time_ms - w1.wait_time_ms AS wait_time_ms,
                   w2.waiting_tasks_count - w1.waiting_tasks_count AS waiting_tasks_count,
                   w2.signal_wait_time_ms - w1.signal_wait_time_ms AS signal_wait_time_ms,
                   @seconds AS sample_seconds
            FROM sys.dm_os_wait_stats w2 JOIN #w1 w1 ON w1.wait_type = w2.wait_type
            WHERE w2.wait_time_ms - w1.wait_time_ms > 0 AND w2.wait_type NOT IN ({BenignWaits})
              AND w2.wait_type NOT LIKE N'SLEEP%' AND w2.wait_type NOT LIKE N'PREEMPTIVE_XE%'
            ORDER BY w2.wait_time_ms - w1.wait_time_ms DESC;
            DROP TABLE #w1;
            """, [new("seconds", "int", 5, "Sampling window in seconds (1-60)."), Top]),

        new("index-usage", "indexes", "Index usage (seeks/scans/lookups/updates since startup) with size, for the current database.", """
            SELECT OBJECT_SCHEMA_NAME(i.object_id) + '.' + OBJECT_NAME(i.object_id) AS table_name, i.name AS index_name, i.index_id, i.type_desc,
                   i.is_unique, i.is_primary_key, i.is_disabled,
                   ISNULL(us.user_seeks, 0) AS user_seeks, ISNULL(us.user_scans, 0) AS user_scans,
                   ISNULL(us.user_lookups, 0) AS user_lookups, ISNULL(us.user_updates, 0) AS user_updates,
                   us.last_user_seek, us.last_user_scan, us.last_user_lookup, us.last_user_update,
                   ps.row_count, CAST(ps.reserved_kb / 1024.0 AS decimal(18,2)) AS size_mb
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id AND o.is_ms_shipped = 0 AND o.type = 'U'
            LEFT JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
            OUTER APPLY (SELECT SUM(row_count) AS row_count, SUM(reserved_page_count) * 8 AS reserved_kb
                         FROM sys.dm_db_partition_stats WHERE object_id = i.object_id AND index_id = i.index_id) ps
            WHERE (@table IS NULL OR i.object_id = OBJECT_ID(@table))
              AND (@unused_only = 0 OR (i.index_id > 1 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0
                   AND ISNULL(us.user_seeks, 0) + ISNULL(us.user_scans, 0) + ISNULL(us.user_lookups, 0) = 0))
            ORDER BY table_name, i.index_id;
            """, [Table, new("unused_only", "bool", false, "Only nonclustered, non-constraint indexes with no reads since startup.")],
            Notes: "Usage counters reset at instance restart (see `sys run server-info` uptime_minutes)."),

        new("missing-indexes", "indexes", "Missing index suggestions with an improvement measure and a CREATE INDEX statement.", """
            SELECT TOP (@top)
                   CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,2)) AS improvement_measure,
                   DB_NAME(mid.database_id) AS database_name, mid.statement AS table_name,
                   mid.equality_columns, mid.inequality_columns, mid.included_columns,
                   migs.user_seeks, migs.user_scans, migs.avg_total_user_cost, migs.avg_user_impact, migs.last_user_seek,
                   'CREATE NONCLUSTERED INDEX [IX_' + OBJECT_NAME(mid.object_id, mid.database_id) + '_missing_' + CAST(mid.index_handle AS varchar(10)) + '] ON '
                       + mid.statement + ' (' + ISNULL(mid.equality_columns, '')
                       + CASE WHEN mid.equality_columns IS NOT NULL AND mid.inequality_columns IS NOT NULL THEN ', ' ELSE '' END
                       + ISNULL(mid.inequality_columns, '') + ')' + ISNULL(' INCLUDE (' + mid.included_columns + ')', '') + ';' AS create_statement
            FROM sys.dm_db_missing_index_groups mig
            JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
            JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
            WHERE (@all_databases = 1 OR mid.database_id = DB_ID())
            ORDER BY improvement_measure DESC;
            """, [Top, new("all_databases", "bool", false, "Include all databases, not just the current one.")],
            Notes: "Suggestions are per-query and overlap; consolidate them before creating indexes."),

        new("index-fragmentation", "indexes", "Index fragmentation and page counts (sys.dm_db_index_physical_stats).", """
            SELECT OBJECT_SCHEMA_NAME(ips.object_id) + '.' + OBJECT_NAME(ips.object_id) AS table_name, i.name AS index_name,
                   ips.index_type_desc, ips.partition_number, ips.alloc_unit_type_desc,
                   CAST(ips.avg_fragmentation_in_percent AS decimal(5,2)) AS avg_fragmentation_pct,
                   ips.page_count, ips.fragment_count, ips.avg_page_space_used_in_percent
            FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@table), NULL, NULL, @mode) ips
            JOIN sys.indexes i ON i.object_id = ips.object_id AND i.index_id = ips.index_id
            WHERE ips.page_count >= @min_pages AND ips.index_id > 0
            ORDER BY ips.avg_fragmentation_in_percent DESC;
            """, [Table, new("min_pages", "int", 1000, "Ignore indexes smaller than this many pages."),
                  new("mode", "string", "LIMITED", "Scan mode. SAMPLED/DETAILED also return page density but read much more.", ["LIMITED", "SAMPLED", "DETAILED"])],
            Notes: "Can be slow and I/O heavy on large databases; pass table=schema.name to limit it."),

        new("stats", "indexes", "Statistics with last update, rows sampled and modifications since the last update.", """
            SELECT OBJECT_SCHEMA_NAME(s.object_id) + '.' + OBJECT_NAME(s.object_id) AS table_name, s.name AS stats_name,
                   s.auto_created, s.user_created, s.no_recompute, s.has_filter, s.filter_definition,
                   sp.last_updated, sp.rows, sp.rows_sampled,
                   CAST(100.0 * sp.rows_sampled / NULLIF(sp.rows, 0) AS decimal(5,2)) AS sample_pct,
                   sp.modification_counter, sp.steps,
                   CAST(100.0 * sp.modification_counter / NULLIF(sp.rows, 0) AS decimal(18,2)) AS modified_pct,
                   DATEDIFF(day, sp.last_updated, SYSDATETIME()) AS days_since_update,
                   STUFF((SELECT ', ' + c.name FROM sys.stats_columns sc
                          JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
                          WHERE sc.object_id = s.object_id AND sc.stats_id = s.stats_id
                          ORDER BY sc.stats_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS columns
            FROM sys.stats s
            JOIN sys.objects o ON o.object_id = s.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U', 'V')
            OUTER APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
            WHERE (@table IS NULL OR s.object_id = OBJECT_ID(@table))
              AND (@min_modified_pct IS NULL OR 100.0 * sp.modification_counter / NULLIF(sp.rows, 0) >= @min_modified_pct)
            ORDER BY sp.modification_counter DESC;
            """, [Table, new("min_modified_pct", "int", null, "Only statistics whose modifications since the last update are at least this % of rows.")]),

        new("table-sizes", "storage", "Largest tables by reserved space with row count, data and index size.", """
            SELECT TOP (@top) OBJECT_SCHEMA_NAME(ps.object_id) + '.' + OBJECT_NAME(ps.object_id) AS table_name,
                   SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS row_count,
                   CAST(SUM(ps.reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) AS reserved_mb,
                   CAST(SUM(ps.used_page_count) * 8 / 1024.0 AS decimal(18,2)) AS used_mb,
                   CAST(SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.used_page_count ELSE 0 END) * 8 / 1024.0 AS decimal(18,2)) AS data_mb,
                   CAST(SUM(CASE WHEN ps.index_id > 1 THEN ps.used_page_count ELSE 0 END) * 8 / 1024.0 AS decimal(18,2)) AS index_mb
            FROM sys.dm_db_partition_stats ps
            JOIN sys.objects o ON o.object_id = ps.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            GROUP BY ps.object_id
            ORDER BY SUM(ps.reserved_page_count) DESC;
            """, [Top]),

        new("db-files", "storage", "Files of the current database with size, used space, max size and growth.", """
            SELECT f.file_id, f.name, f.type_desc, f.physical_name, fg.name AS filegroup,
                   CAST(CAST(f.size AS bigint) * 8 / 1024.0 AS decimal(18,2)) AS size_mb,
                   CAST(CAST(FILEPROPERTY(f.name, 'SpaceUsed') AS bigint) * 8 / 1024.0 AS decimal(18,2)) AS used_mb,
                   CASE WHEN f.max_size = -1 THEN NULL ELSE CAST(CAST(f.max_size AS bigint) * 8 / 1024.0 AS decimal(18,2)) END AS max_size_mb,
                   CASE WHEN f.is_percent_growth = 1 THEN CAST(f.growth AS varchar(10)) + '%'
                        ELSE CAST(CAST(CAST(f.growth AS bigint) * 8 / 1024.0 AS decimal(18,2)) AS varchar(20)) + ' MB' END AS growth,
                   f.state_desc
            FROM sys.database_files f LEFT JOIN sys.filegroups fg ON fg.data_space_id = f.data_space_id
            ORDER BY f.file_id;
            """, []),

        new("file-io", "storage", "I/O statistics and average latency per database file since startup.", """
            SELECT DB_NAME(vfs.database_id) AS database_name, mf.name AS logical_name, mf.type_desc, mf.physical_name,
                   vfs.num_of_reads, vfs.num_of_writes,
                   CAST(vfs.num_of_bytes_read / 1048576.0 AS decimal(18,2)) AS mb_read,
                   CAST(vfs.num_of_bytes_written / 1048576.0 AS decimal(18,2)) AS mb_written,
                   CAST(vfs.io_stall_read_ms * 1.0 / NULLIF(vfs.num_of_reads, 0) AS decimal(18,2)) AS avg_read_latency_ms,
                   CAST(vfs.io_stall_write_ms * 1.0 / NULLIF(vfs.num_of_writes, 0) AS decimal(18,2)) AS avg_write_latency_ms,
                   vfs.io_stall AS io_stall_ms
            FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs
            JOIN sys.master_files mf ON mf.database_id = vfs.database_id AND mf.file_id = vfs.file_id
            WHERE (@database IS NULL OR DB_NAME(vfs.database_id) = @database)
            ORDER BY vfs.io_stall DESC;
            """, [new("database", "string", null, "Only this database.")]),

        new("tempdb", "storage", "tempdb space usage overall and the top consuming sessions.", """
            SELECT CAST(SUM(unallocated_extent_page_count) * 8 / 1024.0 AS decimal(18,2)) AS free_mb,
                   CAST(SUM(user_object_reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) AS user_objects_mb,
                   CAST(SUM(internal_object_reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) AS internal_objects_mb,
                   CAST(SUM(version_store_reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) AS version_store_mb
            FROM tempdb.sys.dm_db_file_space_usage;
            SELECT TOP (@top) su.session_id, s.login_name, s.program_name,
                   CAST((su.user_objects_alloc_page_count - su.user_objects_dealloc_page_count) * 8 / 1024.0 AS decimal(18,2)) AS user_objects_mb,
                   CAST((su.internal_objects_alloc_page_count - su.internal_objects_dealloc_page_count) * 8 / 1024.0 AS decimal(18,2)) AS internal_objects_mb
            FROM sys.dm_db_session_space_usage su JOIN sys.dm_exec_sessions s ON s.session_id = su.session_id
            WHERE s.is_user_process = 1
            ORDER BY (su.user_objects_alloc_page_count - su.user_objects_dealloc_page_count)
                   + (su.internal_objects_alloc_page_count - su.internal_objects_dealloc_page_count) DESC;
            """, [Top], ResultNames: ["summary", "sessions"]),

        new("memory", "performance", "SQL Server process memory, OS memory state, max server memory and page life expectancy.", """
            SELECT pm.physical_memory_in_use_kb / 1024 AS sql_physical_memory_in_use_mb,
                   pm.locked_page_allocations_kb / 1024 AS locked_pages_mb, pm.memory_utilization_percentage,
                   pm.process_physical_memory_low, pm.process_virtual_memory_low,
                   sm.total_physical_memory_kb / 1024 AS total_physical_memory_mb,
                   sm.available_physical_memory_kb / 1024 AS available_physical_memory_mb, sm.system_memory_state_desc,
                   (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = 'max server memory (MB)') AS max_server_memory_mb,
                   (SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters
                    WHERE counter_name = 'Page life expectancy' AND object_name LIKE '%Buffer Manager%') AS page_life_expectancy_sec
            FROM sys.dm_os_process_memory pm CROSS JOIN sys.dm_os_sys_memory sm;
            """, []),

        new("memory-clerks", "performance", "Memory usage by memory clerk type.", """
            SELECT TOP (@top) type, CAST(SUM(pages_kb) / 1024.0 AS decimal(18,2)) AS memory_mb
            FROM sys.dm_os_memory_clerks GROUP BY type ORDER BY SUM(pages_kb) DESC;
            """, [Top]),

        new("agent-jobs", "server", "SQL Agent jobs with last run outcome and duration.", """
            SELECT j.name, j.enabled, c.name AS category, SUSER_SNAME(j.owner_sid) AS owner, j.date_created, j.date_modified,
                   h.run_status, h.last_run, h.duration_sec, h.message
            FROM msdb.dbo.sysjobs j
            LEFT JOIN msdb.dbo.syscategories c ON c.category_id = j.category_id
            OUTER APPLY (SELECT TOP (1)
                                CASE jh.run_status WHEN 0 THEN 'failed' WHEN 1 THEN 'succeeded' WHEN 2 THEN 'retry' WHEN 3 THEN 'canceled' WHEN 4 THEN 'in progress' END AS run_status,
                                msdb.dbo.agent_datetime(jh.run_date, jh.run_time) AS last_run,
                                (jh.run_duration / 10000) * 3600 + (jh.run_duration / 100 % 100) * 60 + jh.run_duration % 100 AS duration_sec,
                                LEFT(jh.message, 500) AS message
                         FROM msdb.dbo.sysjobhistory jh WHERE jh.job_id = j.job_id AND jh.step_id = 0
                         ORDER BY jh.instance_id DESC) h
            ORDER BY j.name;
            """, []),
    ];

    /// <summary>Every preset: the core set followed by the diagnostic presets (indexes, storage, activity, performance).</summary>
    public static readonly Preset[] All = [.. Core, .. DiagnosticPresets.All];

    public static Preset? Find(string name) => All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
