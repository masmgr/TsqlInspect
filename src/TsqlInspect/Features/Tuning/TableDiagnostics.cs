using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using static TsqlInspect.Diagnostics.Thresholds;

namespace TsqlInspect.Features.Tuning;

public sealed record KeyColumn(string Name, bool Descending = false)
{
    public override string ToString() => Descending ? Name + " DESC" : Name;
}

/// <summary>One index (or the heap) of a table with usage and operational statistics.</summary>
public sealed class TableIndex
{
    public int IndexId { get; init; }
    public string? Name { get; init; }
    /// <summary>HEAP, CLUSTERED, NONCLUSTERED, CLUSTERED COLUMNSTORE, ...</summary>
    public string Type { get; init; } = "NONCLUSTERED";
    public bool IsUnique { get; init; }
    public bool IsPrimaryKey { get; init; }
    public bool IsUniqueConstraint { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsHypothetical { get; init; }
    public string? Filter { get; init; }
    public int FillFactor { get; init; }
    public string? Compression { get; init; }
    public long Rows { get; init; }
    public double SizeMb { get; init; }
    public List<KeyColumn> Keys { get; init; } = [];
    public List<string> Includes { get; init; } = [];
    public long Seeks { get; init; }
    public long Scans { get; init; }
    public long Lookups { get; init; }
    public long Updates { get; init; }
    public DateTime? LastRead { get; init; }
    public long RowLockWaits { get; init; }
    public long RowLockWaitMs { get; init; }
    public long PageLockWaits { get; init; }
    public long PageLockWaitMs { get; init; }
    public long PageLatchWaitMs { get; init; }
    public long PageIoLatchWaitMs { get; init; }
    public long LeafAllocations { get; init; }
    public long LockEscalations { get; init; }
    public long ForwardedFetches { get; init; }
    public double? FragmentationPct { get; init; }
    public long? PageCount { get; init; }

    public long Reads => Seeks + Scans + Lookups;
    public bool IsHeap => IndexId == 0;
    public bool IsRowstoreBTree => Type is "CLUSTERED" or "NONCLUSTERED";
    public bool IsConstraint => IsPrimaryKey || IsUniqueConstraint;
    public string Label => Name ?? "(heap)";
}

public sealed record MissingIndex(string[] Equality, string[] Inequality, string[] Include, double Improvement, long Seeks, long Scans, double AvgImpactPct, DateTime? LastSeek);

public sealed class TableStatistic
{
    public int StatsId { get; init; }
    public required string Name { get; init; }
    public string? Columns { get; init; }
    public bool IsIndexStatistic { get; init; }
    public bool AutoCreated { get; init; }
    public bool NoRecompute { get; init; }
    public bool HasFilter { get; init; }
    public DateTime? LastUpdated { get; init; }
    /// <summary>Server-computed age in days (avoids client/server timezone drift); falls back to <see cref="LastUpdated"/> when null.</summary>
    public double? DaysSinceUpdate { get; init; }
    public long? Rows { get; init; }
    public long? RowsSampled { get; init; }
    public long? Modifications { get; init; }
    public double? PersistedSamplePct { get; init; }

