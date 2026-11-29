using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Tuning;

/// <summary>
/// `tune`: performance tuning diagnostics modeled on community tools (sp_BlitzCache, sp_BlitzIndex, sp_BlitzFirst,
/// sp_QuickieStore, sp_PressureDetector, Ola Hallengren's thresholds). Nothing is installed on the server; every command is read-only.
/// </summary>
public static class TuneCommands
{
    public static Command Create()
    {
        var group = new Command("tune", "Performance tuning diagnostics with machine-readable findings (rule id + target + metrics + evidence + next commands): expensive statements with warnings (cache), one table's indexes and statistics (table), everything about one stored procedure (proc), one-shot ad-hoc query diagnosis (query), static T-SQL code lint (lint), what is happening right now (snapshot), CPU/memory pressure (pressure), and the rule catalog (rules).")
        {
            TuneCacheCommand.Create(),
            TuneTableCommand.Create(),
            TuneProcCommand.Create(),
            TuneQueryCommand.Create(),
            TuneLintCommand.Create(),
            TuneSnapshotCommand.Create(),
            TunePressureCommand.Create(),
            CreateRules(),
        };
        return group;
    }

    private static DocumentedCommand CreateRules()
    {
        var category = CliOptions.List("--category", "Only these categories (repeatable or comma separated).", RuleCatalog.Categories);
        var id = CliOptions.List("--id", "Only these rule ids (repeatable or comma separated).");
        var cmd = new DocumentedCommand("rules", "The finding rule catalog (health checks and tuning rules): id, category, priority, severity, title, why, fix, threshold, source and follow-up commands. No connection needed.")
        {
            category, id,
        };
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = "{categories[], priorities:{high:'1-49', medium:'50-99', low:'100-199', info:'200+'}, rules:[{id, category, priority, severity, title, why?, fix, threshold?, source, next?}]}",
            Examples = ["tsqlinspect tune rules", "tsqlinspect tune rules --category plan,code", "tsqlinspect tune rules --id plan-implicit-conversion"],
            Notes = ["Findings of every command carry only the rule id; this catalog (or the rules dictionary in each output) explains it."],
        });
        cmd.Handle((ctx, _) =>
        {
            var cats = ctx.Get(category) ?? [];
            var ids = ctx.Get(id) ?? [];
            RuleCatalog.EnsureKnown(ids);
            var rules = RuleCatalog.All
                .Where(r => (cats.Length == 0 || cats.Contains(r.Category, StringComparer.OrdinalIgnoreCase))
                         && (ids.Length == 0 || ids.Contains(r.Id, StringComparer.OrdinalIgnoreCase)))
                .ToList();
            ctx.RowCount = rules.Count;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["categories"] = Json.Strings(RuleCatalog.Categories),
                ["priorities"] = new JsonObject { ["high"] = "1-49", ["medium"] = "50-99", ["low"] = "100-199", ["info"] = "200+" },
                ["rules"] = Json.Array(rules.Select(r => (JsonNode?)r.ToJson(includeId: true))),
            });
        });
        return cmd;
    }
}
