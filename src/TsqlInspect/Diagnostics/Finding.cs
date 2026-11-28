using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Cli;
using TsqlInspect.Output;

namespace TsqlInspect.Diagnostics;

/// <summary>Standard values for <see cref="Finding.EvidenceLevel"/>.</summary>
public static class EvidenceLevels
{
    public const string StaticOnly = "staticOnly";
    public const string PlanObserved = "planObserved";
    public const string RuntimeObserved = "runtimeObserved";
    public const string MetadataObserved = "metadataObserved";
}

/// <summary>Standard values for <see cref="Finding.RuntimeImpact"/>.</summary>
public static class RuntimeImpacts
{
    public const string NotMeasured = "notMeasured";
    public const string EstimatedOnly = "estimatedOnly";
    public const string Measured = "measured";
}

/// <summary>Standard values for <see cref="Finding.CausalStatus"/>.</summary>
public static class CausalStatuses
{
    public const string Unverified = "unverified";
    public const string Corroborated = "corroborated";
    public const string Confirmed = "confirmed";
}

/// <summary>
/// A machine-readable finding: rule id + where (target) + numbers (metrics) + non-numeric facts + evidence level/impact/causal status + a short evidence string + structured follow-up actions.
/// JSON: {id, priority, severity, category, target{}, metrics{}, facts{}, evidenceLevel, runtimeImpact, causalStatus, evidenceRefs[], evidence, next[]}.
/// </summary>
public sealed partial class Finding
{
    public const int EvidenceLimit = 300;

    public FindingRule Rule { get; }
    public int Priority { get; private set; }
    public JsonObject Target { get; } = [];
    public JsonObject Metrics { get; } = [];
    public JsonObject Facts { get; } = [];
    public string? Evidence { get; private set; }
    public string? EvidenceLevel { get; private set; }
    public string? RuntimeImpact { get; private set; }
    public string CausalStatus { get; private set; } = CausalStatuses.Unverified;
    public List<string> EvidenceRefs { get; } = [];
    private readonly List<NextAction> _nextActions = [];
    private readonly List<string> _nextStrings = [];
    private bool _skipRuleNext;

    public Finding(string ruleId)
    {
        Rule = RuleCatalog.Get(ruleId);
        Priority = Rule.Priority;
    }

    public string Id => Rule.Id;
    public string Severity => FindingRule.SeverityOf(Priority);

    /// <summary>Overrides the rule priority for this finding (e.g. a bigger problem of the same kind).</summary>
    public Finding WithPriority(int priority)
    {
        Priority = priority;
        return this;
    }

    public Finding WithEvidenceLevel(string level)
    {
        EvidenceLevel = level;
        return this;
    }

    public Finding WithRuntimeImpact(string impact)
    {
        RuntimeImpact = impact;
        return this;
    }

    public Finding WithCausalStatus(string status)
    {
        CausalStatus = status;
        return this;
    }

    public Finding WithEvidenceRef(string? reference)
    {
        if (!string.IsNullOrWhiteSpace(reference) && !EvidenceRefs.Contains(reference, StringComparer.Ordinal))
            EvidenceRefs.Add(reference);
        return this;
    }

    /// <summary>Sets a target member (database, object, index, statistic, column, statementId, statementKey, rank, planIndex, nodeId, line, queryHash, planHandle, queryId ...). Nulls are skipped.</summary>
    public Finding At(string key, object? value)
    {
        if (value is not null and not DBNull && !(value is string s && s.Length == 0)) Target[key] = Json.From(value);
        return this;
    }

    /// <summary>Adds a number (null / NaN skipped, doubles rounded to 2 decimals).</summary>
    public Finding Metric(string key, double? value)
    {
        Metrics.Num(key, value);
        return this;
    }

    public Finding Metric(string key, long? value)
    {
        Metrics.Num(key, value);
        return this;
    }

    public Finding Metric(string key, int? value) => Metric(key, (long?)value);

    /// <summary>Adds a non-numeric fact (date, flag, name). Nulls skipped.</summary>
    public Finding Fact(string key, object? value)
    {
        if (value is not null and not DBNull) Facts[key] = Json.From(value);
        return this;
    }

