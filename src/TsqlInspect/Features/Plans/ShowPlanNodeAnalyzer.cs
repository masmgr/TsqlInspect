using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;
using static TsqlInspect.Features.Plans.ShowPlanHelpers;

namespace TsqlInspect.Features.Plans;

/// <summary>Walks ShowPlan RelOp trees, extracts runtime/operator metadata, and runs inline node heuristics.</summary>
internal static class ShowPlanNodeAnalyzer
{
    internal static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly HashSet<string> RemoteOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remote Query", "Remote Scan", "Remote Index Scan", "Remote Index Seek", "Remote Insert", "Remote Update", "Remote Delete",
    };

    private static readonly HashSet<string> SpillWarningNames = new(StringComparer.Ordinal)
    {
        "SpillToTempDb", "HashSpillDetails", "SortSpillDetails", "ExchangeSpillDetails", "SpillOccurred",
    };

    internal readonly record struct WalkResult(PlanNodeInfo Node, double? SubtreeElapsedMs, double? SubtreeCpuMs, double SubtreeReads);

    private readonly record struct ObjectMetadata(string? Database, string? Schema, string? Table, string? ObjectName, string? Alias);

    private readonly record struct OperatorMetadata(
        string? Predicate,
        string? SeekPredicate,
        string? OutputColumns,
        string? DefinedValues,
        string? ConstantScanValues,
        string? OuterReferences,
        bool HasSpillWarning);

    private sealed class RelOpParts
    {
        public List<XElement> ChildRelOps { get; } = [];
        public XElement? ObjectEl;
        public XElement? IndexScanEl;
        public XElement? MergeEl;
        public List<XElement>? OrderByColumns;
        public List<XElement>? HashKeysBuild;
        public List<XElement>? HashKeysProbe;
        public List<XElement>? OuterReferences;
        public List<XElement>? OuterJoinColumns;
        public List<XElement>? InnerJoinColumns;
        public List<XElement>? SeekKeys;
        public List<XElement>? SeekPredicates;
        public List<XElement>? Predicates;
        public List<XElement>? Residuals;
        public List<XElement>? DefinedValues;
        public List<XElement>? ConstantScans;
        public List<XElement>? UserDefinedFunctions;
        public List<XElement>? RemoteElements;
    }

    private sealed class RuntimeStats
    {
        public bool HasActualStats;
        public bool HasActualRowsRead;
        public double? ActualRows;
        public double? ActualExecs;
        public double? ActualRowsRead;
        public double? ActualElapsedMs;
        public double? ActualCpuMs;
        public double? ActualLogicalReads;
        public double ActualRebinds;
        public double ActualRewinds;
        public double UdfElapsedMs;
        public double UdfCpuMs;
        public string? ActualExecMode;
        public JsonObject? ThreadSkew;
        public List<PlanThreadStat> PerThreadStats { get; } = [];
    }

    private sealed class ThreadAccumulator
    {
        public double RowsSum;
        public double ExecsSum;
        public double RowsReadSum;
        public double ElapsedMax;
        public bool HasElapsed;
        public double CpuSum;
        public bool HasCpu;
        public double ReadsSum;
        public bool HasReads;
        public double PhysicalReads;
        public double LobReads;
        public int WorkerCount;
        public double WorkerTotal;
        public double WorkerMax = double.MinValue;
        public double WorkerMin = double.MaxValue;
    }

    internal static WalkResult Walk(
        XElement relop,
        int? parentId,
        PlanNodeInfo? parentNode,
        int depth,
        PlanStatementContext ctx,
        List<JsonObject> operators,
        List<string> tree,
        IssueSink issue)
    {
        var nodeId = IntAttr(relop, "NodeId");
        var physical = Attr(relop, "PhysicalOp") ?? "?";
        var logical = Attr(relop, "LogicalOp");
        var subtree = Dbl(relop, "EstimatedTotalSubtreeCost") ?? 0;
        var parts = CollectRelOpParts(relop);
        var own = Math.Max(0, subtree - parts.ChildRelOps.Sum(c => Dbl(c, "EstimatedTotalSubtreeCost") ?? 0));
        double? pct = ctx.EstimatedCost > 0 ? Math.Round(own / ctx.EstimatedCost * 100, 1) : null;
        var estExecs = Dbl(relop, "EstimateRebinds") is { } rb ? Round(rb + (Dbl(relop, "EstimateRewinds") ?? 0) + 1) : null;

        var o = new JsonObject
        {
            ["nodeId"] = nodeId,
            ["parentNodeId"] = parentId,
            ["depth"] = depth,
            ["physicalOp"] = physical,
            ["logicalOp"] = logical,
        };

        var objMeta = ExtractObjectMetadata(parts.ObjectEl, o);
        PopulateEstimatedFields(relop, o, subtree, pct, estExecs);
        var rt = ExtractRuntimeInfo(relop, o);
        var opMeta = PopulateOperatorMetadata(relop, parts, o);

        var nodeInfo = BuildPlanNodeInfo(relop, nodeId, parentNode, physical, logical, subtree, pct, objMeta, rt, parts, opMeta);
        parentNode?.Children.Add(nodeInfo);

        if (relop.Element(Ns + "Warnings") is { } warnEl)
        {
            o["warnings"] = WarningsToJson(warnEl);
            foreach (var wi in WarningIssues(warnEl))
                issue(wi.Severity, wi.Kind, $"Node {nodeId} {physical}: {wi.Message}", nodeId, NodeData(nodeInfo, wi.Data));
        }

        EvaluateInlineNodeHeuristics(nodeInfo, ctx, relop, parts, rt.ThreadSkew, issue);
        operators.Add(o);

        // Reserve this node's tree slot in pre-order, then recurse so selfCpuMs/selfElapsedMs can be computed.
        var treeIndex = tree.Count;
        tree.Add("");

        var childResults = new List<WalkResult>(parts.ChildRelOps.Count);
        foreach (var child in parts.ChildRelOps)
            childResults.Add(Walk(child, nodeId, nodeInfo, depth + 1, ctx, operators, tree, issue));

        var (subtreeElapsedMs, subtreeCpuMs, subtreeReads) = ComputeSelfMetrics(nodeInfo, o, childResults);
        tree[treeIndex] = FormatTreeLine(nodeInfo, depth, estExecs, o["warnings"] is not null || rt.ThreadSkew is not null);

        return new WalkResult(nodeInfo, subtreeElapsedMs, subtreeCpuMs, subtreeReads);
    }

    private static ObjectMetadata ExtractObjectMetadata(XElement? objEl, JsonObject o)
    {
        if (objEl is null) return default;
        var dbName = Attr(objEl, "Database") is { } d ? Plain(d) : null;
        var schemaName = Attr(objEl, "Schema") is { } sc ? Plain(sc) : null;
        var tableName = Attr(objEl, "Table") is { } tb ? Plain(tb) : null;
        var table = string.IsNullOrEmpty(schemaName) ? (tableName ?? "")
            : string.IsNullOrEmpty(tableName) ? schemaName : $"{schemaName}.{tableName}";
        var objectName = table + (Attr(objEl, "Index") is { } ix ? "." + Plain(ix) : "");
        o["object"] = objectName;
        var alias = Attr(objEl, "Alias") is { } a ? Plain(a) : null;
        AddIfNotNull(o, "alias", alias);
        return new ObjectMetadata(dbName, schemaName, tableName, objectName, alias);
    }

    private static void PopulateEstimatedFields(XElement relop, JsonObject o, double subtree, double? pct, double? estExecs)
    {
        o["estimatedRows"] = Round(Dbl(relop, "EstimateRows"));
        AddIfNotNull(o, "estimatedRowsRead", Round(Dbl(relop, "EstimatedRowsRead")));
        AddIfNotNull(o, "estimatedExecutions", estExecs);
        o["estimatedSubtreeCost"] = Round(subtree);
        o["costPercent"] = pct;
        AddIfNotNull(o, "parallel", Attr(relop, "Parallel") is "1" or "true" ? true : null);
        AddIfNotNull(o, "executionMode", Attr(relop, "EstimatedExecutionMode"));
    }

    private static OperatorMetadata PopulateOperatorMetadata(XElement relop, RelOpParts parts, JsonObject o)
    {
        var outCols = OutputColumnList(relop);
        if (outCols.Count > 0) o["outputColumns"] = Json.Strings(outCols);
        if (parts.OrderByColumns is { Count: > 0 })
            o["orderBy"] = Json.Strings(SortColumnList(parts.OrderByColumns));
        AddColList(o, "hashKeysBuild", parts.HashKeysBuild);
        AddColList(o, "hashKeysProbe", parts.HashKeysProbe);

        var outerRefList = ExtractDistinctColumns(parts.OuterReferences);
        if (outerRefList.Count > 0) o["outerReferences"] = Json.Strings(outerRefList);
        AddColList(o, "outerJoinColumns", parts.OuterJoinColumns);
        AddColList(o, "innerJoinColumns", parts.InnerJoinColumns);

        var seek = ExtractSeekPredicate(parts.SeekKeys, parts.SeekPredicates);
        var predicate = FirstScalarString(parts.Predicates);
        var residual = JoinDistinctScalars(parts.Residuals, " AND ");
        if (seek.Length > 0) o["seekPredicate"] = Clip(seek, 1000);
        if (predicate is not null) o["predicate"] = Clip(predicate, 1000);
        if (residual.Length > 0 && residual != predicate) o["residualPredicate"] = Clip(residual, 1000);

        var definedValues = JoinAllScalars(parts.DefinedValues, desc: false);
        var constantScanValues = JoinAllScalars(parts.ConstantScans, desc: true);
        var warnEl = relop.Element(Ns + "Warnings");
        var hasSpillWarning = warnEl is not null && warnEl.Elements().Any(e => SpillWarningNames.Contains(e.Name.LocalName));

        var outputColNames = OutputColumns(relop);
        return new OperatorMetadata(
            predicate,
            seek.Length > 0 ? seek : null,
            outputColNames.Length > 0 ? outputColNames : null,
            definedValues.Length > 0 ? definedValues : null,
            constantScanValues.Length > 0 ? constantScanValues : null,
            outerRefList.Count > 0 ? string.Join(", ", outerRefList) : null,
            hasSpillWarning);
    }

    private static PlanNodeInfo BuildPlanNodeInfo(
        XElement relop,
        int? nodeId,
        PlanNodeInfo? parentNode,
        string physical,
        string? logical,
        double subtree,
        double? pct,
        ObjectMetadata objMeta,
        RuntimeStats rt,
        RelOpParts parts,
        OperatorMetadata opMeta)
    {
        var info = new PlanNodeInfo
        {
            NodeId = nodeId,
            Parent = parentNode,
            PhysicalOp = physical,
            LogicalOp = logical,
            DatabaseName = objMeta.Database,
            SchemaName = objMeta.Schema,
            TableName = objMeta.Table,
            ObjectName = objMeta.ObjectName,
            Alias = objMeta.Alias,
            EstimatedRows = Dbl(relop, "EstimateRows"),
            EstimateRowsWithoutRowGoal = Dbl(relop, "EstimateRowsWithoutRowGoal"),
            EstimatedRowsRead = Dbl(relop, "EstimatedRowsRead"),
            TableCardinality = Dbl(relop, "TableCardinality"),
            HasTableCardinality = relop.Attribute("TableCardinality") is not null,
            EstimatedSubtreeCost = subtree,
            CostPercent = pct,
            EstimateRebinds = Dbl(relop, "EstimateRebinds") ?? 0,
            EstimateRewinds = Dbl(relop, "EstimateRewinds") ?? 0,
            ExecutionMode = Attr(relop, "EstimatedExecutionMode"),
            ActualExecutionMode = rt.ActualExecMode,
            Lookup = IsTrueAttr(parts.IndexScanEl, "Lookup"),
            Ordered = IsTrueAttr(parts.IndexScanEl, "Ordered"),
            ManyToMany = IsTrueAttr(parts.MergeEl, "ManyToMany"),
            IsAdaptive = IsTrueAttr(relop, "IsAdaptive"),
            ActualJoinType = Attr(relop, "ActualJoinType"),
            HasActualStats = rt.HasActualStats,
            ActualRows = rt.ActualRows,
            ActualExecutions = rt.ActualExecs,
            ActualRowsRead = rt.ActualRowsRead,
            HasActualRowsRead = rt.HasActualRowsRead,
            ActualElapsedMs = rt.ActualElapsedMs,
            ActualCpuMs = rt.ActualCpuMs,
            ActualLogicalReads = rt.ActualLogicalReads,
            ActualRebinds = rt.ActualRebinds,
            ActualRewinds = rt.ActualRewinds,
            UdfElapsedMs = rt.UdfElapsedMs,
            UdfCpuMs = rt.UdfCpuMs,
            Predicate = opMeta.Predicate,
            SeekPredicate = opMeta.SeekPredicate,
            OutputColumns = opMeta.OutputColumns,
            DefinedValues = opMeta.DefinedValues,
            ConstantScanValues = opMeta.ConstantScanValues,
            OuterReferences = opMeta.OuterReferences,
            HasSpillWarning = opMeta.HasSpillWarning,
        };
        info.PerThreadStats.AddRange(rt.PerThreadStats);
        return info;
    }

    private static RuntimeStats ExtractRuntimeInfo(XElement relop, JsonObject o)
    {
        var rt = new RuntimeStats();
        if (relop.Element(Ns + "RunTimeInformation") is not { } rti) return rt;

        rt.HasActualStats = true;
        var acc = new ThreadAccumulator();
        foreach (var t in rti.Elements(Ns + "RunTimeCountersPerThread"))
            AccumulateThreadRow(t, rt, acc);

        WriteRuntimeJson(rt, acc, o);
        return rt;
    }

    private static void AccumulateThreadRow(XElement t, RuntimeStats rt, ThreadAccumulator acc)
    {
        var tid = IntAttr(t, "Thread") ?? 0;
        var tr = Dbl(t, "ActualRows") ?? 0;
        var te = Dbl(t, "ActualExecutions") ?? 0;
        acc.RowsSum += tr;
        acc.ExecsSum += te;
        rt.ActualRebinds += Dbl(t, "ActualRebinds") ?? 0;
        rt.ActualRewinds += Dbl(t, "ActualRewinds") ?? 0;
        rt.UdfElapsedMs += Dbl(t, "ActualUdfElapsedms") ?? 0;
        rt.UdfCpuMs += Dbl(t, "ActualUdfCPUms") ?? 0;
        rt.PerThreadStats.Add(new PlanThreadStat(tid, tr, te));

        if (Dbl(t, "ActualRowsRead") is { } rr)
        {
            rt.HasActualRowsRead = true;
            acc.RowsReadSum += rr;
        }
        if (Dbl(t, "ActualElapsedms") is { } el)
        {
            if (!acc.HasElapsed || el > acc.ElapsedMax) acc.ElapsedMax = el;
            acc.HasElapsed = true;
        }
        if (Dbl(t, "ActualCPUms") is { } cpu)
        {
            acc.HasCpu = true;
            acc.CpuSum += cpu;
        }
        if (Dbl(t, "ActualLogicalReads") is { } lr)
        {
            acc.HasReads = true;
            acc.ReadsSum += lr;
        }
        acc.PhysicalReads += Dbl(t, "ActualPhysicalReads") ?? 0;
        acc.LobReads += Dbl(t, "ActualLobLogicalReads") ?? 0;
        if (rt.ActualExecMode is null && Attr(t, "ActualExecutionMode") is { Length: > 0 } aem)
            rt.ActualExecMode = aem;

        if (tid <= 0) return;
        acc.WorkerCount++;
        acc.WorkerTotal += tr;
        if (tr > acc.WorkerMax) acc.WorkerMax = tr;
        if (tr < acc.WorkerMin) acc.WorkerMin = tr;
    }

    private static void WriteRuntimeJson(RuntimeStats rt, ThreadAccumulator acc, JsonObject o)
    {
        rt.ActualRows = acc.RowsSum;
        rt.ActualExecs = acc.ExecsSum;
        o["actualRows"] = rt.ActualRows;
        o["actualExecutions"] = rt.ActualExecs;
        if (rt.HasActualRowsRead)
        {
            rt.ActualRowsRead = acc.RowsReadSum;
            o["actualRowsRead"] = rt.ActualRowsRead;
        }
        if (acc.HasElapsed)
        {
            rt.ActualElapsedMs = acc.ElapsedMax;
            o["actualElapsedMs"] = rt.ActualElapsedMs;
        }
        if (acc.HasCpu)
        {
            rt.ActualCpuMs = acc.CpuSum;
            o["actualCpuMs"] = rt.ActualCpuMs;
        }
        if (acc.HasReads)
        {
            rt.ActualLogicalReads = acc.ReadsSum;
            o["actualLogicalReads"] = rt.ActualLogicalReads;
        }
        if (acc.PhysicalReads > 0) o["actualPhysicalReads"] = acc.PhysicalReads;
        if (acc.LobReads > 0) o["actualLobLogicalReads"] = acc.LobReads;
        AddIfNotNull(o, "actualExecutionMode", rt.ActualExecMode);

        rt.ThreadSkew = DetectThreadSkew(acc);
        if (rt.ThreadSkew is not null) o["threadSkew"] = rt.ThreadSkew;
    }

    private static JsonObject? DetectThreadSkew(ThreadAccumulator acc)
    {
        // Detect uneven row distribution across parallel worker threads (Thread > 0).
        if (acc.WorkerCount < 2) return null;
        var avg = acc.WorkerTotal / acc.WorkerCount;
        var maxPct = acc.WorkerTotal > 0 ? Math.Round(acc.WorkerMax / acc.WorkerTotal * 100, 1) : 0;
        if (acc.WorkerTotal < Thresholds.ParallelSkewMinRows
            || acc.WorkerMax < avg * Thresholds.ParallelSkewRatio
            || maxPct < Thresholds.ParallelSkewMinSharePct)
        {
            return null;
        }
        return new JsonObject
        {
            ["threads"] = acc.WorkerCount,
            ["totalRows"] = acc.WorkerTotal,
            ["maxThreadRows"] = acc.WorkerMax,
            ["minThreadRows"] = acc.WorkerMin,
            ["maxThreadPct"] = maxPct,
        };
    }

    private static void EvaluateInlineNodeHeuristics(
        PlanNodeInfo node,
        PlanStatementContext ctx,
        XElement relop,
        RelOpParts parts,
        JsonObject? threadSkew,
        IssueSink issue)
    {
        var label = NodeLabel(node);
        CheckImplicitConversion(node, label, issue);
        CheckLookup(node, label, issue);
        CheckScan(node, ctx, label, issue);
        CheckSort(node, parts, label, issue);
        CheckCardinalityMisestimate(node, label, issue);
        CheckThreadSkew(node, label, threadSkew, issue);
        CheckScalarUdfs(node, parts, label, issue);
        CheckTableVariable(node, ctx, label, issue);
        CheckSpecialOperators(node, relop, parts, label, issue);
    }

    private static void CheckImplicitConversion(PlanNodeInfo node, string label, IssueSink issue)
    {
        var predicate = node.Predicate;
        var seek = node.SeekPredicate ?? "";
        if (predicate is null && seek.Length == 0) return;

        var scanIdentity = node.GetScanIdentity();
        var hasPredicateConvert = predicate is not null && ShowPlanPredicateAnalyzer.ConvertImplicitWrapsColumn(predicate, scanIdentity);
        var hasSeekConvert = seek.Length > 0 && ShowPlanPredicateAnalyzer.ConvertImplicitWrapsColumn(seek, scanIdentity);
        if (!hasPredicateConvert && !hasSeekConvert) return;

        issue("medium", "implicit_conversion", $"{label}: CONVERT_IMPLICIT in a predicate can prevent index seeks and skew estimates.", node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = ConvertExpression(predicate ?? "") ?? ConvertExpression(seek) ?? Clip(predicate ?? seek, 300) }));
    }

    private static void CheckLookup(PlanNodeInfo node, string label, IssueSink issue)
    {
        if (node.PhysicalOp == "RID Lookup")
        {
            issue("medium", "rid_lookup", $"{label}: RID lookup on a heap table (no clustered index); add a clustered index or make the nonclustered index covering.", node.NodeId,
                NodeData(node, new JsonObject { ["evidence"] = node.OutputColumns is { Length: > 0 } rcols ? "output columns: " + rcols : null }));
            return;
        }
        if (node.PhysicalOp != "Key Lookup") return;
        if (node.CostPercent is not >= Thresholds.LookupMinCostPct && node.ActualExecutions is not >= Thresholds.LookupMinActualExecutions) return;

        var filteredNote = node.HasActualStats && node.ActualExecutions is > 0 && node.ActualRows is not null
            && node.ActualRows.Value < node.ActualExecutions.Value && node.Predicate is not null
            ? $" (residual predicate filtered {node.ActualExecutions.Value - node.ActualRows.Value:0} rows)"
            : "";
        issue("medium", "lookup", $"{label}: lookup costs {node.CostPercent}% / {node.ActualExecutions ?? 0} executions{filteredNote}; consider a covering index (INCLUDE columns).", node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = node.OutputColumns is { Length: > 0 } cols ? "output columns: " + cols : null }));
    }

    private static void CheckScan(PlanNodeInfo node, PlanStatementContext ctx, string label, IssueSink issue)
    {
        if (node.PhysicalOp is not ("Table Scan" or "Clustered Index Scan" or "Index Scan")) return;
        if (node.HasActualStats && (node.ActualExecutions ?? 0) == 0) return;

        var rowsRead = node.EstimatedRowsRead ?? node.TableCardinality ?? node.EstimatedRows ?? 0;
        if (node.CostPercent is not >= Thresholds.ScanMinCostPct) return;
        if (ctx.EstimatedCost < Thresholds.ScanMinStatementCost && rowsRead < Thresholds.ScanMinRowsRead) return;

        var hasRealPredicate = node.Predicate is not null && !ShowPlanPredicateAnalyzer.IsProbeOnly(node.Predicate);
        var scanShare = node.HasActualStats && ctx.StatementElapsedMs is > 0 && node.ActualElapsedMs is > 0
            ? node.ActualElapsedMs.Value / ctx.StatementElapsedMs.Value * 100
            : (node.CostPercent ?? 0);
        var scanSeverity = scanShare >= 90 || (scanShare >= 50 && ShowPlanRules.HasSignificantIoWaits(ctx.WaitStats)) ? "high" : "medium";
        issue(scanSeverity, "scan", $"{label}: scan accounts for {node.CostPercent}% of the statement cost{(hasRealPredicate ? " and filters rows with a residual predicate; an index on the predicate columns may help" : "")}.", node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = hasRealPredicate ? "predicate: " + Clip(node.Predicate!, 280) : null, ["estimatedRowsRead"] = Round(rowsRead) }));
    }

    private static void CheckSort(PlanNodeInfo node, RelOpParts parts, string label, IssueSink issue)
    {
        if (node.PhysicalOp is not "Sort" || node.CostPercent is not >= Thresholds.SortMinCostPct) return;
        issue("info", "sort", $"{label}: sort accounts for {node.CostPercent}% of the statement cost; an index providing the order may help.", node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = SortColumns(parts.OrderByColumns) is { Length: > 0 } sc ? "order by: " + sc : null }));
    }

    private static void CheckCardinalityMisestimate(PlanNodeInfo node, string label, IssueSink issue)
    {
        if (node.ActualRows is null || node.ActualExecutions is not > 0 || node.EstimatedRows is null) return;
        var actualPerExec = node.ActualRows.Value / node.ActualExecutions.Value;
        var hi = Math.Max(actualPerExec, node.EstimatedRows.Value);
        var lo = Math.Max(Math.Min(actualPerExec, node.EstimatedRows.Value), 1);
        if (hi < Thresholds.CardinalityMisestimateMinRows || hi / lo < Thresholds.CardinalityMisestimateRatio) return;

        issue("medium", "cardinality_misestimate", $"{label}: estimated {Round(node.EstimatedRows)} rows per execution but actual {Round(actualPerExec)} ({hi / lo:0}x off). Check statistics, parameter sniffing or predicates the optimizer cannot estimate.", node.NodeId,
            NodeData(node, new JsonObject { ["actualRowsPerExecution"] = Round(actualPerExec), ["misestimateFactor"] = Math.Round(hi / lo, 1) }));
    }

    private static void CheckThreadSkew(PlanNodeInfo node, string label, JsonObject? threadSkew, IssueSink issue)
    {
        if (threadSkew is null) return;
        var maxPct = threadSkew["maxThreadPct"]!.GetValue<double>();
        var maxRows = threadSkew["maxThreadRows"]!.GetValue<double>();
        var total = threadSkew["totalRows"]!.GetValue<double>();
        var threadsCount = threadSkew["threads"]!.GetValue<int>();
        var isBatchSortByDesign = node.PhysicalOp == "Sort"
            && string.Equals(node.ActualExecutionMode ?? node.ExecutionMode, "Batch", StringComparison.OrdinalIgnoreCase)
            && node.Parent?.PhysicalOp != "Window Aggregate";
        var skewSeverity = isBatchSortByDesign ? "info" : "medium";
        var skewNote = isBatchSortByDesign ? " (batch mode Sort outputs on a single thread by design)" : "";
        issue(skewSeverity, "parallel_skew", $"{label}: parallel thread skew ({maxPct:0.#}% of {total:0} rows processed by 1 of {threadsCount} threads){skewNote}.", node.NodeId,
            NodeData(node, new JsonObject
            {
                ["threads"] = threadsCount,
                ["maxThreadRows"] = maxRows,
                ["maxThreadPct"] = maxPct,
                ["evidence"] = $"{maxRows:0}/{total:0} rows ({maxPct:0.#}%) on 1/{threadsCount} threads",
            }));
    }

    private static void CheckScalarUdfs(PlanNodeInfo node, RelOpParts parts, string label, IssueSink issue)
    {
        if (parts.UserDefinedFunctions is null) return;
        // Non-inlined scalar UDFs (one call per row, serial plan).
        foreach (var fn in parts.UserDefinedFunctions.Select(e => Attr(e, "FunctionName")).OfType<string>()
                     .Select(Data.SqlText.StripBrackets).Distinct())
        {
            issue("high", "scalar_udf", $"{label}: scalar function {fn} is called per row (not inlined).", node.NodeId,
                NodeData(node, new JsonObject { ["evidence"] = fn, ["function"] = fn }));
        }
    }

    private static void CheckTableVariable(PlanNodeInfo node, PlanStatementContext ctx, string label, IssueSink issue)
    {
        if (!node.IsTableVariable) return;
        var isMod = ctx.StatementType is "INSERT" or "UPDATE" or "DELETE" or "MERGE"
            && (node.PhysicalOp.Contains("Insert", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Update", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Delete", StringComparison.OrdinalIgnoreCase)
                || node.PhysicalOp.Contains("Merge", StringComparison.OrdinalIgnoreCase));
        issue(isMod ? "high" : "medium", "table_variable",
            isMod
                ? $"{label}: modifying a table variable forces the entire plan to run single-threaded; use a #temp table instead."
                : $"{label}: table variable (no statistics; estimates are fixed or low).",
            node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = node.TableName, ["modifiesTableVariable"] = isMod ? true : null }));
    }

    private static void CheckSpecialOperators(PlanNodeInfo node, XElement relop, RelOpParts parts, string label, IssueSink issue)
    {
        if (node.PhysicalOp == "Index Spool" && node.LogicalOp == "Eager Spool")
        {
            var (spoolTable, spoolIndex) = SpoolIndex(relop);
            issue("high", "eager_index_spool", $"{label}: the optimizer builds a temporary index on every execution; create a real index instead.", node.NodeId,
                NodeData(node, new JsonObject { ["object"] = spoolTable ?? node.ObjectName, ["evidence"] = spoolIndex }));
        }
        if (node.PhysicalOp == "Table-valued function" && parts.ObjectEl is not null
            && !(string.IsNullOrEmpty(node.DatabaseName) && string.IsNullOrEmpty(node.SchemaName))
            && !string.Equals(node.SchemaName, "sys", StringComparison.OrdinalIgnoreCase))
        {
            issue("medium", "multi_statement_tvf", $"{label}: multi-statement table-valued function (fixed estimates, runs as a black box).", node.NodeId, NodeData(node));
        }
        if (RemoteOps.Contains(node.PhysicalOp))
        {
            issue("medium", "remote_query", $"{label}: remote operator (linked server).", node.NodeId,
                NodeData(node, new JsonObject
                {
                    ["evidence"] = parts.RemoteElements?
                        .Select(e => Attr(e, "RemoteQuery") ?? Attr(e, "RemoteSource")).FirstOrDefault(x => x is not null),
                }));
        }
    }

    private static (double? SubtreeElapsedMs, double? SubtreeCpuMs, double SubtreeReads) ComputeSelfMetrics(
        PlanNodeInfo node,
        JsonObject o,
        List<WalkResult> childResults)
    {
        // Row mode ActualElapsedms / ActualCPUms are cumulative over the subtree; Batch mode values are operator-only.
        var isBatch = string.Equals(node.ActualExecutionMode, "Batch", StringComparison.OrdinalIgnoreCase);
        var (subtreeElapsedMs, selfElapsedMs) = ComputeSelfDimension(
            node.ActualElapsedMs, isBatch, childResults.Select(c => c.SubtreeElapsedMs));
        if (selfElapsedMs is not null)
        {
            o["selfElapsedMs"] = Round(selfElapsedMs);
            node.SelfElapsedMs = selfElapsedMs;
        }

        var (subtreeCpuMs, selfCpuMs) = ComputeSelfDimension(
            node.ActualCpuMs, isBatch, childResults.Select(c => c.SubtreeCpuMs));
        if (selfCpuMs is not null)
        {
            o["selfCpuMs"] = Round(selfCpuMs);
            node.SelfCpuMs = selfCpuMs;
        }

        var subtreeReads = (node.ActualLogicalReads ?? 0) + childResults.Sum(c => c.SubtreeReads);
        node.SubtreeReads = subtreeReads;
        return (subtreeElapsedMs, subtreeCpuMs, subtreeReads);
    }

    private static (double? Subtree, double? Self) ComputeSelfDimension(
        double? nodeValue,
        bool isBatch,
        IEnumerable<double?> childValues)
    {
        double childSum = 0;
        var hasAnyChild = false;
        foreach (var v in childValues)
        {
            if (v is not { } value) continue;
            childSum += value;
            hasAnyChild = true;
        }
        if (nodeValue is not { } current)
            return (hasAnyChild ? childSum : null, null);

        var self = isBatch ? current : Math.Max(0, current - childSum);
        var subtree = isBatch ? current + childSum : current;
        return (subtree, self);
    }

    private static string FormatTreeLine(PlanNodeInfo node, int depth, double? estExecs, bool hasWarningOrSkew)
    {
        var line = new StringBuilder(new string(' ', depth * 2));
        line.Append('#').Append(node.NodeId).Append(' ').Append(node.PhysicalOp);
        if (node.LogicalOp is not null && node.LogicalOp != node.PhysicalOp) line.Append(" (").Append(node.LogicalOp).Append(')');
        if (node.ObjectName is not null) line.Append(" [").Append(node.ObjectName).Append(']');
        if (node.CostPercent is not null) line.Append(" cost=").Append(node.CostPercent.Value.ToString("0.#", CultureInfo.InvariantCulture)).Append('%');
        line.Append(" estRows=").Append(Round(node.EstimatedRows)?.ToString(CultureInfo.InvariantCulture));
        if (node.ActualRows is not null) line.Append(" actRows=").Append(node.ActualRows.Value.ToString(CultureInfo.InvariantCulture));
        if (node.ActualExecutions is not null && node.ActualExecutions.Value != 1) line.Append(" execs=").Append(node.ActualExecutions.Value.ToString(CultureInfo.InvariantCulture));
        else if (node.ActualExecutions is null && estExecs is > 1) line.Append(" estExecs=").Append(estExecs.Value.ToString(CultureInfo.InvariantCulture));
        if (node.ActualRowsRead is not null && node.ActualRowsRead != node.ActualRows) line.Append(" rowsRead=").Append(node.ActualRowsRead.Value.ToString(CultureInfo.InvariantCulture));
        if (node.ActualLogicalReads is > 0) line.Append(" reads=").Append(node.ActualLogicalReads.Value.ToString(CultureInfo.InvariantCulture));
        if (node.SelfCpuMs is > 0) line.Append(" selfCpu=").Append(Round(node.SelfCpuMs)!.Value.ToString(CultureInfo.InvariantCulture)).Append("ms");
        if (node.SelfElapsedMs is > 0) line.Append(" selfMs=").Append(Round(node.SelfElapsedMs)!.Value.ToString(CultureInfo.InvariantCulture)).Append("ms");
        if (hasWarningOrSkew) line.Append(" ⚠");
        return line.ToString();
    }

    internal sealed record WarningIssue(string Severity, string Kind, string Message, JsonObject? Data = null);

    internal static IEnumerable<WarningIssue> WarningIssues(XElement warnings)
    {
        foreach (var a in warnings.Attributes().Where(a => a.Value is "1" or "true"))
            yield return MapWarningAttribute(a.Name.LocalName);

        foreach (var e in warnings.Elements())
            yield return MapWarningElement(e);
    }

    private static WarningIssue MapWarningAttribute(string name) => name switch
    {
        "NoJoinPredicate" => new("high", "no_join_predicate", "Join without a join predicate (possible cartesian product).", new JsonObject { ["evidence"] = "NoJoinPredicate" }),
        "UnmatchedIndexes" => new("info", "unmatched_indexes", "Filtered indexes could not be used because of parameterization."),
        _ => new("info", Json.CamelCase(name), $"Warning: {name}.", new JsonObject { ["evidence"] = name }),
    };

    private static WarningIssue MapWarningElement(XElement e)
    {
        var name = e.Name.LocalName;
        return name switch
        {
            "SpillToTempDb" or "HashSpillDetails" or "SortSpillDetails" or "ExchangeSpillDetails" or "SpillOccurred" =>
                new("high", "spill", $"Operator spilled to tempdb ({name}{(Attr(e, "SpillLevel") is { } lvl ? $", level {lvl}" : "")}); memory grant too small or estimate too low.",
                    new JsonObject { ["evidence"] = name, ["spillLevel"] = Dbl(e, "SpillLevel"), ["spilledThreads"] = Dbl(e, "SpilledThreadCount"), ["writesToTempDb"] = Dbl(e, "WritesToTempDb") }),
            "ColumnsWithNoStatistics" =>
                ColumnWarning(e, "missing_statistics", "Columns without statistics: "),
            "ColumnsWithStaleStatistics" =>
                ColumnWarning(e, "stale_statistics", "Columns with stale statistics: "),
            "PlanAffectingConvert" =>
                new(Attr(e, "ConvertIssue") == "Seek Plan" ? "high" : "medium", "implicit_conversion",
                    $"Type conversion may affect {Attr(e, "ConvertIssue")}: {Attr(e, "Expression")}",
                    new JsonObject { ["evidence"] = Attr(e, "Expression"), ["convertIssue"] = Attr(e, "ConvertIssue") }),
            "MemoryGrantWarning" =>
                new("medium", "memory_grant", $"{Attr(e, "GrantWarningKind")}: requested {Attr(e, "RequestedMemory")} KB, granted {Attr(e, "GrantedMemory")} KB, used {Attr(e, "MaxUsedMemory")} KB.",
                    new JsonObject { ["evidence"] = Attr(e, "GrantWarningKind"), ["requestedKb"] = Dbl(e, "RequestedMemory"), ["grantedKb"] = Dbl(e, "GrantedMemory"), ["usedKb"] = Dbl(e, "MaxUsedMemory") }),
            "Wait" =>
                new("info", "wait", $"Waited {Attr(e, "WaitTime")} ms on {Attr(e, "WaitType")}.",
                    new JsonObject { ["evidence"] = Attr(e, "WaitType"), ["waitMs"] = Dbl(e, "WaitTime") }),
            _ => new("info", Json.CamelCase(name), $"Warning: {name}.", new JsonObject { ["evidence"] = name }),
        };
    }

    private static WarningIssue ColumnWarning(XElement e, string kind, string prefix)
    {
        var cols = JoinWarningColumns(e);
        return new("medium", kind, prefix + cols, new JsonObject { ["evidence"] = cols });
    }

    private static string JoinWarningColumns(XElement e) =>
        string.Join(", ", e.Elements(Ns + "ColumnReference").Select(ColumnRef));

    internal static JsonObject WarningsToJson(XElement warnings)
    {
        var o = new JsonObject();
        foreach (var a in warnings.Attributes()) o[Json.CamelCase(a.Name.LocalName)] = a.Value is "1" or "true" ? true : a.Value;
        foreach (var group in warnings.Elements().GroupBy(e => e.Name.LocalName))
        {
            var items = group.Select(e =>
            {
                var refs = e.Elements(Ns + "ColumnReference").ToList();
                var attrs = AttributesToJson(e);
                if (refs.Count > 0) attrs["columns"] = Json.Strings(refs.Select(ColumnRef));
                return (JsonNode?)attrs;
            }).ToList();
            o[Json.CamelCase(group.Key)] = Json.Array(items);
        }
        return o;
    }

    internal static string ExtractSeekPredicate(List<XElement>? seekKeysList, List<XElement>? seekPredicatesList = null)
    {
        if (seekKeysList is { Count: > 0 })
        {
            var groups = seekKeysList.Take(6)
                .Select(FormatSeekKey)
                .Where(g => g.Length > 0)
                .ToList();
            if (groups.Count > 0)
            {
                var distinct = groups.Distinct().ToList();
                var text = distinct.Count == 1 ? distinct[0] : string.Join(" OR ", distinct.Select(g => $"({g})"));
                if (seekKeysList.Count > 6) text += $" OR ... (+{seekKeysList.Count - 6} more)";
                return text;
            }
        }

        // Fallback for older / non-standard seek structures.
        if (seekPredicatesList is not { Count: > 0 }) return "";
        return string.Join(" AND ", seekPredicatesList
            .SelectMany(e => e.Descendants(Ns + "ScalarOperator").Where(x => x.Attribute("ScalarString") is not null).Take(4))
            .Select(e => Attr(e, "ScalarString")!).Distinct());
    }

    private static string FormatSeekKey(XElement sk)
    {
        var parts = new List<string>();
        foreach (var child in sk.Elements())
        {
            if (child.Name.LocalName is "Prefix" or "StartRange" or "EndRange")
            {
                var op = ScanTypeOperator(Attr(child, "ScanType"));
                var cols = child.Element(Ns + "RangeColumns")?.Elements(Ns + "ColumnReference").Select(ShortColumnRef).ToList() ?? [];
                var exprs = child.Element(Ns + "RangeExpressions")?.Elements(Ns + "ScalarOperator").Select(e => Attr(e, "ScalarString") ?? "").ToList() ?? [];
                var count = Math.Min(cols.Count, exprs.Count);
                for (var i = 0; i < count; i++)
                    parts.Add($"{cols[i]} {op} {exprs[i]}");
            }
            else if (child.Name.LocalName == "IsNotNull")
            {
                foreach (var col in child.Elements(Ns + "ColumnReference"))
                    parts.Add($"{ShortColumnRef(col)} IS NOT NULL");
            }
        }
        return parts.Count > 0 ? string.Join(" AND ", parts) : "";
    }

    private static string ScanTypeOperator(string? scanType) => scanType?.ToUpperInvariant() switch
    {
        "EQ" => "=",
        "GE" => ">=",
        "GT" => ">",
        "LE" => "<=",
        "LT" => "<",
        "NE" => "<>",
        var s when !string.IsNullOrEmpty(s) => s,
        _ => "=",
    };

    /// <summary>The CONVERT_IMPLICIT(...) call inside a predicate (balanced parentheses), or null.</summary>
    internal static string? ConvertExpression(string text)
    {
        var start = text.IndexOf("CONVERT_IMPLICIT(", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        var depth = 0;
        for (var i = start + "CONVERT_IMPLICIT".Length; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return Clip(text[start..(i + 1)], 300);
        }
        return Clip(text[start..], 300);
    }

    /// <summary>Table and CREATE INDEX statement equivalent to what an eager index spool builds (seek columns as keys, output columns as INCLUDE).</summary>
    private static (string? Table, string? Create) SpoolIndex(XElement relop)
    {
        var keys = (relop.Element(Ns + "Spool")?.Elements(Ns + "SeekPredicateNew") ?? [])
            .SelectMany(e => e.Descendants(Ns + "RangeColumns")).SelectMany(e => e.Elements(Ns + "ColumnReference")).ToList();
        if (keys.Count == 0) return (null, null);
        var first = keys[0];
        var schema = Attr(first, "Schema") is { } s ? Plain(s) : null;
        var tableName = Plain(Attr(first, "Table"));
        var table = schema is not null ? $"{schema}.{tableName}" : tableName;
        var quotedTable = schema is not null ? Data.SqlText.Quote(schema, tableName) : Data.SqlText.Quote(tableName);
        var keyCols = keys.Select(c => Plain(Attr(c, "Column"))).Distinct().ToList();
        var include = (relop.Element(Ns + "OutputList")?.Elements(Ns + "ColumnReference") ?? [])
            .Select(c => Plain(Attr(c, "Column"))).Where(c => !keyCols.Contains(c)).Distinct().ToList();
        var create = Data.SqlText.FormatCreateNonClusteredIndex(quotedTable, tableName, keyCols, include);
        return (table, create);
    }

    private static RelOpParts CollectRelOpParts(XElement relop)
    {
        var parts = new RelOpParts();
        var stack = new Stack<XElement>();
        PushChildrenReversed(stack, relop);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (e.Name.LocalName == "RelOp")
            {
                parts.ChildRelOps.Add(e);
                continue;
            }
            AssignRelOpPart(parts, e);
            PushChildrenReversed(stack, e);
        }
        return parts;
    }

    private static void AssignRelOpPart(RelOpParts parts, XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "Object": parts.ObjectEl ??= e; break;
            case "IndexScan" or "TableScan": parts.IndexScanEl ??= e; break;
            case "Merge": parts.MergeEl ??= e; break;
            case "OrderByColumn": (parts.OrderByColumns ??= []).Add(e); break;
            case "HashKeysBuild": (parts.HashKeysBuild ??= []).Add(e); break;
            case "HashKeysProbe": (parts.HashKeysProbe ??= []).Add(e); break;
            case "OuterReferences": (parts.OuterReferences ??= []).Add(e); break;
            case "OuterSideJoinColumns": (parts.OuterJoinColumns ??= []).Add(e); break;
            case "InnerSideJoinColumns": (parts.InnerJoinColumns ??= []).Add(e); break;
            case "SeekKeys": (parts.SeekKeys ??= []).Add(e); break;
            case "SeekPredicates": (parts.SeekPredicates ??= []).Add(e); break;
            case "Predicate": (parts.Predicates ??= []).Add(e); break;
            case "Residual" or "ProbeResidual": (parts.Residuals ??= []).Add(e); break;
            case "DefinedValue": (parts.DefinedValues ??= []).Add(e); break;
            case "ConstantScan": (parts.ConstantScans ??= []).Add(e); break;
            case "UserDefinedFunction": (parts.UserDefinedFunctions ??= []).Add(e); break;
            case "RemoteQuery" or "RemoteScan" or "RemoteRange": (parts.RemoteElements ??= []).Add(e); break;
        }
    }

    private static void PushChildrenReversed(Stack<XElement> stack, XElement parent)
    {
        var child = parent.LastNode;
        while (child is not null)
        {
            if (child is XElement el) stack.Push(el);
            child = child.PreviousNode;
        }
    }

    private static List<string> ExtractDistinctColumns(List<XElement>? elements) =>
        elements is null ? [] :
        [.. elements.SelectMany(e => e.Elements(Ns + "ColumnReference")).Select(ShortColumnRef).Distinct().Take(20)];

    private static string? FirstScalarString(List<XElement>? elements) =>
        elements?.Select(e => e.Element(Ns + "ScalarOperator")).Where(e => e is not null)
            .Select(e => Attr(e!, "ScalarString")).FirstOrDefault(x => x is not null);

    private static string JoinDistinctScalars(List<XElement>? elements, string separator) =>
        elements is null ? "" : string.Join(separator, elements
            .Select(e => e.Element(Ns + "ScalarOperator")).Where(e => e is not null)
            .Select(e => Attr(e!, "ScalarString")).OfType<string>().Distinct());

    private static string JoinAllScalars(List<XElement>? elements, bool desc) =>
        elements is null ? "" : string.Join(", ", elements
            .SelectMany(e => desc ? e.Descendants(Ns + "ScalarOperator") : e.Elements(Ns + "ScalarOperator"))
            .Select(e => Attr(e, "ScalarString"))
            .OfType<string>());

    private static List<string> OutputColumnList(XElement relop) =>
        [.. (relop.Element(Ns + "OutputList")?.Elements(Ns + "ColumnReference") ?? []).Select(ShortColumnRef).Distinct().Take(20)];

    private static string OutputColumns(XElement relop) =>
        string.Join(", ", (relop.Element(Ns + "OutputList")?.Elements(Ns + "ColumnReference") ?? []).Select(c => Plain(Attr(c, "Column"))).Take(20));

    private static List<string> SortColumnList(List<XElement> orderByColumns) =>
        [.. orderByColumns
            .Select(e => (e.Element(Ns + "ColumnReference") is { } c ? ShortColumnRef(c) : "?") + (Attr(e, "Ascending") is "false" or "0" ? " DESC" : ""))
            .Take(10)];

    private static string SortColumns(List<XElement>? orderByColumns) =>
        orderByColumns is not { Count: > 0 } ? "" :
        string.Join(", ", orderByColumns
            .Select(e => (e.Element(Ns + "ColumnReference") is { } c ? Plain(Attr(c, "Column")) : "?") + (Attr(e, "Ascending") is "false" or "0" ? " DESC" : "")).Take(10));

    private static void AddColList(JsonObject target, string key, List<XElement>? elements)
    {
        if (elements is not { Count: > 0 }) return;
        var cols = ExtractDistinctColumns(elements);
        if (cols.Count > 0) target[key] = Json.Strings(cols);
    }

    private static string ShortColumnRef(XElement c)
    {
        var col = Plain(Attr(c, "Column"));
        var prefix = Attr(c, "Alias") ?? Attr(c, "Table");
        return string.IsNullOrEmpty(prefix) ? col : $"{Plain(prefix)}.{col}";
    }

    private static string ColumnRef(XElement c) =>
        string.Join('.', new[] { Attr(c, "Schema"), Attr(c, "Table"), Attr(c, "Column") }.Where(x => x is not null).Select(x => Plain(x!)));

    private static bool IsTrueAttr(XElement? e, string name) => Attr(e, name) is "1" or "true";

    internal static JsonObject AttributesToJson(XElement e)
    {
        var o = new JsonObject();
        foreach (var a in e.Attributes())
        {
            o[Json.CamelCase(a.Name.LocalName)] = double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? JsonValue.Create(d)
                : JsonValue.Create(a.Value);
        }
        return o;
    }

    internal static string? Attr(XElement? e, string name) => e?.Attribute(name)?.Value;

    internal static int? IntAttr(XElement e, string name) =>
        int.TryParse(Attr(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    internal static double? Dbl(XElement e, string name) =>
        double.TryParse(Attr(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    internal static string Plain(string? name) => name is null ? "" : Data.SqlText.Unquote(name);

    internal static void AddIfNotNull(JsonObject o, string key, object? value)
    {
        if (value is not null) o[key] = Json.From(value);
    }
}
