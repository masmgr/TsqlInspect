using System.Text.Json.Nodes;
using TsqlInspect.Output;

namespace TsqlInspect.Diagnostics;

/// <summary>
/// One kind of finding. Findings only carry the rule id plus target, numbers and a short evidence string;
/// the explanation (title / why / fix) lives here and is emitted once per output in <c>rules</c>.
/// Priority follows the sp_Blitz convention: 1-49 high (data loss / outage risk), 50-99 medium (performance or reliability),
/// 100-199 low (worth fixing), 200+ informational.
/// </summary>
/// <param name="Id">Globally unique kebab-case id (stable: agents may key on it).</param>
/// <param name="Fix">What to change (code, index, setting) — written for whoever applies the fix.</param>
/// <param name="Why">Why it matters (optional: the title often says enough).</param>
/// <param name="Source">Community practice the rule is modeled on (e.g. sp_BlitzCache).</param>
/// <param name="Next">Follow-up tsqlinspect commands; {placeholders} are filled from the finding's target (database, object, planHandle, queryId, ...).</param>
public sealed record FindingRule(
    string Id,
    string Category,
    int Priority,
    string Title,
    string Fix,
    string? Why = null,
    string? Threshold = null,
    string Source = "tsqlinspect",
    string[]? Next = null,
    string? Verification = null,
    string? Caveats = null,
    string? Alternatives = null)
{
    public string Severity => SeverityOf(Priority);

    public static string SeverityOf(int priority) => priority switch
    {
        < 50 => "high",
        < 100 => "medium",
        < 200 => "low",
        _ => "info",
    };

    public static readonly string[] Severities = ["high", "medium", "low", "info"];

    /// <summary>The rule as an entry of the <c>rules</c> dictionary.</summary>
    public JsonObject ToJson(bool includeId = false)
    {
        var o = new JsonObject();
        if (includeId) o["id"] = Id;
        if (includeId)
        {
            o["category"] = Category;
            o["priority"] = Priority;
            o["severity"] = Severity;
        }
        o["title"] = Title;
        if (Why is not null) o["why"] = Why;
        o["fix"] = Fix;
        if (Threshold is not null) o["threshold"] = Threshold;
        if (Verification is not null) o["verification"] = Verification;
        if (Caveats is not null) o["caveats"] = Caveats;
        if (Alternatives is not null) o["alternatives"] = Alternatives;
        o["source"] = Source;
        if (includeId && Next is { Length: > 0 }) o["next"] = Json.Strings(Next);
        return o;
    }
}
