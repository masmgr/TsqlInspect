using System.CommandLine;
using System.Globalization;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Query;
using TsqlInspect.Output;

namespace TsqlInspect.Features.SystemViews;

public static class SysCommands
{
    public static Command Create()
    {
        var group = new Command("sys", "System catalog views and DMVs: curated presets (sessions, waits, blocking, index usage ...) and generic access to any sys.* view.")
        {
            CreateList(),
            CreateRun(),
            CreateViews(),
            CreateView()
        };
        return group;
    }

    private static DocumentedCommand CreateList()
    {
        var cmd = new DocumentedCommand("list", "List the built-in DMV presets with their parameters.");
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = "{presets:[{name, category, description, parameters:[{name, type, default, description, allowedValues?, required?}], resultSets?, notes?}]}",
            Examples = ["tsqlinspect sys list"],
        });
        cmd.Handle((ctx, _) =>
        {
            ctx.RowCount = Presets.All.Length;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["presets"] = Json.Array(Presets.All.Select(p => (JsonNode?)PresetJson(p))),
            });
        });
        return cmd;
    }

    private static JsonObject PresetJson(Preset p)
    {
        var o = new JsonObject
        {
            ["name"] = p.Name,
            ["category"] = p.Category,
            ["description"] = p.Description,
            ["parameters"] = Json.Array(p.Params.Select(x =>
            {
                var po = new JsonObject { ["name"] = x.Name, ["type"] = x.Type, ["default"] = Json.From(x.Default), ["description"] = x.Description };
                if (x.Allowed is not null) po["allowedValues"] = Json.Strings(x.Allowed);
                if (x.Required) po["required"] = true;
                return (JsonNode?)po;
            })),
        };
        if (p.ResultNames is not null) o["resultSets"] = Json.Strings(p.ResultNames);
        if (p.Notes is not null) o["notes"] = p.Notes;
        return o;
    }

    private static DocumentedCommand CreateRun()
    {
        var name = new Argument<string>("preset") { Description = "Preset name (see `tsqlinspect sys list`)." }
            .AcceptOnlyFromAmong([.. Presets.All.Select(p => p.Name)]);
        var param = CliOptions.NameValues("--param", "Preset parameter name=value (repeatable), e.g. --param top=50 --param table=dbo.Orders.");
        var showSql = new Option<bool>("--show-sql") { Description = "Include the SQL text of the preset in the output." };
        var cmd = new DocumentedCommand("run", "Run a built-in DMV preset. Use `tsqlinspect sys list` for all preset descriptions and parameters.")
        {
            name, param, showSql,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{preset, category, parameters:{name: value}, resultSets:[{name, rows:[{column: value}], returnedCount, totalCount}]}. sql when --show-sql.",
            Variant = new("preset name contains delta", p => p.GetValue(name)?.Contains("delta", StringComparison.OrdinalIgnoreCase) == true, true, NextExecution.TimedSample),
            Examples =
            [
                "tsqlinspect sys run requests",
                "tsqlinspect sys run waits --param top=10",
                "tsqlinspect sys run wait-stats-delta --param seconds=10",
                "tsqlinspect sys run index-usage --param table=dbo.Orders",
                "tsqlinspect sys run blocking-tree",
                "tsqlinspect sys run active --param include_sleeping=false",
                "tsqlinspect sys run stats-histogram --param table=dbo.Orders",
                "tsqlinspect sys run duplicate-indexes",
                "tsqlinspect sys run log-usage",
                "tsqlinspect sys run cpu-history --param minutes=30",
            ],
            Notes = ["Most presets need VIEW SERVER STATE / VIEW DATABASE STATE (or the *PERFORMANCE STATE permissions on SQL Server 2022+)."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var preset = Presets.Find(ctx.Get(name))!;
            var values = BindParams(preset, ctx.Get(param) ?? []);
            await using var s = await ctx.OpenAsync(ct);
            if (values.TryGetValue("@seconds", out var secs) && secs is int seconds)
            {
                if (seconds is < 1 or > 60) throw CliException.InvalidArgument("seconds must be between 1 and 60.");
                if (s.CommandTimeout != 0) s.CommandTimeout = Math.Max(s.CommandTimeout, seconds + 30);
            }
            var sets = await s.QueryAllAsync(preset.Sql, values, ct, ctx.RowLimit);
            var result = new JsonObject
            {
                ["preset"] = preset.Name,
                ["category"] = preset.Category,
                ["parameters"] = new JsonObject(values.Select(kv => KeyValuePair.Create(kv.Key.TrimStart('@'), Json.From(kv.Value)))),
            };
            result["resultSets"] = Json.Array(sets.Select((rs, i) =>
            {
                var setName = preset.ResultNames?.ElementAtOrDefault(i) ?? $"resultSet{i}";
                return (JsonNode?)new JsonObject
                {
                    ["name"] = setName,
                    ["rows"] = ctx.RowsToJson(rs, setName, camelCase: true),
                    ["returnedCount"] = rs.Rows.Count,
                    ["totalCount"] = rs.TotalRows,
                };
            }));
            ctx.RowCount = sets.Sum(rs => (long)rs.Rows.Count);
            ctx.TotalCount = sets.Sum(rs => rs.TotalRows);
            if (preset.Notes is not null) result["notes"] = preset.Notes;
            if (ctx.Get(showSql)) result["sql"] = preset.Sql;
            return result;
        });
        return cmd;
    }

    public static Dictionary<string, object?> BindParams(Preset preset, IEnumerable<KeyValuePair<string, string>> inputs)
    {
        var values = preset.Params.ToDictionary(p => "@" + p.Name, p => p.Default);
        foreach (var (key, rawValue) in inputs)
        {
            var def = preset.Params.FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (def is null)
            {
                throw CliException.InvalidArgument($"Unknown parameter '{key}' for preset {preset.Name}.",
                    preset.Params.Length == 0 ? "This preset takes no parameters." : $"Valid parameters: {string.Join(", ", preset.Params.Select(p => $"{p.Name} ({p.Type})"))}. Format: --param name=value.");
            }
            var raw = rawValue.Trim();
            object? value = def.Type switch
            {
                "int" => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : throw CliException.InvalidArgument($"{def.Name} must be an integer."),
                "bool" => raw.ToLowerInvariant() switch
                {
                    "1" or "true" or "yes" or "on" => true,
                    "0" or "false" or "no" or "off" => false,
                    _ => throw CliException.InvalidArgument($"{def.Name} must be true or false."),
                },
                _ => raw.Length == 0 ? null : raw,
            };
            if (def.Allowed is not null && value is string sv)
            {
                var match = def.Allowed.FirstOrDefault(a => a.Equals(sv, StringComparison.OrdinalIgnoreCase))
                    ?? throw CliException.InvalidArgument($"{def.Name} must be one of: {string.Join(", ", def.Allowed)}.");
                value = match;
            }
            values["@" + def.Name] = value;
        }
        var missing = preset.Params.Where(p => p.Required && values["@" + p.Name] is null).ToList();
        if (missing.Count > 0)
        {
            throw CliException.InvalidArgument($"Preset {preset.Name} requires parameter(s): {string.Join(", ", missing.Select(p => p.Name))}.",
                $"Example: --param {missing[0].Name}=<{missing[0].Type}>. {missing[0].Description}");
        }
        return values;
    }

    private static DocumentedCommand CreateViews()
    {
        var like = new Option<string?>("--name-like") { Description = "Filter view names (plain text = contains; LIKE wildcards allowed), e.g. dm_exec or dm_db_%index%." };
        var cmd = new DocumentedCommand("views", "Discover system views (sys.* and INFORMATION_SCHEMA.*) available on this server.")
        {
            like,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{views:[{name, columnCount}]}",
            Examples = ["tsqlinspect sys views --name-like dm_exec", "tsqlinspect sys views --name-like query_store"],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var rs = await s.QueryAsync("""
                SELECT SCHEMA_NAME(o.schema_id) + '.' + o.name AS name,
                       (SELECT COUNT(*) FROM sys.all_columns c WHERE c.object_id = o.object_id) AS columnCount
                FROM sys.all_objects o
                WHERE o.type = 'V' AND o.schema_id IN (SCHEMA_ID('sys'), SCHEMA_ID('INFORMATION_SCHEMA'))
                  AND (@like IS NULL OR o.name LIKE @like)
                ORDER BY name
                """, new Dictionary<string, object?> { ["@like"] = SqlText.ToLikePattern(ctx.Get(like)) }, ct, ctx.RowLimit);
            ctx.RowCount = rs.Rows.Count;
            ctx.TotalCount = rs.TotalRows;
            return new JsonObject { ["views"] = ctx.RowsToJson(rs, "views") };
        });
        return cmd;
    }

    private static DocumentedCommand CreateView()
    {
        var name = new Argument<string>("view") { Description = "System view name, e.g. sys.dm_exec_sessions, dm_os_schedulers (sys. is assumed), INFORMATION_SCHEMA.COLUMNS." };
        var columns = CliOptions.List("--columns", "Columns to return (repeatable or comma separated). Default: all.");
        var where = new Option<string?>("--where") { Description = "WHERE clause body, e.g. \"status = 'running'\"." };
        var orderBy = new Option<string?>("--order-by") { Description = "ORDER BY clause body, e.g. \"cpu_time DESC\"." };
        var describe = new Option<bool>("--describe") { Description = "Return only the column list (name, type, nullable) of the view." };
        var cmd = new DocumentedCommand("view", "Query any sys.* / INFORMATION_SCHEMA view with optional column list, WHERE and ORDER BY (connects with ApplicationIntent=ReadOnly).")
        {
            name, columns, where, orderBy, describe,
        };
        cmd.ExclusiveWith(describe, columns, where, orderBy);
        cmd.Doc(new CommandDoc
        {
            Output = "{view, columns:[{name, type, nullable}] (with --describe), rows:[{column: value}], rowCount}",
            Examples =
            [
                "tsqlinspect sys view sys.dm_os_schedulers --where \"status = 'VISIBLE ONLINE'\"",
                "tsqlinspect sys view dm_exec_sessions --columns session_id,login_name,status --where \"is_user_process = 1\" --order-by \"cpu_time DESC\"",
                "tsqlinspect sys view sys.indexes --describe",
            ],
            Notes = ["The view name and --columns are validated against the catalog; --where/--order-by are passed through, so use `query` for joins."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var input = ctx.Get(name);
            var parsed = ObjectName.Parse(input);
            var twoPart = SqlText.Quote(parsed.Schema ?? "sys", parsed.Name);

            await using var s = await ctx.OpenAsync(ct, readOnlyIntent: true);
            var view = await s.FirstRowAsync("""
                SELECT o.object_id, SCHEMA_NAME(o.schema_id) AS schema_name, o.name
                FROM sys.all_objects o
                WHERE o.object_id = OBJECT_ID(@n) AND o.type = 'V' AND o.schema_id IN (SCHEMA_ID('sys'), SCHEMA_ID('INFORMATION_SCHEMA'))
                """, new Dictionary<string, object?> { ["@n"] = twoPart }, ct);
            if (view is null)
            {
                throw CliException.NotFound($"System view '{input}' was not found.", "Use `tsqlinspect sys views --name-like <text>` to discover view names.");
            }
            var viewName = SqlText.Quote(view.Str("schema_name")!, view.Str("name")!);
            var cols = await s.RowsAsync("""
                SELECT c.name, TYPE_NAME(c.user_type_id) AS type_name, c.max_length, c.precision, c.scale, c.is_nullable
                FROM sys.all_columns c WHERE c.object_id = @id ORDER BY c.column_id
                """, new Dictionary<string, object?> { ["@id"] = view.Int("object_id") }, ct);

            var result = new JsonObject { ["view"] = $"{view.Str("schema_name")}.{view.Str("name")}" };
            if (ctx.Get(describe))
            {
                result["columns"] = Json.Array(cols.Select(c => (JsonNode?)new JsonObject
                {
                    ["name"] = c.Str("name"),
                    ["type"] = SqlText.FormatType(c.Str("type_name")!, null, false, c.Int("max_length"), c.Int("precision"), c.Int("scale")),
                    ["nullable"] = c.Bool("is_nullable"),
                }));
                ctx.RowCount = cols.Count;
                return result;
            }

            var selected = (ctx.Get(columns) ?? []).ToList();
            var known = cols.Select(c => c.Str("name")!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = selected.Where(c => !known.Contains(SqlText.Unquote(c))).ToList();
            if (unknown.Count > 0)
            {
                throw CliException.InvalidArgument($"Unknown column(s) for {result["view"]}: {string.Join(", ", unknown)}.",
                    $"Available: {string.Join(", ", known)}");
            }
            var list = selected.Count == 0 ? "*" : string.Join(", ", selected.Select(c => SqlText.Quote(SqlText.Unquote(c))));
            var top = ctx.MaxRows == 0 ? "" : $"TOP ({ctx.MaxRows + 1}) ";
            var sql = $"SELECT {top}{list} FROM {viewName}";
            if (ctx.Get(where) is { Length: > 0 } w) sql += $"\nWHERE {w}";
            if (ctx.Get(orderBy) is { Length: > 0 } ob) sql += $"\nORDER BY {ob}";

            var exec = await BatchExecutor.ExecuteAsync(s, [sql], null, ctx.RowLimit, ct);
            var rs = exec.Batches[0].ResultSets.FirstOrDefault() ?? new ResultSet();
            if (rs.Truncated) ctx.MarkTruncated($"rows: returned {rs.Rows.Count}, more are available (use --max-rows or --where)");
            result["rows"] = Json.Array(rs.Rows.Select(r => (JsonNode?)ctx.RowToJson(r, camelCase: true)));
            ctx.RowCount = rs.Rows.Count;
            if (!rs.Truncated) ctx.TotalCount = rs.TotalRows;
            return result;
        });
        return cmd;
    }
}
