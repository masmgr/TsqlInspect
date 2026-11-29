using System.CommandLine;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Objects;

namespace TsqlInspect.Features.Dependencies;

internal static class DepsCheckCommand
{
    internal static DocumentedCommand Create()
    {
        var names = new Argument<string[]>("names")
        {
            Description = "Module names (name, schema.name). Omit to check visible modules in the current database.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var schema = new Option<string?>("--schema") { Description = "Only modules in this schema." };
        var type = ObjectsCommands.TypeOption();
        var nameLike = new Option<string?>("--name-like") { Description = "Name substring or a LIKE pattern containing %." };
        var includeSystem = new Option<bool>("--include-system") { Description = "Include Microsoft-shipped modules in the target list." };
        var noRules = FindingOutput.NoRulesOption();
        Option[] filters = [schema, type, nameLike, includeSystem];
        var cmd = new DocumentedCommand("check", "Check T-SQL module references.")
        {
            names, schema, type, nameLike, includeSystem, noRules,
        };
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.Compile,
            Output = "{database, summary:{total, bySeverity, byId, modulesTargeted, modulesChecked, modulesWithFindings, modulesSkipped}, skipped:[{object, type?, code, reason}], coverage:{referencedEntities:{status, rowCount, byReason}}, findings:[" + FindingOutput.FindingShape + "], " + FindingOutput.RulesShape + "}",
            Examples = ["tsqlinspect deps check dbo.usp_PlaceOrder dbo.vw_OrderSummary", "tsqlinspect deps check --schema dbo --type procedure"],
            Notes =
            [
                "Checks static references without executing the inspected modules. Dynamic SQL is outside SQL Server dependency tracking.",
                "Cross-database and linked-server references are excluded from unresolved-reference findings.",
                "System modules can be listed with --include-system and are reported as skipped because SQL Server does not track their dependencies.",
            ],
        });
        cmd.AddConstraint("Module names cannot be combined with --schema, --type, --name-like or --include-system.");
        cmd.Validators.Add(result =>
        {
            if (result.GetValue(names) is { Length: > 0 } && filters.Any(option => CliOptions.Given(result, option)))
                result.AddError("Module names cannot be combined with --schema, --type, --name-like or --include-system.");
        });

        return cmd.Handle(async (ctx, ct) =>
        {
            var inputs = ctx.Get(names) ?? [];
            var types = ObjectKinds.Expand(ctx.Get(type));
            await using var session = await ctx.OpenAsync(ct);
            var queries = await ReferenceCheckQueries.CreateAsync(session, ct);
            var result = new ReferenceCheckResult(session.Database)
            {
                CatalogVisibilityLimited = inputs.Length == 0 && !queries.CanInferCatalogAbsence,
            };
            var modules = inputs.Length == 0
                ? await queries.ListAsync(ctx.Get(schema), ctx.Get(nameLike), types, ctx.Get(includeSystem), ct)
                : await ResolveAsync(session, queries, inputs, result, ct);
            foreach (var module in modules)
                await InspectAsync(queries, module, result, ct);
            return result.ToJson(ctx, noRules);
        });
    }

    private static async Task<List<ReferenceModule>> ResolveAsync(
        SqlSession session, ReferenceCheckQueries queries, string[] inputs, ReferenceCheckResult result, CancellationToken ct)
    {
        var modules = new List<ReferenceModule>();
        var seen = new HashSet<int>();
        foreach (var input in inputs)
        {
            ResolvedObject? obj = null;
            try
            {
                obj = await ObjectResolver.ResolveAsync(session, input, ct);
                if (obj.UserTypeId is null && !seen.Add(obj.ObjectId)) continue;
                var module = await queries.FindAsync(obj, ct)
                    ?? throw new CliException(ErrorCodes.NotSupported, $"'{input}' is not a schema-scoped T-SQL module.");
                modules.Add(module);
            }
            catch (CliException ex) when (inputs.Length > 1)
            {
                result.Skip(obj?.Quoted ?? input, obj?.Kind, ex.Code, ex.Message);
            }
        }
        return modules;
    }

    internal static async Task InspectAsync(
        ReferenceCheckQueries queries, ReferenceModule module, ReferenceCheckResult result, CancellationToken ct)
    {
        var obj = module.Object;
        if (obj.IsMsShipped)
            result.Skip(obj.Quoted, obj.Kind, "systemModule", "SQL Server does not track system module dependencies.");
        else if (module.Encrypted)
            result.Skip(obj.Quoted, obj.Kind, "encrypted", "The module definition is encrypted.");
        else if (!module.CanViewDefinition)
            result.Skip(obj.Quoted, obj.Kind, CoverageStatus.PermissionDenied, "The caller lacks VIEW DEFINITION on the module.");
        else
            await InspectReferencesAsync(queries, obj, result, ct);
    }

    private static async Task InspectReferencesAsync(
        ReferenceCheckQueries queries, ResolvedObject obj, ReferenceCheckResult result, CancellationToken ct)
    {
        var read = await queries.ReadAsync(obj, ct);
        if (ReferenceCheck.SkipReason(read.Errors) is { } skip)
        {
            result.Skip(obj.Quoted, obj.Kind, skip.Status, skip.Reason);
            return;
        }
        var candidates = await queries.CandidatesAsync(obj.Schema, read.Rows, ct);
        if (candidates.Values.Any(c => !c.CanInferAbsence && !c.IsSystem && c.Schemas.Length == 0))
            result.CatalogVisibilityLimited = true;
        result.AddCheck(obj, read, candidates);
    }
}
