using System.Text.Json.Nodes;

namespace TsqlInspect.Features.Plans;

/// <summary>Shared formatting, JSON extraction, and issue-building helpers for ShowPlan analysis.</summary>
internal static class ShowPlanHelpers
{
    public static double? Round(double? v) =>
        v is null ? null : v >= 100 ? Math.Round(v.Value, 0) : Math.Round(v.Value, 4);

    public static string Clip(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    public static double? Num(JsonObject o, string key) =>
        o[key] is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : null;

    public static string NodeLabel(PlanNodeInfo node) =>
        NodeLabel(node.NodeId, node.PhysicalOp, node.ObjectName);

    public static string NodeLabel(int? nodeId, string physicalOp, string? objectName) =>
        $"Node {nodeId} {physicalOp}{(objectName is null ? "" : $" on {objectName}")}";

    public static JsonObject NodeData(PlanNodeInfo node, JsonObject? extra = null)
    {
        var d = new JsonObject
        {
            ["object"] = node.ObjectName,
            ["physicalOp"] = node.PhysicalOp,
            ["costPercent"] = node.CostPercent,
            ["estimatedRows"] = Round(node.EstimatedRows),
            ["actualRows"] = node.ActualRows,
            ["actualExecutions"] = node.ActualExecutions,
        };
        if (extra is not null)
            foreach (var (k, v) in extra) d[k] = v?.DeepClone();
        return d;
    }

    public static JsonObject BuildIssue(
        string severity,
        string kind,
        string message,
        int? statementId,
        int? nodeId = null,
        JsonObject? data = null)
    {
        var o = new JsonObject
        {
            ["severity"] = severity,
            ["kind"] = kind,
            ["ruleId"] = ShowPlanAnalyzer.RuleIdFor(kind),
        };
        if (statementId is not null) o["statementId"] = statementId;
        if (nodeId is not null) o["nodeId"] = nodeId;
        o["message"] = message;
        if (data is not null)
        {
            foreach (var k in data.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
                data.Remove(k);
            if (data.Count > 0) o["data"] = data;
        }
        return o;
    }
}
