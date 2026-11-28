using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Diagnostics;
using static TsqlInspect.Features.Plans.ShowPlanHelpers;

namespace TsqlInspect.Features.Plans;

/// <summary>
/// Execution plan diagnostic rules ported from Performance Studio (erikdarlingdata/PerformanceStudio).
/// Runs after ShowPlanAnalyzer builds the PlanStatementContext and PlanNodeInfo tree.
/// </summary>
internal static class ShowPlanRules
{
    private static readonly Regex OptimizeForUnknownRegex = new(
        @"OPTIMIZE\s+FOR\s+UNKNOWN",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MaxDop1Regex = new(
        @"MAXDOP\s+1\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MaxDop2Regex = new(
        @"MAXDOP\s+2\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CursorDeclareRegex = new(
        @"\bDECLARE\s+\w+\s+(?:INSENSITIVE\s+|SCROLL\s+)*CURSOR\b(.*?)\bFOR\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private static readonly Regex LocalKeywordRegex = new(
        @"\bLOCAL\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NotInRegex = new(
        @"\bNOT\s+IN\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TopKeywordRegex = new(@"\bTOP\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExistsKeywordRegex = new(@"\bEXISTS\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex InSubqueryRegex = new(@"\bIN\s*\(\s*SELECT\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FastKeywordRegex = new(@"\bFAST\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void EvaluateStatement(PlanStatementContext stmt, IssueSink issue)
    {
        Rule03_SerialPlan(stmt, issue);
        Rule04Stmt_UdfExecution(stmt, issue);
        Rule09_MemoryGrant(stmt, issue);
        Rule20_LocalVariables(stmt, issue);
        Rule27_OptimizeForUnknown(stmt, issue);
        Rule30_MissingIndexQuality(stmt, issue);
        Rule36_DynamicCursor(stmt, issue);
        Rule37_CursorWithoutLocal(stmt, issue);
        Rule38_StandardEditionDop(stmt, issue);
    }

    public static void EvaluateCursorStatement(string? rawStatementText, string? cursorName, string? cursorActualType, IssueSink issue)
    {
        var ctx = new PlanStatementContext
        {
            RawStatementText = rawStatementText,
            CursorName = cursorName,
            CursorActualType = cursorActualType,
        };
        Rule36_DynamicCursor(ctx, issue);
        Rule37_CursorWithoutLocal(ctx, issue);
    }

    public static void EvaluateTree(PlanNodeInfo root, PlanStatementContext stmt, List<JsonObject> existingIssues, IssueSink issue)
    {
        var nodesWithIssues = existingIssues
            .Select(i => i["nodeId"]?.GetValue<int>())
            .OfType<int>()
            .ToHashSet();

        void Emit(string severity, string kind, string message, int? nodeId, JsonObject? data)
        {
            if (nodeId is not null) nodesWithIssues.Add(nodeId.Value);
            issue(severity, kind, message, nodeId, data);
        }

        WalkNodes(root, stmt, nodesWithIssues, Emit);
    }

    private static void WalkNodes(PlanNodeInfo node, PlanStatementContext stmt, HashSet<int> nodesWithIssues, IssueSink issue)
    {
        Rule01_FilterOperator(node, stmt, issue);
        Rule04Node_UdfTiming(node, issue);
        Rule12_NonSargablePredicate(node, issue);
        Rule13_MismatchedDataTypes(node, issue);
        Rule14_LazyTableSpoolRebind(node, issue);
        Rule15_JoinOrClause(node, issue);
        Rule16_NestedLoopsHighExec(node, stmt, issue);
        Rule17_ManyToManyMerge(node, issue);
        Rule24_TopAboveScan(node, issue);
        Rule26_RowGoal(node, stmt, issue);
        Rule28_RowCountSpool(node, stmt, issue);
        Rule32_ScanCardinalityMisestimate(node, stmt, issue);
        Rule33_CeGuessDetection(node, stmt, issue);
        Rule34_BareScan(node, stmt, issue);

        // Rule 35 runs last on this node and only if no other rule flagged it.
        if (node.NodeId is null || !nodesWithIssues.Contains(node.NodeId.Value))
            Rule35_ExpensiveOperator(node, stmt, issue);

        foreach (var child in node.Children)
            WalkNodes(child, stmt, nodesWithIssues, issue);
    }

    // ---- Statement-level rules ----

    private static void Rule03_SerialPlan(PlanStatementContext stmt, IssueSink issue)
    {
        if (string.IsNullOrEmpty(stmt.NonParallelPlanReason)) return;
        if (stmt.EstimatedCost < 1.0) return;
        if (string.Equals(stmt.OptimizationLevel, "TRIVIAL", StringComparison.OrdinalIgnoreCase)) return;
        if (stmt.StatementElapsedMs is 0) return;

        var reason = stmt.NonParallelPlanReason switch
        {
            "MaxDOPSetToOne" => "MAXDOP is set to 1",
            "QueryHintNoParallelSet" => "OPTION (MAXDOP 1) hint forces serial execution",
            "ParallelismDisabledByTraceFlag" => "Parallelism disabled by trace flag",
            "EstimatedDOPIsOne" => "Estimated DOP is 1 (cost below cost threshold for parallelism)",
            "NoParallelPlansInDesktopOrExpressEdition" => "Express/Desktop edition does not support parallelism",
            "NoParallelCreateIndexInNonEnterpriseEdition" => "Parallel index creation requires Enterprise edition",
            "NoParallelPlansDuringUpgrade" => "Parallel plans disabled during upgrade",
            "NoParallelForPDWCompilation" => "Parallel plans not supported for PDW compilation",
            "NoParallelForCloudDBReplication" => "Parallel plans not supported during cloud DB replication",
            "CouldNotGenerateValidParallelPlan" => "Optimizer could not generate a valid parallel plan (e.g. scalar UDF, table variable modification, or MAXDOP 1)",
            "TSQLUserDefinedFunctionsNotParallelizable" => "T-SQL scalar UDF prevents parallelism",
            "CLRUserDefinedFunctionRequiresDataAccess" => "CLR UDF with data access prevents parallelism",
            "NonParallelizableIntrinsicFunction" => "Non-parallelizable intrinsic function in the query",
            "TableVariableTransactionsDoNotSupportParallelNestedTransaction" => "Table variable modification prevents parallelism",
            "UpdatingWritebackVariable" => "Updating a writeback variable prevents parallelism",
            "DMLQueryReturnsOutputToClient" => "DML with OUTPUT clause returning results to client prevents parallelism",
            "MixedSerialAndParallelOnlineIndexBuildNotSupported" => "Mixed serial/parallel online index build not supported",
            "NoRangesResumableCreate" => "Resumable index create cannot use parallelism",
            "NoParallelCursorFetchByBookmark" => "Cursor fetch by bookmark cannot use parallelism",
            "NoParallelDynamicCursor" => "Dynamic cursors cannot use parallelism",
            "NoParallelFastForwardCursor" => "Fast-forward cursors cannot use parallelism",
            "NoParallelForMemoryOptimizedTables" => "Memory-optimized tables do not support parallel plans",
            "NoParallelForDmlOnMemoryOptimizedTable" => "DML on memory-optimized tables cannot use parallelism",
            "NoParallelForNativelyCompiledModule" => "Natively compiled modules do not support parallelism",
            "NoParallelWithRemoteQuery" => "Remote queries cannot use parallelism",
            "NoRemoteParallelismForMatrix" => "Remote parallelism not available for this query shape",
            _ => stmt.NonParallelPlanReason,
        };

        var isActionable = stmt.NonParallelPlanReason is
            "MaxDOPSetToOne" or "QueryHintNoParallelSet" or "ParallelismDisabledByTraceFlag"
            or "CouldNotGenerateValidParallelPlan"
            or "TSQLUserDefinedFunctionsNotParallelizable"
            or "CLRUserDefinedFunctionRequiresDataAccess"
            or "NonParallelizableIntrinsicFunction"
            or "TableVariableTransactionsDoNotSupportParallelNestedTransaction"
            or "UpdatingWritebackVariable"
            or "DMLQueryReturnsOutputToClient"
            or "NoParallelCursorFetchByBookmark"
            or "NoParallelDynamicCursor"
            or "NoParallelFastForwardCursor"
            or "NoParallelWithRemoteQuery"
            or "NoRemoteParallelismForMatrix";

        if (stmt.NonParallelPlanReason == "MaxDOPSetToOne")
        {
            if (MaxDop1Regex.IsMatch(stmt.MaskedStatementText))
            {
                issue("medium", "serial_plan", "Query running serially: MAXDOP is set to 1 using a query hint.", null,
                    new JsonObject { ["evidence"] = stmt.NonParallelPlanReason, ["estimatedCost"] = Round(stmt.EstimatedCost) });
            }
            else if (stmt.EstimatedCost >= Thresholds.SerialPlanMinCost)
            {
                issue("info", "serial_plan", $"Expensive serial plan (cost {Round(stmt.EstimatedCost)}): {reason}.", null,
                    new JsonObject { ["evidence"] = stmt.NonParallelPlanReason, ["estimatedCost"] = Round(stmt.EstimatedCost) });
            }
            return;
        }

        if (isActionable)
        {
            issue("medium", "serial_plan", $"Query running serially (cost {Round(stmt.EstimatedCost)}): {reason}.", null,
                new JsonObject { ["evidence"] = stmt.NonParallelPlanReason, ["estimatedCost"] = Round(stmt.EstimatedCost) });
        }
        else if (stmt.EstimatedCost >= Thresholds.SerialPlanMinCost)
        {
            issue("info", "serial_plan", $"Expensive serial plan (cost {Round(stmt.EstimatedCost)}): {reason}.", null,
                new JsonObject { ["evidence"] = stmt.NonParallelPlanReason, ["estimatedCost"] = Round(stmt.EstimatedCost) });
        }
    }

    private static void Rule04Stmt_UdfExecution(PlanStatementContext stmt, IssueSink issue)
    {
        var elapsed = stmt.QueryUdfElapsedMs ?? 0;
        var cpu = stmt.QueryUdfCpuMs ?? 0;
        if (elapsed <= 0 && cpu <= 0) return;

        var severity = elapsed >= Thresholds.UdfHighElapsedMs ? "high" : "medium";
        issue(severity, "udf_execution",
            string.Create(CultureInfo.InvariantCulture, $"Scalar UDF execution in statement: {elapsed:0} ms elapsed, {cpu:0} ms CPU."),
            null,
            new JsonObject
            {
                ["udfElapsedMs"] = elapsed,
                ["udfCpuMs"] = cpu,
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"UDF {elapsed:0}ms elapsed / {cpu:0}ms CPU"),
            });
    }

    private static void Rule09_MemoryGrant(PlanStatementContext stmt, IssueSink issue)
    {
        if (stmt.GrantWaitTimeMs is > 0)
        {
            var waitMs = stmt.GrantWaitTimeMs.Value;
            var severity = waitMs >= Thresholds.MemoryGrantWaitHighMs ? "high" : "medium";
            issue(severity, "memory_grant_wait",
                string.Create(CultureInfo.InvariantCulture, $"Query waited {waitMs:0} ms for a memory grant before starting."),
                null,
                new JsonObject
                {
                    ["grantWaitTimeMs"] = waitMs,
                    ["grantedKb"] = stmt.GrantedMemoryKb,
                    ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"waited {waitMs:0}ms for memory grant"),
                });
        }

        if (stmt.GrantedMemoryKb is >= Thresholds.LargeMemoryGrantMinKb && stmt.RootNode is not null)
        {
            var grantedKb = stmt.GrantedMemoryKb.Value;
            var grantMb = grantedKb / 1024.0;
            var consumers = FindMemoryConsumers(stmt.RootNode);
            var top3 = consumers.Take(3).ToList();
            var suffix = top3.Count > 0
                ? $" Largest consumers: {string.Join(", ", top3)}{(consumers.Count > 3 ? $", and {consumers.Count - 3} more" : "")}."
                : "";
            var severity = grantedKb >= Thresholds.CriticalMemoryGrantMinKb ? "high" : "medium";
            issue(severity, "large_memory_grant",
                string.Create(CultureInfo.InvariantCulture, $"Query granted {grantMb:0} MB of memory.{suffix}"),
                null,
                new JsonObject
                {
                    ["grantedKb"] = grantedKb,
                    ["usedKb"] = stmt.MaxUsedMemoryKb,
                    ["evidence"] = top3.Count > 0
                        ? string.Create(CultureInfo.InvariantCulture, $"{grantMb:0} MB grant ({string.Join(", ", top3)})")
                        : string.Create(CultureInfo.InvariantCulture, $"{grantMb:0} MB grant"),
                });
        }
    }

    private static void Rule20_LocalVariables(PlanStatementContext stmt, IssueSink issue)
    {
        if (stmt.Parameters.Count == 0 || stmt.EstimatedCost < 1.0) return;
        var masked = stmt.MaskedStatementText;
        if (OptimizeForUnknownRegex.IsMatch(masked)) return;
        if (masked.Contains("RECOMPILE", StringComparison.OrdinalIgnoreCase)) return;

        var unsniffed = stmt.Parameters.Where(p => string.IsNullOrEmpty(p.CompiledValue)).Select(p => p.Name).ToList();
        if (unsniffed.Count == 0) return;

        var names = string.Join(", ", unsniffed);
        issue("medium", "local_variables",
            $"Local variables without compiled values ({names}): SQL Server cannot sniff their values and uses density estimates.",
            null,
            new JsonObject
            {
                ["unsniffedCount"] = unsniffed.Count,
                ["evidence"] = names,
            });
    }

    private static void Rule27_OptimizeForUnknown(PlanStatementContext stmt, IssueSink issue)
    {
        if (string.IsNullOrEmpty(stmt.RawStatementText)) return;
        if (!OptimizeForUnknownRegex.IsMatch(stmt.MaskedStatementText)) return;

        issue("medium", "optimize_for_unknown",
            "OPTIMIZE FOR UNKNOWN uses average density estimates instead of sniffed parameter values, which may produce suboptimal plans for skewed data.",
            null,
            new JsonObject { ["evidence"] = "OPTIMIZE FOR UNKNOWN" });
    }

    private static void Rule30_MissingIndexQuality(PlanStatementContext stmt, IssueSink issue)
    {
        if (stmt.MissingIndexes.Count == 0) return;

        var duplicates = stmt.MissingIndexes
            .GroupBy(mi => $"{mi.Database}.{mi.Schema}.{mi.Table}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var mi in stmt.MissingIndexes)
        {
            var tableDisplay = string.IsNullOrEmpty(mi.Schema) ? mi.Table : $"{mi.Schema}.{mi.Table}";
            var tableKey = $"{mi.Database}.{mi.Schema}.{mi.Table}";
            var keyCount = mi.EqualityCount + mi.InequalityCount;

            if (mi.Impact < Thresholds.MissingIndexLowImpactPct)
            {
                issue("info", "low_impact_index",
                    string.Create(CultureInfo.InvariantCulture, $"Missing index suggestion for {tableDisplay} has only {mi.Impact:0.#}% estimated impact."),
                    null,
                    new JsonObject
                    {
                        ["object"] = tableDisplay,
                        ["impactPct"] = Round(mi.Impact),
                        ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"{tableDisplay}: {mi.Impact:0.#}% impact"),
                    });
            }

            if (mi.IncludeCount > Thresholds.MissingIndexWideIncludeCols)
            {
                issue("medium", "wide_index_suggestion",
                    $"Missing index suggestion for {tableDisplay} has {mi.IncludeCount} INCLUDE columns; evaluate which columns are actually needed.",
                    null,
                    new JsonObject
                    {
                        ["object"] = tableDisplay,
                        ["keyColumns"] = keyCount,
                        ["includeColumns"] = mi.IncludeCount,
                        ["evidence"] = $"{tableDisplay}: {keyCount} keys, {mi.IncludeCount} includes",
                    });
            }
            else if (keyCount > Thresholds.MissingIndexWideKeyCols)
            {
                issue("medium", "wide_index_suggestion",
                    $"Missing index suggestion for {tableDisplay} has {keyCount} key columns ({mi.EqualityCount} equality + {mi.InequalityCount} inequality).",
                    null,
                    new JsonObject
                    {
                        ["object"] = tableDisplay,
                        ["keyColumns"] = keyCount,
                        ["includeColumns"] = mi.IncludeCount,
                        ["evidence"] = $"{tableDisplay}: {keyCount} key columns",
                    });
            }

            if (duplicates.TryGetValue(tableKey, out var count))
            {
                issue("medium", "duplicate_index_suggestions",
                    $"{count} missing index suggestions target {tableDisplay}; consolidate into fewer indexes rather than creating all of them.",
                    null,
                    new JsonObject
                    {
                        ["object"] = tableDisplay,
                        ["suggestionCount"] = count,
                        ["evidence"] = $"{count} suggestions on {tableDisplay}",
                    });
                duplicates.Remove(tableKey);
            }
        }
    }

    private static void Rule36_DynamicCursor(PlanStatementContext stmt, IssueSink issue)
    {
        if (!string.Equals(stmt.CursorActualType, "Dynamic", StringComparison.OrdinalIgnoreCase)) return;

        var label = string.IsNullOrEmpty(stmt.CursorName) ? "Cursor" : $"Cursor {stmt.CursorName}";
        issue("medium", "dynamic_cursor",
            $"{label} is a dynamic cursor, which prevents many index uses and adds per-fetch overhead; prefer LOCAL FAST_FORWARD or STATIC.",
            null,
            new JsonObject
            {
                ["cursorName"] = stmt.CursorName,
                ["cursorType"] = stmt.CursorActualType,
                ["evidence"] = $"{label} (Dynamic)",
            });
    }

    private static void Rule37_CursorWithoutLocal(PlanStatementContext stmt, IssueSink issue)
    {
        if (string.IsNullOrEmpty(stmt.RawStatementText)) return;
        var match = CursorDeclareRegex.Match(stmt.MaskedStatementText);
        if (!match.Success) return;
        if (LocalKeywordRegex.IsMatch(match.Groups[1].Value)) return;

        issue("medium", "cursor_missing_local",
            "CURSOR declaration is missing the LOCAL keyword; default GLOBAL scope can bloat the plan cache.",
            null,
            new JsonObject { ["evidence"] = "DECLARE ... CURSOR without LOCAL" });
    }

    private static void Rule38_StandardEditionDop(PlanStatementContext stmt, IssueSink issue)
    {
        if (stmt.DegreeOfParallelism != 2 || stmt.RootNode is null) return;
        if (!HasBatchModeNode(stmt.RootNode)) return;
        if (!string.IsNullOrEmpty(stmt.RawStatementText) && MaxDop2Regex.IsMatch(stmt.MaskedStatementText))
            return;

        issue("info", "standard_edition_dop",
            "DOP is 2 and the plan uses batch mode operators; SQL Server Standard Edition caps parallelism at DOP 2 for batch mode.",
            null,
            new JsonObject
            {
                ["degreeOfParallelism"] = 2,
                ["evidence"] = "DOP 2 with batch mode operators",
            });
    }

    // ---- Node-level rules ----

    private static void Rule01_FilterOperator(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (node.PhysicalOp != "Filter" || string.IsNullOrEmpty(node.Predicate) || node.Children.Count == 0) return;

        bool isTrivial;
        double childReads = 0;
        double childElapsed = 0;
        if (node.HasActualStats)
        {
            childReads = node.Children.Sum(c => c.SubtreeReads);
            childElapsed = node.Children.Max(c => c.ActualElapsedMs ?? 0);
            isTrivial = childReads < Thresholds.FilterMinSubtreeReads && childElapsed < Thresholds.FilterMinChildElapsedMs;
        }
        else
        {
            var childCost = node.Children.Sum(c => c.EstimatedSubtreeCost);
            isTrivial = childCost < Thresholds.FilterMinEstimatedCost;
        }

        if (isTrivial) return;

        var inputRows = node.Children.Sum(c => c.ActualRows ?? 0);
        var discarded = node.HasActualStats && inputRows > 0 && (node.ActualRows ?? 0) < inputRows
            ? inputRows - (node.ActualRows ?? 0)
            : (double?)null;
        var data = NodeData(node, new JsonObject
        {
            ["childSubtreeReads"] = childReads > 0 ? childReads : null,
            ["childElapsedMs"] = childElapsed > 0 ? childElapsed : null,
            ["discardedRows"] = discarded,
            ["evidence"] = "predicate: " + Clip(node.Predicate, 260),
        });

        var discardText = discarded is > 0
            ? string.Create(CultureInfo.InvariantCulture, $" ({discarded:0} of {inputRows:0} rows discarded)")
            : "";
        issue("medium", "filter_operator",
            $"{NodeLabel(node)}: Filter operator discarding rows late in the plan{discardText}.",
            node.NodeId, data);
    }

    private static void Rule04Node_UdfTiming(PlanNodeInfo node, IssueSink issue)
    {
        if (node.UdfElapsedMs <= 0 && node.UdfCpuMs <= 0) return;

        var severity = node.UdfElapsedMs >= Thresholds.UdfHighElapsedMs ? "high" : "medium";
        issue(severity, "udf_execution",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: scalar UDF execution ({node.UdfElapsedMs:0} ms elapsed, {node.UdfCpuMs:0} ms CPU)."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["udfElapsedMs"] = node.UdfElapsedMs,
                ["udfCpuMs"] = node.UdfCpuMs,
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"UDF {node.UdfElapsedMs:0}ms elapsed / {node.UdfCpuMs:0}ms CPU"),
            }));
    }

