using System.CommandLine;
using System.Globalization;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Query;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Plans;

public static class PlanCommands
{
    public static Command Create()
    {
        var group = new Command("plan", "Get and analyze execution plans (estimated, actual, plan cache search, cached plan by handle, local .sqlplan file, or diff).")
        {
            CreateEstimated(),
            CreateActual(),
            CreateCached(),
            CreateGet(),
            CreateAnalyze(),
            CreateDiff()
        };
        return group;
    }

    private static Command CreateEstimated()
    {
        var input = new SqlInputOptions();
        var output = new PlanOutputOptions();
        var cmd = new DocumentedCommand("estimated", "Estimated plan via SET SHOWPLAN_XML ON. The SQL is compiled, not executed.");
        input.AddTo(cmd);
        output.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = PlanOutput.Shape,
            Examples =
            [
                "tsqlinspect plan estimated --sql \"SELECT * FROM dbo.Orders WHERE CustomerId = 42\"",
                "tsqlinspect plan estimated --sql \"EXEC dbo.usp_GetOrders @CustomerId = 42\" --no-operators",
                "tsqlinspect plan estimated --file report.sql --save report.sqlplan",
            ],
            Notes = ["Variables must be declared inside the SQL. Batches that reference temp tables created in the same batch cannot be compiled by SHOWPLAN."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var sql = await input.ReadSqlAsync(ctx, ct);
            var parameters = input.ReadParams(ctx);
            await using var s = await ctx.OpenAsync(ct, readOnlyIntent: true);
            var plans = new List<string>();
            await s.ExecuteAsync("SET SHOWPLAN_XML ON", ct);
            try
            {
                foreach (var batch in SqlText.SplitBatches(sql))
                {
                    foreach (var rs in await s.QueryAllAsync(batch, parameters, ct, userSql: true))
                        plans.AddRange(PlanOutput.PlansIn(rs));
                }
            }
            finally
            {
                await s.ExecuteAsync("SET SHOWPLAN_XML OFF", ct);
            }
            return await output.BuildAsync(ctx, plans, ct);
        });
        return cmd;
    }

    private static Command CreateActual()
    {
        var input = new SqlInputOptions();
        var output = new PlanOutputOptions();
        var resultRows = new Option<int>("--result-rows") { Description = "Rows of each query result to include (default 0: only row counts).", DefaultValueFactory = _ => 0 };
        var cmd = new DocumentedCommand("actual", "Actual plan via SET STATISTICS XML ON. The SQL IS executed directly (ApplicationIntent=ReadOnly; no automatic rollback).");
        input.AddTo(cmd);
        output.AddTo(cmd);
        cmd.Add(resultRows);
        cmd.Doc(new CommandDoc
        {
            Output = PlanOutput.Shape.TrimEnd('}') + ", results:[{columns, rows, rowCount, truncated}], messages[]}",
            Examples =
            [
                "tsqlinspect plan actual --sql \"SELECT COUNT(*) FROM dbo.Orders WHERE Status = 'Open'\"",
                "tsqlinspect plan actual --sql \"EXEC dbo.usp_Report @From = '2026-01-01'\" --no-operators --timeout 300",
            ],
            Notes =
            [
                "Actual plans include runtime row counts, executions, operator self/cumulative elapsed & CPU, logical reads, spills, thread skew and wait stats (SQL Server 2016 SP1+ / 2017+).",
                "The statement runs directly without an automatic rollback transaction. Use a read-only login on production.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var sql = await input.ReadSqlAsync(ctx, ct);
            var parameters = input.ReadParams(ctx);
            await using var s = await ctx.OpenAsync(ct, readOnlyIntent: true);
            var keep = Math.Max(0, ctx.Get(resultRows));
            var exec = await BatchExecutor.ExecuteAsync(s, SqlText.SplitBatches(sql), parameters, keep, ct,
                beforeBatches: "SET STATISTICS XML ON", afterBatches: "SET STATISTICS XML OFF");

            var plans = new List<string>();
            var results = new JsonArray();
            foreach (var rs in exec.Batches.SelectMany(b => b.ResultSets))
            {
                if (PlanOutput.IsPlanResultSet(rs))
                {
                    plans.AddRange(PlanOutput.PlansIn(rs));
                }
                else
                {
                    results.Add(QueryCommands.ResultSetJson(ctx, rs, "results"));
                }
            }
            var data = await output.BuildAsync(ctx, plans, ct);
            data["results"] = results;
            data["messages"] = Json.Strings(s.Messages);
            return data;
        });
        return cmd;
    }

    private static Command CreateCached()
    {
        var search = new Option<string?>("--search") { Description = "Text contained in the cached SQL (plain text or LIKE pattern)." };
        var obj = new Option<string?>("--object") { Description = "Only plans of this module (procedure/function/trigger) in the current database." };
        var queryHash = CliOptions.Hex("--query-hash", "Only statements with this query_hash (0x...).");
        var textLength = new Option<int>("--text-length") { Description = "Characters of statement text in the list.", DefaultValueFactory = _ => 500 }.Min(50);
        var cmd = new DocumentedCommand("cached", "Lightweight plan_handle lookup in the plan cache (sys.dm_exec_query_stats) ordered by total CPU. Pass a returned planHandle to `tsqlinspect plan get <plan-handle>` to analyze it; for ranked diagnostics with warnings, use `tsqlinspect tune cache`.")
        {
            search, obj, queryHash, textLength,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{entries:[{planHandle, queryHash, queryPlanHash, statementStartOffset, statementEndOffset, executionCount, totalCpuMs, avgCpuMs, totalDurationMs, avgDurationMs, totalLogicalReads, avgLogicalReads, lastExecutionTime, creationTime, database, objectName, statementText}]}",
            Examples =
            [
                "tsqlinspect plan cached --search \"FROM dbo.Orders\"",
                "tsqlinspect plan cached --object dbo.usp_GetOrders",
            ],
            Notes =
            [
                "Requires VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on 2022+). Entries are ordered by total CPU.",
                "Use `plan cached` to quickly find a planHandle by SQL text, object or query_hash; use `tsqlinspect tune cache` for multi-metric ranking and tuning findings.",
                "Analyze a returned plan with `tsqlinspect plan get <plan-handle>` (add --start-offset / --end-offset for a single statement inside a multi-statement procedure).",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var p = new Dictionary<string, object?>
            {
                ["@search"] = SqlText.ToLikePattern(ctx.Get(search)),
                ["@object"] = ctx.Get(obj),
                ["@qh"] = ctx.Get(queryHash),
                ["@len"] = ctx.Get(textLength),
                ["@top"] = ctx.MaxRows == 0 ? 100000 : ctx.MaxRows + 1,
            };
            if (p["@qh"] is null) p["@qh"] = System.Data.SqlTypes.SqlBinary.Null;
            var rs = await s.QueryAsync($"""
                SELECT TOP (@top)
                       CONVERT(varchar(130), qs.plan_handle, 1) AS planHandle,
                       CONVERT(varchar(20), qs.query_hash, 1) AS queryHash,
                       CONVERT(varchar(20), qs.query_plan_hash, 1) AS queryPlanHash,
                       qs.statement_start_offset AS statementStartOffset,
                       qs.statement_end_offset AS statementEndOffset,
                       qs.execution_count AS executionCount,
                       qs.total_worker_time / 1000 AS totalCpuMs,
                       qs.total_worker_time / 1000.0 / qs.execution_count AS avgCpuMs,
                       qs.total_elapsed_time / 1000 AS totalDurationMs,
                       qs.total_elapsed_time / 1000.0 / qs.execution_count AS avgDurationMs,
                       qs.total_logical_reads AS totalLogicalReads,
                       qs.total_logical_reads / qs.execution_count AS avgLogicalReads,
                       qs.last_execution_time AS lastExecutionTime,
                       qs.creation_time AS creationTime,
                       DB_NAME(st.dbid) AS [database],
                       OBJECT_SCHEMA_NAME(st.objectid, st.dbid) + '.' + OBJECT_NAME(st.objectid, st.dbid) AS objectName,
                       {SqlText.StatementTextSql("st", "qs")} AS statementText
                FROM sys.dm_exec_query_stats qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
                WHERE (@search IS NULL OR st.text LIKE @search)
                  AND (@object IS NULL OR (st.objectid = OBJECT_ID(@object) AND st.dbid = DB_ID()))
                  AND (@qh IS NULL OR qs.query_hash = @qh)
                  AND st.text NOT LIKE '%sys.dm_exec_query_stats qs%'
                ORDER BY qs.total_worker_time DESC
                """, p, ct, ctx.RowLimit);
            ctx.RowCount = rs.Rows.Count;
            if (rs.Truncated) ctx.MarkTruncated($"entries limited to --max-rows={ctx.MaxRows}");
            return new JsonObject { ["entries"] = Json.Array(rs.Rows.Select(r => (JsonNode?)ctx.RowToJson(r))) };
        });
        return cmd;
    }

    private static Command CreateGet()
    {
        var planHandle = CliOptions.HexArgument("plan-handle", "Plan handle (0x... from `plan cached`, `tune cache`, `sys run requests` or `sys run active`).");
        var startOffset = new Option<int?>("--start-offset") { Description = "statement_start_offset to fetch a single statement's plan instead of the whole batch/procedure." };
        var endOffset = new Option<int?>("--end-offset") { Description = "statement_end_offset (-1 = to end of batch)." };
        var output = new PlanOutputOptions();
        var cmd = new DocumentedCommand("get", "Fetch and analyze one cached execution plan by plan_handle (sys.dm_exec_text_query_plan).")
        {
            planHandle, startOffset, endOffset,
        };
        output.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = PlanOutput.Shape,
            Examples =
            [
                "tsqlinspect plan get 0x05000600A1B2C3D4",
                "tsqlinspect plan get 0x05000600A1B2C3D4 --start-offset 120 --end-offset 480 --no-operators",
            ],
            Notes =
            [
                "Requires VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on 2022+).",
                "Use --start-offset and --end-offset (from `plan cached` or `tune cache`) to analyze only one statement inside a multi-statement procedure.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var bytes = ctx.Get(planHandle);
            var start = ctx.Get(startOffset);
            var end = ctx.Get(endOffset);
            IReadOnlyList<Row> rows;
            if (start is not null || end is not null)
            {
                rows = await s.RowsAsync("SELECT query_plan FROM sys.dm_exec_text_query_plan(@h, @s, @e)",
                    new Dictionary<string, object?> { ["@h"] = bytes, ["@s"] = start ?? 0, ["@e"] = end ?? -1 }, ct);
            }
            else
            {
                rows = await s.RowsAsync("SELECT query_plan FROM sys.dm_exec_text_query_plan(@h, DEFAULT, DEFAULT)",
                    new Dictionary<string, object?> { ["@h"] = bytes }, ct);
            }
            var plans = rows.Select(r => r.Str("query_plan")).OfType<string>().ToList();
            if (plans.Count == 0) throw CliException.NotFound("No plan found for that plan handle (it may have been evicted from the cache).");
            return await output.BuildAsync(ctx, plans, ct);
        });
        return cmd;
    }

    private static Command CreateAnalyze()
    {
        var file = new Option<FileInfo?>("--file") { Description = "A .sqlplan / ShowPlan XML file. Use --file - to read from stdin." };
        var xml = new Option<string?>("--xml") { Description = "ShowPlan XML given inline." };
        var noOperators = new Option<bool>("--no-operators") { Description = "Omit the per-operator list." };
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("analyze", "Analyze a ShowPlan XML document from a file, stdin or inline. No connection needed.")
        {
            file, xml, noOperators, noRules,
        };
        cmd.Exclusive(file, xml).RequireOneOf(file, xml);
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = PlanOutput.Shape,
            Examples = ["tsqlinspect plan analyze --file slow.sqlplan", "Get-Content slow.sqlplan -Raw | tsqlinspect plan analyze --file -"],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var text = ctx.Get(file) is { } f
                ? await ValueParsers.ReadTextAsync(f, ct, allowStdin: true)
                : ctx.Get(xml)!;

            var analysis = ShowPlanAnalyzer.Analyze(text, PlanOutput.AnalyzeOptionsFor(ctx, includeOperators: !ctx.Get(noOperators)));
            ctx.RowCount = 1;
            return PlanOutput.Combine([analysis], ctx, includeRules: !ctx.Get(noRules));
        });
        return cmd;
    }

    private static Command CreateDiff()
    {
        var before = new Option<string>("--before") { Description = "Baseline plan: .sqlplan file path, qs:<plan_id> (Query Store), or cache:<plan_handle>[:startOffset:endOffset] (plan cache).", Required = true };
        var after = new Option<string>("--after") { Description = "New plan to compare against --before: .sqlplan file path, qs:<plan_id>, or cache:<plan_handle>[:startOffset:endOffset].", Required = true };
        var cmd = new DocumentedCommand("diff", "Compare two ShowPlan documents (before vs after): cost/runtime deltas, resolved/introduced findings, plan hash changes and side-by-side trees. Supports local .sqlplan files (offline), Query Store plan_ids (qs:<id>) and cached plan_handles (cache:<handle>).")
        {
            before, after,
        };
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = PlanDiffer.Shape,
            Examples =
            [
                "tsqlinspect plan diff --before before.sqlplan --after after.sqlplan",
                "tsqlinspect plan diff --before qs:101 --after qs:205 -d Sales",
                "tsqlinspect plan diff --before cache:0x05000600A1B2C3D4 --after after.sqlplan",
            ],
            Notes =
            [
                "Local .sqlplan files require no SQL Server connection; qs:<plan_id> and cache:<plan_handle> connect automatically.",
                "For a single statement inside a cached procedure, pass cache:<plan_handle>:<startOffset>:<endOffset>.",
                "Statements are aligned by queryHash first (then position), and finding diff normalizes numeric values in evidence so minor timing shifts do not look like new findings.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var beforeSpec = ParsePlanSpec(ctx.Get(before)!, "--before");
            var afterSpec = ParsePlanSpec(ctx.Get(after)!, "--after");
            var needsConn = beforeSpec.NeedsConnection || afterSpec.NeedsConnection;
            SqlSession? session = needsConn ? await ctx.OpenAsync(ct) : null;
            try
            {
                var beforeXml = await LoadPlanSpecAsync(ctx, session, beforeSpec, ct);
                var afterXml = await LoadPlanSpecAsync(ctx, session, afterSpec, ct);
                var opts = PlanOutput.AnalyzeOptionsFor(ctx, includeOperators: true);
                var beforeAnalysis = ShowPlanAnalyzer.Analyze(beforeXml, opts);
                var afterAnalysis = ShowPlanAnalyzer.Analyze(afterXml, opts);
                ctx.RowCount = 1;
                var diff = PlanDiffer.Diff(beforeAnalysis, afterAnalysis);
                diff["beforeSource"] = beforeSpec.Raw;
                diff["afterSource"] = afterSpec.Raw;
                return diff;
            }
            finally
            {
                if (session is not null) await session.DisposeAsync();
            }
        });
        return cmd;
    }

    internal sealed record PlanSpec(string Raw, string Kind, long? QueryStorePlanId = null, byte[]? PlanHandle = null, int? StartOffset = null, int? EndOffset = null)
    {
        public bool NeedsConnection => Kind is "qs" or "cache";
    }

    internal static bool IsLivePlanSpec(string spec) =>
        spec.StartsWith("qs:", StringComparison.OrdinalIgnoreCase)
        || spec.StartsWith("cache:", StringComparison.OrdinalIgnoreCase);

    internal static PlanSpec ParsePlanSpec(string spec, string optionName)
    {
        if (spec.StartsWith("qs:", StringComparison.OrdinalIgnoreCase))
        {
            var idText = spec[3..].Trim();
            if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var planId) || planId <= 0)
                throw CliException.InvalidArgument($"Invalid Query Store plan spec '{spec}' for {optionName}.", "Use qs:<plan_id>, e.g. qs:1234.");
            return new PlanSpec(spec, "qs", QueryStorePlanId: planId);
        }

        if (spec.StartsWith("cache:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = spec[6..].Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length is not (1 or 3) || parts[0].Length == 0)
                throw CliException.InvalidArgument($"Invalid plan cache spec '{spec}' for {optionName}.", "Use cache:<plan_handle> or cache:<plan_handle>:<startOffset>:<endOffset>.");
            var bytes = ValueParsers.ParseHex(parts[0], optionName);
            if (parts.Length == 3)
            {
                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
                    || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var end))
                    throw CliException.InvalidArgument($"Invalid statement offsets in '{spec}' for {optionName}.", "Offsets must be integers, e.g. cache:0x0500...:120:480.");
                return new PlanSpec(spec, "cache", PlanHandle: bytes, StartOffset: start, EndOffset: end);
            }
            return new PlanSpec(spec, "cache", PlanHandle: bytes);
        }

        return new PlanSpec(spec, "file");
    }

    private static async Task<string> LoadPlanSpecAsync(CommandContext ctx, SqlSession? s, PlanSpec spec, CancellationToken ct)
    {
        if (spec.Kind == "qs")
        {
            var planId = spec.QueryStorePlanId!.Value;
            await QueryStoreGuard.EnsureEnabledAsync(s!, ctx, ct);
            var row = await s!.FirstRowAsync(QueryStoreSql.Plan, new Dictionary<string, object?> { ["@id"] = planId }, ct)
                ?? throw CliException.NotFound($"plan_id {planId} is not in Query Store of '{s.Database}'.");
            return row.Str("query_plan") ?? throw CliException.NotFound($"Plan XML for plan_id {planId} is not available.");
        }

        if (spec.Kind == "cache")
        {
            IReadOnlyList<Row> rows = spec.StartOffset is not null
                ? await s!.RowsAsync("SELECT query_plan FROM sys.dm_exec_text_query_plan(@h, @s, @e)",
                    new Dictionary<string, object?> { ["@h"] = spec.PlanHandle, ["@s"] = spec.StartOffset, ["@e"] = spec.EndOffset }, ct)
                : await s!.RowsAsync("SELECT query_plan FROM sys.dm_exec_text_query_plan(@h, DEFAULT, DEFAULT)",
                    new Dictionary<string, object?> { ["@h"] = spec.PlanHandle }, ct);
            return rows.Select(r => r.Str("query_plan")).OfType<string>().FirstOrDefault()
                ?? throw CliException.NotFound($"No cached plan found for '{spec.Raw}' (it may have been evicted).");
        }

        return await ValueParsers.ReadTextAsync(new FileInfo(spec.Raw), ct);
    }
}
