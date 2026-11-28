using TsqlInspect.Diagnostics;
using TsqlInspect.Features.SystemViews;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Health;

/// <summary>
/// One diagnostic check. <see cref="Sql"/> returns one row per finding with the columns
/// <c>database_name</c>, <c>object_name</c>, <c>details</c> (the finding's evidence) plus optional extra columns
/// (numbers go to the finding's metrics, other values to its facts).
/// Priority follows the sp_Blitz convention: 1-49 = urgent (data loss / outage risk), 50-99 = performance or reliability,
/// 100-199 = worth fixing, 200+ = informational.
/// </summary>
public sealed record HealthCheck(
    string Id,
    string Category,
    int Priority,
    string Scope,
    string Title,
    string Sql,
    string Recommendation,
    string? Threshold = null,
    int MinMajorVersion = 0)
{
    public string Severity => FindingRule.SeverityOf(Priority);

    public static string SeverityOf(int priority) => FindingRule.SeverityOf(priority);

    /// <summary>The check as a finding rule (shared catalog used by `tune rules`).</summary>
    public FindingRule Rule => new(Id, Category, Priority, Title, Recommendation, null, Threshold,
        Category is "index" or "statistics" ? "sp_BlitzIndex" : "sp_Blitz", HealthChecks.NextFor(Id));
}

/// <summary>
/// Built-in checks inspired by the community health-check practices (sp_Blitz / sp_BlitzIndex of the First Responder Kit,
/// Glenn Berry's diagnostic queries). Server checks look at every database; database checks look at the current database.
/// </summary>
public static class HealthChecks
{
    public const string Server = "server";
    public const string Database = "database";

    public static readonly string[] Categories = ["backup", "config", "database", "storage", "performance", "index", "statistics"];

    private static string Config(string name, string condition) => $"""
        SELECT NULL AS database_name, NULL AS object_name,
               CONCAT(N'{name} = ', CAST(c.value_in_use AS nvarchar(50))) AS details, CAST(c.value_in_use AS bigint) AS value_in_use
        FROM sys.configurations c
        WHERE c.name = N'{name}' AND {condition};
        """;

