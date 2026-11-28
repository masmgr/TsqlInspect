using TsqlInspect.Diagnostics;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Tuning;

/// <summary>Runtime statistics of one cached statement (sys.dm_exec_query_stats) or one Query Store query.</summary>
public sealed record StatementStats
{
    public long Executions { get; init; }
    public double TotalCpuMs { get; init; }
    public double AvgCpuMs { get; init; }
    public double TotalDurationMs { get; init; }
    public double AvgDurationMs { get; init; }
    public double? MinDurationMs { get; init; }
    public double? MaxDurationMs { get; init; }
    public double AvgLogicalReads { get; init; }
    public double? AvgLogicalWrites { get; init; }
    public double? AvgRows { get; init; }
    public double? AvgGrantKb { get; init; }
    public double? AvgUsedGrantKb { get; init; }
    public double? MaxGrantKb { get; init; }
    public long? Spills { get; init; }
    public int? PlanCount { get; init; }
    public long? PlanGeneration { get; init; }
    public double? AgeHours { get; init; }
    public double? ExecutionsPerMinute { get; init; }
    public double? PctOfTotalCpu { get; init; }
    public double? AvgMemoryKb { get; init; }
}

/// <summary>sp_BlitzCache-style warnings derived from runtime statistics (no plan needed).</summary>
public static class CacheRules
{
    public static List<Finding> Evaluate(StatementStats s, bool queryStore = false)
    {
        var list = new List<Finding>();

        if (s.Executions >= ParameterSensitiveMinExecutions && s.MaxDurationMs is { } max && max >= ParameterSensitiveMinMaxMs
            && s.AvgDurationMs > 0 && max >= ParameterSensitiveRatio * s.AvgDurationMs)
        {
            list.Add(new Finding("cache-parameter-sensitive")
                .Metric("avgDurationMs", s.AvgDurationMs).Metric("maxDurationMs", max).Metric("minDurationMs", s.MinDurationMs)
                .Metric("maxToAvgRatio", max / s.AvgDurationMs).Metric("executions", s.Executions));
        }

        if (s.Spills is > 0)
            list.Add(new Finding("cache-spills").Metric("spills", s.Spills).Metric("spillsPerExecution", (double)s.Spills.Value / Math.Max(1, s.Executions)));

        if (s.AvgGrantKb is { } grant && grant >= UnusedGrantMinKb && s.AvgUsedGrantKb is { } used && used < grant * UnusedGrantUsedPct / 100)
        {
            list.Add(new Finding("cache-unused-grant")
                .Metric("avgGrantKb", grant).Metric("avgUsedGrantKb", used).Metric("usedPct", 100 * used / grant).Metric("maxGrantKb", s.MaxGrantKb));
        }

        if (s.ExecutionsPerMinute is { } perMinute && perMinute >= FrequentExecutionsPerMinute)
            list.Add(new Finding("cache-frequent-execution").Metric("executionsPerMinute", perMinute).Metric("avgCpuMs", s.AvgCpuMs));

        if (queryStore)
        {
            if (s.PlanCount is > 1) list.Add(new Finding("qs-plan-variation").Metric("planCount", s.PlanCount));
        }
        else
        {
            if (s.PlanCount is { } plans && plans > ManyPlans) list.Add(new Finding("cache-many-plans").Metric("planCount", plans));
            if (s.AgeHours is { } age && age < RecentPlanHours && s.PctOfTotalCpu >= 5) list.Add(new Finding("cache-plan-recently-created").Metric("ageHours", age));
            if (s.PlanGeneration is { } gen && gen > HighPlanGeneration) list.Add(new Finding("cache-high-recompiles").Metric("planGeneration", gen));
        }

        if (s.PctOfTotalCpu is { } pct && pct >= DominantCpuPct)
            list.Add(new Finding("cache-dominant-cpu").Metric("pctOfTotalCpu", pct).Metric("totalCpuMs", s.TotalCpuMs));

        if (s.AvgDurationMs >= LongRunningAvgMs)
            list.Add(new Finding("cache-long-running").Metric("avgDurationMs", s.AvgDurationMs).Metric("avgCpuMs", s.AvgCpuMs));

        return list;
    }

    /// <summary>The metrics object of a statement (null values omitted).</summary>
    public static System.Text.Json.Nodes.JsonObject MetricsJson(StatementStats s) => new System.Text.Json.Nodes.JsonObject()
        .Num("executions", s.Executions)
        .Num("totalCpuMs", s.TotalCpuMs).Num("avgCpuMs", s.AvgCpuMs)
        .Num("totalDurationMs", s.TotalDurationMs).Num("avgDurationMs", s.AvgDurationMs)
        .Num("minDurationMs", s.MinDurationMs).Num("maxDurationMs", s.MaxDurationMs)
        .Num("avgLogicalReads", s.AvgLogicalReads).Num("avgLogicalWrites", s.AvgLogicalWrites)
        .Num("avgRows", s.AvgRows)
        .Num("avgGrantKb", s.AvgGrantKb).Num("avgUsedGrantKb", s.AvgUsedGrantKb).Num("maxGrantKb", s.MaxGrantKb)
        .Num("avgMemoryKb", s.AvgMemoryKb)
        .Num("spills", s.Spills).Num("planCount", s.PlanCount).Num("planGeneration", s.PlanGeneration)
        .Num("ageHours", s.AgeHours).Num("executionsPerMinute", s.ExecutionsPerMinute).Num("pctOfTotalCpu", s.PctOfTotalCpu);
}
