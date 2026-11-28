using System.Text.Json.Nodes;
using TsqlInspect.Diagnostics;

namespace TsqlInspect.Features.ExtendedEvents;

/// <summary>Classifies parsed deadlock graphs into prioritized <see cref="Finding"/>s with follow-up commands.</summary>
public static class DeadlockAnalyzer
{
    public static List<Finding> Analyze(JsonObject deadlock, string? timestamp = null)
    {
        var processes = deadlock["processes"] is JsonArray pa ? pa.OfType<JsonObject>().ToList() : [];
        var resources = deadlock["resources"] is JsonArray ra ? ra.OfType<JsonObject>().ToList() : [];
        if (processes.Count == 0 && resources.Count == 0) return [];

        var ruleId = Classify(processes, resources);
        var f = new Finding(ruleId);
        if (!string.IsNullOrEmpty(timestamp)) f.Fact("timestamp", timestamp);

        var distinctObjects = resources
            .Select(r => r["object"]?.GetValue<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => SplitObjectName(s!))
            .DistinctBy(x => $"{x.Database}.{x.Object}", StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctObjects.Count > 0)
        {
            var first = distinctObjects[0];
            f.At("database", first.Database).At("object", first.Object);
            if (distinctObjects.Count > 1)
                f.Fact("objects", distinctObjects.Select(x => x.Object).ToArray());
        }
        else if (processes.Select(p => p["database"]?.GetValue<string>()).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) is { } procDb)
        {
            f.At("database", procDb);
        }

        var indexes = resources
            .Select(r => r["index"]?.GetValue<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (indexes.Count == 1) f.At("index", indexes[0]);
        else if (indexes.Count > 1) f.Fact("indexes", indexes.ToArray());

        var isolationLevels = processes
            .Select(p => p["isolationLevel"]?.GetValue<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (isolationLevels.Count > 0) f.Fact("isolationLevels", isolationLevels.ToArray());

        f.Metric("processes", processes.Count).Metric("resources", resources.Count);

        var evidenceParts = new List<string>();
        foreach (var r in resources.Take(3))
        {
            var type = r["type"]?.GetValue<string>() ?? "resource";
            var obj = r["object"]?.GetValue<string>();
            var ix = r["index"]?.GetValue<string>();
            var mode = r["mode"]?.GetValue<string>();
            var label = obj is not null && ix is not null ? $"{obj}({ix})" : obj ?? type;
            evidenceParts.Add(mode is not null ? $"{type} {label} [{mode}]" : $"{type} {label}");
        }
        if (evidenceParts.Count > 0) f.WithEvidence(string.Join(" <-> ", evidenceParts));

        // Follow-up commands: tune table for involved tables, tune proc / ddl get for involved procedures.
        foreach (var (db, obj) in distinctObjects.Take(2))
        {
            var dbArg = !string.IsNullOrEmpty(db) ? $" -d {QuoteIfSpace(db)}" : "";
            f.Then($"tsqlinspect tune table {obj}{dbArg}");
        }

        var seenProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in processes)
        {
            if (p["frames"] is not JsonArray frames) continue;
            foreach (var fr in frames.OfType<JsonObject>())
            {
                var procName = fr["procedure"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(procName)
                    || procName.Equals("adhoc", StringComparison.OrdinalIgnoreCase)
                    || procName.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var (db, obj) = SplitObjectName(procName);
                if (!seenProcs.Add($"{db}.{obj}")) continue;
                var dbArg = !string.IsNullOrEmpty(db) ? $" -d {QuoteIfSpace(db)}" : "";
                var line = fr["line"]?.GetValue<int>();
                if (line is > 0)
                {
                    var from = Math.Max(1, line.Value - 5);
                    var to = line.Value + 5;
                    f.Then($"tsqlinspect ddl get {obj} --lines {from}-{to} --line-numbers{dbArg}");
                }
                f.Then($"tsqlinspect tune proc {obj}{dbArg}");
                if (seenProcs.Count >= 2) break;
            }
            if (seenProcs.Count >= 2) break;
        }

        return [f];
    }

    internal static string Classify(List<JsonObject> processes, List<JsonObject> resources)
    {
        if (resources.Any(r => string.Equals(r["type"]?.GetValue<string>(), "exchangeEvent", StringComparison.OrdinalIgnoreCase)))
            return "deadlock-parallel-exchange";

        if (resources.Any(HasRangeLock)
            || processes.Any(p => (p["isolationLevel"]?.GetValue<string>() ?? "").Contains("serializable", StringComparison.OrdinalIgnoreCase)))
        {
            return "deadlock-serializable-range";
        }

        if (resources.Any(r => string.Equals(r["type"]?.GetValue<string>(), "objectlock", StringComparison.OrdinalIgnoreCase)))
            return "deadlock-lock-escalation";

        // Conversion deadlock: at least one resource has multiple owners holding S/U and waiters requesting X/U/IX/SIX.
        if (resources.Any(IsConversionResource))
            return "deadlock-conversion";

        // Key lookup deadlock: same table locked on 2+ different indexes (or keylock + ridlock on same table).
        var byObject = resources
            .Where(r => !string.IsNullOrWhiteSpace(r["object"]?.GetValue<string>()))
            .GroupBy(r => r["object"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (byObject.Any(g => g.Select(r => r["index"]?.GetValue<string>() ?? r["type"]?.GetValue<string>() ?? "")
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() >= 2))
        {
            return "deadlock-key-lookup";
        }

        if (byObject.Count >= 2)
            return "deadlock-access-order";

        return "deadlock-other";
    }

    private static bool HasRangeLock(JsonObject resource)
    {
        static bool IsRange(string? mode) => mode is not null && mode.StartsWith("Range", StringComparison.OrdinalIgnoreCase);
        if (IsRange(resource["mode"]?.GetValue<string>())) return true;
        if (resource["owners"] is JsonArray owners && owners.OfType<JsonObject>().Any(o => IsRange(o["mode"]?.GetValue<string>()))) return true;
        if (resource["waiters"] is JsonArray waiters && waiters.OfType<JsonObject>().Any(w => IsRange(w["mode"]?.GetValue<string>()))) return true;
        return false;
    }

    private static bool IsConversionResource(JsonObject resource)
    {
        if (resource["waiters"] is not JsonArray wa) return false;
        return wa.OfType<JsonObject>().Any(w =>
            string.Equals(w["requestType"]?.GetValue<string>(), "convert", StringComparison.OrdinalIgnoreCase));
    }

    private static (string? Database, string Object) SplitObjectName(string raw)
    {
        var parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim().Trim('[', ']'))
            .ToArray();
        return parts.Length switch
        {
            >= 3 => (parts[^3], $"{parts[^2]}.{parts[^1]}"),
            2 => (null, $"{parts[0]}.{parts[1]}"),
            1 => (null, parts[0]),
            _ => (null, raw),
        };
    }

    private static string QuoteIfSpace(string s) => s.Contains(' ') ? $"\"{s}\"" : s;
}