    private static void Rule12_NonSargablePredicate(PlanNodeInfo node, IssueSink issue)
    {
        if (node.HasActualStats && (node.ActualExecutions ?? 0) == 0) return;
        if (!IsRowstoreScan(node) || string.IsNullOrEmpty(node.Predicate)) return;

        var reason = ShowPlanPredicateAnalyzer.DetectNonSargablePattern(node.Predicate, node.GetScanIdentity(), includeConvertImplicit: false);
        if (reason is null) return;

        issue("medium", "non_sargable_predicate",
            $"{NodeLabel(node)}: {reason} prevents an index seek.",
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["reason"] = reason,
                ["evidence"] = $"{reason}: {Clip(node.Predicate, 220)}",
            }));
    }

    private static void Rule13_MismatchedDataTypes(PlanNodeInfo node, IssueSink issue)
    {
        if (node.PhysicalOp != "Compute Scalar" || string.IsNullOrEmpty(node.DefinedValues)) return;

        var hasMismatch = node.DefinedValues.Contains("GetRangeWithMismatchedTypes", StringComparison.OrdinalIgnoreCase);
        var hasConvert = node.DefinedValues.Contains("GetRangeThroughConvert", StringComparison.OrdinalIgnoreCase);
        if (!hasMismatch && !hasConvert) return;

        var kind = hasMismatch ? "GetRangeWithMismatchedTypes" : "GetRangeThroughConvert";
        var msg = hasMismatch
            ? $"{NodeLabel(node)}: mismatched data types ({kind}) forced a dynamic seek range with degraded estimates."
            : $"{NodeLabel(node)}: CONVERT/CAST on a column ({kind}) forced a dynamic seek range with degraded estimates.";
        issue("medium", "data_type_mismatch", msg, node.NodeId,
            NodeData(node, new JsonObject { ["evidence"] = kind }));
    }

    private static void Rule14_LazyTableSpoolRebind(PlanNodeInfo node, IssueSink issue)
    {
        if (node.LogicalOp != "Lazy Spool" || node.PhysicalOp.Contains("Index", StringComparison.OrdinalIgnoreCase))
            return;

        var rebinds = node.HasActualStats ? node.ActualRebinds : node.EstimateRebinds;
        var rewinds = node.HasActualStats ? node.ActualRewinds : node.EstimateRewinds;
        if (rebinds <= Thresholds.LazySpoolMinRebinds || rewinds >= rebinds * Thresholds.LazySpoolMaxRewindRatio)
            return;

        var severity = rewinds < rebinds ? "high" : "medium";
        var source = node.HasActualStats ? "actual" : "estimated";
        issue(severity, "lazy_spool_ineffective",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: lazy table spool has low cache hit ratio ({source}: {rebinds:0} rebinds, {rewinds:0} rewinds)."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["rebinds"] = Round(rebinds),
                ["rewinds"] = Round(rewinds),
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"{rebinds:0} rebinds, {rewinds:0} rewinds ({source})"),
            }));
    }

    private static void Rule15_JoinOrClause(PlanNodeInfo node, IssueSink issue)
    {
        if (node.PhysicalOp != "Concatenation") return;

        var constantScanBranches = node.Children
            .Where(c => c.PhysicalOp == "Constant Scan"
                || (c.PhysicalOp == "Compute Scalar" && c.Children.Any(gc => gc.PhysicalOp == "Constant Scan")))
            .ToList();
        if (constantScanBranches.Count < 2) return;
        if (!IsOrExpansionChain(node)) return;
        if (!constantScanBranches.Any(LookupReadsAnotherInput)) return;

        issue("medium", "join_or_clause",
            $"{NodeLabel(node)}: OR in a join predicate expanded into {constantScanBranches.Count} lookups; consider rewriting with UNION ALL.",
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["branches"] = constantScanBranches.Count,
                ["evidence"] = $"OR expansion ({constantScanBranches.Count} branches)",
            }));
    }

    private static void Rule16_NestedLoopsHighExec(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (node.PhysicalOp != "Nested Loops"
            || !(node.LogicalOp?.Contains("Join", StringComparison.OrdinalIgnoreCase) ?? false)
            || node.IsAdaptive
            || node.Children.Count < 2)
            return;

        var outerChild = node.Children[0];
        var innerChild = node.Children[1];
        if (!innerChild.HasActualStats || (innerChild.ActualExecutions ?? 0) <= Thresholds.NestedLoopsHighExecutions)
            return;

        var execs = innerChild.ActualExecutions!.Value;
        var severity = execs > Thresholds.NestedLoopsCriticalExecutions ? "high" : "medium";
        var innerReads = innerChild.SubtreeReads;
        double? outerRatio = null;
        if (outerChild.HasActualStats && (outerChild.EstimatedRows ?? 0) > 0)
        {
            var r = GetRowAccuracyRatio(outerChild);
            if (r >= 10.0) outerRatio = Math.Round(r, 1);
        }

        issue(severity, "nested_loops_high_executions",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: Nested Loops inner side executed {execs:0} times{(innerReads > 0 ? $" ({innerReads:0} logical reads)" : "")}."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["innerExecutions"] = execs,
                ["innerSubtreeReads"] = innerReads > 0 ? innerReads : null,
                ["innerElapsedMs"] = innerChild.ActualElapsedMs,
                ["outerUnderestimateFactor"] = outerRatio,
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"{execs:0} inner executions"),
            }));
    }

    private static void Rule17_ManyToManyMerge(PlanNodeInfo node, IssueSink issue)
    {
        if (!node.ManyToMany || !node.PhysicalOp.Contains("Merge", StringComparison.OrdinalIgnoreCase)) return;
        if (node.HasActualStats && (node.ActualLogicalReads ?? 0) <= 0) return;

        var reads = node.ActualLogicalReads;
        issue("medium", "many_to_many_merge_join",
            reads is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: many-to-many Merge Join used a TempDB worktable ({reads:0} logical reads).")
                : $"{NodeLabel(node)}: many-to-many Merge Join will create a TempDB worktable due to duplicate join keys.",
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["actualLogicalReads"] = reads,
                ["evidence"] = reads is > 0 ? string.Create(CultureInfo.InvariantCulture, $"ManyToMany ({reads:0} logical reads)") : "ManyToMany",
            }));
    }

    private static void Rule24_TopAboveScan(PlanNodeInfo node, IssueSink issue)
    {
        var isTop = node.PhysicalOp == "Top";
        var isTopNSort = node.LogicalOp is "Top N Sort" or "TopN Sort";
        if ((!isTop && !isTopNSort) || node.Children.Count == 0) return;

        var candidate = node.Children[0];
        while ((candidate.PhysicalOp == "Compute Scalar" || candidate.PhysicalOp == "Parallelism") && candidate.Children.Count > 0)
            candidate = candidate.Children[0];

        if (!IsScanOperator(candidate)) return;
        if (isTop && candidate.Ordered) return;

        var onInner = node.Parent?.PhysicalOp == "Nested Loops"
            && node.Parent.Children.Count >= 2
            && node.Parent.Children[1] == node;

        var topLabel = isTopNSort ? "Top N Sort" : "Top";
        var targetObj = candidate.ObjectName;
        issue(onInner ? "high" : "medium", "top_above_scan",
            $"{NodeLabel(node)}: {topLabel} reads from {candidate.PhysicalOp}{(targetObj is null ? "" : $" on {targetObj}")}{(onInner ? " on the inner side of Nested Loops" : "")}.",
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["object"] = targetObj ?? node.ObjectName,
                ["scanNodeId"] = candidate.NodeId,
                ["onNestedLoopsInner"] = onInner ? true : null,
                ["evidence"] = $"{topLabel} over {candidate.PhysicalOp}{(targetObj is null ? "" : $" [{targetObj}]")}",
            }));
    }

    private static void Rule26_RowGoal(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (!node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase)
            && !node.PhysicalOp.Contains("Seek", StringComparison.OrdinalIgnoreCase))
            return;

        if (node.EstimateRowsWithoutRowGoal is not > 0 || node.EstimatedRows is not > 0) return;
        if (node.EstimateRowsWithoutRowGoal.Value <= node.EstimatedRows.Value) return;

        var reduction = node.EstimateRowsWithoutRowGoal.Value / node.EstimatedRows.Value;
        if (reduction < Thresholds.RowGoalMinReduction) return;

        if (node.HasActualStats && GetRowAccuracyRatio(node) <= 1.0) return;

        var cause = IdentifyRowGoalCause(stmt);
        issue("info", "row_goal",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: row goal reduced estimate from {Round(node.EstimateRowsWithoutRowGoal)} to {Round(node.EstimatedRows)} ({reduction:0.#}x) due to {cause}."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["estimateRowsWithoutRowGoal"] = Round(node.EstimateRowsWithoutRowGoal),
                ["reductionFactor"] = Math.Round(reduction, 1),
                ["cause"] = cause,
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"{Round(node.EstimateRowsWithoutRowGoal)} -> {Round(node.EstimatedRows)} ({cause})"),
            }));
    }

    private static void Rule28_RowCountSpool(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (!node.PhysicalOp.Contains("Row Count Spool", StringComparison.OrdinalIgnoreCase)) return;

        var rewinds = node.HasActualStats ? node.ActualRewinds : node.EstimateRewinds;
        if (rewinds <= Thresholds.RowCountSpoolMinRewinds) return;
        if (!HasNotInPattern(node, stmt)) return;

        var severity = rewinds > Thresholds.RowCountSpoolCriticalRewinds ? "high" : "medium";
        issue(severity, "not_in_nullable",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: Row Count Spool with {rewinds:0} rewinds from NOT IN on a nullable column; rewrite as NOT EXISTS or filter IS NOT NULL."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["rewinds"] = Round(rewinds),
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"Row Count Spool ({rewinds:0} rewinds) with NOT IN"),
            }));
    }

    private static void Rule32_ScanCardinalityMisestimate(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (!node.HasActualStats || !IsRowstoreScan(node)) return;
        if (node.EstimatedRows is not > 0 || node.ActualRowsRead is not > 0) return;

        var costPct = stmt.EstimatedCost > 0 ? node.EstimatedSubtreeCost / stmt.EstimatedCost * 100 : 0;
        var elapsedPct = stmt.StatementElapsedMs is > 0 && node.ActualElapsedMs is > 0
            ? node.ActualElapsedMs.Value / stmt.StatementElapsedMs.Value * 100
            : 0;
        var actualRows = node.ActualRows ?? 0;
        var overestimateRatio = node.EstimatedRows.Value / Math.Max(1.0, actualRows);
        var selectivity = actualRows / node.ActualRowsRead.Value;

        if ((costPct >= 50 || elapsedPct >= 50) && overestimateRatio >= 10.0 && selectivity < 0.10)
        {
            issue("high", "scan_cardinality_misestimate",
                string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: estimated {Round(node.EstimatedRows)} rows but returned {actualRows:0} ({selectivity * 100:0.##}% of {node.ActualRowsRead.Value:0} read); {overestimateRatio:0}x overestimate likely forced a scan instead of a seek."),
                node.NodeId,
                NodeData(node, new JsonObject
                {
                    ["actualRowsRead"] = node.ActualRowsRead,
                    ["overestimateFactor"] = Math.Round(overestimateRatio, 1),
                    ["selectivityPct"] = Math.Round(selectivity * 100, 3),
                    ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"est {Round(node.EstimatedRows)} vs act {actualRows:0} ({overestimateRatio:0}x over, {selectivity * 100:0.##}% selective)"),
                }));
        }
    }

    private static void Rule33_CeGuessDetection(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (node.HasActualStats || !IsRowstoreScan(node)) return;
        if (node.TableCardinality is not >= Thresholds.CeGuessMinTableRows || node.EstimatedRows is not > 0) return;
        if (string.IsNullOrEmpty(node.Predicate)) return;

        var costPct = stmt.EstimatedCost > 0 ? node.EstimatedSubtreeCost / stmt.EstimatedCost * 100 : 0;
        if (costPct < 50) return;

        var guessDesc = DetectCeGuess(node.EstimatedRows.Value, node.TableCardinality.Value, stmt.CardinalityEstimationModelVersion);
        if (guessDesc is null) return;

        issue("medium", "ce_guess",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: estimated {Round(node.EstimatedRows)} of {node.TableCardinality.Value:0} rows — {guessDesc}."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["tableCardinality"] = node.TableCardinality,
                ["evidence"] = guessDesc,
            }));
    }

    private static void Rule34_BareScan(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (node.PhysicalOp is not ("Clustered Index Scan" or "Table Scan")) return;
        if (node.Lookup || !string.IsNullOrEmpty(node.Predicate) || string.IsNullOrEmpty(node.OutputColumns))
            return;

        bool isSignificant;
        if (node.HasActualStats)
        {
            var rows = Math.Max(node.ActualRowsRead ?? 0, node.ActualRows ?? 0);
            var ownShare = stmt.StatementElapsedMs is > 0 && node.SelfElapsedMs is not null
                ? node.SelfElapsedMs.Value / stmt.StatementElapsedMs.Value * 100
                : (double?)null;
            isSignificant = rows >= Thresholds.BareScanMinRows
                && (ownShare.HasValue ? ownShare.Value >= Thresholds.BareScanMinOwnTimeSharePct : (node.SelfElapsedMs ?? 0) > 0);
        }
        else
        {
            isSignificant = (!node.HasTableCardinality || (node.TableCardinality ?? 0) >= Thresholds.BareScanMinRows)
                && (node.CostPercent ?? 0) >= Thresholds.BareScanMinCostPct;
        }

        if (!isSignificant) return;

        var colCount = node.OutputColumns.Split(',').Length;
        var kind = node.PhysicalOp == "Clustered Index Scan" ? "Clustered index scan" : "Heap table scan";
        var advice = colCount <= 3
            ? "consider a narrower nonclustered covering index (or columnstore for analytical workloads)"
            : "for analytical/aggregate workloads, consider a columnstore index";
        issue("medium", "bare_scan",
            $"{NodeLabel(node)}: {kind} reads the full table with no predicate ({colCount} output {(colCount == 1 ? "column" : "columns")}); {advice}.",
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["outputColumnCount"] = colCount,
                ["evidence"] = $"{colCount} output cols: {Clip(node.OutputColumns, 200)}",
            }));
    }

    private static void Rule35_ExpensiveOperator(PlanNodeInfo node, PlanStatementContext stmt, IssueSink issue)
    {
        if (!node.HasActualStats || node.PhysicalOp == "Parallelism") return;
        if (stmt.StatementElapsedMs is not >= Thresholds.ExpensiveOperatorMinStatementMs) return;
        if (node.SelfElapsedMs is not > 0) return;

        var pct = node.SelfElapsedMs.Value / stmt.StatementElapsedMs.Value * 100;
        if (pct < Thresholds.ExpensiveOperatorMinPct) return;

        var severity = pct >= Thresholds.ExpensiveOperatorHighPct ? "high" : "medium";
        issue(severity, "expensive_operator",
            string.Create(CultureInfo.InvariantCulture, $"{NodeLabel(node)}: took {node.SelfElapsedMs.Value:0} ms ({pct:0.#}% of statement elapsed time)."),
            node.NodeId,
            NodeData(node, new JsonObject
            {
                ["selfElapsedMs"] = Round(node.SelfElapsedMs),
                ["elapsedSharePct"] = Math.Round(pct, 1),
                ["evidence"] = string.Create(CultureInfo.InvariantCulture, $"{node.SelfElapsedMs.Value:0}ms ({pct:0.#}% of statement)"),
            }));
    }

    // ---- Shared helpers (used by both ShowPlanAnalyzer and ShowPlanRules) ----

    internal static bool IsRowstoreScan(PlanNodeInfo node) =>
        node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase)
        && !node.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase)
        && !node.PhysicalOp.Contains("Constant", StringComparison.OrdinalIgnoreCase)
        && !node.PhysicalOp.Contains("Columnstore", StringComparison.OrdinalIgnoreCase);

    internal static bool IsScanOperator(PlanNodeInfo node) =>
        node.PhysicalOp.Contains("Scan", StringComparison.OrdinalIgnoreCase)
        && !node.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase)
        && !node.PhysicalOp.Contains("Constant", StringComparison.OrdinalIgnoreCase);

    internal static bool HasSignificantIoWaits(List<PlanWaitStatInfo> waits)
    {
        if (waits.Count == 0) return false;
        var total = waits.Sum(w => w.WaitTimeMs);
        if (total <= 0) return false;
        var io = waits.Where(w =>
            w.WaitType.StartsWith("PAGEIOLATCH", StringComparison.OrdinalIgnoreCase)
            || w.WaitType.Contains("IO_COMPLETION", StringComparison.OrdinalIgnoreCase))
            .Sum(w => w.WaitTimeMs);
        return io >= 100 && io / total * 100 >= 20;
    }

    internal static string? DetectCeGuess(double estimateRows, double tableCardinality, int ceModelVersion = 0)
    {
        if (tableCardinality <= 0) return null;
        var selectivity = estimateRows / tableCardinality;
        var pct = string.Create(CultureInfo.InvariantCulture, $"{selectivity * 100:0.#}%");
        var legacy = ceModelVersion == 70;
        var current = ceModelVersion >= 120;

        static bool Near(double rows, double guess) => Math.Abs(rows - guess) <= guess * 0.01;

        if (!legacy && Near(estimateRows, Math.Sqrt(tableCardinality)))
            return $"matches CE equality guess sqrt(N) ({pct})";
        if (!current && Near(estimateRows, Math.Pow(tableCardinality, 0.75)))
            return $"matches legacy CE equality guess N^0.75 ({pct})";

        return selectivity switch
        {
            >= 0.29 and <= 0.31 => $"matches 30% inequality guess ({pct})",
            >= 0.088 and <= 0.092 => current
                ? $"matches 9% BETWEEN/range/LIKE guess ({pct})"
                : legacy ? $"matches 9% BETWEEN/range/two-inequalities guess ({pct})"
                : $"matches 9% BETWEEN/range guess ({pct})",
            >= 0.098 and <= 0.102 => ceModelVersion is 0 or >= 130
                ? $"matches 10% column-comparison/expression-equality guess ({pct})"
                : $"matches 10% column-comparison guess ({pct})",
            >= 0.155 and <= 0.175 when !legacy => $"matches 16.4% two-inequalities/variable-range guess ({pct})",
            >= 0.009 and <= 0.011 when !current => $"matches 1% legacy CE compound 10% guess ({pct})",
            _ => null,
        };
    }

    internal static bool IsInnerSideOfNestedLoops(PlanNodeInfo node) => FindInnerSide(node, stopAtExchange: false);

    internal static double GetActualExecutions(PlanNodeInfo node)
    {
        if (node.PerThreadStats.Count <= 1 || FindInnerSide(node, stopAtExchange: true))
            return node.ActualExecutions ?? 0;
        return node.PerThreadStats.Max(t => t.ActualExecutions);
    }

    internal static double GetExpectedRows(PlanNodeInfo node)
    {
        var est = node.EstimatedRows ?? 0;
        if (!IsInnerSideOfNestedLoops(node)) return est;
        var execs = GetActualExecutions(node);
        return execs > 0 ? est * execs : est;
    }

    internal static double GetRowAccuracyRatio(PlanNodeInfo node)
    {
        var expected = GetExpectedRows(node);
        var actual = node.ActualRows ?? 0;
        return expected > 0 ? actual / expected : (actual > 0 ? double.MaxValue : 1.0);
    }

    private static bool FindInnerSide(PlanNodeInfo node, bool stopAtExchange)
    {
        var child = node;
        var ancestor = node.Parent;
        while (ancestor is not null)
        {
            if (stopAtExchange && ancestor.PhysicalOp == "Parallelism") return false;
            if (ancestor.PhysicalOp == "Nested Loops" && ancestor.Children.Count > 1 && ancestor.Children[1] == child)
                return true;
            if (ancestor.PhysicalOp == "Adaptive Join" && ancestor.Children.Count > 2 && ancestor.Children[2] == child)
                return true;
            child = ancestor;
            ancestor = ancestor.Parent;
        }
        return false;
    }

    private static bool IsOrExpansionChain(PlanNodeInfo concatenation)
    {
        var parent = concatenation.Parent;
        while (parent is not null && parent.PhysicalOp == "Compute Scalar") parent = parent.Parent;
        if (parent is null || parent.LogicalOp is not ("Top N Sort" or "TopN Sort")) return false;
        parent = parent.Parent;
        if (parent is null || parent.PhysicalOp != "Merge Interval") return false;
        parent = parent.Parent;
        if (parent is null || parent.PhysicalOp != "Nested Loops") return false;
        var nlParent = parent.Parent;
        if (nlParent?.LogicalOp?.Contains("Semi", StringComparison.OrdinalIgnoreCase) == true) return false;
        return true;
    }

    private static bool LookupReadsAnotherInput(PlanNodeInfo branch)
    {
        var values = branch.PhysicalOp == "Constant Scan" ? branch.ConstantScanValues : branch.DefinedValues;
        if (string.IsNullOrEmpty(values)) return true;
        return ShowPlanPredicateAnalyzer.ReadsAnotherInput(values);
    }

    private static bool HasNotInPattern(PlanNodeInfo spoolNode, PlanStatementContext stmt)
    {
        if (string.IsNullOrEmpty(stmt.RawStatementText)
            || !NotInRegex.IsMatch(stmt.MaskedStatementText))
            return false;

        var parent = spoolNode.Parent;
        while (parent is not null)
        {
            if (IsAntiSemiJoinWithIsNull(parent)) return true;
            foreach (var sibling in parent.Children)
            {
                if (sibling != spoolNode && IsAntiSemiJoinWithIsNull(sibling)) return true;
            }
            parent = parent.Parent;
        }
        return false;
    }

    private static bool IsAntiSemiJoinWithIsNull(PlanNodeInfo node) =>
        node.PhysicalOp == "Nested Loops"
        && (node.LogicalOp?.Contains("Anti Semi", StringComparison.OrdinalIgnoreCase) ?? false)
        && !string.IsNullOrEmpty(node.Predicate)
        && node.Predicate.Contains("IS NULL", StringComparison.OrdinalIgnoreCase);

    private static bool HasBatchModeNode(PlanNodeInfo node)
    {
        var mode = node.ActualExecutionMode ?? node.ExecutionMode;
        if (string.Equals(mode, "Batch", StringComparison.OrdinalIgnoreCase)) return true;
        return node.Children.Any(HasBatchModeNode);
    }

    private static List<string> FindMemoryConsumers(PlanNodeInfo root)
    {
        var raw = new List<(string Label, double Rows)>();
        void Collect(PlanNodeInfo n)
        {
            if (n.PhysicalOp.Contains("Sort", StringComparison.OrdinalIgnoreCase) && !n.PhysicalOp.Contains("Spool", StringComparison.OrdinalIgnoreCase))
            {
                var rows = n.HasActualStats ? (n.ActualRows ?? 0) : (n.EstimatedRows ?? 0);
                raw.Add((string.Create(CultureInfo.InvariantCulture, $"Sort (Node {n.NodeId}, {rows:0} {(n.HasActualStats ? "actual" : "est")} rows)"), rows));
            }
            else if (n.PhysicalOp.Contains("Hash", StringComparison.OrdinalIgnoreCase))
            {
                var rows = n.HasActualStats ? (n.ActualRows ?? 0) : (n.EstimatedRows ?? 0);
                raw.Add((string.Create(CultureInfo.InvariantCulture, $"Hash Match (Node {n.NodeId}, {rows:0} {(n.HasActualStats ? "actual" : "est")} rows)"), rows));
            }
            foreach (var c in n.Children) Collect(c);
        }
        Collect(root);
        return [.. raw.OrderByDescending(x => x.Rows).Select(x => x.Label)];
    }

    private static string IdentifyRowGoalCause(PlanStatementContext stmt)
    {
        if (string.IsNullOrEmpty(stmt.RawStatementText)) return "TOP, EXISTS, IN, or FAST hint";
        var text = stmt.MaskedStatementText;
        var causes = new List<string>(4);
        if (TopKeywordRegex.IsMatch(text)) causes.Add("TOP");
        if (ExistsKeywordRegex.IsMatch(text)) causes.Add("EXISTS");
        if (InSubqueryRegex.IsMatch(text)) causes.Add("IN (subquery)");
        if (FastKeywordRegex.IsMatch(text)) causes.Add("FAST hint");
        return causes.Count > 0 ? string.Join(", ", causes) : "TOP, EXISTS, IN, or FAST hint";
    }
}
