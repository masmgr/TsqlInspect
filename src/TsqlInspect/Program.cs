using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;
using System.Text;
using TsqlInspect.Cli;
using TsqlInspect.Output;

// Stable, English parser/runtime messages regardless of the OS UI language (easier for tools and AI to match on).
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = new UTF8Encoding(false);
return await TsqlInspect.CliRunner.RunAsync(args);

namespace TsqlInspect
{
    public static class CliRunner
    {
        public static async Task<int> RunAsync(string[] args)
        {
            var root = CommandTree.Build();
            var parse = root.Parse(args, CommandTree.ParserConfig);

            if (parse.Errors.Count > 0 && parse.Action is not HelpAction)
            {
                var path = parse.CommandResult.Command.PathOf();
                var messages = parse.Errors.Select(e => e.Message.Replace("\n\t", " ").Trim()).ToList();
                var error = Handler.Error(
                    ErrorCodes.InvalidArgument,
                    string.Join(" ", messages),
                    path.Length > 0 ? $"Run `tsqlinspect help {path}` for the JSON documentation of this command." : "Run `tsqlinspect help` to list all commands.",
                    messages.Count > 1 ? Json.Strings(messages) : null);
                Json.Write(Handler.Failure(path, error), parse.GetValue(GlobalOptions.Pretty));
                return ErrorCodes.ExitCodeFor(ErrorCodes.InvalidArgument);
            }

            return await parse.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
        }
    }
}
