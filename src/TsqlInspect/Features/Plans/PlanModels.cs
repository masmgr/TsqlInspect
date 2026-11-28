using System.Text.Json.Nodes;

namespace TsqlInspect.Features.Plans;

/// <summary>Receives one plan issue. <paramref name="data"/> holds structured details (numbers, object, evidence).</summary>
internal delegate void IssueSink(string severity, string kind, string message, int? nodeId, JsonObject? data);

internal sealed record PlanParameterInfo(string Name, string? CompiledValue, string? RuntimeValue);

internal sealed record PlanMissingIndexInfo(
    string Database,
    string Schema,
    string Table,
    double Impact,
    int EqualityCount,
    int InequalityCount,
    int IncludeCount);

internal sealed record PlanWaitStatInfo(string WaitType, double WaitTimeMs);

internal sealed record PlanThreadStat(int ThreadId, double ActualRows, double ActualExecutions);

internal sealed class PlanStatementContext
{
    public int? StatementId { get; init; }
    public string? StatementType { get; init; }
    public string? RawStatementText { get; init; }
    public double EstimatedCost { get; init; }
    public string? OptimizationLevel { get; init; }
    public string? EarlyAbortReason { get; init; }
    public int CardinalityEstimationModelVersion { get; init; }
    public int? DegreeOfParallelism { get; init; }
    public string? NonParallelPlanReason { get; init; }
    public int? CompileTimeMs { get; init; }
    public int? CompileCpuMs { get; init; }
    public int? CompileMemoryKb { get; init; }
    public double? GrantedMemoryKb { get; init; }
    public double? MaxUsedMemoryKb { get; init; }
    public bool HasMaxUsedMemory { get; init; }
    public double? GrantWaitTimeMs { get; init; }
    public double? StatementElapsedMs { get; init; }
    public double? StatementCpuMs { get; init; }
    public double? QueryUdfElapsedMs { get; init; }
    public double? QueryUdfCpuMs { get; init; }
    public string? CursorActualType { get; init; }
    public string? CursorName { get; init; }
    public List<PlanParameterInfo> Parameters { get; } = [];
    public List<PlanMissingIndexInfo> MissingIndexes { get; } = [];
    public List<PlanWaitStatInfo> WaitStats { get; } = [];
    public PlanNodeInfo? RootNode { get; set; }

    private string? _maskedStatementText;
    public string MaskedStatementText => _maskedStatementText ??= ShowPlanPredicateAnalyzer.MaskCommentsAndLiterals(RawStatementText);
}

internal sealed class PlanNodeInfo
{
    public int? NodeId { get; init; }
    public PlanNodeInfo? Parent { get; init; }
    public List<PlanNodeInfo> Children { get; } = [];
    public string PhysicalOp { get; init; } = "?";
    public string? LogicalOp { get; init; }
    public string? DatabaseName { get; init; }
    public string? SchemaName { get; init; }
    public string? TableName { get; init; }
    public string? ObjectName { get; init; }
    public string? Alias { get; init; }
    public double? EstimatedRows { get; init; }
    public double? EstimateRowsWithoutRowGoal { get; init; }
    public double? EstimatedRowsRead { get; init; }
    public double? TableCardinality { get; init; }
    public bool HasTableCardinality { get; init; }
    public double EstimatedSubtreeCost { get; init; }
    public double? CostPercent { get; init; }
    public double EstimateRebinds { get; init; }
    public double EstimateRewinds { get; init; }
    public string? ExecutionMode { get; init; }
    public string? ActualExecutionMode { get; init; }
    public bool Lookup { get; init; }
    public bool Ordered { get; init; }
    public bool ManyToMany { get; init; }
    public bool IsAdaptive { get; init; }
    public string? ActualJoinType { get; init; }
    public bool HasActualStats { get; init; }
    public double? ActualRows { get; init; }
    public double? ActualExecutions { get; init; }
    public double? ActualRowsRead { get; init; }
    public bool HasActualRowsRead { get; init; }
    public double? ActualElapsedMs { get; init; }
    public double? ActualCpuMs { get; init; }
    public double? SelfElapsedMs { get; set; }
    public double? SelfCpuMs { get; set; }
    public double? ActualLogicalReads { get; init; }
    public double SubtreeReads { get; set; }
    public double ActualRebinds { get; init; }
    public double ActualRewinds { get; init; }
    public double UdfElapsedMs { get; init; }
    public double UdfCpuMs { get; init; }
    public List<PlanThreadStat> PerThreadStats { get; } = [];
    public string? Predicate { get; init; }
    public string? SeekPredicate { get; init; }
    public string? OutputColumns { get; init; }
    public string? DefinedValues { get; init; }
    public string? ConstantScanValues { get; init; }
    public string? OuterReferences { get; init; }
    public bool HasSpillWarning { get; init; }
    public bool IsTableVariable => !string.IsNullOrEmpty(TableName) && TableName.StartsWith('@');

    private bool _scanIdentityComputed;
    private ScanIdentity? _scanIdentity;
    public ScanIdentity? GetScanIdentity()
    {
        if (!_scanIdentityComputed)
        {
            _scanIdentity = ShowPlanPredicateAnalyzer.BuildScanIdentity(this);
            _scanIdentityComputed = true;
        }
        return _scanIdentity;
    }
}

internal readonly record struct ScanIdentity(
    string? Alias,
    string? Table,
    bool IsTableVariable,
    IReadOnlySet<string> BareOuterReferences);
