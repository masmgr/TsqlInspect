using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using TsqlInspect.Diagnostics;

namespace TsqlInspect.Cli;

/// <summary>Extra, machine-readable documentation attached to a command (used by <c>tsqlinspect help</c>).</summary>
public sealed record CommandDoc
{
    /// <summary>Shape of the <c>data</c> member of the success envelope.</summary>
    public string? Output { get; init; }
    public string[] Examples { get; init; } = [];
    public string[] Notes { get; init; } = [];
    public bool RequiresConnection { get; init; } = true;
    public NextExecution Execution { get; init; } = NextExecution.ExistingData;
    public ExecutionVariant? Variant { get; init; }
}

/// <summary>An argument-dependent override of the command's default connection and execution characteristics.</summary>
public sealed record ExecutionVariant(string When, Func<ParseResult, bool> Matches, bool RequiresConnection, NextExecution Execution);

/// <summary>A leaf command that carries its <see cref="CommandDoc"/>.</summary>
[SuppressMessage("Design", "CA1010:Generic interface should also be implemented", Justification = "Inherits System.CommandLine.Command which implements IEnumerable<Symbol>.")]
public sealed class DocumentedCommand(string name, string? description = null) : Command(name, description)
{
    public CommandDoc Doc { get; set; } = new();
}

public static class CommandExtensions
{
    public static DocumentedCommand Doc(this DocumentedCommand command, CommandDoc doc)
    {
        command.Doc = doc;
        return command;
    }

    public static CommandDoc? GetDoc(this Command command) => (command as DocumentedCommand)?.Doc;

    /// <summary>Space separated path below the root, e.g. "ddl get".</summary>
    public static string PathOf(this Command command)
    {
        var parts = new List<string>();
        var current = command;
        while (current is not null and not RootCommand)
        {
            parts.Insert(0, current.Name);
            current = current.Parents.OfType<Command>().FirstOrDefault();
        }
        return string.Join(' ', parts);
    }
}
