using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>`tune lint`: static T-SQL ScriptDom analysis of a SQL file, inline SQL, stdin or database module.</summary>
internal static class TuneLintCommand
{
    public static Command Create()
    {
        var sql = new Option<string?>("--sql") { Description = "SQL text to lint. Use - to read from stdin." };
        var file = new Option<FileInfo?>("--file") { Description = "SQL file to lint (UTF-8). Use - to read from stdin." };
        var obj = new Option<string?>("--object") { Description = "Database module (procedure/view/function/trigger) to fetch and lint (requires connection)." };
        var noRules = FindingOutput.NoRulesOption();

        var cmd = new DocumentedCommand("lint", "Static T-SQL code smell and syntax check using ScriptDom AST (cursors, non-SARGable predicates, catch-all OR, NOT IN subquery, SELECT *, NOLOCK, unfiltered DELETE/UPDATE, scalar UDFs, missing SET NOCOUNT ...). Offline for --sql / --file; connects only when --object is given.")
        {
            sql, file, obj, noRules,
        };
        cmd.Exclusive(sql, file).Exclusive(sql, obj).Exclusive(file, obj).RequireOneOf(sql, file, obj);
        cmd.Doc(new CommandDoc
        {
            Variant = new("--object is supplied", p => p.GetValue(obj) is not null, true, NextExecution.Metadata),
            RequiresConnection = false,
            Output = "{source, lines, parseErrors:[{line, column, number, message}], summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + "}",
            Examples =
            [
                "tsqlinspect tune lint --file migration.sql",
                "tsqlinspect tune lint --sql \"SELECT * FROM dbo.Orders WHERE YEAR(OrderDate) = 2026\"",
                "Get-Content proc.sql -Raw | tsqlinspect tune lint --file -",
                "tsqlinspect tune lint --object dbo.usp_GetOrders -d Sales",
            ],
            Notes =
            [
                "Runs completely offline when --sql or --file is used (no SQL Server connection required).",
                "Uses Microsoft.SqlServer.TransactSql.ScriptDom AST parsing (comments and string literals are ignored).",
                "Every finding includes target.line (1-based line number) and rules.<id>.fix.",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteAsync(ctx, ctx.Get(obj), ctx.Get(file), ctx.Get(sql), noRules, ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteAsync(
        CommandContext ctx,
        string? objInput,
        FileInfo? fileInput,
        string? sqlInput,
        Option<bool> noRules,
        CancellationToken ct)
    {
        var (text, source, database, objectName) = await ReadInputAsync(ctx, objInput, fileInput, sqlInput, ct);
        var (findings, parseErrors) = CodeSmells.AnalyzeWithDiagnostics(text, database, objectName);
        var lineCount = string.IsNullOrEmpty(text) ? 0 : CodeSmells.LineStarts(text).Count;
        ctx.RowCount = findings.Count;

        var result = new JsonObject
        {
            ["source"] = source,
            ["lines"] = lineCount,
            ["parseErrors"] = Json.Array(parseErrors.Select(e => (JsonNode?)new JsonObject
            {
                ["line"] = e.Line,
                ["column"] = e.Column,
                ["number"] = e.Number,
                ["message"] = e.Message,
            })),
            ["summary"] = FindingOutput.Summary(findings),
            ["findings"] = FindingOutput.Array(ctx, findings),
        };
        FindingOutput.AddRules(ctx, noRules, result, findings);
        return result;
    }

    private static async Task<(string Text, string Source, string? Database, string? ObjectName)> ReadInputAsync(
        CommandContext ctx,
        string? objInput,
        FileInfo? fileInput,
        string? sqlInput,
        CancellationToken ct)
    {
        if (objInput is not null)
        {
            await using var s = await ctx.OpenAsync(ct);
            var resolved = await ObjectResolver.ResolveAsync(s, objInput, ct);
            var def = await s.ScalarAsync("SELECT OBJECT_DEFINITION(@id)", new Dictionary<string, object?> { ["@id"] = resolved.ObjectId }, ct) as string;
            if (def is null)
                throw CliException.NotFound($"Definition of '{resolved.FullName}' is not available (not a SQL module, encrypted, or missing VIEW DEFINITION).");
            return (def, $"object:{resolved.FullName}", s.Database, resolved.FullName);
        }
        if (fileInput is not null)
        {
            var text = await ValueParsers.ReadTextAsync(fileInput, ct, allowStdin: true);
            return (text, fileInput.Name == "-" ? "stdin" : fileInput.FullName, null, null);
        }
        var raw = sqlInput!;
        var inlineText = raw == "-" ? await Console.In.ReadToEndAsync(ct) : raw;
        return (inlineText, raw == "-" ? "stdin" : "inline", null, null);
    }
}
