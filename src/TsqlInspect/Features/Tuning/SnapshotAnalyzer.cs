using System.Text.Json.Nodes;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Tuning;

public sealed record WaitDelta(string WaitType, long Tasks, long WaitMs, long SignalMs);

/// <summary>A performance counter read before and after the sample. Rate counters (cntr_type 272696576) are per-second deltas.</summary>
public sealed record CounterSample(string Name, long Before, long After, bool IsRate);

public sealed record FileIoDelta(string Database, string File, string Type, long Reads, long ReadBytes, long ReadStallMs, long Writes, long WriteBytes, long WriteStallMs);

public sealed record RequestSample
{
    public int SessionId { get; init; }
    public string? Status { get; init; }
    public string? Command { get; init; }
    public string? WaitType { get; init; }
    public long WaitMs { get; init; }
    public int BlockingSessionId { get; init; }
    public long ElapsedMs { get; init; }
    public long CpuMsInSample { get; init; }
    public long ReadsInSample { get; init; }
    public string? Database { get; init; }
    public string? Text { get; init; }
    public string? PlanHandle { get; init; }
    public double? PercentComplete { get; init; }
    public string? Login { get; init; }
    public string? Program { get; init; }
}

public sealed record ServerSample
{
    public double? SqlCpuPct { get; init; }
    public double? IdlePct { get; init; }
    public double? AvgRunnableTasks { get; init; }
    public int Schedulers { get; init; }
    public int CurrentWorkers { get; init; }
    public int MaxWorkers { get; init; }
    public int ThreadpoolWaiters { get; init; }
    public int GrantsWaiting { get; init; }
    public int GrantsGranted { get; init; }
}

public sealed class SnapshotInput
{
    public int Seconds { get; init; } = 5;
    public List<WaitDelta> Waits { get; init; } = [];
    public List<CounterSample> Counters { get; init; } = [];
    public List<FileIoDelta> Files { get; init; } = [];
    public List<RequestSample> Requests { get; init; } = [];
    public ServerSample Server { get; init; } = new();
}

/// <summary>sp_BlitzFirst-style analysis of a short sample (pure: works on before/after numbers).</summary>
public static class SnapshotAnalyzer
{
    private static readonly HashSet<string> PoisonWaits = new(StringComparer.OrdinalIgnoreCase) { "THREADPOOL", "RESOURCE_SEMAPHORE", "RESOURCE_SEMAPHORE_QUERY_COMPILE" };

    private static readonly string[] MaintenancePrefixes = ["BACKUP", "RESTORE", "DBCC", "ALTER INDEX", "CREATE INDEX", "UPDATE STATISTICS", "BULK INSERT"];

    /// <summary>Per-second value of a rate counter, or the current value of a point-in-time counter.</summary>
    public static double CounterValue(CounterSample c, int seconds) => c.IsRate ? Math.Max(0, c.After - c.Before) / (double)Math.Max(1, seconds) : c.After;

