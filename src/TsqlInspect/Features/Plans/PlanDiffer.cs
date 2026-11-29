using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;
using static TsqlInspect.Features.Plans.ShowPlanHelpers;

namespace TsqlInspect.Features.Plans;

/// <summary>Compares two analyzed ShowPlan documents (before vs after) for AI-assisted tuning verification.</summary>
public static partial class PlanDiffer
{
    public const string Shape =
        "{beforeSource?, afterSource?, beforeKind, afterKind, summary:{beforeStatements, afterStatements, beforeEstimatedCost, afterEstimatedCost, estimatedCostDelta, estimatedCostChangePct?, beforeElapsedMs?, afterElapsedMs?, elapsedMsDelta?, elapsedMsChangePct?, beforeCpuMs?, afterCpuMs?, cpuMsDelta?, cpuMsChangePct?, beforeLogicalReads?, afterLogicalReads?, logicalReadsDelta?, logicalReadsChangePct?, beforeMemoryGrantKb?, afterMemoryGrantKb?, memoryGrantKbDelta?, beforeFindingCount, afterFindingCount, verdict:improved|regressed|mixed|unchanged}, findings:{resolved[], introduced[], unchanged[]}, statements:[{index, beforeQueryPlanHash?, afterQueryPlanHash?, planChanged, metrics:{...}, beforeTree[], afterTree[]}]}";

    private sealed record StmtMetrics(double EstimatedCost, double? ElapsedMs, double? CpuMs, double? LogicalReads, double? MemoryGrantKb);

