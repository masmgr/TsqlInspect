using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Features.Connect;
using TsqlInspect.Features.Ddl;
using TsqlInspect.Features.Dependencies;
using TsqlInspect.Features.ExtendedEvents;
using TsqlInspect.Features.Health;
using TsqlInspect.Features.Objects;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.Query;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Features.RingBuffers;
using TsqlInspect.Features.SystemViews;
using TsqlInspect.Features.Tuning;
using TsqlInspect.Output;

namespace TsqlInspect.Cli;

public static class CommandTree
{
    /// <summary>Disable @response-file expansion so T-SQL parameter names like <c>@id=42</c> or <c>ddl search @CustomerId</c> are parsed literally.</summary>
    public static ParserConfiguration ParserConfig { get; } = new() { ResponseFileTokenReplacer = null };

    public static RootCommand Build()
    {
        var root = new RootCommand(HelpBuilder.ToolDescription);
        GlobalOptions.AddTo(root);

        root.Add(CreateHelp(root));
        root.Add(ConnectCommands.Create());
        root.Add(ObjectsCommands.Create());
        root.Add(DdlCommands.Create());
        root.Add(DepsCommands.Create());
        root.Add(SysCommands.Create());
        root.Add(XeCommands.Create());
        root.Add(RingBufferCommands.Create());
        root.Add(HealthCommands.Create());
        root.Add(TuneCommands.Create());
        root.Add(QueryStoreCommands.Create());
        root.Add(PlanCommands.Create());
        root.Add(QueryCommands.Create());

        // `tsqlinspect` without a command prints the JSON overview (in the normal success envelope).
        root.Handle((_, _) => Task.FromResult<JsonNode?>(HelpBuilder.Overview(root)));
        return root;
    }

    private static DocumentedCommand CreateHelp(RootCommand root)
    {
        var path = new Argument<string[]>("command")
        {
            Description = "Command or group path to document in full, e.g. `ddl` or `ddl get`. Omit for conventions, global options and a command summary.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var all = new Option<bool>("--all")
        {
            Description = "With no command path, include full documentation (arguments, options, constraints, output shape, examples) for every command.",
        };
        var cmd = new DocumentedCommand("help", "Machine-readable JSON help. Without arguments returns conventions, global options and a command summary; pass <group|command> (or --all) for full details.")
        {
            path, all,
        };
        cmd.Doc(new CommandDoc
        {
            RequiresConnection = false,
            Output = "Summary (`tsqlinspect help`): {tool, version, description, next, conventions{...}, globalOptions[], groups[], commands[{command, aliases?[], usage, requiresConnection, description}]}. Detailed (`tsqlinspect help <command...>` or `--all`): commands[{command, aliases?[], description, usage, requiresConnection, arguments[], options[{name, aliases, type, required, default, min?, max?, allowedValues, description}], constraints?[], output, examples[], notes[]}].",
            Examples = ["tsqlinspect help", "tsqlinspect help ddl", "tsqlinspect help querystore top", "tsqlinspect help --all"],
        });
        cmd.Handle((ctx, _) => Task.FromResult<JsonNode?>(HelpBuilder.Full(root, ctx.Get(path) ?? [], ctx.Get(all))));
        return cmd;
    }
}