    public double? SampledPct => Rows is > 0 && RowsSampled is not null ? 100.0 * RowsSampled.Value / Rows.Value : null;
    public double? ModifiedPct => Rows is > 0 && Modifications is not null ? 100.0 * Modifications.Value / Rows.Value : null;
}

public sealed record TableForeignKey(string Name, string ReferencedTable, string[] Columns);

/// <summary>Everything `tune table` reads about one table.</summary>
public sealed class TableInventory
{
    public required string Database { get; init; }
    public required string Table { get; init; }
    public long Rows { get; init; }
    public double SizeMb { get; init; }
    public double? UptimeHours { get; init; }
    /// <summary>SQL Server major version (0 = unknown); used to gate version-specific DDL like PERSIST_SAMPLE_PERCENT.</summary>
    public int ServerMajorVersion { get; init; }
    public List<TableIndex> Indexes { get; init; } = [];
    public List<MissingIndex> MissingIndexes { get; init; } = [];
    public List<TableStatistic> Statistics { get; init; } = [];
    public List<TableForeignKey> ForeignKeys { get; init; } = [];
}

/// <summary>sp_BlitzIndex-style diagnosis of one table (pure: works on an inventory, no SQL).</summary>
public static class TableDiagnostics
{
    public static List<Finding> Analyze(TableInventory t)
    {
        var list = new List<Finding>();
        var btrees = t.Indexes.Where(i => !i.IsDisabled && !i.IsHypothetical && i.IsRowstoreBTree).ToList();

        CheckDuplicateAndOverlappingIndexes(t, btrees, list);
        CheckIndexHealth(t, btrees, list);
        CheckMissingIndexes(t, btrees, list);
        CheckForeignKeys(t, btrees, list);
        CheckStatistics(t, list);

        return list;
    }

    private static Finding TableFinding(TableInventory t, string id, TableIndex? ix = null)
    {
        var f = new Finding(id).At("database", t.Database).At("object", t.Table);
        if (ix is not null) f.At("index", ix.Name);
        return f.SkipRuleNext();
    }

