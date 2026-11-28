namespace TsqlInspect.Diagnostics;

/// <summary>A group of wait types with what it usually means and where to look next.</summary>
public sealed record WaitCategory(string Name, string Meaning, string[] Next);

/// <summary>
/// Maps wait types to categories similar to Query Store's wait_category_desc
/// (CPU, Worker Thread, Lock, Latch, Buffer Latch, Buffer IO, Compilation, Memory, Parallelism, Network IO, Tran Log IO, ...).
/// </summary>
public static class WaitCategories
{
    public static readonly WaitCategory Cpu = new("cpu", "Tasks waiting to get back on a CPU: CPU pressure or long CPU-bound queries.",
        ["tsqlinspect tune pressure --what cpu", "tsqlinspect tune cache --sort cpu"]);
    public static readonly WaitCategory WorkerThread = new("worker-thread", "No free worker thread (THREADPOOL): blocking chains or excessive parallelism exhausted the workers.",
        ["tsqlinspect sys run blocking-tree", "tsqlinspect tune pressure --what cpu"]);
    public static readonly WaitCategory Lock = new("lock", "Waiting for locks held by other sessions (blocking).",
        ["tsqlinspect sys run blocking-tree", "tsqlinspect sys run lock-waits"]);
    public static readonly WaitCategory Latch = new("latch", "Non-buffer latch contention (internal structures).",
        ["tsqlinspect sys run waiting-tasks"]);
    public static readonly WaitCategory BufferLatch = new("buffer-latch", "In-memory page contention (PAGELATCH): hot pages such as last-page inserts or tempdb allocation pages.",
        ["tsqlinspect sys run waiting-tasks", "tsqlinspect sys run tempdb"]);
    public static readonly WaitCategory BufferIo = new("buffer-io", "Reading data pages from disk (PAGEIOLATCH): large scans, missing indexes or too little memory.",
        ["tsqlinspect tune cache --sort reads", "tsqlinspect sys run file-io"]);
    public static readonly WaitCategory Compilation = new("compilation", "Waiting for compile memory: many or very large compilations.",
        ["tsqlinspect tune pressure --what memory"]);
    public static readonly WaitCategory Memory = new("memory", "Waiting for query memory grants or memory objects (RESOURCE_SEMAPHORE).",
        ["tsqlinspect sys run memory-grants", "tsqlinspect tune pressure --what memory"]);
    public static readonly WaitCategory Parallelism = new("parallelism", "Parallel query coordination (CXPACKET / CXSYNC): skewed or unnecessary parallel plans.",
        ["tsqlinspect tune cache --sort cpu", "tsqlinspect sys run config --param name_like=%parallel%"]);
    public static readonly WaitCategory NetworkIo = new("network-io", "The client is slow to consume results (ASYNC_NETWORK_IO): row-by-row processing or huge result sets in the application.",
        ["tsqlinspect sys run active"]);
    public static readonly WaitCategory TranLogIo = new("tran-log-io", "Transaction log writes (WRITELOG): slow log storage or many small commits.",
        ["tsqlinspect sys run file-io", "tsqlinspect sys run log-usage"]);
    public static readonly WaitCategory OtherDiskIo = new("other-disk-io", "Non-page I/O (backups, file growth, bulk operations).",
        ["tsqlinspect sys run file-io", "tsqlinspect sys run autogrowth-events"]);
    public static readonly WaitCategory Replication = new("replication", "Availability group / mirroring / replication synchronization.",
        ["tsqlinspect sys run log-usage"]);
    public static readonly WaitCategory Preemptive = new("preemptive", "Calls out to the OS or external components (PREEMPTIVE_*).",
        ["tsqlinspect sys run waiting-tasks"]);
    public static readonly WaitCategory Other = new("other", "Other waits.", ["tsqlinspect sys run waiting-tasks"]);

    public static readonly WaitCategory[] All =
        [Cpu, WorkerThread, Lock, Latch, BufferLatch, BufferIo, Compilation, Memory, Parallelism, NetworkIo, TranLogIo, OtherDiskIo, Replication, Preemptive, Other];

    public static WaitCategory Of(string waitType)
    {
        var w = waitType.Trim().ToUpperInvariant();
        if (w == "SOS_SCHEDULER_YIELD") return Cpu;
        if (w == "THREADPOOL") return WorkerThread;
        if (w.StartsWith("LCK_M_", StringComparison.Ordinal)) return Lock;
        if (w.StartsWith("PAGEIOLATCH_", StringComparison.Ordinal)) return BufferIo;
        if (w.StartsWith("PAGELATCH_", StringComparison.Ordinal)) return BufferLatch;
        if (w.StartsWith("LATCH_", StringComparison.Ordinal)) return Latch;
        if (w == "RESOURCE_SEMAPHORE_QUERY_COMPILE") return Compilation;
        if (w is "RESOURCE_SEMAPHORE" or "CMEMTHREAD" or "SOS_RESERVEDMEMBLOCKLIST" or "SOS_VIRTUALMEMORY_LOW" or "MEMORY_GRANT_UPDATE") return Memory;
        if (w is "CXPACKET" or "CXCONSUMER" or "EXCHANGE" or "CXROWSET_SYNC" || w.StartsWith("CXSYNC", StringComparison.Ordinal)) return Parallelism;
        if (w is "ASYNC_NETWORK_IO" or "NET_WAITFOR_PACKET" or "EXTERNAL_SCRIPT_NETWORK_IOF") return NetworkIo;
        if (w is "WRITELOG" or "LOGBUFFER" or "LOG_RATE_GOVERNOR" or "POOL_LOG_RATE_GOVERNOR" or "LOGMGR_FLUSH" || w.StartsWith("LOGPOOL", StringComparison.Ordinal)) return TranLogIo;
        if (w is "ASYNC_IO_COMPLETION" or "IO_COMPLETION" or "WRITE_COMPLETION" or "IO_QUEUE_LIMIT" or "IO_RETRY" || w.StartsWith("BACKUP", StringComparison.Ordinal)) return OtherDiskIo;
        if (w.StartsWith("HADR_", StringComparison.Ordinal) || w.StartsWith("DBMIRROR", StringComparison.Ordinal) || w.StartsWith("REPL", StringComparison.Ordinal)) return Replication;
        if (w.StartsWith("PREEMPTIVE_", StringComparison.Ordinal)) return Preemptive;
        return Other;
    }
}
