using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Health;

public static class HealthCommands
{
    private static readonly string[] Columns = ["database_name", "object_name", "details"];

    public static Command Create()
    {
        var group = new Command("health", "Health check in the spirit of sp_Blitz / sp_BlitzIndex: runs built-in checks (backups, CHECKDB, configuration, database options, storage, waits, indexes, statistics) and returns prioritized findings with recommendations.")
        {
            CreateCheck(),
            CreateList(),
        };
        return group;
    }

    private static Option<string[]> CategoryOption() =>
        CliOptions.List("--category", "Only these categories (repeatable or comma separated).", HealthChecks.Categories);

    private static DocumentedCommand CreateList()
    {
        var category = CategoryOption();
        var cmd = new DocumentedCommand("list", "List the built-in health checks with category, priority, scope, threshold and recommendation (no connection needed).")
        {
            category,
        };
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = "{categories[], checks:[{id, category, priority, severity, scope, title, why?, fix, threshold?, source, next?, minVersion?}]}",
            Examples = ["tsqlinspect health list", "tsqlinspect health list --category index"],
            Notes =
            [
                "Priority: 1-49 high (data loss / outage risk), 50-99 medium, 100-199 low, 200+ informational. scope=server checks every database; scope=database checks the current --database.",
                "Lists health checks with their scope and minimum SQL Server version. For the full unified rule catalog (health + tune), use `tsqlinspect tune rules`.",
            ],
        });
        cmd.Handle((ctx, _) =>
        {
            var checks = HealthChecks.Select([.. ctx.Get(category) ?? []], [], null);
            ctx.RowCount = checks.Count;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["categories"] = Json.Strings(HealthChecks.Categories),
                ["checks"] = Json.Array(checks.Select(c => (JsonNode?)CheckJson(c))),
            });
        });
        return cmd;
    }

    private static JsonObject CheckJson(HealthCheck c)
    {
        var o = c.Rule.ToJson(includeId: true);
        o.Insert(4, "scope", c.Scope);
        if (c.MinMajorVersion > 0) o["minVersion"] = MajorVersionName(c.MinMajorVersion);
        return o;
    }

    private static string MajorVersionName(int major) => major switch
    {
        11 => "SQL Server 2012",
        12 => "SQL Server 2014",
        13 => "SQL Server 2016",
        14 => "SQL Server 2017",
        15 => "SQL Server 2019",
        16 => "SQL Server 2022",
        _ => $"major version {major}",
    };

    private static DocumentedCommand CreateCheck()
    {
        var category = CategoryOption();
        var check = CliOptions.List("--check", "Only these check ids (repeatable or comma separated; see `tsqlinspect health list`).");
        var maxPriority = new Option<int?>("--max-priority") { Description = "Only checks with priority <= this (1 = most urgent). e.g. 100 skips low/informational checks, 49 = high severity only." };
        var perCheck = new Option<int>("--max-per-check") { Description = "Maximum findings reported per check (0 = all).", DefaultValueFactory = _ => 20 };
        var noRules = FindingOutput.NoRulesOption();
        var cmd = new DocumentedCommand("check", "Run the health checks and return findings ordered by priority. Checks that fail (permission, version, feature not installed) are reported in skipped and do not stop the run.")
        {
            category, check, maxPriority, perCheck, noRules,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{summary:{findings, bySeverity:{high, medium, low, info}, byId:{id: count}, checksRun, checksWithFindings, skipped, database}, findings:[" + FindingOutput.FindingShape + "], skipped:[{id, reason}], " + FindingOutput.RulesShape + "}",
            Examples =
            [
                "tsqlinspect health check",
                "tsqlinspect health check --max-priority 100",
                "tsqlinspect health check --category index,statistics -d Sales",
                "tsqlinspect health check --check no-full-backup --check last-good-checkdb",
            ],
            Notes =
            [
                "Index and statistics checks (scope=database) run in the current database: pass -d/--database to check another one.",
                "Index usage and wait statistics reset at restart; judge unused-index and wait findings against server uptime (`sys run server-info`).",
                "Read-only: nothing is created on the server. Needs VIEW SERVER STATE and msdb read access for backup checks.",
                "Each finding has the check id, target (database/object), metrics (numbers), facts, evidence (short text) and next (follow-up tsqlinspect commands). The explanation (title/why/fix) is in rules.<id>.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var ids = ctx.Get(check) ?? [];
            var unknown = ids.Where(i => HealthChecks.Find(i) is null).ToList();
            if (unknown.Count > 0)
            {
                throw CliException.NotFound($"Unknown check id: {string.Join(", ", unknown)}.", "Use `tsqlinspect health list` for the check ids.",
                    new JsonObject { ["candidates"] = Json.Strings(HealthChecks.All.Select(c => c.Id).Where(id => unknown.Any(u => id.Contains(u, StringComparison.OrdinalIgnoreCase) || u.Contains(id, StringComparison.OrdinalIgnoreCase)))) });
            }
            var checks = HealthChecks.Select([.. ctx.Get(category) ?? []], [.. ids], ctx.Get(maxPriority));
            var limit = Math.Max(0, ctx.Get(perCheck));

            await using var s = await ctx.OpenAsync(ct);
            return await RunChecksAsync(ctx, s, checks, limit, noRules, ct);
        });
        return cmd;
    }

    internal static async Task<JsonObject> RunChecksAsync(CommandContext ctx, Data.SqlSession s,
        IReadOnlyList<HealthCheck> checks, int limit, Option<bool> noRules, CancellationToken ct)
    {
        var findings = new List<Finding>();
        var skipped = new JsonArray();
        var withFindings = 0;
        foreach (var c in checks)
        {
            if (c.MinMajorVersion > 0 && s.MajorVersion > 0 && s.MajorVersion < c.MinMajorVersion)
            {
                skipped.Add(new JsonObject { ["id"] = c.Id, ["reason"] = $"Requires {MajorVersionName(c.MinMajorVersion)} or later." });
                continue;
            }
            Data.ResultSet rs;
            try
            {
                rs = await s.QueryAsync(c.Sql, null, ct, limit == 0 ? null : limit);
            }
            catch (SqlException ex)
            {
                skipped.Add(new JsonObject { ["id"] = c.Id, ["reason"] = ex.Message, ["sqlError"] = ex.Number });
                continue;
            }
            if (rs.TotalRows > 0) withFindings++;
            if (rs.Truncated) ctx.MarkTruncated($"{c.Id}: returned {rs.Rows.Count} of {rs.TotalRows} findings (use --max-per-check)");
            foreach (var row in rs.Rows) findings.Add(ToFinding(c, row));
        }

        ctx.RowCount = findings.Count;
        var counts = FindingOutput.Summary(findings);
        var result = new JsonObject
        {
            ["summary"] = new JsonObject
            {
                ["findings"] = findings.Count,
                ["bySeverity"] = counts["bySeverity"]!.DeepClone(),
                ["byId"] = counts["byId"]!.DeepClone(),
                ["checksRun"] = checks.Count - skipped.Count,
                ["checksWithFindings"] = withFindings,
                ["skipped"] = skipped.Count,
                ["database"] = s.Database,
            },
            ["findings"] = FindingOutput.Array(ctx, findings),
            ["skipped"] = skipped,
        };
        FindingOutput.AddRules(ctx, noRules, result, findings);
        return result;
    }

    /// <summary>Converts a check row: database_name/object_name -> target, details -> evidence, other columns -> metrics (numbers) or facts.</summary>
    public static Finding ToFinding(HealthCheck c, Data.Row row)
    {
        var f = new Finding(c.Id)
            .At("database", row.Str("database_name"))
            .At("object", row.Str("object_name"))
            .WithEvidence(row.Str("details"));
        foreach (var (k, v) in row)
        {
            if (!Columns.Contains(k, StringComparer.OrdinalIgnoreCase)) f.Value(RuleCatalog.MetricKey(k), v);
        }
        return f;
    }
}