    public static readonly HealthCheck[] All =
    [
        // ---------------- backup ----------------
        new("no-full-backup", "backup", 1, Server, "No recent full backup",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CASE WHEN b.last_full IS NULL THEN N'No full backup in msdb history'
                        ELSE CONCAT(N'Last full backup ', CONVERT(nvarchar(19), b.last_full, 120), N' (', DATEDIFF(day, b.last_full, GETDATE()), N' days ago)') END AS details,
                   b.last_full
            FROM sys.databases d
            OUTER APPLY (SELECT MAX(backup_finish_date) AS last_full FROM msdb.dbo.backupset WHERE database_name = d.name AND type = 'D') b
            WHERE d.database_id <> 2 AND d.state = 0 AND d.source_database_id IS NULL AND d.is_read_only = 0
              AND (b.last_full IS NULL OR b.last_full < DATEADD(day, -7, GETDATE()));
            """,
            "Take full backups regularly (and test restores). Without them the database cannot be recovered after corruption or loss.",
            "no full backup in 7 days"),

        new("no-log-backup", "backup", 1, Server, "FULL/BULK_LOGGED recovery without recent log backups",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CONCAT(d.recovery_model_desc, N' recovery; ',
                          CASE WHEN b.last_log IS NULL THEN N'no log backup in msdb history'
                               ELSE CONCAT(N'last log backup ', CONVERT(nvarchar(19), b.last_log, 120)) END) AS details,
                   b.last_log
            FROM sys.databases d
            OUTER APPLY (SELECT MAX(backup_finish_date) AS last_log FROM msdb.dbo.backupset WHERE database_name = d.name AND type = 'L') b
            WHERE d.database_id NOT IN (2, 3) AND d.state = 0 AND d.recovery_model_desc IN (N'FULL', N'BULK_LOGGED') AND d.is_read_only = 0
              AND (b.last_log IS NULL OR b.last_log < DATEADD(hour, -24, GETDATE()));
            """,
            "Schedule log backups (e.g. every 5-15 minutes) or switch to SIMPLE recovery if point-in-time restore is not needed; otherwise the log grows without bound.",
            "no log backup in 24 hours"),

        new("backup-same-drive", "backup", 50, Server, "Backups written to the same drive as the data files",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CONCAT(N'Last full backup was written to ', lf.dev, N' on the same drive as data files') AS details
            FROM sys.databases d
            CROSS APPLY (SELECT TOP (1) mf.physical_device_name AS dev
                         FROM msdb.dbo.backupset bs JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
                         WHERE bs.database_name = d.name AND bs.type = 'D' ORDER BY bs.backup_finish_date DESC) lf
            WHERE lf.dev LIKE N'[A-Za-z]:\%'
              AND EXISTS (SELECT 1 FROM sys.master_files f WHERE f.database_id = d.database_id AND LEFT(f.physical_name, 3) = LEFT(lf.dev, 3));
            """,
            "Write backups to separate storage (another volume, share or URL); losing the drive would lose both the database and its backups."),

        // ---------------- config ----------------
        new("max-server-memory", "config", 50, Server, "max server memory not configured",
            """
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(N'max server memory (MB) = ', CAST(c.value_in_use AS nvarchar(20)), N'; physical memory = ', i.physical_memory_kb / 1024, N' MB') AS details,
                   CAST(c.value_in_use AS bigint) AS max_server_memory_mb, i.physical_memory_kb / 1024 AS physical_memory_mb
            FROM sys.configurations c CROSS JOIN sys.dm_os_sys_info i
            WHERE c.name = N'max server memory (MB)' AND CAST(c.value_in_use AS bigint) >= i.physical_memory_kb / 1024;
            """,
            "Set max server memory below physical memory so the OS and other processes keep enough (commonly leave 10-20% or at least 4 GB).",
            "value >= physical memory"),

        new("maxdop-default", "config", 100, Server, "MAXDOP left at 0 on a server with many cores",
            """
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(N'max degree of parallelism = 0 with ', i.cpu_count, N' logical CPUs') AS details, i.cpu_count
            FROM sys.configurations c CROSS JOIN sys.dm_os_sys_info i
            WHERE c.name = N'max degree of parallelism' AND CAST(c.value_in_use AS int) = 0 AND i.cpu_count > 8;
            """,
            "Set MAXDOP per Microsoft guidance (usually the cores per NUMA node, at most 8) to avoid excessive parallelism (CXPACKET/CXCONSUMER).",
            "MAXDOP = 0 and > 8 logical CPUs"),

        new("cost-threshold-default", "config", 100, Server, "cost threshold for parallelism at the default of 5",
            Config("cost threshold for parallelism", "CAST(c.value_in_use AS int) = 5"),
            "Raise cost threshold for parallelism (commonly 25-50) so small queries do not go parallel; validate with workload testing.",
            "= 5"),

        new("priority-boost", "config", 20, Server, "priority boost is enabled",
            Config("priority boost", "CAST(c.value_in_use AS int) = 1"),
            "Disable priority boost; it can starve the OS and cluster services and is deprecated."),

        new("lightweight-pooling", "config", 50, Server, "lightweight pooling (fiber mode) is enabled",
            Config("lightweight pooling", "CAST(c.value_in_use AS int) = 1"),
            "Disable lightweight pooling unless Microsoft support asked for it; many features do not support fiber mode."),

        new("ad-hoc-plan-bloat", "config", 100, Server, "Single-use ad hoc plans bloat the plan cache",
            """
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(N'optimize for ad hoc workloads is off; single-use ad hoc plans use ', x.single_mb, N' MB of ', x.total_mb, N' MB plan cache') AS details,
                   x.single_mb, x.total_mb
            FROM (SELECT CAST(SUM(CASE WHEN usecounts = 1 AND objtype = N'Adhoc' THEN CAST(size_in_bytes AS bigint) ELSE 0 END) / 1048576.0 AS decimal(18,1)) AS single_mb,
                         CAST(SUM(CAST(size_in_bytes AS bigint)) / 1048576.0 AS decimal(18,1)) AS total_mb
                  FROM sys.dm_exec_cached_plans) x
            WHERE (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'optimize for ad hoc workloads') = 0
              AND x.single_mb > 100 AND x.single_mb > 0.25 * x.total_mb;
            """,
            "Enable 'optimize for ad hoc workloads' and parameterize the application's queries (or consider forced parameterization).",
            "> 25% of the plan cache and > 100 MB"),

        new("instant-file-initialization", "config", 100, Server, "Instant file initialization is not enabled",
            """
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(servicename, N' (', service_account, N') does not have instant file initialization') AS details
            FROM sys.dm_server_services
            WHERE servicename LIKE N'SQL Server (%' AND instant_file_initialization_enabled = N'N';
            """,
            "Grant the service account 'Perform volume maintenance tasks' so data file growth and restores do not zero-fill.",
            MinMajorVersion: 13),

        new("default-trace-disabled", "config", 200, Server, "Default trace is disabled",
            Config("default trace enabled", "CAST(c.value_in_use AS int) = 0"),
            "Enable the default trace: it records auto-growth, configuration and schema changes used for troubleshooting (`sys run autogrowth-events`)."),

        new("remote-dac-disabled", "config", 200, Server, "Remote dedicated admin connection is disabled",
            Config("remote admin connections", "CAST(c.value_in_use AS int) = 0"),
            "Consider enabling remote admin connections so the DAC can be used when the server is unresponsive."),

        new("backup-compression-off", "config", 200, Server, "Backup compression default is off",
            Config("backup compression default", "CAST(c.value_in_use AS int) = 0"),
            "Enable backup compression by default (smaller and usually faster backups) unless the storage deduplicates/compresses."),

        // ---------------- database ----------------
        new("database-not-online", "database", 20, Server, "Database is not ONLINE",
            """
            SELECT name AS database_name, NULL AS object_name, CONCAT(N'state = ', state_desc) AS details
            FROM sys.databases WHERE state <> 0 AND state_desc <> N'RESTORING';
            """,
            "Investigate why the database is not online (suspect, recovery pending, emergency, offline)."),

        new("last-good-checkdb", "database", 10, Server, "No recent successful DBCC CHECKDB",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CASE WHEN x.last_good IS NULL OR x.last_good < '19010101' THEN N'CHECKDB has never completed successfully'
                        ELSE CONCAT(N'Last good CHECKDB ', CONVERT(nvarchar(19), x.last_good, 120), N' (', DATEDIFF(day, x.last_good, GETDATE()), N' days ago)') END AS details,
                   x.last_good
            FROM sys.databases d
            CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS datetime) AS last_good) x
            WHERE d.database_id <> 2 AND d.state = 0 AND d.source_database_id IS NULL
              AND (x.last_good IS NULL OR x.last_good < DATEADD(day, -14, GETDATE()));
            """,
            "Run DBCC CHECKDB regularly (weekly or more often, or on a restored copy) to detect corruption while good backups still exist.",
            "no successful CHECKDB in 14 days", MinMajorVersion: 13),

        new("page-verify", "database", 20, Server, "PAGE_VERIFY is not CHECKSUM",
            """
            SELECT name AS database_name, NULL AS object_name, CONCAT(N'page_verify = ', page_verify_option_desc) AS details
            FROM sys.databases WHERE database_id <> 2 AND page_verify_option_desc <> N'CHECKSUM';
            """,
            "ALTER DATABASE ... SET PAGE_VERIFY CHECKSUM so corruption is detected when pages are read (existing pages get checksums when rewritten)."),

        new("auto-close", "database", 50, Server, "AUTO_CLOSE is ON",
            "SELECT name AS database_name, NULL AS object_name, N'AUTO_CLOSE is ON' AS details FROM sys.databases WHERE is_auto_close_on = 1;",
            "ALTER DATABASE ... SET AUTO_CLOSE OFF; closing and reopening the database flushes caches and adds connection latency."),

        new("auto-shrink", "database", 50, Server, "AUTO_SHRINK is ON",
            "SELECT name AS database_name, NULL AS object_name, N'AUTO_SHRINK is ON' AS details FROM sys.databases WHERE is_auto_shrink_on = 1;",
            "ALTER DATABASE ... SET AUTO_SHRINK OFF; repeated shrink/grow fragments indexes and wastes I/O."),

        new("auto-stats-off", "database", 100, Server, "Automatic statistics creation/update is OFF",
            """
            SELECT name AS database_name, NULL AS object_name,
                   CONCAT(N'auto_create_stats = ', is_auto_create_stats_on, N', auto_update_stats = ', is_auto_update_stats_on) AS details
            FROM sys.databases WHERE database_id > 4 AND (is_auto_create_stats_on = 0 OR is_auto_update_stats_on = 0);
            """,
            "Turn AUTO_CREATE_STATISTICS / AUTO_UPDATE_STATISTICS on unless a maintenance job keeps statistics current."),

        new("trustworthy", "database", 100, Server, "TRUSTWORTHY is ON for a user database",
            """
            SELECT name AS database_name, NULL AS object_name, CONCAT(N'TRUSTWORTHY ON, owner ', SUSER_SNAME(owner_sid)) AS details
            FROM sys.databases WHERE database_id > 4 AND is_trustworthy_on = 1;
            """,
            "Turn TRUSTWORTHY off unless required; with a sysadmin owner it allows privilege escalation. Prefer module signing."),

        new("old-compatibility-level", "database", 200, Server, "Compatibility level older than the server version",
            """
            SELECT name AS database_name, NULL AS object_name,
                   CONCAT(N'compatibility_level = ', compatibility_level, N' (server supports ', CAST(SERVERPROPERTY('ProductMajorVersion') AS int) * 10, N')') AS details
            FROM sys.databases
            WHERE database_id > 4 AND compatibility_level < CAST(SERVERPROPERTY('ProductMajorVersion') AS int) * 10;
            """,
            "Plan an upgrade of the compatibility level (test with Query Store to catch plan regressions) to get newer optimizer features."),

        new("query-store-off", "database", 200, Server, "Query Store is off",
            """
            SELECT name AS database_name, NULL AS object_name, N'Query Store is off' AS details
            FROM sys.databases WHERE database_id > 4 AND state = 0 AND is_query_store_on = 0 AND is_read_only = 0;
            """,
            "Enable Query Store (ALTER DATABASE ... SET QUERY_STORE = ON) to keep query performance history (`tsqlinspect querystore`).",
            MinMajorVersion: 13),

        // ---------------- storage ----------------
        new("volume-low-free-space", "storage", 50, Server, "Volume with database files is almost full",
            """
            SELECT NULL AS database_name, vs.volume_mount_point AS object_name,
                   CONCAT(CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,1)), N'% free (',
                          CAST(vs.available_bytes / 1073741824.0 AS decimal(18,1)), N' GB of ', CAST(vs.total_bytes / 1073741824.0 AS decimal(18,1)), N' GB)') AS details,
                   CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,1)) AS free_pct, CAST(vs.available_bytes / 1073741824.0 AS decimal(18,1)) AS free_gb
            FROM (SELECT DISTINCT v.volume_mount_point, v.total_bytes, v.available_bytes
                  FROM sys.master_files f JOIN sys.databases d ON d.database_id = f.database_id AND d.state = 0
                  CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) v) vs
            WHERE vs.available_bytes < 0.1 * vs.total_bytes;
            """,
            "Free or add space before files can no longer grow (a full log volume stops all writes).",
            "< 10% free"),

        new("percent-growth", "storage", 150, Server, "Files grow by a percentage",
            """
            SELECT DB_NAME(database_id) AS database_name, name AS object_name,
                   CONCAT(type_desc, N' file grows by ', growth, N'% (size ', CAST(CAST(size AS bigint) * 8 / 1024 AS nvarchar(20)), N' MB)') AS details,
                   growth AS growth_pct, CAST(size AS bigint) * 8 / 1024 AS size_mb
            FROM sys.master_files WHERE is_percent_growth = 1 AND growth > 0 AND (database_id > 4 OR database_id = 2);
            """,
            "Use fixed-size growth increments (e.g. 256 MB-1 GB for data, 64-512 MB for log) so growth time stays predictable."),

        new("slow-file-io", "storage", 100, Server, "High average I/O latency on database files",
            """
            SELECT DB_NAME(vfs.database_id) AS database_name, mf.physical_name AS object_name,
                   CONCAT(mf.type_desc, N': avg read ', CAST(vfs.io_stall_read_ms * 1.0 / NULLIF(vfs.num_of_reads, 0) AS decimal(18,1)),
                          N' ms, avg write ', CAST(vfs.io_stall_write_ms * 1.0 / NULLIF(vfs.num_of_writes, 0) AS decimal(18,1)), N' ms') AS details,
                   CAST(vfs.io_stall_read_ms * 1.0 / NULLIF(vfs.num_of_reads, 0) AS decimal(18,1)) AS avg_read_ms,
                   CAST(vfs.io_stall_write_ms * 1.0 / NULLIF(vfs.num_of_writes, 0) AS decimal(18,1)) AS avg_write_ms, vfs.num_of_reads, vfs.num_of_writes,
                   N'since-startup' AS scope
            FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs
            JOIN sys.master_files mf ON mf.database_id = vfs.database_id AND mf.file_id = vfs.file_id
            WHERE (vfs.num_of_reads > 1000 AND vfs.io_stall_read_ms * 1.0 / vfs.num_of_reads > 20)
               OR (vfs.num_of_writes > 1000 AND vfs.io_stall_write_ms * 1.0 / vfs.num_of_writes > 20);
            """,
            "Check the storage (latency, queue depth, contention) and reduce I/O (indexes, memory). Averages since startup; use `sys run file-io` for details.",
            "avg read or write > 20 ms since startup (> 1000 I/Os), or >= 100 ms in a live sample"),

        new("high-vlf-count", "storage", 100, Server, "Transaction log has too many VLFs",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CONCAT(ls.total_vlf_count, N' VLFs in a ', CAST(ls.total_log_size_mb AS decimal(18,0)), N' MB log') AS details, ls.total_vlf_count
            FROM sys.databases d CROSS APPLY sys.dm_db_log_stats(d.database_id) ls
            WHERE d.state = 0 AND ls.total_vlf_count > 1000;
            """,
            "Shrink the log during a quiet period and regrow it in large fixed increments to reduce VLFs (faster recovery, restores and log backups).",
            "> 1000 VLFs", MinMajorVersion: 13),

        new("log-reuse-blocked", "storage", 100, Server, "Log truncation is held up",
            """
            SELECT d.name AS database_name, NULL AS object_name,
                   CONCAT(N'log_reuse_wait_desc = ', d.log_reuse_wait_desc, N', log size ', l.log_mb, N' MB') AS details, l.log_mb
            FROM sys.databases d
            CROSS APPLY (SELECT SUM(CAST(size AS bigint)) * 8 / 1024 AS log_mb FROM sys.master_files WHERE database_id = d.database_id AND type = 1) l
            WHERE d.log_reuse_wait_desc IN (N'ACTIVE_TRANSACTION', N'REPLICATION', N'DATABASE_MIRRORING', N'AVAILABILITY_REPLICA',
                                            N'ACTIVE_BACKUP_OR_RESTORE', N'XTP_CHECKPOINT', N'SLOG_SCAN')
              AND l.log_mb >= 100;
            """,
            "Resolve what holds the log (long open transaction: `sys run transactions`; replication/AG latency) before the log fills.",
            "log >= 100 MB and held by a transaction, replication, AG, mirroring or backup"),

        new("tempdb-file-count", "storage", 100, Server, "tempdb has fewer data files than recommended",
            """
            SELECT N'tempdb' AS database_name, NULL AS object_name,
                   CONCAT(f.files, N' tempdb data file(s) with ', i.cpu_count, N' logical CPUs') AS details, f.files AS data_files, i.cpu_count
            FROM (SELECT COUNT(*) AS files FROM tempdb.sys.database_files WHERE type = 0) f CROSS JOIN sys.dm_os_sys_info i
            WHERE f.files < CASE WHEN i.cpu_count > 8 THEN 8 ELSE i.cpu_count END;
            """,
            "Use one tempdb data file per logical CPU up to 8, all the same size and growth, to reduce allocation page contention.",
            "< min(8, logical CPUs)"),

        new("tempdb-file-sizes", "storage", 100, Server, "tempdb data files have different sizes or growth",
            """
            SELECT N'tempdb' AS database_name, NULL AS object_name,
                   CONCAT(N'sizes ', MIN(size) * 8 / 1024, N'-', MAX(size) * 8 / 1024, N' MB, growth values: ', COUNT(DISTINCT growth)) AS details
            FROM tempdb.sys.database_files WHERE type = 0
            HAVING MIN(size) <> MAX(size) OR COUNT(DISTINCT growth) > 1;
            """,
            "Make all tempdb data files the same size and growth; proportional fill otherwise favors the largest file."),

        new("data-log-same-volume", "storage", 200, Server, "Data and log files on the same volume",
            """
            SELECT DB_NAME(fd.database_id) AS database_name, vd.volume_mount_point AS object_name, N'Data and log files share this volume' AS details
            FROM sys.master_files fd
            CROSS APPLY sys.dm_os_volume_stats(fd.database_id, fd.file_id) vd
            WHERE fd.type = 0 AND fd.database_id > 4 AND fd.file_id = 1
              AND EXISTS (SELECT 1 FROM sys.master_files fl CROSS APPLY sys.dm_os_volume_stats(fl.database_id, fl.file_id) vl
                          WHERE fl.database_id = fd.database_id AND fl.type = 1 AND vl.volume_mount_point = vd.volume_mount_point)
              AND DATABASEPROPERTYEX(DB_NAME(fd.database_id), 'Status') = 'ONLINE';
            """,
            "On busy systems separate data and log I/O (different volumes / LUNs); less important on modern SAN/SSD."),

        new("user-files-on-c", "storage", 200, Server, "User database files on the system drive",
            """
            SELECT DB_NAME(database_id) AS database_name, name AS object_name, physical_name AS details
            FROM sys.master_files WHERE database_id > 4 AND physical_name LIKE N'C:\%';
            """,
            "Keep user database files off the OS drive so growth cannot fill the system volume."),

        // ---------------- performance ----------------
        new("poison-waits", "performance", 10, Server, "Poison waits occurred (worker or memory starvation)",
            """
            SELECT NULL AS database_name, wait_type AS object_name,
                   CONCAT(wait_time_ms / 1000, N' s total, ', waiting_tasks_count, N' waits, max ', max_wait_time_ms, N' ms since startup') AS details,
                   wait_time_ms, N'since-startup' AS scope
            FROM sys.dm_os_wait_stats
            WHERE wait_type IN (N'THREADPOOL', N'RESOURCE_SEMAPHORE', N'RESOURCE_SEMAPHORE_QUERY_COMPILE') AND wait_time_ms > 5000;
            """,
            "THREADPOOL = no free worker threads (blocking chains, too much parallelism); RESOURCE_SEMAPHORE = queries waiting for memory grants (`sys run memory-grants`); QUERY_COMPILE = compile memory pressure.",
            "> 5 s since startup, or any wait in a live sample / point-in-time"),

        new("signal-wait-pressure", "performance", 50, Server, "High signal wait ratio (CPU pressure)",
            $"""
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(N'signal waits are ', x.pct, N'% of all waits since startup') AS details, x.pct, N'since-startup' AS scope
            FROM (SELECT CAST(100.0 * SUM(signal_wait_time_ms) / NULLIF(SUM(wait_time_ms), 0) AS decimal(5,1)) AS pct
                  FROM sys.dm_os_wait_stats
                  WHERE wait_time_ms > 0 AND wait_type NOT IN ({Presets.BenignWaits}) AND wait_type NOT LIKE N'SLEEP%') x
            WHERE x.pct >= {SignalWaitPct};
            """,
            "Tasks wait long for CPU after their resource is ready: reduce CPU usage (`querystore top --metric cpu`), check parallelism settings, or add CPU.",
            $">= {SignalWaitPct}%"),

        new("low-page-life-expectancy", "performance", 100, Server, "Low page life expectancy",
            """
            SELECT NULL AS database_name, RTRIM(pc.object_name) AS object_name,
                   CONCAT(N'Page life expectancy = ', pc.cntr_value, N' s (expected >= ', t.expected_min, N' s)') AS details,
                   pc.cntr_value AS page_life_expectancy, t.expected_min, bp.buffer_pool_mb
            FROM sys.dm_os_performance_counters pc
            OUTER APPLY (SELECT SUM(pages_kb) / 1024 AS buffer_pool_mb FROM sys.dm_os_memory_clerks WHERE type = N'MEMORYCLERK_SQLBUFFERPOOL') bp
            CROSS APPLY (SELECT CASE WHEN ISNULL(bp.buffer_pool_mb, 0) / 4096.0 * 300 > 300
                                     THEN CAST(bp.buffer_pool_mb / 4096.0 * 300 AS int) ELSE 300 END AS expected_min) t
            WHERE pc.counter_name = N'Page life expectancy' AND pc.object_name LIKE N'%Buffer Manager%' AND pc.cntr_value < t.expected_min;
            """,
            "The buffer pool is churning: look for large scans (`tune cache --sort reads`, `querystore top --metric physical-reads`), missing indexes, or memory pressure.",
            "PLE < 300 s per 4 GB of buffer pool (minimum 300 s)"),

        new("memory-grants-pending", "performance", 50, Server, "Queries are waiting for memory grants",
            """
            SELECT NULL AS database_name, NULL AS object_name, CONCAT(cntr_value, N' memory grant(s) pending') AS details, cntr_value
            FROM sys.dm_os_performance_counters
            WHERE counter_name = N'Memory Grants Pending' AND cntr_value > 0;
            """,
            "Check `sys run memory-grants` for oversized grants (bad estimates, big sorts/hashes) and memory configuration.",
            "> 0"),

        new("memory-dumps", "performance", 50, Server, "Recent memory dumps",
            """
            SELECT NULL AS database_name, filename AS object_name, CONCAT(N'Dump created ', CONVERT(nvarchar(19), creation_time, 120)) AS details
            FROM sys.dm_server_memory_dumps WHERE creation_time > DATEADD(day, -30, SYSDATETIME());
            """,
            "Memory dumps indicate assertions, access violations or non-yielding schedulers: check the error log and apply the latest CU.",
            "in the last 30 days"),

        new("deadlocks", "performance", 100, Server, "Deadlocks occurred",
            """
            SELECT NULL AS database_name, NULL AS object_name,
                   CONCAT(pc.cntr_value, N' deadlocks since startup (', DATEDIFF(hour, i.sqlserver_start_time, SYSDATETIME()), N' h ago)') AS details,
                   pc.cntr_value, N'since-startup' AS scope
            FROM sys.dm_os_performance_counters pc CROSS JOIN sys.dm_os_sys_info i
            WHERE pc.counter_name = N'Number of Deadlocks/sec' AND RTRIM(pc.instance_name) = N'_Total' AND pc.cntr_value > 0;
            """,
            "Inspect the deadlock graphs with `tsqlinspect xe deadlocks` (access order, missing indexes, isolation level / RCSI).",
            "> 0"),

        new("long-open-transactions", "performance", 50, Server, "Long-running open transactions",
            """
            SELECT DB_NAME(s.database_id) AS database_name, CONCAT(N'session ', st.session_id) AS object_name,
                   CONCAT(N'open for ', DATEDIFF(minute, at.transaction_begin_time, SYSDATETIME()), N' min, login ', s.login_name COLLATE DATABASE_DEFAULT, N', program ', s.program_name COLLATE DATABASE_DEFAULT, N', status ', s.status COLLATE DATABASE_DEFAULT) AS details,
                   at.transaction_begin_time
            FROM sys.dm_tran_active_transactions at
            JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id
            JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
            WHERE s.is_user_process = 1 AND st.session_id <> @@SPID AND at.transaction_begin_time < DATEADD(minute, -30, SYSDATETIME());
            """,
            "Long transactions hold locks, block log truncation and grow the version store: find them with `sys run active` / `sys run blocking-tree`.",
            "> 30 minutes"),

        new("forced-plan-failures", "performance", 50, Database, "Query Store forced plans are failing",
            """
            SELECT DB_NAME() AS database_name, CONCAT(N'query_id ', p.query_id, N', plan_id ', p.plan_id) AS object_name,
                   CONCAT(N'forcing failed ', p.force_failure_count, N' time(s): ', p.last_force_failure_reason_desc) AS details
            FROM sys.query_store_plan p WHERE p.is_forced_plan = 1 AND p.force_failure_count > 0;
            """,
            "Fix or unforce the plan (an index it needs was dropped/renamed). See `tsqlinspect querystore forced`.",
            MinMajorVersion: 13),

        // ---------------- index (current database) ----------------
        new("duplicate-indexes", "index", 100, Database, "Duplicate indexes (same key columns)",
            DiagnosticPresets.DuplicateIndexPairsCte + """
            SELECT DB_NAME() AS database_name, table_name AS object_name,
                   CONCAT(QUOTENAME(index_name), N' and ', QUOTENAME(overlapping_index_name), N' have the same keys (', key_cols, N')',
                          CASE WHEN overlap_type = 'same-keys' THEN N', different includes' ELSE N'' END) AS details,
                   size_mb, overlapping_size_mb
            FROM pairs WHERE overlap_type IN ('exact', 'same-keys');
            """,
            "Drop or merge one of them (keep the unique/PK one, merge INCLUDE columns); duplicates cost writes, memory and storage. See `sys run duplicate-indexes`."),

        new("overlapping-indexes", "index", 150, Database, "Overlapping indexes (keys are a left prefix of another index)",
            DiagnosticPresets.DuplicateIndexPairsCte + """
            SELECT DB_NAME() AS database_name, table_name AS object_name,
                   CONCAT(QUOTENAME(index_name), N' (', key_cols, N') is a prefix of ', QUOTENAME(overlapping_index_name), N' (', overlapping_key_cols, N')') AS details,
                   size_mb, user_reads
            FROM pairs WHERE overlap_type = 'prefix' AND is_unique = 0 AND is_primary_key = 0;
            """,
            "The narrower index is often redundant: consider dropping it after checking usage and plans that depend on it."),

        new("unused-indexes", "index", 150, Database, "Nonclustered indexes that are written but never read",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(i.object_id) + '.' + OBJECT_NAME(i.object_id) AS object_name,
                   CONCAT(QUOTENAME(i.name), N': 0 reads, ', us.user_updates, N' writes since startup') AS details, us.user_updates
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
            WHERE i.index_id > 1 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.is_unique = 0
              AND us.user_seeks + us.user_scans + us.user_lookups = 0 AND us.user_updates > 1000;
            """,
            "Consider dropping it if the server has been up through a full business cycle (month-end, reports). Usage resets at restart.",
            "0 reads and > 1000 writes"),

        new("heap-forwarded-fetches", "index", 100, Database, "Heaps with many forwarded fetches",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(os.object_id) + '.' + OBJECT_NAME(os.object_id) AS object_name,
                   CONCAT(SUM(os.forwarded_fetch_count), N' forwarded fetches') AS details, SUM(os.forwarded_fetch_count) AS forwarded_fetch_count
            FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) os
            JOIN sys.objects o ON o.object_id = os.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            WHERE os.index_id = 0
            GROUP BY os.object_id HAVING SUM(os.forwarded_fetch_count) > 1000;
            """,
            "Add a clustered index or rebuild the heap (ALTER TABLE ... REBUILD) to remove forwarded records.",
            "> 1000 forwarded fetches"),

        new("index-heap", "index", 150, Database, "Table is a heap",
            $"""
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(ps.object_id) + '.' + OBJECT_NAME(ps.object_id) AS object_name,
                   CONCAT(SUM(ps.row_count), N' rows, ', SUM(ps.reserved_page_count) * 8 / 1024, N' MB, no clustered index') AS details,
                   SUM(ps.row_count) AS row_count, SUM(ps.reserved_page_count) * 8 / 1024 AS size_mb
            FROM sys.dm_db_partition_stats ps
            JOIN sys.objects o ON o.object_id = ps.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            WHERE ps.index_id = 0
            GROUP BY ps.object_id HAVING SUM(ps.row_count) >= {HeapMinRows};
            """,
            "Add a clustered index (narrow, unique, ever-increasing key such as an identity) unless the table is a staging table loaded and read in bulk. See `sys run heaps`.",
            $">= {HeapMinRows} rows"),

        new("disabled-indexes", "index", 150, Database, "Disabled indexes",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(object_id) + '.' + OBJECT_NAME(object_id) AS object_name,
                   CONCAT(QUOTENAME(name), N' (', type_desc COLLATE DATABASE_DEFAULT, N') is disabled') AS details
            FROM sys.indexes WHERE is_disabled = 1 AND OBJECTPROPERTY(object_id, 'IsMSShipped') = 0;
            """,
            "Rebuild (ALTER INDEX ... REBUILD) or drop disabled indexes; a disabled clustered index makes the table unreadable."),