    public static JsonObject Diff(JsonObject before, JsonObject after)
    {
        var beforeStmts = GetStatements(before);
        var afterStmts = GetStatements(after);

        var beforeMetrics = beforeStmts.Select(ExtractMetrics).ToList();
        var afterMetrics = afterStmts.Select(ExtractMetrics).ToList();

        var totalBefore = SumMetrics(beforeMetrics);
        var totalAfter = SumMetrics(afterMetrics);

        var beforeFindings = ShowPlanAnalyzer.Findings(before);
        var afterFindings = ShowPlanAnalyzer.Findings(after);
        var (resolved, introduced, unchanged) = DiffFindings(beforeFindings, afterFindings);
        var verdict = ComputeVerdict(totalBefore, totalAfter, resolved, introduced);

        var summary = new JsonObject
        {
            ["beforeStatements"] = beforeStmts.Count,
            ["afterStatements"] = afterStmts.Count,
        };
        AddMetricDelta(summary, "estimatedCost", totalBefore.EstimatedCost, totalAfter.EstimatedCost, alwaysInclude: true);
        AddMetricDelta(summary, "elapsedMs", totalBefore.ElapsedMs, totalAfter.ElapsedMs);
        AddMetricDelta(summary, "cpuMs", totalBefore.CpuMs, totalAfter.CpuMs);
        AddMetricDelta(summary, "logicalReads", totalBefore.LogicalReads, totalAfter.LogicalReads);
        AddMetricDelta(summary, "memoryGrantKb", totalBefore.MemoryGrantKb, totalAfter.MemoryGrantKb);
        summary["beforeFindingCount"] = beforeFindings.Count;
        summary["afterFindingCount"] = afterFindings.Count;
        summary["verdict"] = verdict;

        var stmtDiffs = new JsonArray();
        var pairs = AlignStatements(beforeStmts, afterStmts, beforeMetrics, afterMetrics);
        for (var i = 0; i < pairs.Count; i++)
        {
            var (bs, bm, aS, am) = pairs[i];
            var bHash = bs?["queryPlanHash"]?.GetValue<string>();
            var aHash = aS?["queryPlanHash"]?.GetValue<string>();
            var bTree = bs?["tree"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [];
            var aTree = aS?["tree"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [];

            var planChanged = (bHash is not null && aHash is not null)
                ? !string.Equals(bHash, aHash, StringComparison.OrdinalIgnoreCase)
                : !bTree.SequenceEqual(aTree, StringComparer.Ordinal);

            var metrics = new JsonObject();
            AddMetricDelta(metrics, "estimatedCost", bm.EstimatedCost, am.EstimatedCost, alwaysInclude: true);
            AddMetricDelta(metrics, "elapsedMs", bm.ElapsedMs, am.ElapsedMs);
            AddMetricDelta(metrics, "cpuMs", bm.CpuMs, am.CpuMs);
            AddMetricDelta(metrics, "logicalReads", bm.LogicalReads, am.LogicalReads);
            AddMetricDelta(metrics, "memoryGrantKb", bm.MemoryGrantKb, am.MemoryGrantKb);

            var item = new JsonObject
            {
                ["index"] = i,
                ["planChanged"] = planChanged,
                ["metrics"] = metrics,
                ["beforeTree"] = Json.Strings(bTree),
                ["afterTree"] = Json.Strings(aTree),
            };
            if (bHash is not null) item["beforeQueryPlanHash"] = bHash;
            if (aHash is not null) item["afterQueryPlanHash"] = aHash;
            stmtDiffs.Add(item);
        }

        return new JsonObject
        {
            ["beforeKind"] = before["kind"]?.DeepClone(),
            ["afterKind"] = after["kind"]?.DeepClone(),
            ["summary"] = summary,
            ["findings"] = new JsonObject
            {
                ["resolved"] = Json.Array(resolved.Select(x => (JsonNode?)x.ToJson())),
                ["introduced"] = Json.Array(introduced.Select(x => (JsonNode?)x.ToJson())),
                ["unchanged"] = Json.Array(unchanged.Select(x => (JsonNode?)x.ToJson())),
            },
            ["statements"] = stmtDiffs,
        };
    }

    private static List<JsonObject> GetStatements(JsonObject analysis) =>
        analysis["statements"] is JsonArray arr ? [.. arr.OfType<JsonObject>()] : [];

    private static StmtMetrics ExtractMetrics(JsonObject stmt)
    {
        var cost = Num(stmt, "estimatedCost") ?? 0;
        var qts = stmt["queryTimeStats"] as JsonObject;
        var elapsed = qts is not null ? Num(qts, "elapsedTime") : null;
        var cpu = qts is not null ? Num(qts, "cpuTime") : null;

        if ((elapsed is null || cpu is null) && stmt["operators"] is JsonArray ops)
        {
            var opList = ops.OfType<JsonObject>().ToList();
            if (elapsed is null && opList.Any(o => o["selfElapsedMs"] is not null))
                elapsed = opList.Sum(o => Num(o, "selfElapsedMs") ?? 0);
            if (cpu is null && opList.Any(o => o["selfCpuMs"] is not null))
                cpu = opList.Sum(o => Num(o, "selfCpuMs") ?? 0);
        }

        var reads = Num(stmt, "actualLogicalReads");
        var grant = (stmt["memoryGrantInfo"] as JsonObject) is { } mgi
            ? Num(mgi, "grantedMemory") ?? Num(mgi, "serialDesiredMemory")
            : Num(stmt, "memoryGrantKB");
        return new StmtMetrics(cost, elapsed, cpu, reads, grant);
    }

    private static StmtMetrics SumMetrics(List<StmtMetrics> items)
    {
        static double? SumOpt(IEnumerable<double?> vals)
        {
            double? sum = null;
            foreach (var v in vals)
            {
                if (v is null) continue;
                sum = (sum ?? 0) + v.Value;
            }
            return sum;
        }
        return new StmtMetrics(
            items.Sum(x => x.EstimatedCost),
            SumOpt(items.Select(x => x.ElapsedMs)),
            SumOpt(items.Select(x => x.CpuMs)),
            SumOpt(items.Select(x => x.LogicalReads)),
            SumOpt(items.Select(x => x.MemoryGrantKb)));
    }

    private static void AddMetricDelta(JsonObject target, string name, double? before, double? after, bool alwaysInclude = false)
    {
        if (!alwaysInclude && before is null && after is null) return;
        var cap = char.ToUpperInvariant(name[0]) + name[1..];
        if (before is not null) target["before" + cap] = Round(before.Value);
        if (after is not null) target["after" + cap] = Round(after.Value);
        if (before is not null && after is not null)
        {
            var delta = after.Value - before.Value;
            target[name + "Delta"] = Round(delta);
            if (before.Value > 0) target[name + "ChangePct"] = Math.Round(delta / before.Value * 100, 1);
        }
    }

    private static (List<Finding> Resolved, List<Finding> Introduced, List<Finding> Unchanged) DiffFindings(
        List<Finding> before, List<Finding> after)
    {
        static string Key(Finding finding)
        {
            var obj = finding.Target["object"]?.GetValue<string>() ?? "";
            var ev = finding.Evidence ?? "";
            // Normalize numbers in evidence so small runtime/cost shifts (e.g. 120ms -> 115ms) match as unchanged.
            ev = NumberToken().Replace(ev, "#");
            return $"{finding.Id}|{obj}|{ev}".ToLowerInvariant();
        }

        var remaining = new Dictionary<string, Queue<Finding>>(StringComparer.Ordinal);
        foreach (var a in after)
        {
            var k = Key(a);
            if (!remaining.TryGetValue(k, out var q)) remaining[k] = q = new Queue<Finding>();
            q.Enqueue(a);
        }

        var resolved = new List<Finding>();
        var unchanged = new List<Finding>();
        foreach (var b in before)
        {
            var k = Key(b);
            if (remaining.TryGetValue(k, out var q) && q.Count > 0)
            {
                unchanged.Add(q.Dequeue());
            }
            else
            {
                resolved.Add(b);
            }
        }
        var introduced = remaining.Values.SelectMany(q => q).ToList();
        return (resolved, introduced, unchanged);
    }

    private static string ComputeVerdict(StmtMetrics before, StmtMetrics after, List<Finding> resolved, List<Finding> introduced)
    {
        var improved = 0;
        var regressed = 0;

        void Check(double? b, double? a)
        {
            if (b is null || a is null) return;
            if (b.Value == 0 && a.Value == 0) return;
            if (b.Value == 0) { regressed++; return; }
            if (a.Value == 0) { improved++; return; }
            var pct = (a.Value - b.Value) / b.Value * 100;
            if (pct <= -5) improved++;
            else if (pct >= 5) regressed++;
        }

        var hasRuntime = (before.ElapsedMs is not null && after.ElapsedMs is not null)
                      || (before.CpuMs is not null && after.CpuMs is not null)
                      || (before.LogicalReads is not null && after.LogicalReads is not null);
        if (hasRuntime)
        {
            Check(before.ElapsedMs, after.ElapsedMs);
            Check(before.CpuMs, after.CpuMs);
            Check(before.LogicalReads, after.LogicalReads);
        }
        else
        {
            Check(before.EstimatedCost, after.EstimatedCost);
        }

        static bool Significant(Finding finding) => finding.Severity is "high" or "medium";
        if (resolved.Any(Significant)) improved++;
        if (introduced.Any(Significant)) regressed++;

        return (improved, regressed) switch
        {
            ( > 0, 0) => "improved",
            (0, > 0) => "regressed",
            ( > 0, > 0) => "mixed",
            _ => "unchanged",
        };
    }

    private static List<(JsonObject? Before, StmtMetrics BeforeMetrics, JsonObject? After, StmtMetrics AfterMetrics)> AlignStatements(
        List<JsonObject> beforeStmts,
        List<JsonObject> afterStmts,
        List<StmtMetrics> beforeMetrics,
        List<StmtMetrics> afterMetrics)
    {
        var zero = new StmtMetrics(0, null, null, null, null);
        // Fast path: single-statement plans or identical counts with matching queryHashes in order.
        if (beforeStmts.Count <= 1 && afterStmts.Count <= 1)
        {
            var count = Math.Max(beforeStmts.Count, afterStmts.Count);
            var single = new List<(JsonObject?, StmtMetrics, JsonObject?, StmtMetrics)>(count);
            for (var i = 0; i < count; i++)
                single.Add((i < beforeStmts.Count ? beforeStmts[i] : null, i < beforeMetrics.Count ? beforeMetrics[i] : zero,
                            i < afterStmts.Count ? afterStmts[i] : null, i < afterMetrics.Count ? afterMetrics[i] : zero));
            return single;
        }

        // Index after statements by queryHash for order-independent matching.
        var afterByHash = new Dictionary<string, Queue<int>>(StringComparer.OrdinalIgnoreCase);
        for (var j = 0; j < afterStmts.Count; j++)
        {
            var h = afterStmts[j]["queryHash"]?.GetValue<string>();
            if (string.IsNullOrEmpty(h)) continue;
            if (!afterByHash.TryGetValue(h, out var q)) afterByHash[h] = q = new Queue<int>();
            q.Enqueue(j);
        }

        var matchedAfter = new bool[afterStmts.Count];
        var matchedBefore = new int[beforeStmts.Count];
        Array.Fill(matchedBefore, -1);

        for (var i = 0; i < beforeStmts.Count; i++)
        {
            var h = beforeStmts[i]["queryHash"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(h) && afterByHash.TryGetValue(h, out var q) && q.Count > 0)
            {
                var j = q.Dequeue();
                matchedBefore[i] = j;
                matchedAfter[j] = true;
            }
        }

        // Pair remaining unmatched statements positionally.
        var unmatchedAfter = new Queue<int>();
        for (var j = 0; j < afterStmts.Count; j++)
            if (!matchedAfter[j]) unmatchedAfter.Enqueue(j);

        var pairs = new List<(JsonObject?, StmtMetrics, JsonObject?, StmtMetrics)>();
        for (var i = 0; i < beforeStmts.Count; i++)
        {
            var j = matchedBefore[i];
            if (j < 0 && unmatchedAfter.Count > 0) j = unmatchedAfter.Dequeue();
            pairs.Add(j >= 0
                ? (beforeStmts[i], beforeMetrics[i], afterStmts[j], afterMetrics[j])
                : (beforeStmts[i], beforeMetrics[i], null, zero));
        }
        while (unmatchedAfter.Count > 0)
        {
            var j = unmatchedAfter.Dequeue();
            pairs.Add((null, zero, afterStmts[j], afterMetrics[j]));
        }
        return pairs;
    }

    private static double Round(double v) => Math.Abs(v) >= 100 ? Math.Round(v, 0) : Math.Round(v, 4);

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex NumberToken();
}
