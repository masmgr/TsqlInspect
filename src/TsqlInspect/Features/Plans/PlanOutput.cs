using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Plans;

/// <summary>Output options and JSON shaping shared by every command that returns analyzed plans.</summary>
public sealed class PlanOutputOptions
{
    public Option<bool> IncludeXml { get; } = new("--include-xml") { Description = "Also return the raw ShowPlan XML (large)." };
    public Option<string?> Save { get; } = new("--save") { Description = "Write the plan XML to this .sqlplan path (several plans get _1, _2 suffixes). Open it in SSMS or pass it to `plan analyze`." };
    public Option<bool> NoOperators { get; } = new("--no-operators") { Description = "Omit the per-operator list (tree, hotspots and findings are still returned)." };
    public Option<bool> NoRules { get; } = FindingOutput.NoRulesOption();

    public void AddTo(Command c)
    {
        c.Add(IncludeXml);
        c.Add(Save);
        c.Add(NoOperators);
        c.Add(NoRules);
    }

    public async Task<JsonObject> BuildAsync(CommandContext ctx, IReadOnlyList<string> xmlPlans, CancellationToken ct)
    {
        var analyzeOptions = PlanOutput.AnalyzeOptionsFor(ctx, includeOperators: !ctx.Get(NoOperators));
        var analyses = new List<JsonObject>();
        var saved = new JsonArray();
        var savePath = ctx.Get(Save);
        for (var i = 0; i < xmlPlans.Count; i++)
        {
            var analysis = ShowPlanAnalyzer.Analyze(xmlPlans[i], analyzeOptions);
            if (ctx.Get(IncludeXml)) analysis["xml"] = ctx.Truncate(xmlPlans[i]);
            analyses.Add(analysis);
            if (savePath is not null)
            {
                var path = PlanOutput.SavePathFor(savePath, i, xmlPlans.Count);
                await File.WriteAllTextAsync(path, xmlPlans[i], ct);
                saved.Add(Path.GetFullPath(path));
            }
        }
        var result = PlanOutput.Combine(analyses, ctx, includeRules: !ctx.Get(NoRules), database: ctx.Database);
        if (saved.Count > 0) result["savedFiles"] = saved;
        ctx.RowCount = xmlPlans.Count;
        return result;
    }
}

public static class PlanOutput
{
    public const string Shape =
        "{planCount, summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + ", plans:[{planVersion, build, kind:estimated|actual, statementCount, statements:[{statementId, statementType, text, estimatedCost, estimatedRows, optimizationLevel, earlyAbortReason?, cardinalityEstimationModel, queryHash, queryPlanHash, degreeOfParallelism?, nonParallelPlanReason?, memoryGrantInfo?, queryTimeStats?, actualLogicalReads?, statsUsage?[{table, statistics, lastUpdate?, modificationCount?, samplingPercent?}], parameters[{name, dataType, compiledValue, runtimeValue}], warnings?, missingIndexes[{impact, table, equalityColumns, inequalityColumns, includeColumns, createStatement}], waitStats?, tree[\"#0 Hash Match (Inner Join) cost=12% estRows=100 actRows=98 reads=50 selfCpu=4ms\"], hotspots[{nodeId, physicalOp, object, costPercent, basis, selfCpuMs?, selfElapsedMs?, actualLogicalReads?, actualRows?, actualExecutions?}], operators[{nodeId, parentNodeId, depth, physicalOp, logicalOp, object, estimatedRows, estimatedRowsRead, estimatedExecutions?, estimatedSubtreeCost, costPercent, actualRows?, actualExecutions?, actualRowsRead?, actualElapsedMs?, actualCpuMs?, selfElapsedMs?, selfCpuMs?, actualLogicalReads?, actualPhysicalReads?, actualLobLogicalReads?, actualExecutionMode?, threadSkew?, outputColumns?, orderBy?, hashKeysBuild?, hashKeysProbe?, outerReferences?, outerJoinColumns?, innerJoinColumns?, seekPredicate?, predicate?, residualPredicate?, warnings?}]}], xml?}], savedFiles?}";

    public static AnalyzeOptions AnalyzeOptionsFor(CommandContext ctx, bool includeOperators) => new()
    {
        IncludeOperators = includeOperators,
        StatementTextLimit = ctx.MaxChars,
        StatementTextTruncated = () => ctx.MarkTruncated($"statements[].text limited to {ctx.MaxChars} chars (use --max-chars 0 for full text)"),
    };

    /// <summary>The --save path for plan <paramref name="index"/>: unchanged for a single plan, otherwise name_N.ext (default .sqlplan).</summary>
    public static string SavePathFor(string savePath, int index, int count)
    {
        if (count == 1) return savePath;
        var directory = Path.GetDirectoryName(Path.GetFullPath(savePath))!;
        var extension = Path.HasExtension(savePath) ? Path.GetExtension(savePath) : ".sqlplan";
        return Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(savePath)}_{index + 1}{extension}");
    }

    /// <summary>True for result sets produced by SET SHOWPLAN_XML / SET STATISTICS XML.</summary>
    public static bool IsPlanResultSet(ResultSet rs) => rs.Columns.Count == 1 && rs.Columns[0].Name == SqlSession.ShowPlanColumn;

    /// <summary>The plan XML documents in a ShowPlan result set.</summary>
    public static IEnumerable<string> PlansIn(ResultSet rs) => rs.Rows.Select(r => r.Str(SqlSession.ShowPlanColumn)).OfType<string>();

    /// <summary>Hoists each plan's diagnostics into one top-level findings[] list (tagged with target.planIndex when there are several plans) and attaches matching rule docs.</summary>
    public static JsonObject Combine(IReadOnlyList<JsonObject> analyses, CommandContext? ctx = null, bool includeRules = true, string? database = null)
    {
        var findings = new List<Finding>();
        for (var i = 0; i < analyses.Count; i++)
        {
            findings.AddRange(ShowPlanAnalyzer.Findings(analyses[i], analyses.Count > 1 ? i : null, database));
            analyses[i].Remove("issues");
        }
        var result = new JsonObject
        {
            ["planCount"] = analyses.Count,
            ["summary"] = FindingOutput.Summary(findings),
            ["findings"] = FindingOutput.Array(ctx, findings),
        };
        if (ctx is not null) ctx.RulesVersion = RuleCatalog.Version;
        if (includeRules)
            result["rules"] = FindingOutput.Rules(findings);
        result["plans"] = Json.Array(analyses);
        return result;
    }
}