    /// <summary>Copies an arbitrary value into metrics when numeric, otherwise into facts.</summary>
    public Finding Value(string key, object? value)
    {
        switch (value)
        {
            case null or DBNull: break;
            case byte or short or int or long: Metric(key, Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case decimal or double or float: Metric(key, Convert.ToDouble(value, CultureInfo.InvariantCulture)); break;
            default: Fact(key, value); break;
        }
        return this;
    }

    public Finding WithEvidence(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence)) return this;
        var e = Whitespace().Replace(evidence.Trim(), " ");
        Evidence = e.Length <= EvidenceLimit ? e : e[..EvidenceLimit] + "…";
        return this;
    }

    /// <summary>Adds a structured follow-up action.</summary>
    public Finding Then(NextAction action)
    {
        if (!_nextActions.Any(a => a.Command.Equals(action.Command, StringComparison.Ordinal)))
            _nextActions.Add(action);
        return this;
    }

    /// <summary>Adds a follow-up command string (converted to a structured <see cref="NextAction"/> on emission).</summary>
    public Finding Then(string command)
    {
        if (!_nextStrings.Contains(command, StringComparer.Ordinal)) _nextStrings.Add(command);
        return this;
    }

    /// <summary>Drops the rule's own next templates (e.g. when they would point back at the command that produced the finding).</summary>
    public Finding SkipRuleNext()
    {
        _skipRuleNext = true;
        return this;
    }

    /// <summary>Resolved structured follow-up actions (from rule templates + explicit actions).</summary>
    public List<NextAction> NextActionList()
    {
        var database = Target["database"]?.GetValue<string>();
        var list = new List<NextAction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddAction(NextAction a)
        {
            if (seen.Add(a.Command)) list.Add(a);
        }

        foreach (var template in (_skipRuleNext ? [] : Rule.Next ?? []).Concat(_nextStrings))
        {
            if (ResolveTemplate(template, database) is { } action)
                AddAction(action);
        }
        foreach (var action in _nextActions)
            AddAction(action);
        return list;
    }

    /// <summary>Display command strings for all resolved follow-up actions.</summary>
    public List<string> NextCommands() => [.. NextActionList().Select(a => a.Command)];

    private NextAction? ResolveTemplate(string template, string? database)
    {
        var rawTokens = NextActions.SplitArgs(template);
        var resolved = new List<string>(rawTokens.Count);
        foreach (var token in rawTokens)
        {
            var ok = true;
            var value = Placeholder().Replace(token, m =>
            {
                var key = m.Groups[1].Value;
                var v = Target[key]?.ToString();
                if (string.IsNullOrEmpty(v)) { ok = false; return ""; }
                return v;
            });
            if (!ok) return null;
            resolved.Add(value);
        }
        if (resolved.Count == 0) return null;
        return NextActions.FromArgv(resolved, database);
    }

    public string EffectiveEvidenceLevel => EvidenceLevel ?? Rule.Category switch
    {
        "code" => EvidenceLevels.StaticOnly,
        "plan" => EvidenceLevels.PlanObserved,
        "cache" or "snapshot" or "cpu" or "memory" or "deadlock" => EvidenceLevels.RuntimeObserved,
        _ => EvidenceLevels.MetadataObserved,
    };

    public string EffectiveRuntimeImpact => RuntimeImpact ?? EffectiveEvidenceLevel switch
    {
        EvidenceLevels.RuntimeObserved => RuntimeImpacts.Measured,
        EvidenceLevels.PlanObserved => RuntimeImpacts.EstimatedOnly,
        _ => RuntimeImpacts.NotMeasured,
    };

    public JsonObject ToJson(CommandContext? ctx = null)
    {
        var o = new JsonObject
        {
            ["id"] = Rule.Id,
            ["priority"] = Priority,
            ["severity"] = Severity,
            ["category"] = Rule.Category,
        };
        if (Target.Count > 0) o["target"] = Target.DeepClone();
        if (Metrics.Count > 0) o["metrics"] = Metrics.DeepClone();
        if (Facts.Count > 0) o["facts"] = Facts.DeepClone();
        o["evidenceLevel"] = EffectiveEvidenceLevel;
        o["runtimeImpact"] = EffectiveRuntimeImpact;
        o["causalStatus"] = CausalStatus;
        if (EvidenceRefs.Count > 0) o["evidenceRefs"] = Json.Strings(EvidenceRefs);
        if (Evidence is not null) o["evidence"] = ctx is null ? Evidence : ctx.Truncate(Evidence);
        var next = NextActionList();
        if (next.Count > 0) o["next"] = Json.Array(next.Select(a => (JsonNode?)a.ToJson()));
        return o;
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>Helpers that add numbers to a metrics object (nulls / NaN skipped, doubles rounded to 2 decimals).</summary>
public static class JsonMetrics
{
    public static JsonObject Num(this JsonObject o, string key, double? value)
    {
        if (value is { } v && double.IsFinite(v)) o[key] = JsonValue.Create(Math.Round(v, 2));
        return o;
    }

    public static JsonObject Num(this JsonObject o, string key, long? value)
    {
        if (value is not null) o[key] = JsonValue.Create(value.Value);
        return o;
    }

    public static JsonObject Num(this JsonObject o, string key, int? value) => o.Num(key, (long?)value);
}
