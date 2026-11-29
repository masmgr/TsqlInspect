using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Dependencies;

internal sealed record ReferenceName(string Class, string? Schema, string Name, string? Database = null, string? Server = null)
{
    public bool IsLocal => Database is null && Server is null;
}

internal sealed record ReferencedEntity(ReferenceName Name, bool Resolved, bool CallerDependent, bool Ambiguous);

internal sealed record ReferenceCandidates(bool IsSystem, string[] Schemas, bool CanInferAbsence)
{
    public static readonly ReferenceCandidates Unknown = new(false, [], false);
}

internal sealed record ReferenceError(int Number, string Message);

internal sealed partial class ReferenceCheck(string database, ResolvedObject module)
{
    internal static bool IsBindingError(int number) => number is 207 or 208 or 209 or 2020 or 2812 or 4121 or 4413 or 8158 or 8159;

    internal static (string Status, string Reason)? SkipReason(IReadOnlyList<ReferenceError> errors)
    {
        if (errors.FirstOrDefault(e => e.Number == -2) is { } timeout)
            return (CoverageStatus.Timeout, timeout.Message);
        if (errors.FirstOrDefault(e => e.Number is 229 or 297 or 300) is { } denied)
            return (CoverageStatus.PermissionDenied, denied.Message);
        return null;
    }

    internal static bool NeedsCandidates(ReferencedEntity row) =>
        row.Name.IsLocal && row.Name.Class == "OBJECT_OR_COLUMN" && row.CallerDependent && !row.Ambiguous;

    internal List<Finding> Analyze(
        IReadOnlyList<ReferencedEntity> rows, IReadOnlyList<ReferenceError> errors,
        IReadOnlyDictionary<ReferenceName, ReferenceCandidates> candidates)
    {
        var findings = new List<Finding>();
        if (errors.Count > 0) findings.Add(BindingFinding(errors));
        foreach (var group in rows.GroupBy(row => row.Name))
        {
            var resolution = candidates.GetValueOrDefault(group.Key, ReferenceCandidates.Unknown);
            if (EntityFinding(group, resolution) is { } finding) findings.Add(finding);
        }
        return findings;
    }

    private Finding BindingFinding(IReadOnlyList<ReferenceError> errors)
    {
        var maybeTempTable = errors.Any(e => e.Number == 208 && TemporaryName().IsMatch(e.Message));
        var causalStatus = maybeTempTable || errors.All(e => e.Number == 2020)
            ? CausalStatuses.Unverified : CausalStatuses.Confirmed;
        var finding = NewFinding("deps-broken-reference", causalStatus)
            .WithEvidence(errors.FirstOrDefault(e => e.Number != 2020)?.Message ?? errors[0].Message);
        finding.Facts["sqlErrorNumbers"] = Json.Array(errors.Select(e => e.Number).Distinct().Select(n => (JsonNode?)JsonValue.Create(n)));
        if (maybeTempTable) finding.Fact("maybeTempTable", true);
        return finding;
    }

    private Finding? EntityFinding(IGrouping<ReferenceName, ReferencedEntity> group, ReferenceCandidates candidates)
    {
        var name = group.Key;
        if (candidates.IsSystem && candidates.Schemas.Length == 0) return null;
        var id = EntityRule(group, candidates);
        if (id is null) return null;

        var finding = NewFinding(id, id == "deps-unresolved-reference" ? CausalStatuses.Corroborated : CausalStatuses.Unverified)
            .Fact("referencedClass", name.Class).Fact("referencedSchema", name.Schema)
            .Fact("referencedEntity", name.Name).Fact("referencedDatabase", name.Database)
            .Fact("referencedServer", name.Server);
        if (candidates.Schemas.Length > 0) finding.Fact("candidateSchemas", candidates.Schemas);
        return finding;
    }

    private static string? EntityRule(IEnumerable<ReferencedEntity> group, ReferenceCandidates candidates)
    {
        var first = group.First();
        if (group.Any(row => row.Ambiguous)) return "deps-ambiguous-reference";
        if (group.Any(row => row.CallerDependent))
            return first.Name.IsLocal && candidates.CanInferAbsence && candidates.Schemas.Length == 0
                ? "deps-unresolved-reference" : "deps-caller-dependent";
        return first.Name.IsLocal && !group.Any(row => row.Resolved) ? "deps-unresolved-reference" : null;
    }

    private Finding NewFinding(string id, string causalStatus) => new Finding(id)
        .At("database", database).At("object", module.Quoted)
        .WithEvidenceLevel(EvidenceLevels.MetadataObserved).WithRuntimeImpact(RuntimeImpacts.NotMeasured)
        .WithCausalStatus(causalStatus).WithEvidenceRef("coverage.referencedEntities");

    [GeneratedRegex("""['"\[]#[^\s'"\]]+['"\]]""", RegexOptions.CultureInvariant)]
    private static partial Regex TemporaryName();
}
