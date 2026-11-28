namespace TsqlInspect.Features.SystemViews;

/// <summary>Parameter definitions shared by <see cref="Presets"/> and <see cref="DiagnosticPresets"/>.</summary>
internal static class PresetParts
{
    public static readonly PresetParam Top = new("top", "int", 20, "Maximum rows.");
    public static readonly PresetParam TextLength = new("text_length", "int", 1000, "Characters of SQL text to return.");
    public static readonly PresetParam Table = new("table", "string", null, "Limit to one table (schema.name). Default: all tables in the current database.");
    public static readonly PresetParam Database = new("database", "string", null, "Only this database.");
}

/// <summary>
/// Deeper diagnostic presets: index internals, storage/log/backup state, blocking trees and lock waits,
/// memory grants, a WhoIsActive-style activity view, and CPU/memory history from the ring buffers.
/// </summary>
public static class DiagnosticPresets
{
    private static readonly PresetParam Top = PresetParts.Top;
    private static readonly PresetParam TextLength = PresetParts.TextLength;
    private static readonly PresetParam Table = PresetParts.Table;
    private static readonly PresetParam Database = PresetParts.Database;

    /// <summary>
    /// CTEs <c>ix</c> (clustered/nonclustered rowstore indexes of the current database with key/included column lists,
    /// size and usage) and <c>pairs</c> (index pairs whose keys are identical or where one key list is a left prefix of the other).
    /// Shared with the <c>health</c> index checks. Append a SELECT ... FROM pairs.
    /// </summary>
    public const string DuplicateIndexPairsCte = """
        WITH ix AS (
            SELECT i.object_id, i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
                   ISNULL(i.filter_definition, N'') AS filter_definition,
                   k.key_cols, ISNULL(inc.included_cols, N'') AS included_cols,
                   CAST(ISNULL(ps.reserved_kb, 0) / 1024.0 AS decimal(18,2)) AS size_mb,
                   ISNULL(us.user_seeks, 0) + ISNULL(us.user_scans, 0) + ISNULL(us.user_lookups, 0) AS user_reads,
                   ISNULL(us.user_updates, 0) AS user_updates
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            CROSS APPLY (SELECT STUFF((SELECT N', ' + QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END
                                       FROM sys.index_columns ic
                                       JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                                       WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                                       ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS key_cols) k
            CROSS APPLY (SELECT STUFF((SELECT N', ' + QUOTENAME(c.name)
                                       FROM sys.index_columns ic
                                       JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                                       WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                                       ORDER BY c.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS included_cols) inc
            OUTER APPLY (SELECT SUM(reserved_page_count) * 8 AS reserved_kb FROM sys.dm_db_partition_stats
                         WHERE object_id = i.object_id AND index_id = i.index_id) ps
            LEFT JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
            WHERE i.type IN (1, 2) AND i.is_hypothetical = 0 AND i.is_disabled = 0 AND k.key_cols IS NOT NULL
        ),
        pairs AS (
            SELECT a.object_id,
                   OBJECT_SCHEMA_NAME(a.object_id) + '.' + OBJECT_NAME(a.object_id) AS table_name,
                   CASE WHEN a.key_cols = b.key_cols AND a.included_cols = b.included_cols THEN 'exact'
                        WHEN a.key_cols = b.key_cols THEN 'same-keys'
                        ELSE 'prefix' END AS overlap_type,
                   a.name AS index_name, a.type_desc, a.key_cols, a.included_cols, a.is_unique, a.is_primary_key,
                   a.size_mb, a.user_reads, a.user_updates,
                   b.name AS overlapping_index_name, b.key_cols AS overlapping_key_cols, b.included_cols AS overlapping_included_cols,
                   b.is_unique AS overlapping_is_unique, b.size_mb AS overlapping_size_mb, b.user_reads AS overlapping_user_reads,
                   NULLIF(a.filter_definition, N'') AS filter_definition
            FROM ix a
            JOIN ix b ON b.object_id = a.object_id AND b.index_id <> a.index_id AND b.filter_definition = a.filter_definition
            WHERE (a.key_cols = b.key_cols AND a.index_id < b.index_id)
               OR (a.key_cols <> b.key_cols AND LEFT(b.key_cols, LEN(a.key_cols) + 1) = a.key_cols + N',')
        )
        """;

    /// <summary>Converts ring buffer timestamps (ms ticks) to server local time; declares @ms_ticks.</summary>
    private const string MsTicks = "DECLARE @ms_ticks bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);";

    private const string RingBufferTime = "DATEADD(second, -CAST((@ms_ticks - rb.[timestamp]) / 1000 AS int), SYSDATETIME())";