    private static void CheckDuplicateAndOverlappingIndexes(TableInventory t, List<TableIndex> btrees, List<Finding> list)
    {
        foreach (var a in btrees)
        {
            foreach (var b in btrees.Where(b => b.IndexId > a.IndexId))
            {
                if ((a.Filter ?? "") != (b.Filter ?? "")) continue;
                var ka = a.Keys.Select(k => k.ToString()).ToList();
                var kb = b.Keys.Select(k => k.ToString()).ToList();
                if (ka.Count == 0 || kb.Count == 0) continue;
                if (ka.SequenceEqual(kb, StringComparer.OrdinalIgnoreCase))
                {
                    // Report the one that is easier to drop (not a constraint, not clustered).
                    var (keep, drop) = DropCandidate(a, b);
                    var sameIncludes = keep.Includes.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(drop.Includes.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                    list.Add(TableFinding(t, "duplicate-indexes", drop)
                        .Fact("duplicateOf", keep.Name).Fact("overlap", sameIncludes ? "exact" : "same-keys")
                        .Fact("keys", string.Join(", ", ka))
                        .Metric("sizeMb", drop.SizeMb).Metric("reads", drop.Reads).Metric("writes", drop.Updates)
                        .WithEvidence(sameIncludes
                            ? $"{drop.Label} is identical to {keep.Label} ({string.Join(", ", ka)})"
                            : $"{drop.Label} has the same keys as {keep.Label} ({string.Join(", ", ka)}); includes [{string.Join(", ", drop.Includes)}] vs [{string.Join(", ", keep.Includes)}]: keep one index with the union of the includes"));
                }
            }
        }
        foreach (var a in btrees.Where(i => i.Type == "NONCLUSTERED" && !i.IsUnique && !i.IsConstraint))
        {
            var ka = a.Keys.Select(k => k.ToString()).ToList();
            var wider = btrees.FirstOrDefault(b => b.IndexId != a.IndexId && (a.Filter ?? "") == (b.Filter ?? "") && b.Keys.Count > ka.Count
                && b.Keys.Take(ka.Count).Select(k => k.ToString()).SequenceEqual(ka, StringComparer.OrdinalIgnoreCase));
            if (ka.Count == 0 || wider is null) continue;
            var widerCols = wider.Keys.Select(k => k.Name).Concat(wider.Includes).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var extraIncludes = a.Includes.Where(c => !widerCols.Contains(c)).ToList();
            var f = TableFinding(t, "overlapping-indexes", a)
                .Fact("prefixOf", wider.Name).Fact("keys", string.Join(", ", ka)).Fact("widerKeys", string.Join(", ", wider.Keys))
                .Metric("sizeMb", a.SizeMb).Metric("reads", a.Reads).Metric("writes", a.Updates);
            if (extraIncludes.Count > 0)
            {
                f.Fact("extraIncludes", string.Join(", ", extraIncludes))
                    .WithEvidence($"{a.Label} ({string.Join(", ", ka)}) is a left prefix of {wider.Label} ({string.Join(", ", wider.Keys)}), but includes [{string.Join(", ", extraIncludes)}] not covered by {wider.Label}: merge includes before dropping");
            }
            else
            {
                f.WithEvidence($"{a.Label} ({string.Join(", ", ka)}) is a left prefix of {wider.Label} ({string.Join(", ", wider.Keys)})");
            }
            list.Add(f);
        }
    }

    private static void CheckIndexHealth(TableInventory t, List<TableIndex> btrees, List<Finding> list)
    {
        foreach (var ix in t.Indexes)
            EvaluateSingleIndex(t, ix, btrees, list);

        var ncCount = btrees.Count(i => i.Type == "NONCLUSTERED");
        if (ncCount >= TooManyIndexes) list.Add(TableFinding(t, "index-hoarder").Metric("nonclusteredIndexes", ncCount));
    }

    private static void EvaluateSingleIndex(TableInventory t, TableIndex ix, List<TableIndex> btrees, List<Finding> list)
    {
        if (ix.IsDisabled) list.Add(TableFinding(t, "disabled-indexes", ix).Fact("type", ix.Type));
        if (ix.IsHypothetical) list.Add(TableFinding(t, "hypothetical-indexes", ix));
        if (ix.IsDisabled || ix.IsHypothetical) return;

        CheckHeapIndex(t, ix, btrees, list);
        CheckIndexUsage(t, ix, list);
        CheckIndexContentionAndStructure(t, ix, list);
        CheckIndexFragmentation(t, ix, list);
    }

    private static void CheckHeapIndex(TableInventory t, TableIndex ix, List<TableIndex> btrees, List<Finding> list)
    {
        if (!ix.IsHeap) return;
        if (t.Rows >= HeapMinRows) list.Add(TableFinding(t, "index-heap").Metric("rows", t.Rows).Metric("sizeMb", ix.SizeMb).Metric("nonclusteredIndexes", btrees.Count(i => i.Type == "NONCLUSTERED")));
        if (ix.ForwardedFetches >= ForwardedFetches) list.Add(TableFinding(t, "heap-forwarded-fetches").Metric("forwardedFetches", ix.ForwardedFetches).Metric("rows", ix.Rows));
    }

    private static void CheckIndexUsage(TableInventory t, TableIndex ix, List<Finding> list)
    {
        if (ix.Type != "NONCLUSTERED" || ix.IsUnique || ix.IsConstraint) return;
        if (ix.Reads == 0 && ix.Updates >= UnusedIndexMinWrites)
            list.Add(TableFinding(t, "unused-indexes", ix).Metric("reads", 0L).Metric("writes", ix.Updates).Metric("sizeMb", ix.SizeMb).Metric("uptimeHours", t.UptimeHours));
        else if (ix.Reads > 0 && ix.Updates >= WriteHeavyMinWrites && ix.Updates >= WriteHeavyRatio * ix.Reads)
            list.Add(TableFinding(t, "index-write-heavy", ix).Metric("reads", ix.Reads).Metric("writes", ix.Updates).Metric("writesPerRead", (double)ix.Updates / ix.Reads));
    }

    private static void CheckIndexContentionAndStructure(TableInventory t, TableIndex ix, List<Finding> list)
    {
        var lockMs = ix.RowLockWaitMs + ix.PageLockWaitMs;
        if (lockMs >= LockWaitMs)
        {
            list.Add(new Finding("index-lock-contention").At("database", t.Database).At("object", t.Table).At("index", ix.Name)
                .Metric("lockWaitMs", lockMs).Metric("lockWaits", ix.RowLockWaits + ix.PageLockWaits)
                .Metric("avgLockWaitMs", (double)lockMs / Math.Max(1, ix.RowLockWaits + ix.PageLockWaits)));
        }
        if (ix.PageLatchWaitMs >= LatchWaitMs) list.Add(TableFinding(t, "index-latch-contention", ix).Metric("pageLatchWaitMs", ix.PageLatchWaitMs));
        if (ix.LockEscalations > 0) list.Add(TableFinding(t, "index-lock-escalation", ix).Metric("lockEscalations", ix.LockEscalations));
        if (!ix.IsHeap && ix.LeafAllocations >= PageSplitsLeafAllocations)
            list.Add(TableFinding(t, "index-page-splits", ix).Metric("leafAllocations", ix.LeafAllocations).Fact("keys", string.Join(", ", ix.Keys)));
        if (ix.Keys.Count > WideIndexKeyColumns) list.Add(TableFinding(t, "wide-indexes", ix).Metric("keyColumns", ix.Keys.Count));
        if (ix.FillFactor is > 0 and < LowFillFactor) list.Add(TableFinding(t, "low-fill-factor", ix).Metric("fillFactor", ix.FillFactor));
    }

    private static void CheckIndexFragmentation(TableInventory t, TableIndex ix, List<Finding> list)
    {
        if (ix.FragmentationPct is not { } frag || ix.PageCount is not { } pages || pages < FragmentationMinPages) return;
        if (frag >= FragmentationRebuildPct) list.Add(TableFinding(t, "index-fragmented-rebuild", ix).Metric("fragmentationPct", frag).Metric("pageCount", pages));
        else if (frag >= FragmentationReorganizePct) list.Add(TableFinding(t, "index-fragmented-reorganize", ix).Metric("fragmentationPct", frag).Metric("pageCount", pages));
    }

    private static void CheckMissingIndexes(TableInventory t, List<TableIndex> btrees, List<Finding> list)
    {
        foreach (var mi in t.MissingIndexes.Where(m => m.Improvement >= MissingIndexMinImprovement))
        {
            var extends = ExtendableIndex(btrees, mi);
            var f = TableFinding(t, "index-missing")
                .Metric("improvement", mi.Improvement).Metric("avgImpactPct", mi.AvgImpactPct).Metric("seeks", mi.Seeks).Metric("scans", mi.Scans)
                .Fact("equality", string.Join(", ", mi.Equality)).Fact("inequality", string.Join(", ", mi.Inequality)).Fact("include", string.Join(", ", mi.Include))
                .Fact("extendsIndex", extends?.Name)
                .WithEvidence(CreateIndexStatement(t.Table, mi));
            if (mi.Improvement < MissingIndexHighImprovement) f.WithPriority(150);
            list.Add(f);
        }
    }

    private static void CheckForeignKeys(TableInventory t, List<TableIndex> btrees, List<Finding> list)
    {
        foreach (var fk in t.ForeignKeys)
        {
            var supported = btrees.Any(i => i.Filter is null && i.Keys.Count >= fk.Columns.Length
                && i.Keys.Take(fk.Columns.Length).Select(k => k.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(fk.Columns));
            if (!supported)
            {
                list.Add(TableFinding(t, "index-fk-not-indexed").Fact("foreignKey", fk.Name).Fact("references", fk.ReferencedTable).Fact("columns", string.Join(", ", fk.Columns))
                    .WithEvidence(CreateFkIndexStatement(t.Table, fk.Columns)));
            }
        }
    }

    private static void CheckStatistics(TableInventory t, List<Finding> list)
    {
        foreach (var st in t.Statistics)
        {
            Finding S(string id) => new Finding(id).At("database", t.Database).At("object", t.Table).At("statistic", st.Name).SkipRuleNext();
            if (st.NoRecompute) list.Add(S("norecompute-statistics"));
            if (st.Rows is not { } rows || rows < StatsMinRows) continue;
            if (st.Modifications is { } mods && mods > StaleStatsModifications(rows))
            {
                var days = st.DaysSinceUpdate ?? (st.LastUpdated is { } lu ? (DateTime.Now - lu).TotalDays : null);
                list.Add(S("stale-statistics").Metric("modifications", mods).Metric("rows", rows).Metric("modifiedPct", st.ModifiedPct)
                    .Metric("thresholdModifications", StaleStatsModifications(rows))
                    .Metric("daysSinceUpdate", days)
                    .Fact("columns", st.Columns)
                    .WithEvidence($"UPDATE STATISTICS {QuoteTable(t.Table)} ({SqlText.Quote(st.Name)});"));
            }
            if (rows >= StatsLowSampleMinRows && st.SampledPct is { } pct && pct < StatsLowSamplePct && st.PersistedSamplePct is null or 0)
            {
                var persist = t.ServerMajorVersion is 0 or >= 14 ? ", PERSIST_SAMPLE_PERCENT = ON" : "";
                list.Add(S("stats-low-sample").Metric("sampledPct", pct).Metric("rows", rows).Fact("columns", st.Columns)
                    .WithEvidence($"UPDATE STATISTICS {QuoteTable(t.Table)} ({SqlText.Quote(st.Name)}) WITH SAMPLE 25 PERCENT{persist};"));
            }
        }
    }

    /// <summary>Of two identical indexes, which to keep and which to report as droppable.</summary>
    private static (TableIndex Keep, TableIndex Drop) DropCandidate(TableIndex a, TableIndex b)
    {
        static int Score(TableIndex i) => (i.IsPrimaryKey ? 8 : 0) + (i.Type == "CLUSTERED" ? 4 : 0) + (i.IsConstraint ? 2 : 0) + (i.IsUnique ? 1 : 0);
        var sa = Score(a);
        var sb = Score(b);
        if (sa != sb) return sa > sb ? (a, b) : (b, a);
        return a.Reads >= b.Reads ? (a, b) : (b, a);
    }

    /// <summary>An existing nonclustered, non-unique, unfiltered index whose leading keys are the suggestion's equality columns (add the rest to it instead of creating a new index).</summary>
    public static TableIndex? ExtendableIndex(IEnumerable<TableIndex> indexes, MissingIndex mi)
    {
        if (mi.Equality.Length == 0) return null;
        var eq = mi.Equality.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return indexes.Where(i => i.Type == "NONCLUSTERED" && !i.IsConstraint && !i.IsUnique && i.Filter is null && i.Keys.Count >= eq.Count)
            .OrderByDescending(i => i.Reads)
            .FirstOrDefault(i => i.Keys.Take(eq.Count).Select(k => k.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(eq));
    }

    public static string CreateIndexStatement(string table, MissingIndex mi) =>
        SqlText.FormatCreateNonClusteredIndex(QuoteTable(table), Short(table), mi.Equality.Concat(mi.Inequality), mi.Include);

    public static string CreateFkIndexStatement(string table, string[] columns) =>
        SqlText.FormatCreateNonClusteredIndex(QuoteTable(table), Short(table), columns);

    /// <summary>"[a], [b c]" (missing index DMV format) -> ["a", "b c"].</summary>
    public static string[] ParseColumnList(string? list) =>
        string.IsNullOrWhiteSpace(list) ? [] : [.. list.Split(", ").Select(c => SqlText.Unquote(c.Trim())).Where(c => c.Length > 0)];

    private static string QuoteTable(string table)
    {
        var parts = ObjectName.SplitParts(table).Where(p => p.Length > 0).ToList();
        return parts.Count == 0 ? SqlText.Quote(table) : string.Join('.', parts.Select(SqlText.Quote));
    }

    private static string Short(string table)
    {
        var parts = ObjectName.SplitParts(table).Where(p => p.Length > 0).ToList();
        return parts.Count > 0 ? parts[^1] : table;
    }
}