        new("hypothetical-indexes", "index", 150, Database, "Hypothetical indexes left by the tuning advisor",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(object_id) + '.' + OBJECT_NAME(object_id) AS object_name,
                   CONCAT(QUOTENAME(name), N' is hypothetical') AS details
            FROM sys.indexes WHERE is_hypothetical = 1;
            """,
            "Drop hypothetical indexes (DROP INDEX); they are left behind by interrupted Database Engine Tuning Advisor sessions."),

        new("wide-indexes", "index", 200, Database, "Indexes with many key columns",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(ic.object_id) + '.' + OBJECT_NAME(ic.object_id) AS object_name,
                   CONCAT(QUOTENAME(i.name), N' has ', COUNT(*), N' key columns') AS details, i.name AS index_name, COUNT(*) AS key_columns
            FROM sys.index_columns ic
            JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            JOIN sys.objects o ON o.object_id = i.object_id AND o.is_ms_shipped = 0 AND o.type = 'U'
            WHERE ic.key_ordinal > 0
            GROUP BY ic.object_id, i.name HAVING COUNT(*) > 7;
            """,
            "Very wide keys are expensive to maintain; move non-seek columns to INCLUDE.",
            "> 7 key columns"),

        new("index-hoarder", "index", 150, Database, "Tables with many nonclustered indexes",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(i.object_id) + '.' + OBJECT_NAME(i.object_id) AS object_name,
                   CONCAT(COUNT(*), N' nonclustered indexes') AS details, COUNT(*) AS nonclustered_indexes
            FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id AND o.type = 'U' AND o.is_ms_shipped = 0
            WHERE i.type = 2 AND i.is_hypothetical = 0
            GROUP BY i.object_id HAVING COUNT(*) >= 10;
            """,
            "Every index slows writes; consolidate duplicates/overlaps and drop unused ones.",
            ">= 10 nonclustered indexes"),

        new("low-fill-factor", "index", 150, Database, "Indexes with a low fill factor",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(object_id) + '.' + OBJECT_NAME(object_id) AS object_name,
                   CONCAT(QUOTENAME(name), N' fill factor ', fill_factor, N'%') AS details, name AS index_name, fill_factor
            FROM sys.indexes WHERE fill_factor BETWEEN 1 AND 79 AND OBJECTPROPERTY(object_id, 'IsMSShipped') = 0;
            """,
            "Low fill factors waste memory and I/O on every read; use 100 (0) unless page splits are proven to hurt.",
            "< 80%"),

