using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Output;

namespace TsqlInspect.Diagnostics;

/// <summary>JSON shaping shared by every command that returns findings.</summary>
public static class FindingOutput
{
    public const string FindingShape =
        "{id, priority, severity:high|medium|low|info, category, target?{database, object, index, statistic, column, statementId, statementKey, rank, planIndex, nodeId, line, queryHash, planHandle, queryId, sessionId, waitType, file}, metrics?{numbers}, facts?{dates, flags, names}, evidenceLevel:staticOnly|planObserved|runtimeObserved|metadataObserved, runtimeImpact:notMeasured|estimatedOnly|measured, causalStatus:unverified|corroborated|confirmed, evidenceRefs?[], evidence?, next?[{id, purpose, executable, argv[], command, connectionRef, expectedEvidence[], execution:{mode, executesUserSql, costClass}}]}";

    public const string RulesShape = "rules:{<id>:{title, why?, fix, threshold?, verification?, caveats?, alternatives?, source}} (only the ids that occur; omitted with --no-rules)";

    public static Option<bool> NoRulesOption() => new("--no-rules")
    {
        Description = "Omit the rules dictionary (title/why/fix per finding id). Look ids up later with `tsqlinspect tune rules --id <id>`.",
    };

    /// <summary>Findings ordered by priority, then id.</summary>
    public static List<Finding> Ordered(IEnumerable<Finding> findings) =>
        [.. findings.OrderBy(f => f.Priority).ThenBy(f => f.Id, StringComparer.Ordinal)];

    public static JsonArray Array(CommandContext? ctx, IEnumerable<Finding> findings) =>
        Json.Array(Ordered(findings).Select(f => (JsonNode?)f.ToJson(ctx)));

    /// <summary>The rules dictionary for the rule ids that occur in <paramref name="findings"/>.</summary>
    public static JsonObject Rules(IEnumerable<Finding> findings)
    {
        var o = new JsonObject();
        foreach (var rule in findings.Select(f => f.Rule).DistinctBy(r => r.Id).OrderBy(r => r.Priority).ThenBy(r => r.Id, StringComparer.Ordinal))
            o[rule.Id] = rule.ToJson();
        return o;
    }

    /// <summary>{total, bySeverity{high, medium, low, info}, byId{id: count}}.</summary>
    public static JsonObject Summary(IReadOnlyCollection<Finding> findings)
    {
        var bySeverity = new JsonObject();
        foreach (var sev in FindingRule.Severities) bySeverity[sev] = findings.Count(f => f.Severity == sev);
        var byId = new JsonObject();
        foreach (var g in findings.GroupBy(f => f.Id).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            byId[g.Key] = g.Count();
        return new JsonObject { ["total"] = findings.Count, ["bySeverity"] = bySeverity, ["byId"] = byId };
    }

    /// <summary>Adds <c>rules</c> to <paramref name="result"/> unless --no-rules was given.</summary>
    public static void AddRules(CommandContext ctx, Option<bool> noRules, JsonObject result, IEnumerable<Finding> findings)
    {
        ctx.RulesVersion = RuleCatalog.Version;
        if (!ctx.Get(noRules)) result["rules"] = Rules(findings);
    }
}
