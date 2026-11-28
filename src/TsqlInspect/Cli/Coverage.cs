using System.Text.Json.Nodes;
using TsqlInspect.Output;

namespace TsqlInspect.Cli;

/// <summary>Standard coverage statuses distinguishing "collected (even if 0 rows)" from "could not observe".</summary>
public static class CoverageStatus
{
    public const string Collected = "collected";
    public const string Unavailable = "unavailable";
    public const string Disabled = "disabled";
    public const string Unsupported = "unsupported";
    public const string PermissionDenied = "permissionDenied";
    public const string Timeout = "timeout";
    public const string NotRequested = "notRequested";
    public const string Omitted = "omitted";
    public const string Error = "error";
}

/// <summary>Observation state and conditions for a single data source in a command response.</summary>
public sealed class CoverageEntry
{
    public required string Status { get; init; }
    public int? RowCount { get; init; }
    public string? Reason { get; init; }
    public string? AbsenceMeaning { get; init; }
    public string? RequiredPermission { get; init; }
    public JsonObject? Window { get; init; }
    public DateTimeOffset? CollectedAtUtc { get; init; }
    public string? Note { get; init; }
    public JsonObject? Extra { get; init; }

    public bool IsComplete => Status is CoverageStatus.Collected or CoverageStatus.NotRequested;

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["status"] = Status };
        if (RowCount is not null) o["rowCount"] = RowCount.Value;
        if (!string.IsNullOrEmpty(Reason)) o["reason"] = Reason;
        if (!string.IsNullOrEmpty(AbsenceMeaning)) o["absenceMeaning"] = AbsenceMeaning;
        if (!string.IsNullOrEmpty(RequiredPermission)) o["requiredPermission"] = RequiredPermission;
        if (Window is not null) o["window"] = Window.DeepClone();
        if (CollectedAtUtc is not null) o["collectedAtUtc"] = Json.From(CollectedAtUtc.Value);
        if (!string.IsNullOrEmpty(Note)) o["note"] = Note;
        if (Extra is not null)
        {
            foreach (var (k, v) in Extra) o[k] = v?.DeepClone();
        }
        return o;
    }
}

/// <summary>Tracks per-source observation coverage for a single command invocation.</summary>
public sealed class CoverageTracker
{
    private readonly Dictionary<string, CoverageEntry> _entries = new(StringComparer.Ordinal);

    public bool HasEntries => _entries.Count > 0;

    public string Completeness => _entries.Values.All(e => e.IsComplete) ? "complete" : "partial";

    public void Set(string source, CoverageEntry entry) => _entries[source] = entry;

    public void Collected(string source, int? rowCount = null, string? absenceMeaning = null, JsonObject? window = null, string? note = null, JsonObject? extra = null) =>
        _entries[source] = new CoverageEntry
        {
            Status = CoverageStatus.Collected,
            RowCount = rowCount,
            AbsenceMeaning = rowCount == 0 ? absenceMeaning : null,
            Window = window,
            CollectedAtUtc = DateTimeOffset.UtcNow,
            Note = note,
            Extra = extra,
        };

    public void Unavailable(string source, string status, string reason, string? requiredPermission = null, string? note = null) =>
        _entries[source] = new CoverageEntry
        {
            Status = status,
            Reason = reason,
            RequiredPermission = requiredPermission,
            CollectedAtUtc = DateTimeOffset.UtcNow,
            Note = note,
        };

    public void NotRequested(string source, string? reason = null) =>
        _entries[source] = new CoverageEntry
        {
            Status = CoverageStatus.NotRequested,
            Reason = reason,
        };

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var (k, v) in _entries) o[k] = v.ToJson();
        return o;
    }
}
