using System.CommandLine;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml;
using Microsoft.Data.SqlClient;
using TsqlInspect.Output;

namespace TsqlInspect.Cli;

public static class Handler
{
    public const string SchemaVersion = "3";

    public static string Version { get; } =
        typeof(Handler).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>Binds a command body. The body returns the <c>data</c> member; errors are converted to the JSON error envelope.</summary>
    public static T Handle<T>(this T command, Func<CommandContext, CancellationToken, Task<JsonNode?>> body) where T : Command
    {
        command.SetAction(async (parse, ct) =>
        {
            var ctx = new CommandContext(parse, command.PathOf());
            try
            {
                var data = await body(ctx, ct);
                Json.Write(Success(ctx, data), ctx.Pretty);
                return 0;
            }
            catch (Exception ex)
            {
                return WriteFailure(ctx, ex);
            }
        });
        return command;
    }

    public static JsonObject Success(CommandContext ctx, JsonNode? data) => new()
    {
        ["ok"] = true,
        ["command"] = ctx.CommandPath,
        ["data"] = data,
        ["meta"] = Meta(ctx),
    };

    internal static int WriteFailure(CommandContext ctx, Exception ex)
    {
        var error = ToError(ex);
        Json.Write(new JsonObject
        {
            ["ok"] = false,
            ["command"] = ctx.CommandPath,
            ["error"] = error,
            ["meta"] = Meta(ctx),
        }, ctx.Pretty);
        return ErrorCodes.ExitCodeFor(error["code"]!.GetValue<string>());
    }

    private static JsonObject Meta(CommandContext ctx)
    {
        var meta = new JsonObject
        {
            ["tool"] = "tsqlinspect",
            ["version"] = Version,
            ["schemaVersion"] = SchemaVersion,
        };
        if (ctx.RulesVersion is not null) meta["rulesVersion"] = ctx.RulesVersion;
        if (ctx.Coverage.HasEntries) meta["completeness"] = ctx.Coverage.Completeness;
        if (ctx.Server is not null) meta["server"] = ctx.Server;
        if (ctx.Database is not null) meta["database"] = ctx.Database;
        meta["elapsedMs"] = ctx.Stopwatch.ElapsedMilliseconds;
        if (ctx.RowCount is not null)
        {
            meta["rowCount"] = ctx.RowCount;
            meta["returnedCount"] = ctx.RowCount;
        }
        if (ctx.TotalCount is not null) meta["totalCount"] = ctx.TotalCount;
        meta["truncated"] = ctx.Truncations.Count > 0;
        if (ctx.Truncations.Count > 0) meta["truncation"] = Json.Strings(ctx.Truncations);
        if (ctx.Warnings.Count > 0) meta["warnings"] = Json.Strings(ctx.Warnings);
        Json.Merge(meta, ctx.ExtraMeta);
        return meta;
    }

    public static JsonObject Error(string code, string message, string? hint = null, JsonNode? details = null, bool? retryable = null)
    {
        var e = new JsonObject { ["code"] = code, ["message"] = message };
        if (retryable is not null) e["retryable"] = retryable.Value;
        if (hint is not null) e["hint"] = hint;
        if (details is not null) e["details"] = details;
        return e;
    }

    public static JsonObject ToError(Exception ex, CommandContext? ctx = null)
    {
        switch (ex)
        {
            case CliException cli:
                return Error(cli.Code, cli.Message, cli.Hint, cli.Details?.DeepClone(),
                    retryable: cli.InnerException is SqlException cause && IsRetryableSql(cause.Number));
            case SqlException sql:
                var e = Error(ErrorCodes.SqlError, sql.Message, SqlHint(sql), retryable: IsRetryableSql(sql.Number));
                e["sqlErrors"] = SqlErrors(sql);
                return e;
            case OperationCanceledException:
                return Error(ErrorCodes.Cancelled, "Operation was cancelled.", retryable: true);
            case FileNotFoundException fnf:
                return Error(ErrorCodes.FileNotFound, fnf.Message, retryable: false);
            case DirectoryNotFoundException dnf:
                return Error(ErrorCodes.FileNotFound, dnf.Message, retryable: false);
            case XmlException xml:
                return Error(ErrorCodes.InvalidPlanXml, xml.Message, "Pass a ShowPlan XML document (.sqlplan).", retryable: false);
            default:
                var err = Error(ErrorCodes.Internal, ex.Message, retryable: false);
                err["exceptionType"] = ex.GetType().FullName;
                return err;
        }
    }

    internal static bool IsRetryableSql(int number) => number is -2 or 1205 or 1222 or 40197 or 40501 or 40613 or 10928 or 10929 or 10053 or 10054 or 10060;

    public static JsonArray SqlErrors(SqlException sql)
    {
        var arr = new JsonArray();
        foreach (SqlError err in sql.Errors)
        {
            var o = new JsonObject
            {
                ["number"] = err.Number,
                ["severity"] = (int)err.Class,
                ["state"] = (int)err.State,
                ["line"] = err.LineNumber,
                ["message"] = err.Message,
            };
            if (!string.IsNullOrEmpty(err.Procedure)) o["procedure"] = err.Procedure;
            arr.Add(o);
        }
        return arr;
    }

    private static string? SqlHint(SqlException sql) => sql.Number switch
    {
        229 or 297 or 300 => "Permission denied. Many DMVs need VIEW SERVER STATE / VIEW DATABASE STATE (or VIEW SERVER PERFORMANCE STATE on SQL Server 2022+).",
        208 => "Invalid object name. Check --database, or the object may not exist on this server version.",
        207 => "Invalid column name. The column may not exist on this server version.",
        -2 => "Command timeout. Increase --timeout.",
        569 => "The plan handle is invalid or the plan was evicted from the cache. Get a fresh handle from `tsqlinspect plan cached --search ...`.",
        1934 => "Wrong SET options for this statement (e.g. QUOTED_IDENTIFIER / ANSI_NULLS).",
        _ => null,
    };
}
