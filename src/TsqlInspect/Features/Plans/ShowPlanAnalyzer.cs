using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;
using static TsqlInspect.Features.Plans.ShowPlanHelpers;

namespace TsqlInspect.Features.Plans;

public sealed record AnalyzeOptions
{
    /// <summary>Max characters of statement text (0 = unlimited).</summary>
    public int StatementTextLimit { get; init; } = 4000;
    public Action? StatementTextTruncated { get; init; }
    /// <summary>Include the flattened operator list (the text tree is always included).</summary>
    public bool IncludeOperators { get; init; } = true;
}

/// <summary>Turns ShowPlan XML into a compact, AI-friendly summary: statements, operator tree, hotspots and issues.</summary>
public static class ShowPlanAnalyzer
{
    private static readonly HashSet<string> RemoteOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remote Query", "Remote Scan", "Remote Index Scan", "Remote Index Seek", "Remote Insert", "Remote Update", "Remote Delete",
    };

    /// <summary>Finding rule id for an issue kind (plan-&lt;kind&gt;, or plan-warning for generic warnings).</summary>
    public static string RuleIdFor(string kind)
    {
        var id = "plan-" + kind.Replace('_', '-');
        return RuleCatalog.Find(id) is not null ? id : "plan-warning";
    }

    /// <summary>
    /// Converts the issues of an analysis (as returned by <see cref="Analyze"/>) into findings:
    /// target {database?, planIndex?, statementId, nodeId, object}, metrics from the numeric issue data, evidence from data.evidence (or the message).
    /// </summary>
    public static List<Finding> Findings(JsonObject analysis, int? planIndex = null, string? database = null)
    {
        var list = new List<Finding>();
        if (analysis["issues"] is not JsonArray issues) return list;
        var isActual = string.Equals(analysis["kind"]?.GetValue<string>(), "actual", StringComparison.OrdinalIgnoreCase);
        var evidenceLevel = isActual ? EvidenceLevels.RuntimeObserved : EvidenceLevels.PlanObserved;
        var runtimeImpact = isActual ? RuntimeImpacts.Measured : RuntimeImpacts.EstimatedOnly;

        foreach (var node in issues)
        {
            if (node is not JsonObject issue) continue;
            var kind = issue["kind"]?.GetValue<string>() ?? "warning";
            var stmtId = issue["statementId"]?.GetValue<int>();
            var nodeId = issue["nodeId"]?.GetValue<int>();
            var f = new Finding(RuleIdFor(kind))
                .At("database", database)
                .At("planIndex", planIndex)
                .At("statementId", stmtId)
                .At("nodeId", nodeId)
                .WithEvidenceLevel(evidenceLevel)
                .WithRuntimeImpact(runtimeImpact);
            if (stmtId is not null) f.WithEvidenceRef($"plan:stmt:{stmtId}");
            if (nodeId is not null) f.WithEvidenceRef($"plan:node:{nodeId}");
            if (issue["severity"]?.GetValue<string>() == "high" && f.Priority >= 50) f.WithPriority(Math.Min(f.Priority, 40));
            string? evidence = null;
            if (issue["data"] is JsonObject data)
            {
                foreach (var (k, v) in data)
                {
                    if (v is null) continue;
                    if (k == "evidence") evidence = v.GetValue<string>();
                    else if (k == "object") f.At("object", v.GetValue<string>());
                    else if (v is JsonValue jv && jv.TryGetValue<double>(out var d)) f.Metric(k, d);
                    else if (v is JsonValue sv && sv.TryGetValue<string>(out var str)) f.Fact(k, str);
                    else f.Fact(k, v.DeepClone());
                }
            }
            if (kind == "warning" || f.Id == "plan-warning") f.Fact("kind", kind);
            f.WithEvidence(evidence ?? issue["message"]?.GetValue<string>());
            list.Add(f);
        }
        return list;
    }

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    public static JsonObject Analyze(string xml, AnalyzeOptions? options = null)
    {
        options ??= new AnalyzeOptions();
        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new System.Xml.XmlException("Empty plan document.");
        if (root.Name.LocalName != "ShowPlanXML") throw new System.Xml.XmlException($"Root element is <{root.Name.LocalName}>, expected <ShowPlanXML>.");

        var statements = new List<XElement>();
        var declareCursors = new List<XElement>();
        var allStatements = 0;
        var isActual = false;
        foreach (var e in root.Descendants())
        {
            var localName = e.Name.LocalName;
            if (localName.StartsWith("Stmt", StringComparison.Ordinal))
            {
                allStatements++;
                if (e.Element(Ns + "QueryPlan") is not null)
                    statements.Add(e);
                if (localName == "StmtCursor" && Attr(e, "StatementType") == "DECLARE CURSOR")
                    declareCursors.Add(e);
            }
            else if (!isActual && localName == "RunTimeInformation")
            {
                isActual = true;
            }
        }

        var result = new JsonObject
        {
            ["planVersion"] = Attr(root, "Version"),
            ["build"] = Attr(root, "Build"),
            ["kind"] = isActual ? "actual" : "estimated",
            ["statementCount"] = statements.Count,
        };
        if (allStatements > statements.Count) result["statementsWithoutPlan"] = allStatements - statements.Count;

        var statementJson = new JsonArray();
        var allIssues = new JsonArray();
        foreach (var stmt in statements)
        {
            var (s, issues) = AnalyzeStatement(stmt, options);
            statementJson.Add(s);
            foreach (var i in issues) allIssues.Add(i.DeepClone());
        }
        foreach (var cursor in declareCursors)
        {
            var statementId = IntAttr(cursor, "StatementId");
            var plan = cursor.Descendants(Ns + "CursorPlan").FirstOrDefault();
            var actualType = plan is null ? null : Attr(plan, "CursorActualType");
            var type = actualType ?? (plan is null ? null : Attr(plan, "CursorRequestedType"));
            var name = plan is null ? null : Attr(plan, "CursorName");
            var cursorIssues = new List<JsonObject>();
            ShowPlanRules.EvaluateCursorStatement(Attr(cursor, "StatementText"), name, actualType, (sev, kind, msg, nodeId, data) =>
                cursorIssues.Add(BuildIssue(sev, kind, msg, statementId, nodeId, data)));

            if (!cursorIssues.Any(i => i["kind"]?.GetValue<string>() == "dynamic_cursor"))
            {
                var o = new JsonObject { ["severity"] = "medium", ["kind"] = "cursor", ["ruleId"] = RuleIdFor("cursor") };
                if (statementId is { } id) o["statementId"] = id;
                o["message"] = $"Cursor {name}{(type is null ? "" : $" ({type})")}: row-by-row processing.";
                o["data"] = new JsonObject { ["evidence"] = $"cursor {name} {type}".Trim(), ["cursorName"] = name, ["cursorType"] = type };
                allIssues.Add(o);
            }
            foreach (var ci in cursorIssues) allIssues.Add(ci);
        }
        result["issues"] = allIssues;
        result["statements"] = statementJson;
        return result;
    }

    private static (JsonObject, List<JsonObject>) AnalyzeStatement(XElement stmt, AnalyzeOptions options)
    {
        var issues = new List<JsonObject>();
        var qp = stmt.Element(Ns + "QueryPlan")!;
        var statementId = IntAttr(stmt, "StatementId");
        var statementType = Attr(stmt, "StatementType");
        var cost = Dbl(stmt, "StatementSubTreeCost") ?? 0;
        var rawText = Attr(stmt, "StatementText")?.Trim();
        var text = rawText;
        if (text is not null && options.StatementTextLimit > 0 && text.Length > options.StatementTextLimit)
        {
            text = text[..options.StatementTextLimit] + "…";
            options.StatementTextTruncated?.Invoke();
        }

        void Issue(string severity, string kind, string message, int? nodeId = null, JsonObject? data = null) =>
            issues.Add(BuildIssue(severity, kind, message, statementId, nodeId, data));

        var s = new JsonObject
        {
            ["statementId"] = statementId,
            ["statementType"] = statementType,
            ["text"] = text,
            ["estimatedCost"] = Round(cost),
            ["estimatedRows"] = Round(Dbl(stmt, "StatementEstRows")),
            ["optimizationLevel"] = Attr(stmt, "StatementOptmLevel"),
        };
        AddIfNotNull(s, "earlyAbortReason", Attr(stmt, "StatementOptmEarlyAbortReason"));
        AddIfNotNull(s, "cardinalityEstimationModel", Attr(stmt, "CardinalityEstimationModelVersion"));
        AddIfNotNull(s, "queryHash", Attr(stmt, "QueryHash"));
        AddIfNotNull(s, "queryPlanHash", Attr(stmt, "QueryPlanHash"));
        AddIfNotNull(s, "parameterizedPlanHandle", Attr(stmt, "ParameterizedPlanHandle"));

        // GoodEnoughPlanFound is normal; TimeOut / MemoryLimitExceeded mean the search was cut short.
        if (Attr(stmt, "StatementOptmEarlyAbortReason") is { } abort && abort != "GoodEnoughPlanFound")
            Issue(abort == "MemoryLimitExceeded" ? "high" : "medium", "optimizer_early_abort",
                $"Optimizer stopped early ({abort}); the plan may be suboptimal. Simplifying the query can help.",
                data: new JsonObject { ["evidence"] = abort, ["estimatedCost"] = Round(cost) });

        var dop = IntAttr(qp, "DegreeOfParallelism");
        AddIfNotNull(s, "degreeOfParallelism", dop);
        var npr = Attr(qp, "NonParallelPlanReason");
        if (npr is not null) s["nonParallelPlanReason"] = npr;
        AddIfNotNull(s, "cachedPlanSizeKB", IntAttr(qp, "CachedPlanSize"));
        var compileMs = IntAttr(qp, "CompileTime");
        var compileCpuMs = IntAttr(qp, "CompileCPU");
        var compileMemKb = IntAttr(qp, "CompileMemory");
        AddIfNotNull(s, "compileTimeMs", compileMs);
        if (compileMs is >= (int)Thresholds.HighCompileTimeMs || compileCpuMs is >= (int)Thresholds.HighCompileCpuMs)
        {
            var sev = compileCpuMs is >= (int)Thresholds.CriticalCompileCpuMs ? "high" : "medium";
            var detail = compileMs is not null ? $"Compilation took {compileMs} ms" : $"Compilation took {compileCpuMs} ms CPU";
            if (compileMs is not null && compileCpuMs is not null) detail += $" ({compileCpuMs} ms CPU)";
            Issue(sev, "high_compile_time", $"{detail}.",
                data: new JsonObject { ["compileTimeMs"] = compileMs, ["compileCpuMs"] = compileCpuMs, ["compileMemoryKb"] = compileMemKb });
        }
        AddIfNotNull(s, "compileCpuMs", compileCpuMs);
        AddIfNotNull(s, "memoryGrantKB", IntAttr(qp, "MemoryGrant"));

        double? grantedKb = null, maxUsedKb = null, grantWaitMs = null;
        var hasMaxUsed = false;
        if (qp.Element(Ns + "MemoryGrantInfo") is { } mgi)
        {
            s["memoryGrantInfo"] = AttributesToJson(mgi);
            grantedKb = Dbl(mgi, "GrantedMemory");
            maxUsedKb = Dbl(mgi, "MaxUsedMemory");
            hasMaxUsed = mgi.Attribute("MaxUsedMemory") is not null;
            grantWaitMs = Dbl(mgi, "GrantWaitTime");
            if (grantedKb is >= Thresholds.UnusedGrantMinKb && hasMaxUsed && maxUsedKb is not null && maxUsedKb.Value < grantedKb.Value * Thresholds.UnusedGrantUsedPct / 100)
                Issue("info", "excessive_memory_grant", $"Granted {grantedKb:0} KB but used only {maxUsedKb:0} KB.",
                    data: new JsonObject { ["grantedKb"] = grantedKb, ["usedKb"] = maxUsedKb });
        }

        double? stmtElapsedMs = null, stmtCpuMs = null, queryUdfElapsedMs = null, queryUdfCpuMs = null;
        if (qp.Element(Ns + "QueryTimeStats") is { } qts)
        {
            s["queryTimeStats"] = AttributesToJson(qts);
            stmtElapsedMs = Dbl(qts, "ElapsedTime");
            stmtCpuMs = Dbl(qts, "CpuTime");
            queryUdfElapsedMs = Dbl(qts, "UdfElapsedTime");
            queryUdfCpuMs = Dbl(qts, "UdfCpuTime");
        }

        var cursorPlan = stmt.Ancestors(Ns + "CursorPlan").FirstOrDefault();
        var ctx = new PlanStatementContext
        {
            StatementId = statementId,
            StatementType = statementType,
            RawStatementText = rawText,
            EstimatedCost = cost,
            OptimizationLevel = Attr(stmt, "StatementOptmLevel"),
            EarlyAbortReason = Attr(stmt, "StatementOptmEarlyAbortReason"),
            CardinalityEstimationModelVersion = IntAttr(stmt, "CardinalityEstimationModelVersion") ?? 0,
            DegreeOfParallelism = dop,
            NonParallelPlanReason = npr,
            CompileTimeMs = compileMs,
            CompileCpuMs = compileCpuMs,
            CompileMemoryKb = compileMemKb,
            GrantedMemoryKb = grantedKb,
            MaxUsedMemoryKb = maxUsedKb,
            HasMaxUsedMemory = hasMaxUsed,
            GrantWaitTimeMs = grantWaitMs,
            StatementElapsedMs = stmtElapsedMs,
            StatementCpuMs = stmtCpuMs,
            QueryUdfElapsedMs = queryUdfElapsedMs,
            QueryUdfCpuMs = queryUdfCpuMs,
            CursorActualType = cursorPlan is null ? null : Attr(cursorPlan, "CursorActualType"),
            CursorName = cursorPlan is null ? null : Attr(cursorPlan, "CursorName"),
        };

        if (ExtractStatsUsage(qp) is { Count: > 0 } stats) s["statsUsage"] = stats;
        if (ExtractParameters(qp, ctx, Issue) is { } parameters) s["parameters"] = parameters;
        if (qp.Element(Ns + "Warnings") is { } sw)
        {
            s["warnings"] = WarningsToJson(sw);
            foreach (var w in WarningIssues(sw)) Issue(w.Severity, w.Kind, w.Message, data: w.Data);
        }
        if (ExtractMissingIndexes(qp, ctx, Issue) is { } missingIndexes) s["missingIndexes"] = missingIndexes;
        if (ExtractWaitStats(qp, ctx) is { } waitStats) s["waitStats"] = waitStats;

        var operators = new List<JsonObject>();
        var tree = new List<string>();
        if (qp.Element(Ns + "RelOp") is { } top)
            ctx.RootNode = Walk(top, null, null, 0, ctx, operators, tree, Issue).Node;
        DeduplicateImplicitConversions(issues);
        ShowPlanRules.EvaluateStatement(ctx, Issue);
        if (ctx.RootNode is not null)
            ShowPlanRules.EvaluateTree(ctx.RootNode, ctx, issues, Issue);
        DeduplicateIssues(issues);

        var totalReads = operators.Sum(o => Num(o, "actualLogicalReads") ?? 0);
        if (operators.Any(o => o["actualLogicalReads"] is not null)) s["actualLogicalReads"] = totalReads;

        s["tree"] = Json.Strings(tree);
        s["hotspots"] = BuildHotspots(operators);
        if (options.IncludeOperators) s["operators"] = Json.Array(operators);
        return (s, issues);
    }

    private static JsonArray? ExtractStatsUsage(XElement qp)
    {
        if (qp.Element(Ns + "OptimizerStatsUsage") is not { } osu) return null;
        var stats = new JsonArray();
        foreach (var si in osu.Elements(Ns + "StatisticsInfo"))
        {
            var table = string.Join('.', new[] { Attr(si, "Schema"), Attr(si, "Table") }.Where(x => x is not null).Select(Plain));
            var entry = new JsonObject
            {
                ["table"] = table,
                ["statistics"] = Plain(Attr(si, "Statistics")),
            };
            AddIfNotNull(entry, "database", Attr(si, "Database"));
            AddIfNotNull(entry, "lastUpdate", Attr(si, "LastUpdate"));
            AddIfNotNull(entry, "modificationCount", Dbl(si, "ModificationCount"));
            AddIfNotNull(entry, "samplingPercent", Round(Dbl(si, "SamplingPercent")));
            stats.Add(entry);
        }
        return stats;
    }

    private static JsonArray? ExtractParameters(XElement qp, PlanStatementContext ctx, IssueSink issue)
    {
        if (qp.Element(Ns + "ParameterList") is not { } pl) return null;
        var parameters = new JsonArray();
        foreach (var p in pl.Elements(Ns + "ColumnReference"))
        {
            var pName = Attr(p, "Column") ?? "";
            var cv = Attr(p, "ParameterCompiledValue");
            var rv = Attr(p, "ParameterRuntimeValue");
            ctx.Parameters.Add(new PlanParameterInfo(pName, cv, rv));
            var o = new JsonObject { ["name"] = pName, ["dataType"] = Attr(p, "ParameterDataType") };
            AddIfNotNull(o, "compiledValue", cv);
            AddIfNotNull(o, "runtimeValue", rv);
            parameters.Add(o);
            if (cv is not null && rv is not null && cv != rv)
                issue("info", "parameter_sniffing", $"{pName} compiled with {cv} but executed with {rv}; check for parameter sensitivity.",
                    null, new JsonObject { ["evidence"] = $"{pName}: compiled {cv}, runtime {rv}", ["parameter"] = pName });
        }
        return parameters;
    }

    private static JsonArray? ExtractMissingIndexes(XElement qp, PlanStatementContext ctx, IssueSink issue)
    {
        if (qp.Element(Ns + "MissingIndexes") is not { } mis) return null;
        var arr = new JsonArray();
        foreach (var group in mis.Elements(Ns + "MissingIndexGroup"))
        {
            var impact = Dbl(group, "Impact") ?? 0;
            foreach (var mi in group.Elements(Ns + "MissingIndex"))
            {
                var cols = mi.Elements(Ns + "ColumnGroup").ToDictionary(
                    g => Attr(g, "Usage") ?? "",
                    g => g.Elements(Ns + "Column").Select(c => Attr(c, "Name") ?? "").ToList());
                var eq = cols.GetValueOrDefault("EQUALITY") ?? [];
                var ineq = cols.GetValueOrDefault("INEQUALITY") ?? [];
                var inc = cols.GetValueOrDefault("INCLUDE") ?? [];
                var db = Plain(Attr(mi, "Database"));
                var schema = Plain(Attr(mi, "Schema"));
                var tableName = ShowPlanPredicateAnalyzer.CleanTempTableName(Plain(Attr(mi, "Table")));
                ctx.MissingIndexes.Add(new PlanMissingIndexInfo(db, schema, tableName, impact, eq.Count, ineq.Count, inc.Count));
                var table = string.IsNullOrEmpty(schema) ? Data.SqlText.Quote(tableName) : Data.SqlText.Quote(schema, tableName);
                var create = Data.SqlText.FormatCreateNonClusteredIndex(table, tableName, eq.Concat(ineq).Select(Plain), inc.Select(Plain));
                arr.Add(new JsonObject
                {
                    ["impact"] = Round(impact),
                    ["database"] = Attr(mi, "Database"),
                    ["table"] = table,
                    ["equalityColumns"] = Json.Strings(eq),
                    ["inequalityColumns"] = Json.Strings(ineq),
                    ["includeColumns"] = Json.Strings(inc),
                    ["createStatement"] = create,
                });
                if (impact >= Thresholds.MissingIndexLowImpactPct)
                {
                    var plainTable = table.Replace("[", "").Replace("]", "");
                    issue(impact >= 50 ? "medium" : "info", "missing_index", $"Missing index on {plainTable} (estimated impact {impact:0.#}%): {create}",
                        null, new JsonObject { ["object"] = plainTable, ["impactPct"] = Round(impact), ["evidence"] = create });
                }
            }
        }
        return arr;
    }

    private static JsonArray? ExtractWaitStats(XElement qp, PlanStatementContext ctx)
    {
        if (qp.Element(Ns + "WaitStats") is not { } ws) return null;
        var waitArr = new JsonArray();
        foreach (var w in ws.Elements(Ns + "Wait"))
        {
            var wt = Attr(w, "WaitType") ?? "";
            var wtMs = Dbl(w, "WaitTimeMs") ?? 0;
            ctx.WaitStats.Add(new PlanWaitStatInfo(wt, wtMs));
            waitArr.Add(new JsonObject
            {
                ["waitType"] = wt,
                ["waitTimeMs"] = Dbl(w, "WaitTimeMs"),
                ["waitCount"] = Dbl(w, "WaitCount"),
            });
        }
        return waitArr;
    }

    /// <summary>Merges statement-level PlanAffectingConvert warnings into matching operator-level CONVERT_IMPLICIT issues to avoid duplicates.</summary>
    private static void DeduplicateImplicitConversions(List<JsonObject> issues)
    {
        static string Norm(string? s) => s is null ? "" : string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

        var nodeConverts = new List<(JsonObject Issue, string NormExpr, string? InnerExpr)>();
        foreach (var issue in issues)
        {
            if (issue["kind"]?.GetValue<string>() == "implicit_conversion" && issue["nodeId"] is not null)
            {
                var norm = Norm(issue["data"]?["evidence"]?.GetValue<string>());
                nodeConverts.Add((issue, norm, ConvertExpression(norm)));
            }
        }
        if (nodeConverts.Count == 0) return;

        static bool Matches(string stmtExpr, string? stmtInner, string nodeExpr, string? nodeInner)
        {
            if (stmtExpr.Length == 0 || nodeExpr.Length == 0) return false;
            if (nodeExpr.Equals(stmtExpr, StringComparison.OrdinalIgnoreCase)
                || nodeExpr.Contains(stmtExpr, StringComparison.OrdinalIgnoreCase)
                || stmtExpr.Contains(nodeExpr, StringComparison.OrdinalIgnoreCase))
                return true;
            // PlanAffectingConvert may omit/include database qualifier or alias compared to the operator predicate; match by normalized CONVERT_IMPLICIT(..., col, 0) inner token.
            return stmtInner is not null && nodeInner is not null && stmtInner.Equals(nodeInner, StringComparison.OrdinalIgnoreCase);
        }

        for (var i = issues.Count - 1; i >= 0; i--)
        {
            var stmtIssue = issues[i];
            if (stmtIssue["kind"]?.GetValue<string>() != "implicit_conversion" || stmtIssue["nodeId"] is not null) continue;
            var stmtExpr = Norm(stmtIssue["data"]?["evidence"]?.GetValue<string>());
            var stmtInner = ConvertExpression(stmtExpr);
            JsonObject? matched = null;
            foreach (var nc in nodeConverts)
            {
                if (Matches(stmtExpr, stmtInner, nc.NormExpr, nc.InnerExpr))
                {
                    matched = nc.Issue;
                    break;
                }
            }
            if (matched is null) continue;
            if (stmtIssue["severity"]?.GetValue<string>() == "high") matched["severity"] = "high";
            if (stmtIssue["data"]?["convertIssue"] is { } ci)
            {
                var data = matched["data"] as JsonObject ?? (JsonObject)(matched["data"] = new JsonObject());
                data["convertIssue"] ??= ci.DeepClone();
            }
            issues.RemoveAt(i);
        }
    }

    /// <summary>Suppresses generic statement/node issues when a more specific rule already explains the same root cause.</summary>
    private static void DeduplicateIssues(List<JsonObject> issues)
    {
        HashSet<int>? scanMisestNodes = null;
        HashSet<int>? specificScanNodes = null;
        Dictionary<int, JsonObject>? scalarUdfByNode = null;
        var hasExcessiveGrantWarning = false;

        foreach (var issue in issues)
        {
            var kind = issue["kind"]?.GetValue<string>();
            var nodeId = issue["nodeId"]?.GetValue<int>();
            if (kind == "scan_cardinality_misestimate" && nodeId is { } sm)
            {
                (scanMisestNodes ??= []).Add(sm);
                (specificScanNodes ??= []).Add(sm);
            }
            else if (kind is "bare_scan" or "non_sargable_predicate" && nodeId is { } sn)
            {
                (specificScanNodes ??= []).Add(sn);
            }
            else if (kind == "memory_grant"
                && string.Equals(issue["data"]?["evidence"]?.GetValue<string>(), "ExcessiveGrant", StringComparison.OrdinalIgnoreCase))
            {
                hasExcessiveGrantWarning = true;
            }
            else if (kind == "scalar_udf" && nodeId is { } un)
            {
                (scalarUdfByNode ??= []).TryAdd(un, issue);
            }
        }

        for (var i = issues.Count - 1; i >= 0; i--)
        {
            var issue = issues[i];
            var kind = issue["kind"]?.GetValue<string>();
            var nodeId = issue["nodeId"]?.GetValue<int>();

            if (kind == "scan" && nodeId is { } sNode && specificScanNodes?.Contains(sNode) == true)
            {
                issues.RemoveAt(i);
            }
            else if (kind == "cardinality_misestimate" && nodeId is { } cNode && scanMisestNodes?.Contains(cNode) == true)
            {
                issues.RemoveAt(i);
            }
            else if (kind == "excessive_memory_grant" && hasExcessiveGrantWarning)
            {
                issues.RemoveAt(i);
            }
            else if (kind == "udf_execution" && nodeId is { } uNode && scalarUdfByNode?.TryGetValue(uNode, out var scalarUdf) == true)
            {
                if (issue["severity"]?.GetValue<string>() == "high") scalarUdf["severity"] = "high";
                if (issue["data"] is JsonObject src)
                {
                    var dst = scalarUdf["data"] as JsonObject ?? (JsonObject)(scalarUdf["data"] = new JsonObject());
                    if (src["udfElapsedMs"] is { } el) dst["udfElapsedMs"] = el.DeepClone();
                    if (src["udfCpuMs"] is { } cpu) dst["udfCpuMs"] = cpu.DeepClone();
                }
                issues.RemoveAt(i);
            }
        }
    }

    private static JsonArray BuildHotspots(List<JsonObject> operators)
    {
        var totalSelfCpu = operators.Sum(o => Num(o, "selfCpuMs") ?? 0);
        var totalSelfElapsed = operators.Sum(o => Num(o, "selfElapsedMs") ?? 0);
        var totalReads = operators.Sum(o => Num(o, "actualLogicalReads") ?? 0);
        var useActual = totalSelfCpu > 0 || totalSelfElapsed > 0 || totalReads > 0;

        static (double Score, string Basis) Rank(JsonObject o, bool useActual, double totalCpu, double totalElapsed, double totalReads)
        {
            if (!useActual) return (Num(o, "costPercent") ?? -1, "estimatedCost");
            var cpuShare = totalCpu > 0 ? (Num(o, "selfCpuMs") ?? 0) / totalCpu : 0;
            var elapsedShare = totalElapsed > 0 ? (Num(o, "selfElapsedMs") ?? 0) / totalElapsed : 0;
            var readsShare = totalReads > 0 ? (Num(o, "actualLogicalReads") ?? 0) / totalReads : 0;
            if (cpuShare >= elapsedShare && cpuShare >= readsShare && cpuShare > 0) return (cpuShare, "cpu");
            if (readsShare >= elapsedShare && readsShare > 0) return (readsShare, "reads");
            if (elapsedShare > 0) return (elapsedShare, "elapsed");
            return (0, "estimatedCost");
        }

        var ranked = operators
            .Select(o => (Op: o, Rank: Rank(o, useActual, totalSelfCpu, totalSelfElapsed, totalReads)))
            .Where(x => useActual ? (x.Rank.Score > 0 || x.Op["costPercent"] is not null) : x.Op["costPercent"] is not null)
            .OrderByDescending(x => x.Rank.Score)
            .ThenByDescending(x => Num(x.Op, "costPercent") ?? 0)
            .Take(5);

        var arr = new JsonArray();
        foreach (var (o, rank) in ranked)
        {
            var h = new JsonObject
            {
                ["nodeId"] = o["nodeId"]?.DeepClone(),
                ["physicalOp"] = o["physicalOp"]?.DeepClone(),
                ["object"] = o["object"]?.DeepClone(),
                ["costPercent"] = o["costPercent"]?.DeepClone(),
                ["basis"] = rank.Basis,
            };
            CopyIfPresent(o, h, "selfCpuMs");
            CopyIfPresent(o, h, "selfElapsedMs");
            CopyIfPresent(o, h, "actualLogicalReads");
            CopyIfPresent(o, h, "actualRows");
            CopyIfPresent(o, h, "actualExecutions");
            arr.Add(h);
        }
        return arr;
    }

    private readonly record struct WalkResult(PlanNodeInfo Node, double? SubtreeElapsedMs, double? SubtreeCpuMs, double SubtreeReads);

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

    private static RelOpParts CollectRelOpParts(XElement relop)
    {
        var parts = new RelOpParts();
        var stack = new Stack<XElement>();
        PushChildrenReversed(stack, relop);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            var name = e.Name.LocalName;
            if (name == "RelOp")
            {
                parts.ChildRelOps.Add(e);
                continue;
            }
            switch (name)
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
            PushChildrenReversed(stack, e);
        }
        return parts;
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

    private static RuntimeStats ExtractRuntimeInfo(XElement relop, JsonObject o)
    {
        var rt = new RuntimeStats();
        if (relop.Element(Ns + "RunTimeInformation") is not { } rti) return rt;

        rt.HasActualStats = true;
        double rowsSum = 0, execsSum = 0, rowsReadSum = 0, elapsedMax = 0, cpuSum = 0, readsSum = 0, physicalReads = 0, lobReads = 0;
        bool hasElapsed = false, hasCpu = false, hasReads = false;
        int workerCount = 0;
        double workerTotal = 0, workerMax = double.MinValue, workerMin = double.MaxValue;

        foreach (var t in rti.Elements(Ns + "RunTimeCountersPerThread"))
        {
            var tid = IntAttr(t, "Thread") ?? 0;
            var tr = Dbl(t, "ActualRows") ?? 0;
            var te = Dbl(t, "ActualExecutions") ?? 0;
            rowsSum += tr;
            execsSum += te;
            rt.ActualRebinds += Dbl(t, "ActualRebinds") ?? 0;
            rt.ActualRewinds += Dbl(t, "ActualRewinds") ?? 0;
            rt.UdfElapsedMs += Dbl(t, "ActualUdfElapsedms") ?? 0;
            rt.UdfCpuMs += Dbl(t, "ActualUdfCPUms") ?? 0;
            rt.PerThreadStats.Add(new PlanThreadStat(tid, tr, te));

            if (t.Attribute("ActualRowsRead") is not null)
            {
                rt.HasActualRowsRead = true;
                rowsReadSum += Dbl(t, "ActualRowsRead") ?? 0;
            }
            if (t.Attribute("ActualElapsedms") is not null)
            {
                var el = Dbl(t, "ActualElapsedms") ?? 0;
                if (!hasElapsed || el > elapsedMax) elapsedMax = el;
                hasElapsed = true;
            }
            if (t.Attribute("ActualCPUms") is not null)
            {
                hasCpu = true;
                cpuSum += Dbl(t, "ActualCPUms") ?? 0;
            }
            if (t.Attribute("ActualLogicalReads") is not null)
            {
                hasReads = true;
                readsSum += Dbl(t, "ActualLogicalReads") ?? 0;
            }
            physicalReads += Dbl(t, "ActualPhysicalReads") ?? 0;
            lobReads += Dbl(t, "ActualLobLogicalReads") ?? 0;
            if (rt.ActualExecMode is null && Attr(t, "ActualExecutionMode") is { Length: > 0 } aem)
                rt.ActualExecMode = aem;

            if (tid > 0)
            {
                workerCount++;
                workerTotal += tr;
                if (tr > workerMax) workerMax = tr;
                if (tr < workerMin) workerMin = tr;
            }
        }

        rt.ActualRows = rowsSum;
        rt.ActualExecs = execsSum;
        o["actualRows"] = rt.ActualRows;
        o["actualExecutions"] = rt.ActualExecs;
        if (rt.HasActualRowsRead)
        {
            rt.ActualRowsRead = rowsReadSum;
            o["actualRowsRead"] = rt.ActualRowsRead;
        }
        if (hasElapsed)
        {
            rt.ActualElapsedMs = elapsedMax;
            o["actualElapsedMs"] = rt.ActualElapsedMs;
        }
        if (hasCpu)
        {
            rt.ActualCpuMs = cpuSum;
            o["actualCpuMs"] = rt.ActualCpuMs;
        }
        if (hasReads)
        {
            rt.ActualLogicalReads = readsSum;
            o["actualLogicalReads"] = rt.ActualLogicalReads;
        }
        if (physicalReads > 0) o["actualPhysicalReads"] = physicalReads;
        if (lobReads > 0) o["actualLobLogicalReads"] = lobReads;
        AddIfNotNull(o, "actualExecutionMode", rt.ActualExecMode);

        // Detect uneven row distribution across parallel worker threads (Thread > 0).
        if (workerCount >= 2)
        {
            var avg = workerTotal / workerCount;
            var maxPct = workerTotal > 0 ? Math.Round(workerMax / workerTotal * 100, 1) : 0;
            if (workerTotal >= Thresholds.ParallelSkewMinRows && workerMax >= avg * Thresholds.ParallelSkewRatio && maxPct >= Thresholds.ParallelSkewMinSharePct)
            {
                rt.ThreadSkew = new JsonObject
                {
                    ["threads"] = workerCount,
                    ["totalRows"] = workerTotal,
                    ["maxThreadRows"] = workerMax,
                    ["minThreadRows"] = workerMin,
                    ["maxThreadPct"] = maxPct,
                };
                o["threadSkew"] = rt.ThreadSkew;
            }
        }
        return rt;
    }

    private static WalkResult Walk(XElement relop, int? parentId, PlanNodeInfo? parentNode, int depth, PlanStatementContext ctx, List<JsonObject> operators, List<string> tree,
        IssueSink issue)
    {
        var statementCost = ctx.EstimatedCost;
        var nodeId = IntAttr(relop, "NodeId");
        var physical = Attr(relop, "PhysicalOp") ?? "?";
        var logical = Attr(relop, "LogicalOp");
        var subtree = Dbl(relop, "EstimatedTotalSubtreeCost") ?? 0;
        var parts = CollectRelOpParts(relop);
        var children = parts.ChildRelOps;
        double childSubtreeSum = 0;
        foreach (var c in children) childSubtreeSum += Dbl(c, "EstimatedTotalSubtreeCost") ?? 0;
        var own = Math.Max(0, subtree - childSubtreeSum);
        double? pct = statementCost > 0 ? Math.Round(own / statementCost * 100, 1) : null;
        var estRows = Dbl(relop, "EstimateRows");
        var estRebinds = Dbl(relop, "EstimateRebinds") ?? 0;
        var estRewinds = Dbl(relop, "EstimateRewinds") ?? 0;
        var estExecs = Dbl(relop, "EstimateRebinds") is { } rb ? Round(rb + estRewinds + 1) : null;

        var o = new JsonObject
        {
            ["nodeId"] = nodeId,
            ["parentNodeId"] = parentId,
            ["depth"] = depth,
            ["physicalOp"] = physical,
            ["logicalOp"] = logical,
        };

        var objEl = parts.ObjectEl;
        string? dbName = null, schemaName = null, tableName = null, objectName = null, alias = null;
        if (objEl is not null)
        {
            dbName = Attr(objEl, "Database") is { } d ? Plain(d) : null;
            schemaName = Attr(objEl, "Schema") is { } sc ? Plain(sc) : null;
            tableName = Attr(objEl, "Table") is { } tb ? Plain(tb) : null;
            var table = string.IsNullOrEmpty(schemaName) ? (tableName ?? "")
                : string.IsNullOrEmpty(tableName) ? schemaName : $"{schemaName}.{tableName}";
            objectName = table + (Attr(objEl, "Index") is { } ix ? "." + Plain(ix) : "");
            o["object"] = objectName;
            alias = Attr(objEl, "Alias") is { } a ? Plain(a) : null;
            AddIfNotNull(o, "alias", alias);
        }

        o["estimatedRows"] = Round(estRows);
        var estRowsRead = Dbl(relop, "EstimatedRowsRead");
        AddIfNotNull(o, "estimatedRowsRead", Round(estRowsRead));
        AddIfNotNull(o, "estimatedExecutions", estExecs);
        o["estimatedSubtreeCost"] = Round(subtree);
        o["costPercent"] = pct;
        AddIfNotNull(o, "parallel", Attr(relop, "Parallel") is "1" or "true" ? true : null);
        var execMode = Attr(relop, "EstimatedExecutionMode");
        AddIfNotNull(o, "executionMode", execMode);

        var rt = ExtractRuntimeInfo(relop, o);

        // Columns, predicates and operator-specific metadata.
        var outCols = OutputColumnList(relop);
        if (outCols.Count > 0) o["outputColumns"] = Json.Strings(outCols);
        if (parts.OrderByColumns is { Count: > 0 })
            o["orderBy"] = Json.Strings(SortColumnList(parts.OrderByColumns));
        AddColList(o, "hashKeysBuild", parts.HashKeysBuild);
        AddColList(o, "hashKeysProbe", parts.HashKeysProbe);
        var outerRefList = parts.OuterReferences is null ? [] : parts.OuterReferences
            .SelectMany(e => e.Elements(Ns + "ColumnReference"))
            .Select(ShortColumnRef)
            .Distinct()
            .Take(20)
            .ToList();
        if (outerRefList.Count > 0) o["outerReferences"] = Json.Strings(outerRefList);
        AddColList(o, "outerJoinColumns", parts.OuterJoinColumns);
        AddColList(o, "innerJoinColumns", parts.InnerJoinColumns);

        var seek = ExtractSeekPredicate(parts.SeekKeys, parts.SeekPredicates);
        var predicate = parts.Predicates?
            .Select(e => e.Element(Ns + "ScalarOperator")).Where(e => e is not null)
            .Select(e => Attr(e!, "ScalarString")).FirstOrDefault(x => x is not null);
        var residual = parts.Residuals is null ? "" : string.Join(" AND ", parts.Residuals
            .Select(e => e.Element(Ns + "ScalarOperator")).Where(e => e is not null)
            .Select(e => Attr(e!, "ScalarString")).OfType<string>().Distinct());
        if (seek.Length > 0) o["seekPredicate"] = Clip(seek, 1000);
        if (predicate is not null) o["predicate"] = Clip(predicate, 1000);
        if (residual.Length > 0 && residual != predicate) o["residualPredicate"] = Clip(residual, 1000);

        var definedValues = parts.DefinedValues is null ? "" : string.Join(", ", parts.DefinedValues
            .SelectMany(e => e.Elements(Ns + "ScalarOperator"))
            .Select(e => Attr(e, "ScalarString"))
            .OfType<string>());
        var constantScanValues = parts.ConstantScans is null ? "" : string.Join(", ", parts.ConstantScans
            .SelectMany(e => e.Descendants(Ns + "ScalarOperator"))
            .Select(e => Attr(e, "ScalarString"))
            .OfType<string>());
        var warnEl = relop.Element(Ns + "Warnings");
        var hasSpillWarning = warnEl is not null
            && warnEl.Elements().Any(e => e.Name.LocalName is "SpillToTempDb" or "HashSpillDetails" or "SortSpillDetails" or "ExchangeSpillDetails" or "SpillOccurred");

        var nodeInfo = new PlanNodeInfo
        {
            NodeId = nodeId,
            Parent = parentNode,
            PhysicalOp = physical,
            LogicalOp = logical,
            DatabaseName = dbName,
            SchemaName = schemaName,
            TableName = tableName,
            ObjectName = objectName,
            Alias = alias,
            EstimatedRows = estRows,
            EstimateRowsWithoutRowGoal = Dbl(relop, "EstimateRowsWithoutRowGoal"),
            EstimatedRowsRead = estRowsRead,
            TableCardinality = Dbl(relop, "TableCardinality"),
            HasTableCardinality = relop.Attribute("TableCardinality") is not null,
            EstimatedSubtreeCost = subtree,
            CostPercent = pct,
            EstimateRebinds = estRebinds,
            EstimateRewinds = estRewinds,
            ExecutionMode = execMode,
            ActualExecutionMode = rt.ActualExecMode,
            Lookup = Attr(parts.IndexScanEl, "Lookup") is "1" or "true",
            Ordered = Attr(parts.IndexScanEl, "Ordered") is "1" or "true",
            ManyToMany = Attr(parts.MergeEl, "ManyToMany") is "1" or "true",
            IsAdaptive = Attr(relop, "IsAdaptive") is "1" or "true",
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
            Predicate = predicate,
            SeekPredicate = seek.Length > 0 ? seek : null,
            OutputColumns = OutputColumns(relop) is { Length: > 0 } oc ? oc : null,
            DefinedValues = definedValues.Length > 0 ? definedValues : null,
            ConstantScanValues = constantScanValues.Length > 0 ? constantScanValues : null,
            OuterReferences = outerRefList.Count > 0 ? string.Join(", ", outerRefList) : null,
            HasSpillWarning = hasSpillWarning,
        };
        nodeInfo.PerThreadStats.AddRange(rt.PerThreadStats);
        parentNode?.Children.Add(nodeInfo);

        if (warnEl is not null)
        {
            o["warnings"] = WarningsToJson(warnEl);
            foreach (var wi in WarningIssues(warnEl)) issue(wi.Severity, wi.Kind, $"Node {nodeId} {physical}: {wi.Message}", nodeId, NodeData(nodeInfo, wi.Data));
        }

        EvaluateInlineNodeHeuristics(nodeInfo, ctx, relop, parts, rt.ThreadSkew, issue);
        operators.Add(o);

        // Reserve this node's tree slot in pre-order, then recurse so selfCpuMs/selfElapsedMs can be computed.
        var treeIndex = tree.Count;
        tree.Add("");

        var childResults = new List<WalkResult>(children.Count);
        foreach (var child in children) childResults.Add(Walk(child, nodeId, nodeInfo, depth + 1, ctx, operators, tree, issue));

        var (subtreeElapsedMs, subtreeCpuMs, subtreeReads) = ComputeSelfMetrics(nodeInfo, o, childResults);
        tree[treeIndex] = FormatTreeLine(nodeInfo, depth, estExecs, o["warnings"] is not null || rt.ThreadSkew is not null);

        return new WalkResult(nodeInfo, subtreeElapsedMs, subtreeCpuMs, subtreeReads);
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
        var nodeId = node.NodeId;
        var physical = node.PhysicalOp;
        var pct = node.CostPercent;
        var predicate = node.Predicate;
        var seek = node.SeekPredicate ?? "";

        if (predicate is not null || seek.Length > 0)
        {
            var scanIdentity = node.GetScanIdentity();
            if ((predicate is not null && ShowPlanPredicateAnalyzer.ConvertImplicitWrapsColumn(predicate, scanIdentity))
                || (seek.Length > 0 && ShowPlanPredicateAnalyzer.ConvertImplicitWrapsColumn(seek, scanIdentity)))
                issue("medium", "implicit_conversion", $"{label}: CONVERT_IMPLICIT in a predicate can prevent index seeks and skew estimates.", nodeId,
                    NodeData(node, new JsonObject { ["evidence"] = ConvertExpression(predicate ?? "") ?? ConvertExpression(seek) ?? Clip(predicate ?? seek, 300) }));
        }
        if (physical == "RID Lookup")
            issue("medium", "rid_lookup", $"{label}: RID lookup on a heap table (no clustered index); add a clustered index or make the nonclustered index covering.", nodeId,
                NodeData(node, new JsonObject { ["evidence"] = node.OutputColumns is { Length: > 0 } rcols ? "output columns: " + rcols : null }));
        else if (physical == "Key Lookup" && (pct >= Thresholds.LookupMinCostPct || node.ActualExecutions >= Thresholds.LookupMinActualExecutions))
        {
            var filteredNote = node.HasActualStats && node.ActualExecutions is > 0 && node.ActualRows is not null && node.ActualRows.Value < node.ActualExecutions.Value && predicate is not null
                ? $" (residual predicate filtered {node.ActualExecutions.Value - node.ActualRows.Value:0} rows)"
                : "";
            issue("medium", "lookup", $"{label}: lookup costs {pct}% / {node.ActualExecutions ?? 0} executions{filteredNote}; consider a covering index (INCLUDE columns).", nodeId,
                NodeData(node, new JsonObject { ["evidence"] = node.OutputColumns is { Length: > 0 } cols ? "output columns: " + cols : null }));
        }

        var rowsRead = node.EstimatedRowsRead ?? node.TableCardinality ?? node.EstimatedRows ?? 0;
        var hasRealPredicate = predicate is not null && !ShowPlanPredicateAnalyzer.IsProbeOnly(predicate);
        if (physical is "Table Scan" or "Clustered Index Scan" or "Index Scan"
            && !(node.HasActualStats && (node.ActualExecutions ?? 0) == 0)
            && pct >= Thresholds.ScanMinCostPct
            && (ctx.EstimatedCost >= Thresholds.ScanMinStatementCost || rowsRead >= Thresholds.ScanMinRowsRead))
        {
            var scanShare = node.HasActualStats && ctx.StatementElapsedMs is > 0 && node.ActualElapsedMs is > 0
                ? node.ActualElapsedMs.Value / ctx.StatementElapsedMs.Value * 100
                : (pct ?? 0);
            var scanSeverity = scanShare >= 90 || (scanShare >= 50 && ShowPlanRules.HasSignificantIoWaits(ctx.WaitStats))
                ? "high"
                : "medium";
            issue(scanSeverity, "scan", $"{label}: scan accounts for {pct}% of the statement cost{(hasRealPredicate ? " and filters rows with a residual predicate; an index on the predicate columns may help" : "")}.", nodeId,
                NodeData(node, new JsonObject { ["evidence"] = hasRealPredicate ? "predicate: " + Clip(predicate!, 280) : null, ["estimatedRowsRead"] = Round(rowsRead) }));
        }
        if (physical is "Sort" && pct >= Thresholds.SortMinCostPct)
            issue("info", "sort", $"{label}: sort accounts for {pct}% of the statement cost; an index providing the order may help.", nodeId,
                NodeData(node, new JsonObject { ["evidence"] = SortColumns(parts.OrderByColumns) is { Length: > 0 } sc ? "order by: " + sc : null }));
        if (node.ActualRows is not null && node.ActualExecutions is > 0 && node.EstimatedRows is not null)
        {
            var actualPerExec = node.ActualRows.Value / node.ActualExecutions.Value;
            var hi = Math.Max(actualPerExec, node.EstimatedRows.Value);
            var lo = Math.Max(Math.Min(actualPerExec, node.EstimatedRows.Value), 1);
            if (hi >= Thresholds.CardinalityMisestimateMinRows && hi / lo >= Thresholds.CardinalityMisestimateRatio)
                issue("medium", "cardinality_misestimate", $"{label}: estimated {Round(node.EstimatedRows)} rows per execution but actual {Round(actualPerExec)} ({hi / lo:0}x off). Check statistics, parameter sniffing or predicates the optimizer cannot estimate.", nodeId,
                    NodeData(node, new JsonObject { ["actualRowsPerExecution"] = Round(actualPerExec), ["misestimateFactor"] = Math.Round(hi / lo, 1) }));
        }
        if (threadSkew is not null)
        {
            var maxPct = threadSkew["maxThreadPct"]!.GetValue<double>();
            var maxRows = threadSkew["maxThreadRows"]!.GetValue<double>();
            var total = threadSkew["totalRows"]!.GetValue<double>();
            var threadsCount = threadSkew["threads"]!.GetValue<int>();
            var isBatchSortByDesign = physical == "Sort"
                && string.Equals(node.ActualExecutionMode ?? node.ExecutionMode, "Batch", StringComparison.OrdinalIgnoreCase)
                && node.Parent?.PhysicalOp != "Window Aggregate";
            var skewSeverity = isBatchSortByDesign ? "info" : "medium";
            var skewNote = isBatchSortByDesign ? " (batch mode Sort outputs on a single thread by design)" : "";
            issue(skewSeverity, "parallel_skew", $"{label}: parallel thread skew ({maxPct:0.#}% of {total:0} rows processed by 1 of {threadsCount} threads){skewNote}.", nodeId,
                NodeData(node, new JsonObject
                {
                    ["threads"] = threadsCount,
                    ["maxThreadRows"] = maxRows,
                    ["maxThreadPct"] = maxPct,
                    ["evidence"] = $"{maxRows:0}/{total:0} rows ({maxPct:0.#}%) on 1/{threadsCount} threads",
                }));
        }

        // Non-inlined scalar UDFs (one call per row, serial plan).
        if (parts.UserDefinedFunctions is not null)
        {
            foreach (var fn in parts.UserDefinedFunctions.Select(e => Attr(e, "FunctionName")).OfType<string>()
                         .Select(Data.SqlText.StripBrackets).Distinct())
                issue("high", "scalar_udf", $"{label}: scalar function {fn} is called per row (not inlined).", nodeId,
                    NodeData(node, new JsonObject { ["evidence"] = fn, ["function"] = fn }));
        }
        if (node.IsTableVariable)
        {
            var isMod = ctx.StatementType is "INSERT" or "UPDATE" or "DELETE" or "MERGE"
                && (physical.Contains("Insert", StringComparison.OrdinalIgnoreCase)
                    || physical.Contains("Update", StringComparison.OrdinalIgnoreCase)
                    || physical.Contains("Delete", StringComparison.OrdinalIgnoreCase)
                    || physical.Contains("Merge", StringComparison.OrdinalIgnoreCase));
            issue(isMod ? "high" : "medium", "table_variable",
                isMod
                    ? $"{label}: modifying a table variable forces the entire plan to run single-threaded; use a #temp table instead."
                    : $"{label}: table variable (no statistics; estimates are fixed or low).",
                nodeId,
                NodeData(node, new JsonObject { ["evidence"] = node.TableName, ["modifiesTableVariable"] = isMod ? true : null }));
        }
        if (physical == "Index Spool" && node.LogicalOp == "Eager Spool")
        {
            var (spoolTable, spoolIndex) = SpoolIndex(relop);
            issue("high", "eager_index_spool", $"{label}: the optimizer builds a temporary index on every execution; create a real index instead.", nodeId,
                NodeData(node, new JsonObject { ["object"] = spoolTable ?? node.ObjectName, ["evidence"] = spoolIndex }));
        }
        if (physical == "Table-valued function" && parts.ObjectEl is not null
            && !(string.IsNullOrEmpty(node.DatabaseName) && string.IsNullOrEmpty(node.SchemaName))
            && !string.Equals(node.SchemaName, "sys", StringComparison.OrdinalIgnoreCase))
            issue("medium", "multi_statement_tvf", $"{label}: multi-statement table-valued function (fixed estimates, runs as a black box).", nodeId, NodeData(node));
        if (RemoteOps.Contains(physical))
            issue("medium", "remote_query", $"{label}: remote operator (linked server).", nodeId,
                NodeData(node, new JsonObject
                {
                    ["evidence"] = parts.RemoteElements?
                    .Select(e => Attr(e, "RemoteQuery") ?? Attr(e, "RemoteSource")).FirstOrDefault(x => x is not null)
                }));
    }

    private static (double? SubtreeElapsedMs, double? SubtreeCpuMs, double SubtreeReads) ComputeSelfMetrics(
        PlanNodeInfo node,
        JsonObject o,
        List<WalkResult> childResults)
    {
        // Row mode ActualElapsedms / ActualCPUms are cumulative over the subtree; Batch mode values are operator-only.
        var isBatch = string.Equals(node.ActualExecutionMode, "Batch", StringComparison.OrdinalIgnoreCase);
        double? subtreeElapsedMs = null, subtreeCpuMs = null;

        if (node.ActualElapsedMs is not null)
        {
            var childElapsed = childResults.Sum(c => c.SubtreeElapsedMs ?? 0);
            var selfElapsedMs = isBatch ? node.ActualElapsedMs.Value : Math.Max(0, node.ActualElapsedMs.Value - childElapsed);
            subtreeElapsedMs = isBatch ? node.ActualElapsedMs.Value + childElapsed : node.ActualElapsedMs.Value;
            o["selfElapsedMs"] = Round(selfElapsedMs);
            node.SelfElapsedMs = selfElapsedMs;
        }
        else if (childResults.Any(c => c.SubtreeElapsedMs is not null))
        {
            subtreeElapsedMs = childResults.Sum(c => c.SubtreeElapsedMs ?? 0);
        }

        if (node.ActualCpuMs is not null)
        {
            var childCpu = childResults.Sum(c => c.SubtreeCpuMs ?? 0);
            var selfCpuMs = isBatch ? node.ActualCpuMs.Value : Math.Max(0, node.ActualCpuMs.Value - childCpu);
            subtreeCpuMs = isBatch ? node.ActualCpuMs.Value + childCpu : node.ActualCpuMs.Value;
            o["selfCpuMs"] = Round(selfCpuMs);
            node.SelfCpuMs = selfCpuMs;
        }
        else if (childResults.Any(c => c.SubtreeCpuMs is not null))
        {
            subtreeCpuMs = childResults.Sum(c => c.SubtreeCpuMs ?? 0);
        }

        var subtreeReads = (node.ActualLogicalReads ?? 0) + childResults.Sum(c => c.SubtreeReads);
        node.SubtreeReads = subtreeReads;
        return (subtreeElapsedMs, subtreeCpuMs, subtreeReads);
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

    private sealed record WarningIssue(string Severity, string Kind, string Message, JsonObject? Data = null);

    private static IEnumerable<WarningIssue> WarningIssues(XElement warnings)
    {
        foreach (var a in warnings.Attributes().Where(a => a.Value is "1" or "true"))
        {
            yield return a.Name.LocalName switch
            {
                "NoJoinPredicate" => new WarningIssue("high", "no_join_predicate", "Join without a join predicate (possible cartesian product).", new JsonObject { ["evidence"] = "NoJoinPredicate" }),
                "UnmatchedIndexes" => new WarningIssue("info", "unmatched_indexes", "Filtered indexes could not be used because of parameterization."),
                var n => new WarningIssue("info", Json.CamelCase(n), $"Warning: {n}.", new JsonObject { ["evidence"] = n }),
            };
        }
        foreach (var e in warnings.Elements())
        {
            var name = e.Name.LocalName;
            yield return name switch
            {
                "SpillToTempDb" or "HashSpillDetails" or "SortSpillDetails" or "ExchangeSpillDetails" or "SpillOccurred" =>
                    new WarningIssue("high", "spill", $"Operator spilled to tempdb ({name}{(Attr(e, "SpillLevel") is { } lvl ? $", level {lvl}" : "")}); memory grant too small or estimate too low.",
                        new JsonObject { ["evidence"] = name, ["spillLevel"] = Dbl(e, "SpillLevel"), ["spilledThreads"] = Dbl(e, "SpilledThreadCount"), ["writesToTempDb"] = Dbl(e, "WritesToTempDb") }),
                "ColumnsWithNoStatistics" =>
                    new WarningIssue("medium", "missing_statistics", "Columns without statistics: " + string.Join(", ", e.Elements(Ns + "ColumnReference").Select(ColumnRef)),
                        new JsonObject { ["evidence"] = string.Join(", ", e.Elements(Ns + "ColumnReference").Select(ColumnRef)) }),
                "ColumnsWithStaleStatistics" =>
                    new WarningIssue("medium", "stale_statistics", "Columns with stale statistics: " + string.Join(", ", e.Elements(Ns + "ColumnReference").Select(ColumnRef)),
                        new JsonObject { ["evidence"] = string.Join(", ", e.Elements(Ns + "ColumnReference").Select(ColumnRef)) }),
                "PlanAffectingConvert" =>
                    new WarningIssue(Attr(e, "ConvertIssue") == "Seek Plan" ? "high" : "medium", "implicit_conversion",
                        $"Type conversion may affect {Attr(e, "ConvertIssue")}: {Attr(e, "Expression")}",
                        new JsonObject { ["evidence"] = Attr(e, "Expression"), ["convertIssue"] = Attr(e, "ConvertIssue") }),
                "MemoryGrantWarning" =>
                    new WarningIssue("medium", "memory_grant", $"{Attr(e, "GrantWarningKind")}: requested {Attr(e, "RequestedMemory")} KB, granted {Attr(e, "GrantedMemory")} KB, used {Attr(e, "MaxUsedMemory")} KB.",
                        new JsonObject { ["evidence"] = Attr(e, "GrantWarningKind"), ["requestedKb"] = Dbl(e, "RequestedMemory"), ["grantedKb"] = Dbl(e, "GrantedMemory"), ["usedKb"] = Dbl(e, "MaxUsedMemory") }),
                "Wait" =>
                    new WarningIssue("info", "wait", $"Waited {Attr(e, "WaitTime")} ms on {Attr(e, "WaitType")}.",
                        new JsonObject { ["evidence"] = Attr(e, "WaitType"), ["waitMs"] = Dbl(e, "WaitTime") }),
                _ => new WarningIssue("info", Json.CamelCase(name), $"Warning: {name}.", new JsonObject { ["evidence"] = name }),
            };
        }
    }

    private static JsonObject WarningsToJson(XElement warnings)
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

    /// <summary>Formats SeekKeys (column + operator + expression) across SeekPredicateNew / SeekPredicate / Spool elements.</summary>
    internal static string ExtractSeekPredicate(List<XElement>? seekKeysList, List<XElement>? seekPredicatesList = null)
    {
        if (seekKeysList is { Count: > 0 })
        {
            var groups = new List<string>();
            foreach (var sk in seekKeysList.Take(6))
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
                if (parts.Count > 0) groups.Add(string.Join(" AND ", parts));
            }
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
        var cols = elements
            .SelectMany(e => e.Elements(Ns + "ColumnReference"))
            .Select(ShortColumnRef)
            .Distinct()
            .Take(20)
            .ToList();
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

    private static JsonObject AttributesToJson(XElement e)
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

    private static string? Attr(XElement? e, string name) => e?.Attribute(name)?.Value;

    private static int? IntAttr(XElement e, string name) =>
        int.TryParse(Attr(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static double? Dbl(XElement e, string name) =>
        double.TryParse(Attr(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static void CopyIfPresent(JsonObject source, JsonObject target, string key)
    {
        if (source[key] is { } v) target[key] = v.DeepClone();
    }

    private static string Plain(string? name) => name is null ? "" : Data.SqlText.Unquote(name);

    private static void AddIfNotNull(JsonObject o, string key, object? value)
    {
        if (value is not null) o[key] = Json.From(value);
    }
}
