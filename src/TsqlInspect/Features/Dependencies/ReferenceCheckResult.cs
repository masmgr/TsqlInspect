using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;

namespace TsqlInspect.Features.Dependencies;

internal sealed class ReferenceCheckResult(string database)
{
    private const string Source = "referencedEntities";
    private readonly List<Finding> _findings = [];
    private readonly JsonArray _skipped = [];
    private readonly SortedDictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private int _modulesChecked;
    private int _modulesWithFindings;
    private int _rowCount;

    internal bool CatalogVisibilityLimited { get; set; }

    internal void Skip(string name, string? kind, string code, string reason)
    {
        var entry = new JsonObject { ["object"] = name, ["code"] = code, ["reason"] = reason };
        if (kind is not null) entry["type"] = kind;
        _skipped.Add(entry);
        CountReason(code);
    }

    internal void AddCheck(ResolvedObject module, ReferenceRead read, IReadOnlyDictionary<ReferenceName, ReferenceCandidates> candidates)
    {
        _modulesChecked++;
        _rowCount += read.Rows.Count;
        if (read.Errors.Count > 0) CountReason("incompleteBinding");
        var findings = new ReferenceCheck(database, module).Analyze(read.Rows, read.Errors, candidates);
        if (findings.Count > 0) _modulesWithFindings++;
        _findings.AddRange(findings);
    }

    private void CountReason(string reason) => _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;

    internal JsonObject ToJson(CommandContext ctx, Option<bool> noRules)
    {
        AddCoverage(ctx.Coverage);
        var summary = FindingOutput.Summary(_findings);
        summary["modulesTargeted"] = _modulesChecked + _skipped.Count;
        summary["modulesChecked"] = _modulesChecked;
        summary["modulesWithFindings"] = _modulesWithFindings;
        summary["modulesSkipped"] = _skipped.Count;

        var returned = ctx.Limit(FindingOutput.Ordered(_findings), "findings");
        ctx.TotalCount = _findings.Count;
        ctx.RowCount = returned.Count;
        var data = new JsonObject
        {
            ["database"] = database,
            ["summary"] = summary,
            ["findings"] = FindingOutput.Array(ctx, returned),
            ["skipped"] = _skipped.DeepClone(),
            ["coverage"] = ctx.Coverage.ToJson(),
        };
        FindingOutput.AddRules(ctx, noRules, data, returned);
        return data;
    }

    private void AddCoverage(CoverageTracker coverage)
    {
        var reasons = new JsonObject();
        foreach (var (reason, count) in _reasons) reasons[reason] = count;
        if (CatalogVisibilityLimited) reasons["catalogVisibilityLimited"] = 1;
        var extra = new JsonObject { ["byReason"] = reasons };
        if (reasons.Count == 0)
        {
            coverage.Collected(Source, _rowCount, "No static reference rows were returned for the selected modules.", extra: extra);
            return;
        }

        coverage.Set(Source, new CoverageEntry
        {
            Status = PartialStatus(reasons),
            RowCount = _rowCount,
            Reason = "Some targets or references could not be fully observed.",
            RequiredPermission = reasons.ContainsKey(CoverageStatus.PermissionDenied) ? "VIEW DEFINITION" : null,
            Note = CatalogVisibilityLimited ? "Object-level permissions can hide catalog entries from the current database principal." : null,
            CollectedAtUtc = DateTimeOffset.UtcNow,
            Extra = extra,
        });
    }

    private string PartialStatus(JsonObject reasons)
    {
        if (_modulesChecked != 0 || reasons.Count != 1) return CoverageStatus.Omitted;
        if (reasons.ContainsKey(CoverageStatus.PermissionDenied)) return CoverageStatus.PermissionDenied;
        return reasons.ContainsKey(CoverageStatus.Timeout) ? CoverageStatus.Timeout : CoverageStatus.Omitted;
    }
}
