using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune table`: one table's indexes, usage, contention, missing indexes, statistics and foreign keys with findings (sp_BlitzIndex @TableName).</summary>
internal static class TuneTableCommand
{
    private const string Sql = """
        SELECT DB_NAME() AS database_name, OBJECT_SCHEMA_NAME(@id) + '.' + OBJECT_NAME(@id) AS table_name,
               (SELECT SUM(row_count) FROM sys.dm_db_partition_stats WHERE object_id = @id AND index_id IN (0, 1)) AS row_count,
               (SELECT CAST(SUM(reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) FROM sys.dm_db_partition_stats WHERE object_id = @id) AS size_mb,
               (SELECT CAST(DATEDIFF(minute, sqlserver_start_time, SYSDATETIME()) / 60.0 AS decimal(18,1)) FROM sys.dm_os_sys_info) AS uptime_hours,
               o.create_date, o.modify_date
        FROM sys.objects o WHERE o.object_id = @id;

        SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint, i.is_disabled, i.is_hypothetical,
               i.filter_definition, i.fill_factor, ps.row_count, ps.size_mb, p.compression,
               ISNULL(us.user_seeks, 0) AS user_seeks, ISNULL(us.user_scans, 0) AS user_scans, ISNULL(us.user_lookups, 0) AS user_lookups,
               ISNULL(us.user_updates, 0) AS user_updates,
               (SELECT MAX(v) FROM (VALUES (us.last_user_seek), (us.last_user_scan), (us.last_user_lookup)) x(v)) AS last_read,
               ISNULL(os.row_lock_wait_count, 0) AS row_lock_wait_count, ISNULL(os.row_lock_wait_in_ms, 0) AS row_lock_wait_in_ms,
               ISNULL(os.page_lock_wait_count, 0) AS page_lock_wait_count, ISNULL(os.page_lock_wait_in_ms, 0) AS page_lock_wait_in_ms,
               ISNULL(os.page_latch_wait_in_ms, 0) AS page_latch_wait_in_ms, ISNULL(os.page_io_latch_wait_in_ms, 0) AS page_io_latch_wait_in_ms,
               ISNULL(os.leaf_allocation_count, 0) AS leaf_allocation_count, ISNULL(os.index_lock_promotion_count, 0) AS index_lock_promotion_count,
               ISNULL(os.forwarded_fetch_count, 0) AS forwarded_fetch_count
        FROM sys.indexes i
        OUTER APPLY (SELECT SUM(row_count) AS row_count, CAST(SUM(reserved_page_count) * 8 / 1024.0 AS decimal(18,2)) AS size_mb
                     FROM sys.dm_db_partition_stats WHERE object_id = i.object_id AND index_id = i.index_id) ps
        OUTER APPLY (SELECT TOP (1) data_compression_desc AS compression FROM sys.partitions WHERE object_id = i.object_id AND index_id = i.index_id) p
        LEFT JOIN sys.dm_db_index_usage_stats us ON us.database_id = DB_ID() AND us.object_id = i.object_id AND us.index_id = i.index_id
        OUTER APPLY (SELECT SUM(row_lock_wait_count) AS row_lock_wait_count, SUM(row_lock_wait_in_ms) AS row_lock_wait_in_ms,
                            SUM(page_lock_wait_count) AS page_lock_wait_count, SUM(page_lock_wait_in_ms) AS page_lock_wait_in_ms,
                            SUM(page_latch_wait_in_ms) AS page_latch_wait_in_ms, SUM(page_io_latch_wait_in_ms) AS page_io_latch_wait_in_ms,
                            SUM(leaf_allocation_count) AS leaf_allocation_count, SUM(index_lock_promotion_count) AS index_lock_promotion_count,
                            SUM(forwarded_fetch_count) AS forwarded_fetch_count
                     FROM sys.dm_db_index_operational_stats(DB_ID(), i.object_id, i.index_id, NULL)
                     WHERE i.is_hypothetical = 0 AND i.is_disabled = 0) os
        WHERE i.object_id = @id
        ORDER BY i.index_id;

        SELECT ic.index_id, c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
        FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = @id
        ORDER BY ic.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;

        SELECT mid.equality_columns, mid.inequality_columns, mid.included_columns, migs.user_seeks, migs.user_scans,
               migs.avg_user_impact, migs.last_user_seek,
               CAST(migs.avg_total_user_cost * (migs.avg_user_impact / 100.0) * (migs.user_seeks + migs.user_scans) AS decimal(18,0)) AS improvement
        FROM sys.dm_db_missing_index_details mid
        JOIN sys.dm_db_missing_index_groups mig ON mig.index_handle = mid.index_handle
        JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
        WHERE mid.database_id = DB_ID() AND mid.object_id = @id
        ORDER BY improvement DESC;

        SELECT s.stats_id, s.name, s.auto_created, s.no_recompute, s.has_filter,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = s.object_id AND i.index_id = s.stats_id AND i.name = s.name) THEN 1 ELSE 0 END AS bit) AS is_index_stat,
               sp.last_updated, DATEDIFF(second, sp.last_updated, SYSDATETIME()) / 86400.0 AS days_since_update,
               sp.rows, sp.rows_sampled, sp.modification_counter, {PERSISTED} AS persisted_sample_percent,
               STUFF((SELECT N', ' + c.name FROM sys.stats_columns sc JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
                      WHERE sc.object_id = s.object_id AND sc.stats_id = s.stats_id ORDER BY sc.stats_column_id
                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS columns
        FROM sys.stats s
        OUTER APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
        WHERE s.object_id = @id
        ORDER BY s.stats_id;

        SELECT fk.name, OBJECT_SCHEMA_NAME(fk.referenced_object_id) + '.' + OBJECT_NAME(fk.referenced_object_id) AS referenced_table, c.name AS column_name
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
        WHERE fk.parent_object_id = @id
        ORDER BY fk.name, fkc.constraint_column_id;
        """;

    private const string FragmentationSql = """
        SELECT index_id, SUM(page_count) AS page_count,
               CAST(SUM(avg_fragmentation_in_percent * page_count) / NULLIF(SUM(page_count), 0) AS decimal(9,2)) AS fragmentation_pct
        FROM sys.dm_db_index_physical_stats(DB_ID(), @id, NULL, NULL, 'LIMITED')
        WHERE alloc_unit_type_desc = N'IN_ROW_DATA' AND index_level = 0
        GROUP BY index_id;
        """;

    public static Command Create()
    {
        var table = new Argument<string>("table") { Description = "Table or indexed view (schema.name) in the current database." };
        var fragmentation = new Option<bool>("--fragmentation") { Description = "Also read fragmentation (sys.dm_db_index_physical_stats LIMITED; reads the index pages, slow on big tables)." };
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("table", "Index and statistics diagnosis of one table (sp_BlitzIndex style): every index with keys, includes, size, usage and lock/latch/page-split counters, missing index suggestions (with CREATE INDEX and an existing index to extend), statistics freshness, foreign keys without an index, and findings.")
        {
            table, fragmentation, noRules,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{table, context:{rows, sizeMb, uptimeHours, createDate, modifyDate, usageNote}, indexes:[{indexId, name, type, keys[], includes[], filter?, unique, primaryKey, disabled?, fillFactor, compression, rows, sizeMb, usage:{seeks, scans, lookups, updates, lastRead}, operational:{rowLockWaits, rowLockWaitMs, pageLockWaits, pageLockWaitMs, pageLatchWaitMs, pageIoLatchWaitMs, leafAllocations, lockEscalations, forwardedFetches}, fragmentation?:{pct, pageCount}}], missingIndexes:[{equality[], inequality[], include[], improvement, avgImpactPct, seeks, scans, createStatement, extendsIndex?}], statistics:[{name, columns, index, lastUpdated, rows, sampledPct, modifications, modifiedPct, noRecompute}], foreignKeys:[{name, references, columns[], indexed}], summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + "}",
            Execution = NextExecution.Metadata,
            Variant = new("--fragmentation", p => p.GetValue(fragmentation), true, NextExecution.PageScan),
            Examples = ["tsqlinspect tune table sales.Orders", "tsqlinspect tune table dbo.AuditLog --fragmentation -d Sales"],
            Notes =
            [
                "Usage and operational counters reset at restart (and operational counters when the metadata is evicted): judge 'unused' against context.uptimeHours.",
                "Evidence of index-missing / index-fk-not-indexed / stats-* findings is a ready-to-review DDL statement; check facts.extendsIndex before adding a new index.",
                "Fragmentation thresholds follow Ola Hallengren's IndexOptimize defaults (reorganize >= 5%, rebuild >= 30%, >= 1000 pages).",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteAsync(ctx, ctx.Get(table), ctx.Get(fragmentation), noRules, ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteAsync(
        CommandContext ctx,
        string tableInput,
        bool includeFragmentation,
        Option<bool> noRules,
        CancellationToken ct)
    {
        await using var s = await ctx.OpenAsync(ct);
        var obj = await ObjectResolver.ResolveAsync(s, tableInput, ct);
        if (obj.TypeCode is not ("U" or "V"))
            throw CliException.InvalidArgument($"'{obj.FullName}' is a {obj.Kind}, not a table.", "Pass a table (or indexed view). For procedures use `tsqlinspect tune proc`.");

        var p = new Dictionary<string, object?> { ["@id"] = obj.ObjectId };
        var sql = Sql.Replace("{PERSISTED}", s.MajorVersion >= 14 ? "sp.persisted_sample_percent" : "NULL");
        var sets = await s.QueryAllAsync(sql, p, ct);
        Dictionary<int, Row> frag = includeFragmentation
            ? (await s.RowsAsync(FragmentationSql, p, ct)).ToDictionary(r => r.Int("index_id"))
            : [];

        var inv = Build(sets, frag, obj.FullName, s.MajorVersion);
        var findings = TableDiagnostics.Analyze(inv);
        ctx.RowCount = inv.Indexes.Count;

        var result = BuildResultJson(ctx, obj.FullName, inv, sets[0].Rows.FirstOrDefault(), findings);
        FindingOutput.AddRules(ctx, noRules, result, findings);
        return result;
    }

    private static JsonObject BuildResultJson(
        CommandContext ctx,
        string fullName,
        TableInventory inv,
        Row? context,
        List<Finding> findings) => new()
        {
            ["table"] = fullName,
            ["context"] = new JsonObject
            {
                ["rows"] = inv.Rows,
                ["sizeMb"] = inv.SizeMb,
                ["uptimeHours"] = inv.UptimeHours,
                ["createDate"] = ctx.Value(context?.Get("create_date")),
                ["modifyDate"] = ctx.Value(context?.Get("modify_date")),
                ["usageNote"] = "usage/operational counters are since the last restart or metadata eviction",
            },
            ["indexes"] = Json.Array(inv.Indexes.Select(i => (JsonNode?)IndexJson(ctx, i))),
            ["missingIndexes"] = Json.Array(inv.MissingIndexes.Select(m => (JsonNode?)MissingJson(inv, m))),
            ["statistics"] = Json.Array(inv.Statistics.Select(st => (JsonNode?)StatJson(ctx, st))),
            ["foreignKeys"] = Json.Array(inv.ForeignKeys.Select(fk => (JsonNode?)new JsonObject
            {
                ["name"] = fk.Name,
                ["references"] = fk.ReferencedTable,
                ["columns"] = Json.Strings(fk.Columns),
                ["indexed"] = !findings.Any(f => f.Id == "index-fk-not-indexed" && f.Facts["foreignKey"]?.GetValue<string>() == fk.Name),
            })),
            ["summary"] = FindingOutput.Summary(findings),
            ["findings"] = FindingOutput.Array(ctx, findings),
        };

    internal static TableInventory Build(List<ResultSet> sets, Dictionary<int, Row> frag, string table, int serverMajorVersion = 0)
    {
        var context = sets[0].Rows.FirstOrDefault();
        var columns = sets[2].Rows.GroupBy(r => r.Int("index_id")).ToDictionary(g => g.Key, g => g.ToList());
        return new TableInventory
        {
            Database = context?.Str("database_name") ?? "",
            Table = context?.Str("table_name") ?? table,
            Rows = context?.LongN("row_count") ?? 0,
            SizeMb = context?.DblN("size_mb") ?? 0,
            UptimeHours = context?.DblN("uptime_hours"),
            ServerMajorVersion = serverMajorVersion,
            Indexes = [.. sets[1].Rows.Select(r => BuildIndex(r, columns, frag))],
            MissingIndexes = [.. sets[3].Rows.Select(BuildMissingIndex)],
            Statistics = [.. sets[4].Rows.Select(BuildStatistic)],
            ForeignKeys = BuildForeignKeys(sets[5].Rows),
        };
    }

    private static TableIndex BuildIndex(Row r, Dictionary<int, List<Row>> columns, Dictionary<int, Row> frag)
    {
        var id = r.Int("index_id");
        var cols = columns.GetValueOrDefault(id) ?? [];
        frag.TryGetValue(id, out var fr);
        return new TableIndex
        {
            IndexId = id,
            Name = r.Str("name"),
            Type = r.Str("type_desc") ?? "",
            IsUnique = r.Bool("is_unique"),
            IsPrimaryKey = r.Bool("is_primary_key"),
            IsUniqueConstraint = r.Bool("is_unique_constraint"),
            IsDisabled = r.Bool("is_disabled"),
            IsHypothetical = r.Bool("is_hypothetical"),
            Filter = r.Str("filter_definition"),
            FillFactor = r.Int("fill_factor"),
            Compression = r.Str("compression"),
            Rows = r.LongN("row_count") ?? 0,
            SizeMb = r.DblN("size_mb") ?? 0,
            Keys = [.. cols.Where(c => !c.Bool("is_included_column") && c.Int("key_ordinal") > 0)
                          .OrderBy(c => c.Int("key_ordinal")).Select(c => new KeyColumn(c.Str("name")!, c.Bool("is_descending_key")))],
            Includes = [.. cols.Where(c => c.Bool("is_included_column")).Select(c => c.Str("name")!)],
            Seeks = r.LongN("user_seeks") ?? 0,
            Scans = r.LongN("user_scans") ?? 0,
            Lookups = r.LongN("user_lookups") ?? 0,
            Updates = r.LongN("user_updates") ?? 0,
            LastRead = r.Get("last_read") as DateTime?,
            RowLockWaits = r.LongN("row_lock_wait_count") ?? 0,
            RowLockWaitMs = r.LongN("row_lock_wait_in_ms") ?? 0,
            PageLockWaits = r.LongN("page_lock_wait_count") ?? 0,
            PageLockWaitMs = r.LongN("page_lock_wait_in_ms") ?? 0,
            PageLatchWaitMs = r.LongN("page_latch_wait_in_ms") ?? 0,
            PageIoLatchWaitMs = r.LongN("page_io_latch_wait_in_ms") ?? 0,
            LeafAllocations = r.LongN("leaf_allocation_count") ?? 0,
            LockEscalations = r.LongN("index_lock_promotion_count") ?? 0,
            ForwardedFetches = r.LongN("forwarded_fetch_count") ?? 0,
            FragmentationPct = fr?.DblN("fragmentation_pct"),
            PageCount = fr?.LongN("page_count"),
        };
    }

    private static MissingIndex BuildMissingIndex(Row r) => new(
        TableDiagnostics.ParseColumnList(r.Str("equality_columns")),
        TableDiagnostics.ParseColumnList(r.Str("inequality_columns")),
        TableDiagnostics.ParseColumnList(r.Str("included_columns")),
        r.DblN("improvement") ?? 0,
        r.LongN("user_seeks") ?? 0,
        r.LongN("user_scans") ?? 0,
        r.DblN("avg_user_impact") ?? 0,
        r.Get("last_user_seek") as DateTime?);

    private static TableStatistic BuildStatistic(Row r) => new()
    {
        StatsId = r.Int("stats_id"),
        Name = r.Str("name")!,
        Columns = r.Str("columns"),
        IsIndexStatistic = r.Bool("is_index_stat"),
        AutoCreated = r.Bool("auto_created"),
        NoRecompute = r.Bool("no_recompute"),
        HasFilter = r.Bool("has_filter"),
        LastUpdated = r.Get("last_updated") as DateTime?,
        DaysSinceUpdate = r.DblN("days_since_update"),
        Rows = r.LongN("rows"),
        RowsSampled = r.LongN("rows_sampled"),
        Modifications = r.LongN("modification_counter"),
        PersistedSamplePct = r.DblN("persisted_sample_percent"),
    };

    private static List<TableForeignKey> BuildForeignKeys(IReadOnlyList<Row> rows) =>
        [.. rows.GroupBy(r => r.Str("name")!).Select(g =>
            new TableForeignKey(g.Key, g.First().Str("referenced_table")!, [.. g.Select(r => r.Str("column_name")!)]))];

    private static JsonObject IndexJson(CommandContext ctx, TableIndex i)
    {
        var o = new JsonObject
        {
            ["indexId"] = i.IndexId,
            ["name"] = i.Name,
            ["type"] = i.Type,
            ["keys"] = Json.Strings(i.Keys.Select(k => k.ToString())),
            ["includes"] = Json.Strings(i.Includes),
        };
        if (i.Filter is not null) o["filter"] = i.Filter;
        o["unique"] = i.IsUnique;
        o["primaryKey"] = i.IsPrimaryKey;
        if (i.IsDisabled) o["disabled"] = true;
        if (i.IsHypothetical) o["hypothetical"] = true;
        o["fillFactor"] = i.FillFactor;
        o["compression"] = i.Compression;
        o["rows"] = i.Rows;
        o["sizeMb"] = i.SizeMb;
        o["usage"] = new JsonObject { ["seeks"] = i.Seeks, ["scans"] = i.Scans, ["lookups"] = i.Lookups, ["updates"] = i.Updates, ["lastRead"] = ctx.Value(i.LastRead) };
        o["operational"] = new JsonObject
        {
            ["rowLockWaits"] = i.RowLockWaits,
            ["rowLockWaitMs"] = i.RowLockWaitMs,
            ["pageLockWaits"] = i.PageLockWaits,
            ["pageLockWaitMs"] = i.PageLockWaitMs,
            ["pageLatchWaitMs"] = i.PageLatchWaitMs,
            ["pageIoLatchWaitMs"] = i.PageIoLatchWaitMs,
            ["leafAllocations"] = i.LeafAllocations,
            ["lockEscalations"] = i.LockEscalations,
            ["forwardedFetches"] = i.ForwardedFetches,
        };
        if (i.FragmentationPct is not null) o["fragmentation"] = new JsonObject { ["pct"] = i.FragmentationPct, ["pageCount"] = i.PageCount };
        return o;
    }

    private static JsonObject MissingJson(TableInventory t, MissingIndex m)
    {
        var o = new JsonObject
        {
            ["equality"] = Json.Strings(m.Equality),
            ["inequality"] = Json.Strings(m.Inequality),
            ["include"] = Json.Strings(m.Include),
            ["improvement"] = m.Improvement,
            ["avgImpactPct"] = m.AvgImpactPct,
            ["seeks"] = m.Seeks,
            ["scans"] = m.Scans,
            ["createStatement"] = TableDiagnostics.CreateIndexStatement(t.Table, m),
        };
        if (TableDiagnostics.ExtendableIndex(t.Indexes.Where(i => i.IsRowstoreBTree && !i.IsDisabled), m) is { } ext) o["extendsIndex"] = ext.Name;
        return o;
    }

    private static JsonObject StatJson(CommandContext ctx, TableStatistic s)
    {
        var o = new JsonObject
        {
            ["name"] = s.Name,
            ["columns"] = s.Columns,
            ["index"] = s.IsIndexStatistic,
            ["autoCreated"] = s.AutoCreated,
            ["lastUpdated"] = ctx.Value(s.LastUpdated),
            ["rows"] = s.Rows,
            ["sampledPct"] = s.SampledPct is { } sp ? Math.Round(sp, 1) : null,
            ["modifications"] = s.Modifications,
            ["modifiedPct"] = s.ModifiedPct is { } mp ? Math.Round(mp, 1) : null,
        };
        if (s.NoRecompute) o["noRecompute"] = true;
        if (s.HasFilter) o["filtered"] = true;
        if (s.PersistedSamplePct is > 0) o["persistedSamplePct"] = s.PersistedSamplePct;
        return o;
    }
}
