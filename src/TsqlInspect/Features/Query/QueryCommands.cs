using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Query;

/// <summary>--sql / --file / --param options shared by `query` and `plan`.</summary>
public sealed class SqlInputOptions
{
    public Option<string?> Sql { get; } = new("--sql") { Description = "SQL text. Use - to read from stdin. Batches may be separated by GO lines." };
    public Option<FileInfo?> File { get; } = new("--file") { Description = "Read the SQL from a file (UTF-8). Use - to read from stdin." };
    public Option<KeyValuePair<string, string>[]> Params { get; } = CliOptions.NameValues("--param",
        "Query parameter name[:type]=value (repeatable). Untyped values bind as nvarchar; specify a SQL type to avoid implicit conversion, e.g. --param id:int=42 --param from:date=2026-01-01 --param code:varchar(10)=ABC --param x:int=null.");

    public void AddTo(Command cmd)
    {
        cmd.Add(Sql);
        cmd.Add(File);
        cmd.Add(Params);
        cmd.Exclusive(Sql, File).RequireOneOf(Sql, File);
    }

    public async Task<string> ReadSqlAsync(CommandContext ctx, CancellationToken ct)
    {
        var sql = ctx.Get(Sql);
        var file = ctx.Get(File);
        if (file is not null) return await ValueParsers.ReadTextAsync(file, ct, allowStdin: true);
        if (sql == "-") return await Console.In.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(sql)) throw CliException.InvalidArgument("No SQL given.", "Pass --sql \"SELECT ...\", --sql - / --file - (stdin) or --file path.sql.");
        return sql;
    }

    public Dictionary<string, object?> ReadParams(CommandContext ctx)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (name, value) in ctx.Get(Params) ?? [])
        {
            var (paramName, boundValue) = SqlParamParser.Parse(name, value);
            result[paramName] = boundValue;
        }
        return result;
    }
}

public static class QueryCommands
{
    public static Command Create()
    {
        var input = new SqlInputOptions();
        var cmd = new DocumentedCommand("query", "Run ad-hoc SQL and return all result sets as JSON (connects with ApplicationIntent=ReadOnly; no automatic rollback).");
        input.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.ExecuteUserSql,
            Output = "{batches:[{index, recordsAffected, resultSets:[{columns:[{name, type}], rows:[{<column>: value}], rowCount, returnedCount, totalCount, truncated}]}], messages[]}",
            Examples =
            [
                "tsqlinspect query --sql \"SELECT TOP (10) * FROM dbo.Orders ORDER BY OrderDate DESC\"",
                "tsqlinspect query --sql \"SELECT * FROM dbo.Customers WHERE CustomerId = @id\" --param id=42",
                "tsqlinspect query --file check.sql --max-rows 50",
                "Get-Content q.sql | tsqlinspect query --sql -",
            ],
            Notes =
            [
                "SQL is executed directly without an automatic rollback transaction (to avoid holding locks or altering transaction behavior). Use a read-only login on production.",
                "Rows beyond --max-rows are counted (totalCount) but not returned.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var sql = await input.ReadSqlAsync(ctx, ct);
            var parameters = input.ReadParams(ctx);
            await using var s = await ctx.OpenAsync(ct, readOnlyIntent: true);
            var result = await BatchExecutor.ExecuteAsync(s, SqlText.SplitBatches(sql), parameters, ctx.RowLimit, ct);

            long total = 0;
            long returned = 0;
            var batches = new JsonArray();
            foreach (var b in result.Batches)
            {
                var sets = new JsonArray();
                foreach (var (rs, i) in b.ResultSets.Select((rs, i) => (rs, i)))
                {
                    total += rs.TotalRows;
                    returned += rs.Rows.Count;
                    sets.Add(ResultSetJson(ctx, rs, $"batch {b.Index} resultSet {i}"));
                }
                batches.Add(new JsonObject
                {
                    ["index"] = b.Index,
                    ["recordsAffected"] = b.RecordsAffected,
                    ["resultSets"] = sets,
                });
            }
            ctx.RowCount = returned;
            ctx.TotalCount = total;
            return new JsonObject
            {
                ["batches"] = batches,
                ["messages"] = Json.Strings(s.Messages),
            };
        });
        return cmd;
    }

    public static JsonObject ResultSetJson(CommandContext ctx, ResultSet rs, string label) => new()
    {
        ["columns"] = Json.Array(rs.Columns.Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["type"] = c.SqlType })),
        ["rows"] = ctx.RowsToJson(rs, label),
        ["rowCount"] = rs.Rows.Count,
        ["returnedCount"] = rs.Rows.Count,
        ["totalCount"] = rs.TotalRows,
        ["truncated"] = rs.Truncated,
    };
}