    private static readonly Preset[] Indexes =
    [
        new("index-operational", "indexes", "Index internals since the metadata was cached: lock and latch waits, page splits (leaf allocations), range scans/lookups, forwarded fetches, lock escalations.", """
            SELECT TOP (@top) OBJECT_SCHEMA_NAME(os.object_id) + '.' + OBJECT_NAME(os.object_id) AS table_name, i.name AS index_name,
                   os.index_id, i.type_desc, os.partition_number,
                   os.leaf_insert_count, os.leaf_update_count, os.leaf_delete_count,
                   os.leaf_allocation_count AS leaf_page_splits, os.nonleaf_allocation_count AS nonleaf_page_splits,
                   os.range_scan_count, os.singleton_lookup_count, os.forwarded_fetch_count,
                   os.row_lock_count, os.row_lock_wait_count, os.row_lock_wait_in_ms,
                   os.page_lock_count, os.page_lock_wait_count, os.page_lock_wait_in_ms,
                   os.index_lock_promotion_attempt_count, os.index_lock_promotion_count AS lock_escalation_count,
                   os.page_latch_wait_count, os.page_latch_wait_in_ms, os.page_io_latch_wait_count, os.page_io_latch_wait_in_ms
            FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) os
            JOIN sys.objects o ON o.object_id = os.object_id AND o.is_ms_shipped = 0 AND o.type IN ('U', 'V')
            LEFT JOIN sys.indexes i ON i.object_id = os.object_id AND i.index_id = os.index_id
            WHERE (@table IS NULL OR os.object_id = OBJECT_ID(@table))
            ORDER BY CASE @order
                         WHEN 'lock-waits' THEN os.row_lock_wait_in_ms + os.page_lock_wait_in_ms
                         WHEN 'latch-waits' THEN os.page_latch_wait_in_ms + os.page_io_latch_wait_in_ms
                         WHEN 'page-splits' THEN os.leaf_allocation_count
                         WHEN 'forwarded' THEN os.forwarded_fetch_count
                         WHEN 'writes' THEN os.leaf_insert_count + os.leaf_update_count + os.leaf_delete_count
                         WHEN 'scans' THEN os.range_scan_count
                         WHEN 'escalations' THEN os.index_lock_promotion_count
                     END DESC;
            """, [Table, Top, new("order", "string", "lock-waits", "Sort order.", ["lock-waits", "latch-waits", "page-splits", "forwarded", "writes", "scans", "escalations"])],
            Notes: "Counters live while the index metadata is cached (tables not touched since startup are absent) and reset at restart; leaf_page_splits also counts normal end-of-index allocations."),

        new("duplicate-indexes", "indexes", "Duplicate (same keys) and overlapping (one key list is a left prefix of another) indexes in the current database, with size and usage of both.",
            DuplicateIndexPairsCte + """
            SELECT table_name, overlap_type, index_name, type_desc, key_cols, included_cols, is_unique, is_primary_key, size_mb, user_reads, user_updates,
                   overlapping_index_name, overlapping_key_cols, overlapping_included_cols, overlapping_is_unique, overlapping_size_mb, overlapping_user_reads,
                   filter_definition
            FROM pairs
            WHERE (@table IS NULL OR object_id = OBJECT_ID(@table))
              AND (@exact_only = 0 OR overlap_type <> 'prefix')
            ORDER BY table_name, overlap_type, index_name;
            """, [Table, new("exact_only", "bool", false, "Only indexes with identical key columns (skip prefix overlaps).")],
            Notes: "overlap_type: exact = same keys and includes; same-keys = same keys, different includes; prefix = index_name's keys are a left prefix of overlapping_index_name's keys (index_name is usually redundant unless it is unique, a PK, or much narrower). Check usage before dropping."),

        new("heaps", "indexes", "Heaps (tables without a clustered index) with size, forwarded fetches, nonclustered index count and usage.", """
            SELECT TOP (@top) OBJECT_SCHEMA_NAME(t.object_id) + '.' + t.name AS table_name,
                   ps.row_count, CAST(ISNULL(ps.reserved_kb, 0) / 1024.0 AS decimal(18,2)) AS size_mb,
                   (SELECT COUNT(*) FROM sys.indexes x WHERE x.object_id = t.object_id AND x.index_id > 1) AS nonclustered_index_count,
                   ISNULL(os.forwarded_fetch_count, 0) AS forwarded_fetch_count,
                   ISNULL(us.user_scans, 0) AS user_scans, ISNULL(us.user_lookups, 0) AS rid_lookups, ISNULL(us.user_updates, 0) AS user_updates,
                   us.last_user_scan, us.last_user_update
            FROM sys.tables t
            JOIN sys.indexes h ON h.object_id = t.object_id AND h.index_id = 0
            OUTER APPLY (SELECT SUM(row_count) AS row_count, SUM(reserved_page_count) * 8 AS reserved_kb
                         FROM sys.dm_db_partition_stats WHERE object_id = t.object_id AND index_id = 0) ps
            OUTER APPLY (SELECT SUM(forwarded_fetch_count) AS forwarded_fetch_count
                         FROM sys.dm_db_index_operational_stats(DB_ID(), t.object_id, 0, NULL)) os
            LEFT JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = t.object_id AND us.index_id = 0
            WHERE t.is_ms_shipped = 0
            ORDER BY ISNULL(os.forwarded_fetch_count, 0) DESC, ps.reserved_kb DESC;
            """, [Top], Notes: "Forwarded fetches mean updated rows moved off their page; a clustered index (or ALTER TABLE ... REBUILD) removes them."),

        new("stats-histogram", "indexes", "Statistics histogram steps (sys.dm_db_stats_histogram) and header for one table, optionally one statistic.", """
            DECLARE @oid int = OBJECT_ID(@table);
            IF @oid IS NULL
            BEGIN
                DECLARE @msg nvarchar(600) = N'Table or view not found in the current database: ' + @table;
                THROW 50000, @msg, 1;
            END;
            SELECT s.name AS stats_name, sp.last_updated, sp.rows, sp.rows_sampled, sp.modification_counter,
                   COL_NAME(s.object_id, (SELECT TOP (1) column_id FROM sys.stats_columns sc
                                          WHERE sc.object_id = s.object_id AND sc.stats_id = s.stats_id ORDER BY sc.stats_column_id)) AS leading_column,
                   h.step_number, h.range_high_key, h.range_rows, h.equal_rows, h.distinct_range_rows, h.average_range_rows
            FROM sys.stats s
            OUTER APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
            CROSS APPLY sys.dm_db_stats_histogram(s.object_id, s.stats_id) h
            WHERE s.object_id = @oid AND (@stats IS NULL OR s.name = @stats)
            ORDER BY s.stats_id, h.step_number;
            """, [new("table", "string", null, "Table or indexed view (schema.name).", Required: true), new("stats", "string", null, "Statistics or index name. Default: all statistics of the table.")],
            Notes: "Needs SQL Server 2016 SP1 CU2+. Use --max-rows 0 for every step (up to 200 per statistic)."),
    ];