        new("untrusted-constraints", "index", 150, Database, "Untrusted foreign key / check constraints",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(parent_object_id) + '.' + OBJECT_NAME(parent_object_id) AS object_name,
                   CONCAT(QUOTENAME(name), N' (', type_desc COLLATE DATABASE_DEFAULT, N') is not trusted') AS details
            FROM sys.foreign_keys WHERE is_not_trusted = 1 AND is_disabled = 0
            UNION ALL
            SELECT DB_NAME(), OBJECT_SCHEMA_NAME(parent_object_id) + '.' + OBJECT_NAME(parent_object_id),
                   CONCAT(QUOTENAME(name), N' (', type_desc COLLATE DATABASE_DEFAULT, N') is not trusted')
            FROM sys.check_constraints WHERE is_not_trusted = 1 AND is_disabled = 0;
            """,
            "Re-validate with ALTER TABLE ... WITH CHECK CHECK CONSTRAINT ...; the optimizer ignores untrusted constraints (no join elimination)."),

        new("index-missing", "index", 100, Database, "Missing index suggestion",
            $"""
            SELECT DB_NAME() AS database_name, mid.statement AS object_name,
                   CONCAT(N'improvement ', CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,0)),
                          N'; equality (', ISNULL(mid.equality_columns, N''), N') inequality (', ISNULL(mid.inequality_columns, N''),
                          N') include (', ISNULL(mid.included_columns, N''), N')') AS details,
                   CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,0)) AS improvement
            FROM sys.dm_db_missing_index_groups mig
            JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
            JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
            WHERE mid.database_id = DB_ID()
              AND migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) > {MissingIndexHighImprovement};
            """,
            "Create the suggested index — or, when facts.extendsIndex is set (`tune table`), add the columns to that existing index instead of creating a near-duplicate. Consolidate overlapping suggestions first.",
            $"improvement >= {MissingIndexMinImprovement} (priority 100 when >= {MissingIndexHighImprovement}; health check reports > {MissingIndexHighImprovement})"),

        // ---------------- statistics (current database) ----------------
        new("stale-statistics", "statistics", 150, Database, "Outdated statistics with many modifications",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(s.object_id) + '.' + OBJECT_NAME(s.object_id) AS object_name,
                   CONCAT(QUOTENAME(s.name), N': updated ', CONVERT(nvarchar(19), sp.last_updated, 120), N', ', sp.modification_counter,
                          N' modifications (', CAST(100.0 * sp.modification_counter / NULLIF(sp.rows, 0) AS decimal(18,1)), N'% of ', sp.rows, N' rows)') AS details,
                   s.name AS statistic_name, sp.modification_counter, sp.rows, CAST(100.0 * sp.modification_counter / NULLIF(sp.rows, 0) AS decimal(18,1)) AS modified_pct, sp.last_updated
            FROM sys.stats s
            JOIN sys.objects o ON o.object_id = s.object_id AND o.is_ms_shipped = 0 AND o.type = 'U'
            CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
            WHERE sp.rows >= 1000
              AND sp.modification_counter > CASE WHEN 500 + 0.2 * sp.rows < SQRT(1000.0 * sp.rows) THEN 500 + 0.2 * sp.rows ELSE SQRT(1000.0 * sp.rows) END;
            """,
            "Update statistics (UPDATE STATISTICS / maintenance job); stale statistics cause bad row estimates and plans.",
            "modifications > MIN(500 + 20% of rows, SQRT(1000 * rows)) and rows >= 1000"),

        new("norecompute-statistics", "statistics", 200, Database, "Statistics with NORECOMPUTE",
            """
            SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(s.object_id) + '.' + OBJECT_NAME(s.object_id) AS object_name,
                   CONCAT(QUOTENAME(s.name), N' is NORECOMPUTE (never auto-updated)') AS details
            FROM sys.stats s JOIN sys.objects o ON o.object_id = s.object_id AND o.is_ms_shipped = 0
            WHERE s.no_recompute = 1;
            """,
            "Make sure a job updates these statistics, or remove NORECOMPUTE (UPDATE STATISTICS ... WITH RESAMPLE)."),
    ];

    private static readonly Dictionary<string, string[]> Next = new(StringComparer.OrdinalIgnoreCase)
    {
        ["no-full-backup"] = ["tsqlinspect sys run backups"],
        ["no-log-backup"] = ["tsqlinspect sys run backups", "tsqlinspect sys run log-usage"],
        ["backup-same-drive"] = ["tsqlinspect sys run backups", "tsqlinspect sys run volumes"],
        ["max-server-memory"] = ["tsqlinspect sys run memory", "tsqlinspect tune pressure --what memory"],
        ["maxdop-default"] = ["tsqlinspect sys run config --param name_like=%parallel%"],
        ["cost-threshold-default"] = ["tsqlinspect sys run config --param name_like=%parallel%"],
        ["ad-hoc-plan-bloat"] = ["tsqlinspect tune cache --sort executions"],
        ["database-not-online"] = ["tsqlinspect sys run databases"],
        ["auto-close"] = ["tsqlinspect sys run databases"],
        ["auto-shrink"] = ["tsqlinspect sys run databases", "tsqlinspect sys run autogrowth-events"],
        ["volume-low-free-space"] = ["tsqlinspect sys run volumes"],
        ["percent-growth"] = ["tsqlinspect sys run db-files -d {database}"],
        ["slow-file-io"] = ["tsqlinspect sys run file-io", "tsqlinspect tune snapshot --seconds 10"],
        ["high-vlf-count"] = ["tsqlinspect sys run log-usage"],
        ["log-reuse-blocked"] = ["tsqlinspect sys run log-usage", "tsqlinspect sys run transactions"],
        ["tempdb-file-count"] = ["tsqlinspect sys run tempdb"],
        ["tempdb-file-sizes"] = ["tsqlinspect sys run tempdb"],
        ["poison-waits"] = ["tsqlinspect tune pressure", "tsqlinspect sys run waits"],
        ["signal-wait-pressure"] = ["tsqlinspect tune pressure --what cpu", "tsqlinspect tune cache --sort cpu"],
        ["low-page-life-expectancy"] = ["tsqlinspect tune pressure --what memory", "tsqlinspect tune cache --sort reads"],
        ["memory-grants-pending"] = ["tsqlinspect sys run memory-grants", "tsqlinspect tune pressure --what memory"],
        ["memory-dumps"] = ["tsqlinspect xe health --since 30d"],
        ["deadlocks"] = ["tsqlinspect xe deadlocks --since 7d"],
        ["long-open-transactions"] = ["tsqlinspect sys run active", "tsqlinspect sys run blocking-tree"],
        ["forced-plan-failures"] = ["tsqlinspect querystore forced -d {database}"],
        ["duplicate-indexes"] = ["tsqlinspect tune table {object} -d {database}", "tsqlinspect sys run duplicate-indexes -d {database}"],
        ["overlapping-indexes"] = ["tsqlinspect tune table {object} -d {database}"],
        ["unused-indexes"] = ["tsqlinspect tune table {object} -d {database}"],
        ["heap-forwarded-fetches"] = ["tsqlinspect tune table {object} -d {database}"],
        ["index-heap"] = ["tsqlinspect tune table {object} -d {database}"],
        ["disabled-indexes"] = ["tsqlinspect tune table {object} -d {database}"],
        ["wide-indexes"] = ["tsqlinspect tune table {object} -d {database}"],
        ["index-hoarder"] = ["tsqlinspect tune table {object} -d {database}"],
        ["low-fill-factor"] = ["tsqlinspect tune table {object} -d {database}"],
        ["untrusted-constraints"] = ["tsqlinspect objects describe {object} -d {database}"],
        ["index-missing"] = ["tsqlinspect tune table {object} -d {database}", "tsqlinspect sys run missing-indexes -d {database}"],
        ["stale-statistics"] = ["tsqlinspect tune table {object} -d {database}"],
        ["norecompute-statistics"] = ["tsqlinspect tune table {object} -d {database}"],
    };

    /// <summary>Follow-up command templates of a check ({database} / {object} are filled from the finding).</summary>
    public static string[]? NextFor(string id) => Next.GetValueOrDefault(id);

    public static HealthCheck? Find(string id) => All.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks matching the filters (categories, explicit ids, maximum priority number).</summary>
    public static List<HealthCheck> Select(IReadOnlyCollection<string> categories, IReadOnlyCollection<string> ids, int? maxPriority) =>
        [.. All.Where(c => (categories.Count == 0 || categories.Contains(c.Category, StringComparer.OrdinalIgnoreCase))
                        && (ids.Count == 0 || ids.Contains(c.Id, StringComparer.OrdinalIgnoreCase))
                        && (maxPriority is null || c.Priority <= maxPriority))];
}