    public static double? Counter(SnapshotInput s, string name) =>
        s.Counters.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } c ? CounterValue(c, s.Seconds) : null;

    public static bool IsMaintenance(string? command) =>
        command is not null && MaintenancePrefixes.Any(p => command.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static List<Finding> Analyze(SnapshotInput s)
    {
        var list = new List<Finding>();
        var seconds = Math.Max(1, s.Seconds);

        AnalyzeWaits(s, seconds, list);
        AnalyzeCounters(s, list);
        AnalyzeFileIo(s, list);
        AnalyzeRequests(s, list);

        if (s.Server.GrantsWaiting > 0)
            list.Add(new Finding("memory-grants-pending").Fact("scope", "sample").Metric("grantsWaiting", s.Server.GrantsWaiting).Metric("grantsGranted", s.Server.GrantsGranted));

        AddTopWaitFinding(s, list);
        return list;
    }

    private static void AnalyzeWaits(SnapshotInput s, int seconds, List<Finding> list)
    {
        var totalWait = s.Waits.Sum(w => w.WaitMs);
        var totalSignal = s.Waits.Sum(w => w.SignalMs);
        foreach (var w in s.Waits.Where(w => PoisonWaits.Contains(w.WaitType) && w.WaitMs > 0))
            list.Add(new Finding("poison-waits").At("waitType", w.WaitType).Fact("scope", "sample").Metric("waitMs", w.WaitMs).Metric("waitingTasks", w.Tasks));
        if (s.Server.ThreadpoolWaiters > 0 && !list.Any(f => f.Id == "poison-waits" && f.Target["waitType"]?.GetValue<string>() == "THREADPOOL"))
            list.Add(new Finding("poison-waits").At("waitType", "THREADPOOL").Fact("scope", "sample").Metric("waitingTasksNow", s.Server.ThreadpoolWaiters));

        var signalPct = totalWait > 0 ? 100.0 * totalSignal / totalWait : 0;
        var waitsPerSec = totalWait / (double)seconds;
        if (signalPct >= SignalWaitPct && waitsPerSec >= 1000)
            list.Add(new Finding("signal-wait-pressure").Fact("scope", "sample").Metric("signalWaitPct", signalPct).Metric("waitMsPerSec", waitsPerSec));
        if (s.Server.AvgRunnableTasks >= RunnableTasksPerScheduler)
            list.Add(new Finding("cpu-runnable-tasks").Fact("scope", "sample").Metric("avgRunnableTasks", s.Server.AvgRunnableTasks));
        if (s.Server.SqlCpuPct >= HighCpuPct)
        {
            list.Add(new Finding("cpu-high").Fact("scope", "sample").Metric("sqlCpuPct", s.Server.SqlCpuPct)
                .Metric("otherCpuPct", s.Server.IdlePct is { } idle ? Math.Max(0, 100 - idle - s.Server.SqlCpuPct!.Value) : null));
        }
    }

    private static void AnalyzeCounters(SnapshotInput s, List<Finding> list)
    {
        var batches = Counter(s, "Batch Requests/sec");
        var compiles = Counter(s, "SQL Compilations/sec");
        var recompiles = Counter(s, "SQL Re-Compilations/sec");
        if (batches >= MinBatchRequestsPerSec && compiles is { } c && c >= batches * CompilationsPctOfBatches / 100)
        {
            list.Add(new Finding("snapshot-high-compilations").Metric("compilationsPerSec", c).Metric("batchRequestsPerSec", batches)
                .Metric("compilationsPctOfBatches", 100 * c / batches!.Value));
        }
        if (recompiles is { } r && r >= 1 && compiles is > 0 && r >= compiles.Value * RecompilationsPctOfCompilations / 100)
        {
            list.Add(new Finding("snapshot-high-recompilations").Metric("recompilationsPerSec", r).Metric("compilationsPerSec", compiles)
                .Metric("recompilationsPctOfCompilations", 100 * r / compiles.Value));
        }
        if (s.Counters.FirstOrDefault(x => x.Name.Equals("Number of Deadlocks/sec", StringComparison.OrdinalIgnoreCase)) is { } dl && dl.After > dl.Before)
        {
            list.Add(new Finding("deadlocks").WithPriority(50).Fact("scope", "sample").Metric("deadlocks", dl.After - dl.Before)
                .SkipRuleNext().Then("tsqlinspect xe deadlocks --since 1h"));
        }
    }

    private static void AnalyzeFileIo(SnapshotInput s, List<Finding> list)
    {
        foreach (var f in s.Files)
        {
            double? avgRead = f.Reads >= SlowIoMinOps ? f.ReadStallMs / (double)f.Reads : null;
            double? avgWrite = f.Writes >= SlowIoMinOps ? f.WriteStallMs / (double)f.Writes : null;
            if (avgRead >= SlowIoMs || avgWrite >= SlowIoMs)
            {
                list.Add(new Finding("slow-file-io").WithPriority(50).At("database", f.Database).At("file", f.File)
                    .Fact("type", f.Type).Fact("scope", "sample")
                    .Metric("avgReadMs", avgRead).Metric("avgWriteMs", avgWrite).Metric("reads", f.Reads).Metric("writes", f.Writes)
                    .SkipRuleNext().Then("tsqlinspect sys run file-io"));
            }
        }
    }

    private static void AnalyzeRequests(SnapshotInput s, List<Finding> list)
    {
        foreach (var q in s.Requests.Where(q => q.BlockingSessionId > 0 && q.WaitMs >= BlockingWaitMs).OrderByDescending(q => q.WaitMs).Take(10))
        {
            list.Add(new Finding("snapshot-blocking").At("sessionId", q.SessionId).At("database", q.Database).At("waitType", q.WaitType)
                .Metric("blockedMs", q.WaitMs).Metric("blockingSessionId", q.BlockingSessionId).WithEvidence(q.Text));
        }
        foreach (var q in s.Requests.Where(q => IsMaintenance(q.Command)))
        {
            list.Add(new Finding("snapshot-maintenance-running").At("sessionId", q.SessionId).At("database", q.Database).Fact("command", q.Command)
                .Metric("elapsedMs", q.ElapsedMs).Metric("percentComplete", q.PercentComplete));
        }
        foreach (var q in s.Requests.Where(q => q.ElapsedMs >= LongQueryMs && q.BlockingSessionId == 0 && !IsMaintenance(q.Command)
                                                && q.Command is not ("WAITFOR" or "TASK MANAGER") && q.WaitType != "WAITFOR")
                                    .OrderByDescending(q => q.ElapsedMs).Take(10))
        {
            list.Add(new Finding("snapshot-long-query").At("sessionId", q.SessionId).At("database", q.Database).At("planHandle", q.PlanHandle)
                .Metric("elapsedMs", q.ElapsedMs).Metric("cpuMsInSample", q.CpuMsInSample).Metric("readsInSample", q.ReadsInSample)
                .Fact("waitType", q.WaitType).WithEvidence(q.Text));
        }
    }

    private static void AddTopWaitFinding(SnapshotInput s, List<Finding> list)
    {
        var top = Categories(s).FirstOrDefault();
        if (top.Category is null || top.WaitMsPerSec <= 0) return;
        var f = new Finding("snapshot-top-wait").At("waitType", top.TopWaitType).Fact("category", top.Category.Name).Fact("meaning", top.Category.Meaning)
            .Metric("waitMsPerSec", top.WaitMsPerSec).Metric("pctOfWaits", top.Pct);
        foreach (var n in top.Category.Next) f.Then(n);
        list.Add(f);
    }

    public static List<(WaitCategory Category, double WaitMsPerSec, double Pct, string TopWaitType)> Categories(SnapshotInput s)
    {
        var total = Math.Max(1, s.Waits.Sum(w => w.WaitMs));
        return [.. s.Waits.Where(w => w.WaitMs > 0).GroupBy(w => WaitCategories.Of(w.WaitType))
            .Select(g => (g.Key, g.Sum(w => w.WaitMs) / (double)Math.Max(1, s.Seconds), 100.0 * g.Sum(w => w.WaitMs) / total,
                          g.OrderByDescending(w => w.WaitMs).First().WaitType))
            .OrderByDescending(x => x.Item2)];
    }

    public static JsonArray WaitsJson(SnapshotInput s, int top) => Json.Array(s.Waits.Where(w => w.WaitMs > 0).OrderByDescending(w => w.WaitMs).Take(top)
        .Select(w => (JsonNode?)new JsonObject { ["waitType"] = w.WaitType, ["category"] = WaitCategories.Of(w.WaitType).Name }
            .Num("waitMsPerSec", w.WaitMs / (double)Math.Max(1, s.Seconds)).Num("waitingTasks", w.Tasks)
            .Num("avgWaitMs", w.Tasks > 0 ? w.WaitMs / (double)w.Tasks : null).Num("signalPct", w.WaitMs > 0 ? 100.0 * w.SignalMs / w.WaitMs : null)));

    public static JsonArray CategoriesJson(SnapshotInput s) => Json.Array(Categories(s).Select(c => (JsonNode?)new JsonObject
    {
        ["category"] = c.Category.Name,
        ["topWaitType"] = c.TopWaitType,
    }.Num("waitMsPerSec", c.WaitMsPerSec).Num("pct", c.Pct)));

    public static JsonObject CountersJson(SnapshotInput s)
    {
        var o = new JsonObject();
        foreach (var c in s.Counters.OrderBy(c => c.IsRate ? 0 : 1).ThenBy(c => c.Name, StringComparer.Ordinal))
            o.Num(CounterKey(c), CounterValue(c, s.Seconds));
        return o;
    }

    /// <summary>"Batch Requests/sec" -> "batchRequestsPerSec", "Page life expectancy" -> "pageLifeExpectancy".</summary>
    public static string CounterKey(CounterSample c)
    {
        var name = c.Name.Replace("/sec", " Per Sec").Replace("(KB)", "Kb").Replace("-", " ");
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(words.Select((w, i) => i == 0 ? w.ToLowerInvariant() : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }
}