    private static readonly Preset[] Storage =
    [
        new("volumes", "storage", "Disk volumes that hold database files: size, free space and how many databases/files live there.", """
            SELECT vs.volume_mount_point, vs.logical_volume_name, vs.file_system_type,
                   CAST(vs.total_bytes / 1073741824.0 AS decimal(18,2)) AS total_gb,
                   CAST(vs.available_bytes / 1073741824.0 AS decimal(18,2)) AS free_gb,
                   CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,2)) AS free_pct,
                   COUNT(DISTINCT f.database_id) AS database_count, COUNT(*) AS file_count,
                   SUM(CASE WHEN f.type = 0 THEN 1 ELSE 0 END) AS data_files, SUM(CASE WHEN f.type = 1 THEN 1 ELSE 0 END) AS log_files,
                   CAST(SUM(CAST(f.size AS bigint)) * 8 / 1048576.0 AS decimal(18,2)) AS database_files_gb
            FROM sys.master_files f
            JOIN sys.databases d ON d.database_id = f.database_id AND d.state = 0
            CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) vs
            GROUP BY vs.volume_mount_point, vs.logical_volume_name, vs.file_system_type, vs.total_bytes, vs.available_bytes
            ORDER BY free_pct;
            """, []),

        new("log-usage", "storage", "Transaction log size, usage, VLF counts, last log backup and why the log cannot be truncated, per database.", """
            SELECT d.name AS database_name, d.recovery_model_desc, d.log_reuse_wait_desc,
                   CAST(ls.total_log_size_mb AS decimal(18,2)) AS total_log_size_mb,
                   CAST(ls.active_log_size_mb AS decimal(18,2)) AS active_log_size_mb,
                   CAST(100.0 * ls.active_log_size_mb / NULLIF(ls.total_log_size_mb, 0) AS decimal(5,2)) AS used_pct,
                   ls.total_vlf_count, ls.active_vlf_count, ls.log_truncation_holdup_reason,
                   ls.log_backup_time, CAST(ls.log_since_last_log_backup_mb AS decimal(18,2)) AS log_since_last_log_backup_mb,
                   CAST(ls.log_recovery_size_mb AS decimal(18,2)) AS log_recovery_size_mb
            FROM sys.databases d
            CROSS APPLY sys.dm_db_log_stats(d.database_id) ls
            WHERE d.state = 0 AND (@database IS NULL OR d.name = @database)
            ORDER BY ls.total_log_size_mb DESC;
            """, [Database], Notes: "Needs SQL Server 2016 SP2+. Many VLFs (>1000) slow recovery and log backups; a growing log with log_reuse_wait_desc other than NOTHING shows what holds it."),

        new("backups", "storage", "Last full / differential / log backup per database from msdb, with age, size and device of the last full backup.", """
            SELECT d.name AS database_name, d.recovery_model_desc, d.state_desc,
                   b.last_full, b.last_diff, b.last_log,
                   DATEDIFF(hour, b.last_full, GETDATE()) AS hours_since_full,
                   DATEDIFF(minute, b.last_log, GETDATE()) AS minutes_since_log,
                   lf.size_mb AS last_full_size_mb, lf.compressed_mb AS last_full_compressed_mb, lf.duration_sec AS last_full_duration_sec,
                   lf.is_copy_only AS last_full_is_copy_only, lf.device AS last_full_device
            FROM sys.databases d
            OUTER APPLY (SELECT MAX(CASE WHEN bs.type = 'D' THEN bs.backup_finish_date END) AS last_full,
                                MAX(CASE WHEN bs.type = 'I' THEN bs.backup_finish_date END) AS last_diff,
                                MAX(CASE WHEN bs.type = 'L' THEN bs.backup_finish_date END) AS last_log
                         FROM msdb.dbo.backupset bs WHERE bs.database_name = d.name) b
            OUTER APPLY (SELECT TOP (1) CAST(bs.backup_size / 1048576.0 AS decimal(18,2)) AS size_mb,
                                CAST(bs.compressed_backup_size / 1048576.0 AS decimal(18,2)) AS compressed_mb,
                                DATEDIFF(second, bs.backup_start_date, bs.backup_finish_date) AS duration_sec,
                                bs.is_copy_only, mf.physical_device_name AS device
                         FROM msdb.dbo.backupset bs
                         LEFT JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id AND mf.family_sequence_number = 1
                         WHERE bs.database_name = d.name AND bs.type = 'D'
                         ORDER BY bs.backup_finish_date DESC) lf
            WHERE d.database_id <> 2 AND (@database IS NULL OR d.name = @database)
            ORDER BY d.name;
            """, [Database], Notes: "Times are server local time. Backups taken by tools that do not write msdb history (some VM/storage snapshots) do not appear."),

        new("autogrowth-events", "storage", "Recent data/log file auto-grow and auto-shrink events from the default trace (time, database, file, growth size, duration).", """
            DECLARE @path nvarchar(520) = (SELECT LEFT(path, LEN(path) - CHARINDEX(N'\', REVERSE(path))) + N'\log.trc' FROM sys.traces WHERE is_default = 1);
            IF @path IS NOT NULL
                SELECT TOP (@top) t.StartTime AS start_time, te.name AS event_name, t.DatabaseName AS database_name, t.FileName AS file_name,
                       CAST(t.IntegerData * 8 / 1024.0 AS decimal(18,2)) AS growth_mb, t.Duration / 1000 AS duration_ms,
                       t.ApplicationName AS application_name, t.LoginName AS login_name, t.SPID AS session_id
                FROM sys.fn_trace_gettable(@path, DEFAULT) t
                JOIN sys.trace_events te ON te.trace_event_id = t.EventClass
                WHERE t.EventClass IN (92, 93, 94, 95) AND (@database IS NULL OR t.DatabaseName = @database)
                ORDER BY t.StartTime DESC;
            ELSE
                SELECT CAST(NULL AS datetime) AS start_time WHERE 1 = 0;
            """, [new("top", "int", 50, "Maximum events."), Database],
            Notes: "Empty when the default trace is disabled ('default trace enabled' in sys.configurations) or rolled over. Slow growths (duration_ms) point to missing instant file initialization or too large/percent growth settings."),
    ];

