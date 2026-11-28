using TsqlInspect.Cli;
using TsqlInspect.Features.Health;

namespace TsqlInspect.Diagnostics;

/// <summary>Every finding rule known to the tool: the health checks plus the tuning rules.</summary>
public static class RuleCatalog
{
    public const string Version = "2026.11.1";

    private static readonly Lazy<FindingRule[]> AllRules = new(() => [.. HealthChecks.All.Select(c => c.Rule), .. TuneRules.All]);
    private static readonly Lazy<Dictionary<string, FindingRule>> ById = new(() => AllRules.Value.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyList<FindingRule> All => AllRules.Value;

    public static string[] Categories => [.. All.Select(r => r.Category).Distinct()];

    public static FindingRule? Find(string id) => ById.Value.GetValueOrDefault(id);

    /// <summary>The rule with this id; an unknown id is a programming error.</summary>
    public static FindingRule Get(string id) =>
        Find(id) ?? throw new InvalidOperationException($"Unknown finding rule '{id}'.");

    /// <summary>"lower_snake_case" / "PascalCase" -> "camelCase" (metric keys).</summary>
    public static string MetricKey(string column)
    {
        if (!column.Contains('_')) return Output.Json.CamelCase(column);
        var parts = column.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select((p, i) => i == 0 ? p.ToLowerInvariant() : char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
    }

    /// <summary>Validates rule ids given on the command line (NOT_FOUND with similar ids as candidates).</summary>
    public static void EnsureKnown(IEnumerable<string> ids)
    {
        var unknown = ids.Where(i => Find(i) is null).ToList();
        if (unknown.Count == 0) return;
        throw CliException.NotFound($"Unknown rule id: {string.Join(", ", unknown)}.", "Use `tsqlinspect tune rules` for the rule ids.",
            new System.Text.Json.Nodes.JsonObject
            {
                ["candidates"] = Output.Json.Strings(All.Select(r => r.Id)
                    .Where(id => unknown.Any(u => id.Contains(u, StringComparison.OrdinalIgnoreCase) || u.Contains(id, StringComparison.OrdinalIgnoreCase)))),
            });
    }
}
