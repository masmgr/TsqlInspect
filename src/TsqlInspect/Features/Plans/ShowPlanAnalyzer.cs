using System.Text.Json.Nodes;
using System.Xml.Linq;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;
using static TsqlInspect.Features.Plans.ShowPlanHelpers;
using static TsqlInspect.Features.Plans.ShowPlanNodeAnalyzer;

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
    private readonly record struct CompileAndGrantStats(
        int? Dop,
        string? NonParallelReason,
        int? CompileTimeMs,
        int? CompileCpuMs,
        int? CompileMemoryKb,
        double? GrantedKb,
        double? MaxUsedKb,
        bool HasMaxUsed,
        double? GrantWaitMs);

    private readonly record struct QueryTimeStats(
        double? ElapsedMs,
        double? CpuMs,
        double? UdfElapsedMs,
        double? UdfCpuMs);

    private sealed record SupersedingIssues(
        HashSet<int>? ScanMisestNodes,
        HashSet<int>? SpecificScanNodes,
        Dictionary<int, JsonObject>? ScalarUdfByNode,
        bool HasExcessiveGrantWarning);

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
            if (node is JsonObject issue)
                list.Add(BuildFindingFromIssue(issue, planIndex, database, evidenceLevel, runtimeImpact));
        }
        return list;
    }

    private static Finding BuildFindingFromIssue(
        JsonObject issue,
        int? planIndex,
        string? database,
        string evidenceLevel,
        string runtimeImpact)
    {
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

        var evidence = issue["data"] is JsonObject data ? PopulateFindingData(f, data) : null;
        if (kind == "warning" || f.Id == "plan-warning") f.Fact("kind", kind);
        f.WithEvidence(evidence ?? issue["message"]?.GetValue<string>());
        return f;
    }

    private static string? PopulateFindingData(Finding f, JsonObject data)
    {
        string? evidence = null;
        foreach (var (k, v) in data)
        {
            if (v is null) continue;
            if (k == "evidence") evidence = v.GetValue<string>();
            else if (k == "object") f.At("object", v.GetValue<string>());
            else if (v is JsonValue jv && jv.TryGetValue<double>(out var d)) f.Metric(k, d);
            else if (v is JsonValue sv && sv.TryGetValue<string>(out var str)) f.Fact(k, str);
            else f.Fact(k, v.DeepClone());
        }
        return evidence;
    }

    public static JsonObject Analyze(string xml, AnalyzeOptions? options = null)
    {
        options ??= new AnalyzeOptions();
        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new System.Xml.XmlException("Empty plan document.");
        if (root.Name.LocalName != "ShowPlanXML") throw new System.Xml.XmlException($"Root element is <{root.Name.LocalName}>, expected <ShowPlanXML>.");

        var (statements, declareCursors, allStatements, isActual) = CollectPlanElements(root);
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
        ProcessDeclareCursors(declareCursors, allIssues);

        result["issues"] = allIssues;
        result["statements"] = statementJson;
        return result;
    }

    private static (List<XElement> Statements, List<XElement> DeclareCursors, int AllStatements, bool IsActual) CollectPlanElements(XElement root)
    {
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
        return (statements, declareCursors, allStatements, isActual);
    }

    private static void ProcessDeclareCursors(List<XElement> declareCursors, JsonArray allIssues)
    {
        foreach (var cursor in declareCursors)
        {
            var statementId = IntAttr(cursor, "StatementId");
            var plan = cursor.Descendants(Ns + "CursorPlan").FirstOrDefault();
            var actualType = Attr(plan, "CursorActualType");
            var type = actualType ?? Attr(plan, "CursorRequestedType");
            var name = Attr(plan, "CursorName");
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
    }

    private static (JsonObject, List<JsonObject>) AnalyzeStatement(XElement stmt, AnalyzeOptions options)
    {
        var issues = new List<JsonObject>();
        var qp = stmt.Element(Ns + "QueryPlan")!;
        var statementId = IntAttr(stmt, "StatementId");
        var rawText = Attr(stmt, "StatementText")?.Trim();
        var text = TruncateStatementText(rawText, options);

        void Issue(string severity, string kind, string message, int? nodeId = null, JsonObject? data = null) =>
            issues.Add(BuildIssue(severity, kind, message, statementId, nodeId, data));

        var s = CreateStatementHeader(stmt, statementId, text, Issue);
        var compileGrant = ExtractCompileAndMemoryGrant(qp, s, Issue);
        var timeStats = ExtractQueryTimeStats(qp, s);
        var ctx = BuildStatementContext(stmt, statementId, rawText, compileGrant, timeStats);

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

        if (operators.Any(o => o["actualLogicalReads"] is not null))
            s["actualLogicalReads"] = operators.Sum(o => Num(o, "actualLogicalReads") ?? 0);

        s["tree"] = Json.Strings(tree);
        s["hotspots"] = BuildHotspots(operators);
        if (options.IncludeOperators) s["operators"] = Json.Array(operators);
        return (s, issues);
    }

    private static string? TruncateStatementText(string? rawText, AnalyzeOptions options)
    {
        if (rawText is null || options.StatementTextLimit <= 0 || rawText.Length <= options.StatementTextLimit)
            return rawText;
        options.StatementTextTruncated?.Invoke();
        return rawText[..options.StatementTextLimit] + "…";
    }

    private static JsonObject CreateStatementHeader(XElement stmt, int? statementId, string? text, IssueSink issue)
    {
        var cost = Dbl(stmt, "StatementSubTreeCost") ?? 0;
        var s = new JsonObject
        {
            ["statementId"] = statementId,
            ["statementType"] = Attr(stmt, "StatementType"),
            ["text"] = text,
            ["estimatedCost"] = Round(cost),
            ["estimatedRows"] = Round(Dbl(stmt, "StatementEstRows")),
            ["optimizationLevel"] = Attr(stmt, "StatementOptmLevel"),
        };
        var abort = Attr(stmt, "StatementOptmEarlyAbortReason");
        AddIfNotNull(s, "earlyAbortReason", abort);
        AddIfNotNull(s, "cardinalityEstimationModel", Attr(stmt, "CardinalityEstimationModelVersion"));
        AddIfNotNull(s, "queryHash", Attr(stmt, "QueryHash"));
        AddIfNotNull(s, "queryPlanHash", Attr(stmt, "QueryPlanHash"));
        AddIfNotNull(s, "parameterizedPlanHandle", Attr(stmt, "ParameterizedPlanHandle"));

        // GoodEnoughPlanFound is normal; TimeOut / MemoryLimitExceeded mean the search was cut short.
        if (abort is not null && abort != "GoodEnoughPlanFound")
        {
            issue(abort == "MemoryLimitExceeded" ? "high" : "medium", "optimizer_early_abort",
                $"Optimizer stopped early ({abort}); the plan may be suboptimal. Simplifying the query can help.",
                null, new JsonObject { ["evidence"] = abort, ["estimatedCost"] = Round(cost) });
        }
        return s;
    }

    private static CompileAndGrantStats ExtractCompileAndMemoryGrant(XElement qp, JsonObject s, IssueSink issue)
    {
        var dop = IntAttr(qp, "DegreeOfParallelism");
        AddIfNotNull(s, "degreeOfParallelism", dop);
        var npr = Attr(qp, "NonParallelPlanReason");
        if (npr is not null) s["nonParallelPlanReason"] = npr;
        AddIfNotNull(s, "cachedPlanSizeKB", IntAttr(qp, "CachedPlanSize"));

        var compileMs = IntAttr(qp, "CompileTime");
        var compileCpuMs = IntAttr(qp, "CompileCPU");
        var compileMemKb = IntAttr(qp, "CompileMemory");
        AddIfNotNull(s, "compileTimeMs", compileMs);
        ReportHighCompileTime(compileMs, compileCpuMs, compileMemKb, issue);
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
            if (grantedKb is >= Thresholds.UnusedGrantMinKb && hasMaxUsed && maxUsedKb is not null
                && maxUsedKb.Value < grantedKb.Value * Thresholds.UnusedGrantUsedPct / 100)
            {
                issue("info", "excessive_memory_grant", $"Granted {grantedKb:0} KB but used only {maxUsedKb:0} KB.",
                    null, new JsonObject { ["grantedKb"] = grantedKb, ["usedKb"] = maxUsedKb });
            }
        }
        return new CompileAndGrantStats(dop, npr, compileMs, compileCpuMs, compileMemKb, grantedKb, maxUsedKb, hasMaxUsed, grantWaitMs);
    }

    private static void ReportHighCompileTime(int? compileMs, int? compileCpuMs, int? compileMemKb, IssueSink issue)
    {
        if (compileMs is not >= (int)Thresholds.HighCompileTimeMs && compileCpuMs is not >= (int)Thresholds.HighCompileCpuMs)
            return;
        var sev = compileCpuMs is >= (int)Thresholds.CriticalCompileCpuMs ? "high" : "medium";
        var detail = compileMs is not null ? $"Compilation took {compileMs} ms" : $"Compilation took {compileCpuMs} ms CPU";
        if (compileMs is not null && compileCpuMs is not null) detail += $" ({compileCpuMs} ms CPU)";
        issue(sev, "high_compile_time", $"{detail}.",
            null, new JsonObject { ["compileTimeMs"] = compileMs, ["compileCpuMs"] = compileCpuMs, ["compileMemoryKb"] = compileMemKb });
    }

    private static QueryTimeStats ExtractQueryTimeStats(XElement qp, JsonObject s)
    {
        if (qp.Element(Ns + "QueryTimeStats") is not { } qts) return default;
        s["queryTimeStats"] = AttributesToJson(qts);
        return new QueryTimeStats(
            Dbl(qts, "ElapsedTime"),
            Dbl(qts, "CpuTime"),
            Dbl(qts, "UdfElapsedTime"),
            Dbl(qts, "UdfCpuTime"));
    }

    private static PlanStatementContext BuildStatementContext(
        XElement stmt,
        int? statementId,
        string? rawText,
        CompileAndGrantStats cg,
        QueryTimeStats ts)
    {
        var cursorPlan = stmt.Ancestors(Ns + "CursorPlan").FirstOrDefault();
        return new PlanStatementContext
        {
            StatementId = statementId,
            StatementType = Attr(stmt, "StatementType"),
            RawStatementText = rawText,
            EstimatedCost = Dbl(stmt, "StatementSubTreeCost") ?? 0,
            OptimizationLevel = Attr(stmt, "StatementOptmLevel"),
            EarlyAbortReason = Attr(stmt, "StatementOptmEarlyAbortReason"),
            CardinalityEstimationModelVersion = IntAttr(stmt, "CardinalityEstimationModelVersion") ?? 0,
            DegreeOfParallelism = cg.Dop,
            NonParallelPlanReason = cg.NonParallelReason,
            CompileTimeMs = cg.CompileTimeMs,
            CompileCpuMs = cg.CompileCpuMs,
            CompileMemoryKb = cg.CompileMemoryKb,
            GrantedMemoryKb = cg.GrantedKb,
            MaxUsedMemoryKb = cg.MaxUsedKb,
            HasMaxUsedMemory = cg.HasMaxUsed,
            GrantWaitTimeMs = cg.GrantWaitMs,
            StatementElapsedMs = ts.ElapsedMs,
            StatementCpuMs = ts.CpuMs,
            QueryUdfElapsedMs = ts.UdfElapsedMs,
            QueryUdfCpuMs = ts.UdfCpuMs,
            CursorActualType = Attr(cursorPlan, "CursorActualType"),
            CursorName = Attr(cursorPlan, "CursorName"),
        };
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
            {
                issue("info", "parameter_sniffing", $"{pName} compiled with {cv} but executed with {rv}; check for parameter sensitivity.",
                    null, new JsonObject { ["evidence"] = $"{pName}: compiled {cv}, runtime {rv}", ["parameter"] = pName });
            }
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
                arr.Add(ExtractSingleMissingIndex(mi, impact, ctx, issue));
        }
        return arr;
    }

    private static JsonObject ExtractSingleMissingIndex(XElement mi, double impact, PlanStatementContext ctx, IssueSink issue)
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

        if (impact >= Thresholds.MissingIndexLowImpactPct)
        {
            var plainTable = table.Replace("[", "").Replace("]", "");
            issue(impact >= 50 ? "medium" : "info", "missing_index", $"Missing index on {plainTable} (estimated impact {impact:0.#}%): {create}",
                null, new JsonObject { ["object"] = plainTable, ["impactPct"] = Round(impact), ["evidence"] = create });
        }

        return new JsonObject
        {
            ["impact"] = Round(impact),
            ["database"] = Attr(mi, "Database"),
            ["table"] = table,
            ["equalityColumns"] = Json.Strings(eq),
            ["inequalityColumns"] = Json.Strings(ineq),
            ["includeColumns"] = Json.Strings(inc),
            ["createStatement"] = create,
        };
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
        var nodeConverts = CollectNodeConversions(issues);
        if (nodeConverts.Count == 0) return;

        for (var i = issues.Count - 1; i >= 0; i--)
        {
            var stmtIssue = issues[i];
            if (stmtIssue["kind"]?.GetValue<string>() != "implicit_conversion" || stmtIssue["nodeId"] is not null) continue;
            var stmtExpr = StripWhitespace(stmtIssue["data"]?["evidence"]?.GetValue<string>());
            var matched = FindMatchingNodeConvert(stmtExpr, ConvertExpression(stmtExpr), nodeConverts);
            if (matched is null) continue;
            MergeStatementConvert(stmtIssue, matched);
            issues.RemoveAt(i);
        }
    }

    private static string StripWhitespace(string? s) =>
        s is null ? "" : string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

    private static List<(JsonObject Issue, string NormExpr, string? InnerExpr)> CollectNodeConversions(List<JsonObject> issues)
    {
        var result = new List<(JsonObject, string, string?)>();
        foreach (var issue in issues)
        {
            if (issue["kind"]?.GetValue<string>() == "implicit_conversion" && issue["nodeId"] is not null)
            {
                var norm = StripWhitespace(issue["data"]?["evidence"]?.GetValue<string>());
                result.Add((issue, norm, ConvertExpression(norm)));
            }
        }
        return result;
    }

    private static JsonObject? FindMatchingNodeConvert(
        string stmtExpr,
        string? stmtInner,
        List<(JsonObject Issue, string NormExpr, string? InnerExpr)> nodeConverts)
    {
        foreach (var nc in nodeConverts)
        {
            if (stmtExpr.Length == 0 || nc.NormExpr.Length == 0) continue;
            if (nc.NormExpr.Equals(stmtExpr, StringComparison.OrdinalIgnoreCase)
                || nc.NormExpr.Contains(stmtExpr, StringComparison.OrdinalIgnoreCase)
                || stmtExpr.Contains(nc.NormExpr, StringComparison.OrdinalIgnoreCase))
            {
                return nc.Issue;
            }
            // PlanAffectingConvert may omit/include database qualifier or alias compared to the operator predicate; match by normalized CONVERT_IMPLICIT(..., col, 0) inner token.
            if (stmtInner is not null && nc.InnerExpr is not null && stmtInner.Equals(nc.InnerExpr, StringComparison.OrdinalIgnoreCase))
                return nc.Issue;
        }
        return null;
    }

    private static void MergeStatementConvert(JsonObject stmtIssue, JsonObject matched)
    {
        if (stmtIssue["severity"]?.GetValue<string>() == "high") matched["severity"] = "high";
        if (stmtIssue["data"]?["convertIssue"] is { } ci)
        {
            var data = matched["data"] as JsonObject ?? (JsonObject)(matched["data"] = new JsonObject());
            data["convertIssue"] ??= ci.DeepClone();
        }
    }

    /// <summary>Suppresses generic statement/node issues when a more specific rule already explains the same root cause.</summary>
    private static void DeduplicateIssues(List<JsonObject> issues)
    {
        var sup = CollectSupersedingIssues(issues);
        for (var i = issues.Count - 1; i >= 0; i--)
        {
            if (ShouldSuppressOrMergeIssue(issues[i], sup))
                issues.RemoveAt(i);
        }
    }

    private static SupersedingIssues CollectSupersedingIssues(List<JsonObject> issues)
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
        return new SupersedingIssues(scanMisestNodes, specificScanNodes, scalarUdfByNode, hasExcessiveGrantWarning);
    }

    private static bool ShouldSuppressOrMergeIssue(JsonObject issue, SupersedingIssues sup)
    {
        var kind = issue["kind"]?.GetValue<string>();
        var nodeId = issue["nodeId"]?.GetValue<int>();

        if (kind == "scan" && nodeId is { } sNode && sup.SpecificScanNodes?.Contains(sNode) == true) return true;
        if (kind == "cardinality_misestimate" && nodeId is { } cNode && sup.ScanMisestNodes?.Contains(cNode) == true) return true;
        if (kind == "excessive_memory_grant" && sup.HasExcessiveGrantWarning) return true;

        if (kind == "udf_execution" && nodeId is { } uNode && sup.ScalarUdfByNode?.TryGetValue(uNode, out var scalarUdf) == true)
        {
            MergeUdfExecutionData(issue, scalarUdf);
            return true;
        }
        return false;
    }

    private static void MergeUdfExecutionData(JsonObject udfIssue, JsonObject scalarUdf)
    {
        if (udfIssue["severity"]?.GetValue<string>() == "high") scalarUdf["severity"] = "high";
        if (udfIssue["data"] is not JsonObject src) return;
        var dst = scalarUdf["data"] as JsonObject ?? (JsonObject)(scalarUdf["data"] = new JsonObject());
        if (src["udfElapsedMs"] is { } el) dst["udfElapsedMs"] = el.DeepClone();
        if (src["udfCpuMs"] is { } cpu) dst["udfCpuMs"] = cpu.DeepClone();
    }

    private static JsonArray BuildHotspots(List<JsonObject> operators)
    {
        var totalSelfCpu = operators.Sum(o => Num(o, "selfCpuMs") ?? 0);
        var totalSelfElapsed = operators.Sum(o => Num(o, "selfElapsedMs") ?? 0);
        var totalReads = operators.Sum(o => Num(o, "actualLogicalReads") ?? 0);
        var useActual = totalSelfCpu > 0 || totalSelfElapsed > 0 || totalReads > 0;

        var ranked = operators
            .Select(o => (Op: o, Rank: RankOperator(o, useActual, totalSelfCpu, totalSelfElapsed, totalReads)))
            .Where(x => useActual ? (x.Rank.Score > 0 || x.Op["costPercent"] is not null) : x.Op["costPercent"] is not null)
            .OrderByDescending(x => x.Rank.Score)
            .ThenByDescending(x => Num(x.Op, "costPercent") ?? 0)
            .Take(5);

        return Json.Array(ranked.Select(x => (JsonNode?)CreateHotspotEntry(x.Op, x.Rank.Basis)));
    }

    private static (double Score, string Basis) RankOperator(JsonObject o, bool useActual, double totalCpu, double totalElapsed, double totalReads)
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

    private static JsonObject CreateHotspotEntry(JsonObject o, string basis)
    {
        var h = new JsonObject
        {
            ["nodeId"] = o["nodeId"]?.DeepClone(),
            ["physicalOp"] = o["physicalOp"]?.DeepClone(),
            ["object"] = o["object"]?.DeepClone(),
            ["costPercent"] = o["costPercent"]?.DeepClone(),
            ["basis"] = basis,
        };
        CopyIfPresent(o, h, "selfCpuMs");
        CopyIfPresent(o, h, "selfElapsedMs");
        CopyIfPresent(o, h, "actualLogicalReads");
        CopyIfPresent(o, h, "actualRows");
        CopyIfPresent(o, h, "actualExecutions");
        return h;
    }

    /// <summary>Formats SeekKeys (column + operator + expression) across SeekPredicateNew / SeekPredicate / Spool elements.</summary>
    internal static string ExtractSeekPredicate(List<XElement>? seekKeysList, List<XElement>? seekPredicatesList = null) =>
        ShowPlanNodeAnalyzer.ExtractSeekPredicate(seekKeysList, seekPredicatesList);

    /// <summary>The CONVERT_IMPLICIT(...) call inside a predicate (balanced parentheses), or null.</summary>
    internal static string? ConvertExpression(string text) => ShowPlanNodeAnalyzer.ConvertExpression(text);

    private static void CopyIfPresent(JsonObject source, JsonObject target, string key)
    {
        if (source[key] is { } v) target[key] = v.DeepClone();
    }
}