    private static readonly Preset[] Activity =
    [
        new("blocking-tree", "activity", "Blocking chains as a tree: each head blocker with every session it blocks directly or indirectly (level, path, wait, statement, input buffer, transaction age).", $"""
            WITH s AS (
                SELECT ses.session_id, ISNULL(r.blocking_session_id, 0) AS blocking_session_id
                FROM sys.dm_exec_sessions ses LEFT JOIN sys.dm_exec_requests r ON r.session_id = ses.session_id
            ),
            involved AS (
                SELECT * FROM s
                WHERE (blocking_session_id <> 0 AND blocking_session_id <> session_id)
                   OR session_id IN (SELECT blocking_session_id FROM s WHERE blocking_session_id <> 0 AND blocking_session_id <> session_id)
            ),
            tree AS (
                SELECT i.session_id, i.blocking_session_id, 0 AS level, i.session_id AS head_blocker_session_id,
                       CAST(RIGHT(N'00000' + CAST(i.session_id AS nvarchar(10)), 5) AS nvarchar(4000)) AS sort_path,
                       CAST(CAST(i.session_id AS nvarchar(10)) AS nvarchar(4000)) AS path
                FROM involved i
                WHERE i.blocking_session_id = 0 OR i.blocking_session_id = i.session_id
                   OR NOT EXISTS (SELECT 1 FROM involved x WHERE x.session_id = i.blocking_session_id)
                UNION ALL
                SELECT c.session_id, c.blocking_session_id, t.level + 1, t.head_blocker_session_id,
                       CAST(t.sort_path + N'/' + RIGHT(N'00000' + CAST(c.session_id AS nvarchar(10)), 5) AS nvarchar(4000)),
                       CAST(t.path + N' > ' + CAST(c.session_id AS nvarchar(10)) AS nvarchar(4000))
                FROM involved c JOIN tree t ON c.blocking_session_id = t.session_id
                WHERE c.session_id <> c.blocking_session_id AND t.level < 30
            )
            SELECT bt.head_blocker_session_id, bt.level, bt.path, bt.session_id, NULLIF(bt.blocking_session_id, 0) AS blocking_session_id,
                   (SELECT COUNT(*) FROM involved x WHERE x.blocking_session_id = bt.session_id AND x.session_id <> bt.session_id) AS directly_blocked_count,
                   r.wait_type, r.wait_time AS wait_time_ms, r.wait_resource, r.command,
                   COALESCE(r.status, ses.status) AS status, ses.login_name, ses.host_name, ses.program_name,
                   DB_NAME(COALESCE(r.database_id, ses.database_id)) AS database_name,
                   ses.open_transaction_count, tx.transaction_begin_time,
                   DATEDIFF(second, tx.transaction_begin_time, SYSDATETIME()) AS transaction_age_sec,
                   r.cpu_time AS cpu_ms, r.total_elapsed_time AS elapsed_ms,
                   {Presets.StatementText} AS statement_text,
                   LEFT(ib.event_info, @text_length) AS input_buffer
            FROM tree bt
            JOIN sys.dm_exec_sessions ses ON ses.session_id = bt.session_id
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = bt.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            OUTER APPLY sys.dm_exec_input_buffer(bt.session_id, NULL) ib
            OUTER APPLY (SELECT MIN(at.transaction_begin_time) AS transaction_begin_time
                         FROM sys.dm_tran_session_transactions sx
                         JOIN sys.dm_tran_active_transactions at ON at.transaction_id = sx.transaction_id
                         WHERE sx.session_id = bt.session_id) tx
            ORDER BY bt.sort_path
            OPTION (MAXRECURSION 100);
            """, [TextLength],
            Notes: "Empty result = no blocking right now. Head blockers (level 0) are often sleeping sessions with an open transaction: see input_buffer and transaction_age_sec."),

        new("waiting-tasks", "activity", "Tasks waiting right now (sys.dm_os_waiting_tasks): wait type, duration, blocker and resource_description (lock/page/latch detail), with the statement.", $"""
            SELECT wt.session_id, wt.exec_context_id, wt.wait_type, wt.wait_duration_ms,
                   wt.blocking_session_id, wt.blocking_exec_context_id, wt.resource_description,
                   s.login_name, s.program_name, DB_NAME(r.database_id) AS database_name, r.command,
                   {Presets.StatementText} AS statement_text
            FROM sys.dm_os_waiting_tasks wt
            LEFT JOIN sys.dm_exec_sessions s ON s.session_id = wt.session_id
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = wt.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE ISNULL(wt.session_id, 0) <> @@SPID
              AND (@include_system = 1 OR s.is_user_process = 1)
              AND (@session_id IS NULL OR wt.session_id = @session_id)
              AND wt.wait_type NOT IN ({Presets.BenignWaits})
              AND wt.wait_type NOT LIKE N'SLEEP%'
            ORDER BY wt.wait_duration_ms DESC;
            """, [new("session_id", "int", null, "Only this session."), new("include_system", "bool", false, "Include system (background) tasks."), TextLength],
            Notes: "Parallel queries show one row per waiting thread (exec_context_id). resource_description for PAGEIOLATCH/PAGELATCH is dbid:fileid:pageid."),

        new("lock-waits", "activity", "Lock requests that are waiting, paired with the sessions holding a lock on the same resource (who blocks whom, on which object, in which modes).", """
            SELECT w.request_session_id AS waiting_session_id, w.request_mode AS requested_mode,
                   w.resource_type, DB_NAME(w.resource_database_id) AS database_name, RTRIM(w.resource_description) AS resource_description,
                   CASE WHEN w.resource_type = 'OBJECT'
                            THEN OBJECT_SCHEMA_NAME(w.resource_associated_entity_id, w.resource_database_id) + '.' + OBJECT_NAME(w.resource_associated_entity_id, w.resource_database_id)
                        WHEN p.object_id IS NOT NULL THEN OBJECT_SCHEMA_NAME(p.object_id) + '.' + OBJECT_NAME(p.object_id)
                   END AS object_name,
                   ix.name AS index_name,
                   wt.wait_duration_ms,
                   h.request_session_id AS holding_session_id, h.request_mode AS held_mode, h.request_status AS held_status,
                   ws.login_name AS waiting_login, ws.program_name AS waiting_program,
                   hs.login_name AS holding_login, hs.program_name AS holding_program, hs.status AS holding_session_status,
                   hs.open_transaction_count AS holding_open_transaction_count
            FROM sys.dm_tran_locks w
            JOIN sys.dm_tran_locks h ON h.resource_type = w.resource_type AND h.resource_database_id = w.resource_database_id
                 AND h.resource_associated_entity_id = w.resource_associated_entity_id AND h.resource_description = w.resource_description
                 AND h.request_status = 'GRANT' AND h.request_session_id <> w.request_session_id
            LEFT JOIN sys.partitions p ON p.hobt_id = w.resource_associated_entity_id
                 AND w.resource_type IN ('KEY', 'PAGE', 'RID', 'HOBT') AND w.resource_database_id = DB_ID()
            LEFT JOIN sys.indexes ix ON ix.object_id = p.object_id AND ix.index_id = p.index_id
            LEFT JOIN sys.dm_os_waiting_tasks wt ON wt.resource_address = w.lock_owner_address
            LEFT JOIN sys.dm_exec_sessions ws ON ws.session_id = w.request_session_id
            LEFT JOIN sys.dm_exec_sessions hs ON hs.session_id = h.request_session_id
            WHERE w.request_status IN ('WAIT', 'CONVERT')
            ORDER BY wt.wait_duration_ms DESC;
            """, [], Notes: "Empty result = no lock waits. Object/index names for KEY/PAGE/RID locks are resolved only for the current database; use --database to switch."),

        new("memory-grants", "activity", "Query memory grants: granted, waiting (RESOURCE_SEMAPHORE), requested vs used vs ideal memory, plus the resource semaphore summary.", """
            SELECT mg.session_id, mg.request_id, CASE WHEN mg.grant_time IS NULL THEN 1 ELSE 0 END AS is_waiting,
                   mg.request_time, mg.grant_time, mg.wait_time_ms, mg.dop,
                   mg.requested_memory_kb, mg.granted_memory_kb, mg.used_memory_kb, mg.max_used_memory_kb, mg.ideal_memory_kb, mg.required_memory_kb,
                   mg.query_cost, mg.queue_id, mg.wait_order, mg.timeout_sec, mg.resource_semaphore_id, mg.pool_id,
                   s.login_name, s.program_name, LEFT(t.text, @text_length) AS sql_text,
                   CONVERT(varchar(130), mg.plan_handle, 1) AS plan_handle
            FROM sys.dm_exec_query_memory_grants mg
            LEFT JOIN sys.dm_exec_sessions s ON s.session_id = mg.session_id
            OUTER APPLY sys.dm_exec_sql_text(mg.sql_handle) t
            WHERE mg.session_id <> @@SPID
            ORDER BY is_waiting DESC, mg.requested_memory_kb DESC;
            SELECT pool_id, resource_semaphore_id, target_memory_kb, max_target_memory_kb, total_memory_kb, available_memory_kb,
                   granted_memory_kb, used_memory_kb, grantee_count, waiter_count, timeout_error_count, forced_grant_count
            FROM sys.dm_exec_query_resource_semaphores;
            """, [TextLength], ResultNames: ["grants", "semaphores"],
            Notes: "Large requested_memory_kb with small max_used_memory_kb means over-estimated grants (check row estimates in the plan)."),

        new("active", "activity", "WhoIsActive-style view: running requests plus sleeping sessions holding an open transaction, with waits, blocking, CPU/reads, tempdb use, memory grant, statement, input buffer and plan_handle.", $"""
            SELECT s.session_id, COALESCE(r.status, s.status) AS status, r.command,
                   DB_NAME(COALESCE(r.database_id, s.database_id)) AS database_name,
                   r.total_elapsed_time AS elapsed_ms,
                   CASE WHEN r.session_id IS NULL THEN DATEDIFF(second, s.last_request_end_time, GETDATE()) END AS idle_sec,
                   NULLIF(r.blocking_session_id, 0) AS blocking_session_id,
                   (SELECT COUNT(*) FROM sys.dm_exec_requests b WHERE b.blocking_session_id = s.session_id AND b.session_id <> s.session_id) AS blocked_session_count,
                   r.wait_type, r.wait_time AS wait_time_ms, r.wait_resource,
                   r.cpu_time AS cpu_ms, r.logical_reads, r.reads, r.writes, r.percent_complete,
                   ISNULL(r.open_transaction_count, s.open_transaction_count) AS open_transaction_count, tx.transaction_begin_time,
                   CAST(ISNULL(tsu.pages, 0) * 8 / 1024.0 AS decimal(18,2)) AS tempdb_mb,
                   mg.granted_memory_kb, mg.used_memory_kb,
                   s.login_name, s.host_name, s.program_name,
                   OBJECT_SCHEMA_NAME(t.objectid, t.dbid) + '.' + OBJECT_NAME(t.objectid, t.dbid) AS object_name,
                   {Presets.StatementText} AS statement_text,
                   LEFT(ib.event_info, @text_length) AS input_buffer,
                   CONVERT(varchar(130), r.plan_handle, 1) AS plan_handle,
                   CONVERT(varchar(20), r.query_hash, 1) AS query_hash
            FROM sys.dm_exec_sessions s
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            OUTER APPLY sys.dm_exec_input_buffer(s.session_id, NULL) ib
            OUTER APPLY (SELECT MIN(at.transaction_begin_time) AS transaction_begin_time
                         FROM sys.dm_tran_session_transactions sx
                         JOIN sys.dm_tran_active_transactions at ON at.transaction_id = sx.transaction_id
                         WHERE sx.session_id = s.session_id) tx
            OUTER APPLY (SELECT SUM(x.pages) AS pages FROM (
                             SELECT user_objects_alloc_page_count - user_objects_dealloc_page_count
                                    + internal_objects_alloc_page_count - internal_objects_dealloc_page_count AS pages
                             FROM sys.dm_db_session_space_usage WHERE session_id = s.session_id
                             UNION ALL
                             SELECT user_objects_alloc_page_count - user_objects_dealloc_page_count
                                    + internal_objects_alloc_page_count - internal_objects_dealloc_page_count
                             FROM sys.dm_db_task_space_usage WHERE session_id = s.session_id) x) tsu
            OUTER APPLY (SELECT SUM(granted_memory_kb) AS granted_memory_kb, SUM(used_memory_kb) AS used_memory_kb
                         FROM sys.dm_exec_query_memory_grants WHERE session_id = s.session_id) mg
            WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
              AND (r.session_id IS NOT NULL OR (@include_sleeping = 1 AND s.open_transaction_count > 0))
            ORDER BY CASE WHEN r.session_id IS NULL THEN 1 ELSE 0 END, r.total_elapsed_time DESC, tx.transaction_begin_time;
            """, [TextLength, new("include_sleeping", "bool", true, "Also list sleeping sessions that hold an open transaction (typical head blockers).")],
            Notes: "Needs SQL Server 2016+ (sys.dm_exec_input_buffer). Pass plan_handle to `tsqlinspect plan get <plan-handle>`."),
    ];

