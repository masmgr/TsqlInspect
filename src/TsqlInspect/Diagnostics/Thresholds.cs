namespace TsqlInspect.Diagnostics;

/// <summary>
/// Thresholds used by the tuning rules, in one place. Values follow widely used community practice;
/// the source is noted on each group. They are heuristics: the rules report the measured numbers so the reader can judge.
/// </summary>
public static class Thresholds
{
    // ---- Plan cache / Query Store (modeled on sp_BlitzCache warnings) ----
    /// <summary>max duration >= this x avg duration: parameter sensitive ("Parameter Sniffing" warning).</summary>
    public const double ParameterSensitiveRatio = 10;
    public const int ParameterSensitiveMinExecutions = 10;
    public const double ParameterSensitiveMinMaxMs = 100;
    /// <summary>Unused memory grant: used &lt; 10% of a grant of at least 100 MB ("Unused Memory Grant").</summary>
    public const double UnusedGrantMinKb = 100 * 1024;
    public const double UnusedGrantUsedPct = 10;
    /// <summary>Executions per minute that make a statement "chatty" ("Frequent Execution").</summary>
    public const double FrequentExecutionsPerMinute = 1000;
    /// <summary>Plans for one query_hash above this suggest missing parameterization ("Multiple Plans").</summary>
    public const int ManyPlans = 10;
    /// <summary>Plans created within this many hours that already rank among the top ("Plan created recently").</summary>
    public const double RecentPlanHours = 4;
    public const long HighPlanGeneration = 100;
    public const double LongRunningAvgMs = 1000;
    /// <summary>A single statement using this share of all plan-cache CPU.</summary>
    public const double DominantCpuPct = 25;

    // ---- Execution plans (modeled on sp_BlitzCache & Performance Studio) ----
    public const double HighCompileTimeMs = 1000;
    public const double HighCompileCpuMs = 1000;
    public const double CriticalCompileCpuMs = 5000;
    public const double SerialPlanMinCost = 50;
    public const double LookupMinCostPct = 10;
    public const double LookupMinActualExecutions = 1000;
    public const double ScanMinCostPct = 25;
    public const double ScanMinStatementCost = 1;
    public const double ScanMinRowsRead = 10_000;
    public const double SortMinCostPct = 25;
    public const double CardinalityMisestimateMinRows = 100;
    public const double CardinalityMisestimateRatio = 10;
    public const double ParallelSkewMinRows = 1000;
    public const double ParallelSkewRatio = 3;
    public const double ParallelSkewMinSharePct = 50;
    public const double LargeMemoryGrantMinKb = 1024 * 1024;       // 1 GB
    public const double CriticalMemoryGrantMinKb = 4 * 1024 * 1024; // 4 GB
    public const double MemoryGrantWaitHighMs = 5000;
    public const double UdfHighElapsedMs = 1000;
    public const double FilterMinSubtreeReads = 128;
    public const double FilterMinChildElapsedMs = 10;
    public const double FilterMinEstimatedCost = 1.0;
    public const double LazySpoolMinRebinds = 100;
    public const double LazySpoolMaxRewindRatio = 5;
    public const double NestedLoopsHighExecutions = 100_000;
    public const double NestedLoopsCriticalExecutions = 1_000_000;
    public const double RowCountSpoolMinRewinds = 10_000;
    public const double RowCountSpoolCriticalRewinds = 1_000_000;
    public const double RowGoalMinReduction = 2.0;
    public const double MissingIndexLowImpactPct = 25;
    public const int MissingIndexWideIncludeCols = 5;
    public const int MissingIndexWideKeyCols = 4;
    public const double CeGuessMinTableRows = 100_000;
    public const double BareScanMinRows = 10_000;
    public const double BareScanMinOwnTimeSharePct = 10;
    public const double BareScanMinCostPct = 20;
    public const double ExpensiveOperatorMinStatementMs = 1000;
    public const double ExpensiveOperatorMinPct = 20;
    public const double ExpensiveOperatorHighPct = 50;

    // ---- Indexes (modeled on sp_BlitzIndex) ----
    public const long UnusedIndexMinWrites = 1000;
    public const double WriteHeavyRatio = 10;
    public const long WriteHeavyMinWrites = 10000;
    public const long LockWaitMs = 60_000;
    public const long LatchWaitMs = 60_000;
    public const long PageSplitsLeafAllocations = 10_000;
    public const long ForwardedFetches = 1000;
    public const int WideIndexKeyColumns = 7;
    public const int TooManyIndexes = 10;
    public const int LowFillFactor = 80;
    public const long HeapMinRows = 10_000;
    public const double MissingIndexMinImprovement = 1000;
    public const double MissingIndexHighImprovement = 100_000;

    // ---- Index maintenance (Ola Hallengren IndexOptimize defaults) ----
    public const long FragmentationMinPages = 1000;
    public const double FragmentationReorganizePct = 5;
    public const double FragmentationRebuildPct = 30;

    // ---- Statistics ----
    public const long StatsMinRows = 1000;
    public const long StatsLowSampleMinRows = 1_000_000;
    public const double StatsLowSamplePct = 10;

    /// <summary>
    /// Modifications after which statistics count as stale: the SQL Server 2016+ dynamic auto-update threshold
    /// MIN(500 + 20% of rows, SQRT(1000 * rows)) (trace flag 2371 behavior).
    /// </summary>
    public static double StaleStatsModifications(long rows) => Math.Min(500 + 0.2 * rows, Math.Sqrt(1000.0 * rows));

    // ---- Live snapshot (modeled on sp_BlitzFirst) ----
    public const long BlockingWaitMs = 30_000;
    public const long LongQueryMs = 30_000;
    public const double HighCpuPct = 80;
    public const double SignalWaitPct = 25;
    public const double RunnableTasksPerScheduler = 1;
    public const double CompilationsPctOfBatches = 10;
    public const double RecompilationsPctOfCompilations = 10;
    public const double MinBatchRequestsPerSec = 10;
    public const double SlowIoMs = 100;
    public const long SlowIoMinOps = 10;

    // ---- CPU / memory pressure (modeled on sp_PressureDetector) ----
    public const double WorkerExhaustionPct = 90;
    /// <summary>Page life expectancy floor: 300 s per 4 GB of buffer pool (at least 300 s).</summary>
    public static double MinPageLifeExpectancy(double bufferPoolMb) => Math.Max(300, bufferPoolMb / 4096.0 * 300);
    public const double LowOsMemoryPct = 5;
    /// <summary>Minimum time a running query has held its memory grant before flagging low peak usage as oversized.</summary>
    public const long OversizedGrantMinElapsedMs = 5_000;
}