    private static readonly Preset[] Performance =
    [
        new("cpu-history", "performance", "CPU utilization per minute for the last few hours (SQL Server process vs other processes vs idle) from RING_BUFFER_SCHEDULER_MONITOR.", $"""
            {MsTicks}
            SELECT TOP (@minutes) {RingBufferTime} AS event_time,
                   x.sql_cpu_pct, 100 - x.sql_cpu_pct - x.idle_pct AS other_cpu_pct, x.idle_pct, x.memory_utilization_pct
            FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
                  WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') rb
            CROSS APPLY (SELECT rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS sql_cpu_pct,
                                rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int') AS idle_pct,
                                rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/MemoryUtilization)[1]', 'int') AS memory_utilization_pct) x
            ORDER BY rb.[timestamp] DESC;
            """, [new("minutes", "int", 60, "Number of one-minute samples (the ring buffer keeps about 256).")],
            Notes: "High other_cpu_pct means something outside SQL Server is using the CPU. Empty when the instance records no scheduler monitor ring buffer (e.g. LocalDB)."),

        new("memory-pressure", "performance", "Memory pressure notifications from RING_BUFFER_RESOURCE_MONITOR (RESOURCE_MEMPHYSICAL_LOW etc.) with process/system indicators and available memory.", $"""
            {MsTicks}
            SELECT TOP (@top) {RingBufferTime} AS event_time,
                   rb.rec.value('(./Record/ResourceMonitor/Notification)[1]', 'nvarchar(100)') AS notification,
                   rb.rec.value('(./Record/ResourceMonitor/IndicatorsProcess)[1]', 'int') AS indicators_process,
                   rb.rec.value('(./Record/ResourceMonitor/IndicatorsSystem)[1]', 'int') AS indicators_system,
                   rb.rec.value('(./Record/MemoryNode/@id)[1]', 'int') AS memory_node,
                   rb.rec.value('(./Record/MemoryNode/TargetMemory)[1]', 'bigint') / 1024 AS target_memory_mb,
                   rb.rec.value('(./Record/MemoryNode/CommittedMemory)[1]', 'bigint') / 1024 AS committed_memory_mb,
                   rb.rec.value('(./Record/MemoryRecord/AvailablePhysicalMemory)[1]', 'bigint') / 1024 AS available_physical_memory_mb,
                   rb.rec.value('(./Record/MemoryRecord/MemoryUtilization)[1]', 'int') AS memory_utilization_pct
            FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
                  WHERE ring_buffer_type = N'RING_BUFFER_RESOURCE_MONITOR') rb
            ORDER BY rb.[timestamp] DESC;
            """, [Top], Notes: "indicators_process 2 = high physical memory pressure inside SQL Server; indicators_system 2 = OS low memory."),

        new("schedulers", "performance", "Scheduler (CPU) load: runnable tasks (CPU pressure), work queue and worker counts (THREADPOOL risk), pending disk I/O.", """
            SELECT i.cpu_count, i.scheduler_count, i.max_workers_count,
                   SUM(s.current_workers_count) AS current_workers, SUM(s.active_workers_count) AS active_workers,
                   SUM(s.runnable_tasks_count) AS runnable_tasks, SUM(s.work_queue_count) AS work_queue,
                   SUM(s.pending_disk_io_count) AS pending_disk_io,
                   CAST(AVG(s.runnable_tasks_count * 1.0) AS decimal(9,2)) AS avg_runnable_tasks_per_scheduler
            FROM sys.dm_os_schedulers s CROSS JOIN sys.dm_os_sys_info i
            WHERE s.status = N'VISIBLE ONLINE'
            GROUP BY i.cpu_count, i.scheduler_count, i.max_workers_count;
            SELECT scheduler_id, cpu_id, parent_node_id, is_idle, current_tasks_count, runnable_tasks_count,
                   current_workers_count, active_workers_count, work_queue_count, pending_disk_io_count, load_factor
            FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE' ORDER BY scheduler_id;
            """, [], ResultNames: ["summary", "schedulers"],
            Notes: "Sustained runnable_tasks > 0 on many schedulers = CPU pressure; work_queue > 0 = no free workers (THREADPOOL waits)."),

        new("perf-counters-delta", "performance", "Key performance counters sampled over a short window: per-second rates (batch requests, compilations, page splits, lock waits, deadlocks, ...) and current values (PLE, grants pending, blocked processes, ...).", """
            SET NOCOUNT ON;
            SELECT RTRIM(object_name) AS object_name, RTRIM(counter_name) AS counter_name, RTRIM(instance_name) AS instance_name, cntr_value, cntr_type
            INTO #c1
            FROM sys.dm_os_performance_counters
            WHERE RTRIM(counter_name) IN (N'Batch Requests/sec', N'SQL Compilations/sec', N'SQL Re-Compilations/sec', N'Page Splits/sec',
                      N'Lock Waits/sec', N'Lock Timeouts/sec', N'Number of Deadlocks/sec', N'Full Scans/sec', N'Index Searches/sec',
                      N'Forwarded Records/sec', N'Page reads/sec', N'Page writes/sec', N'Checkpoint pages/sec', N'Lazy writes/sec',
                      N'Transactions/sec', N'Log Flushes/sec', N'Logins/sec', N'Workfiles Created/sec', N'Worktables Created/sec',
                      N'Memory Grants Pending', N'Memory Grants Outstanding', N'Page life expectancy', N'User Connections',
                      N'Processes blocked', N'Target Server Memory (KB)', N'Total Server Memory (KB)')
              AND RTRIM(instance_name) IN (N'', N'_Total')
              AND cntr_type IN (272696576, 65792);
            DECLARE @delay varchar(8) = CONVERT(varchar(8), DATEADD(second, @seconds, 0), 108);
            WAITFOR DELAY @delay;
            SELECT SUBSTRING(c1.object_name, CHARINDEX(N':', c1.object_name) + 1, 128) AS object_name, c1.counter_name, c1.instance_name,
                   CASE WHEN c1.cntr_type = 272696576 THEN CAST((pc.cntr_value - c1.cntr_value) * 1.0 / @seconds AS decimal(18,2)) END AS per_second,
                   CASE WHEN c1.cntr_type = 65792 THEN pc.cntr_value END AS current_value,
                   @seconds AS sample_seconds
            FROM #c1 c1
            JOIN sys.dm_os_performance_counters pc ON RTRIM(pc.object_name) = c1.object_name AND RTRIM(pc.counter_name) = c1.counter_name
                 AND RTRIM(pc.instance_name) = c1.instance_name
            ORDER BY CASE WHEN c1.cntr_type = 272696576 THEN 0 ELSE 1 END, c1.object_name, c1.counter_name;
            DROP TABLE #c1;
            """, [new("seconds", "int", 5, "Sampling window in seconds (1-60).")],
            Notes: "Rules of thumb: compilations > 10% of batch requests = plan reuse problem; Memory Grants Pending > 0 = memory grant waits. Empty when the instance exposes no SQL Server counters (e.g. LocalDB)."),
    ];

    public static readonly Preset[] All = [.. Indexes, .. Storage, .. Activity, .. Performance];
}
