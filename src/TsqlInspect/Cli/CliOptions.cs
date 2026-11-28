using System.CommandLine;
using System.CommandLine.Parsing;
using System.Runtime.CompilerServices;

namespace TsqlInspect.Cli;

/// <summary>
/// Typed options whose values are parsed and validated by System.CommandLine at parse time
/// (<see cref="Argument{T}.CustomParser"/> / validators). Errors surface as INVALID_ARGUMENT before any handler runs.
/// </summary>
public static class CliOptions
{
    private sealed record IntRange(int Min, int? Max);

    private static readonly ConditionalWeakTable<Option, IntRange> Ranges = [];
    private static readonly ConditionalWeakTable<Command, List<string>> Constraints = [];

    /// <summary>Returns the documented min/max bounds registered via <see cref="Range"/> or <see cref="Min"/>.</summary>
    public static (int Min, int? Max)? GetRange(Option option) =>
        Ranges.TryGetValue(option, out var r) ? (r.Min, r.Max) : null;

    /// <summary>Returns the documented option constraints registered on <paramref name="command"/>.</summary>
    public static IReadOnlyList<string> GetConstraints(Command command) =>
        Constraints.TryGetValue(command, out var list) ? list : [];

    /// <summary>Records a human- and machine-readable constraint note on <paramref name="command"/> for <c>tsqlinspect help</c>.</summary>
    public static T AddConstraint<T>(this T command, string description) where T : Command
    {
        Constraints.GetOrCreateValue(command).Add(description);
        return command;
    }
    /// <summary>A list option: repeatable and/or comma separated (<c>--x a,b --x c</c>). With <paramref name="allowed"/>, values are checked case-insensitively and normalized to the listed spelling.</summary>
    public static Option<string[]> List(string name, string description, IReadOnlyCollection<string>? allowed = null)
    {
        var option = new Option<string[]>(name)
        {
            Description = description,
            CustomParser = result =>
            {
                var values = result.Tokens
                    .SelectMany(t => t.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .ToList();
                if (allowed is null) return [.. values];

                var unknown = values.Where(v => !allowed.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();
                if (unknown.Count > 0)
                {
                    result.AddError($"Unknown {name} value(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", allowed)}.");
                    return [];
                }
                return [.. values.Select(v => allowed.First(a => a.Equals(v, StringComparison.OrdinalIgnoreCase)))];
            },
        };
        if (allowed is not null) option.CompletionSources.Add([.. allowed]);
        return option;
    }

    /// <summary>An ISO date/time or a relative value (30m, 6h, 7d, 2w), optionally with a default such as "24h".</summary>
    public static Option<TimeSpec?> Time(string name, string description, string? defaultValue = null)
    {
        var option = new Option<TimeSpec?>(name)
        {
            Description = description,
            HelpName = "time",
            CustomParser = result =>
            {
                var text = result.Tokens.Single().Value;
                if (TimeSpec.TryParse(text, out var value)) return value;
                result.AddError($"Invalid {name} value '{text}'. {TimeSpec.FormatHint}");
                return null;
            },
        };
        if (defaultValue is not null) option.DefaultValueFactory = _ => TimeSpec.Parse(defaultValue);
        return option;
    }

    /// <summary>A binary value as hex, with or without the 0x prefix.</summary>
    public static Option<byte[]?> Hex(string name, string description) => new(name)
    {
        Description = description,
        HelpName = "hex",
        Arity = ArgumentArity.ExactlyOne,
        CustomParser = result =>
        {
            var text = result.Tokens.Single().Value;
            var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
            try { return Convert.FromHexString(hex); }
            catch (FormatException)
            {
                result.AddError($"{name} must be a hex value like 0x0500..., got '{text}'.");
                return null;
            }
        },
    };

    /// <summary>A binary positional argument as hex, with or without the 0x prefix.</summary>
    public static Argument<byte[]> HexArgument(string name, string description) => new(name)
    {
        Description = description,
        Arity = ArgumentArity.ExactlyOne,
        CustomParser = result =>
        {
            var text = result.Tokens.Single().Value;
            var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
            try { return Convert.FromHexString(hex); }
            catch (FormatException)
            {
                result.AddError($"{name} must be a hex value like 0x0500..., got '{text}'.");
                return [];
            }
        },
    };

    /// <summary>Repeatable <c>name=value</c> pairs. The name is trimmed and a leading @ removed.</summary>
    public static Option<KeyValuePair<string, string>[]> NameValues(string name, string description) => new(name)
    {
        Description = description,
        HelpName = "name=value",
        CustomParser = result =>
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var token in result.Tokens)
            {
                if (!ValueParsers.TrySplitNameValue(token.Value, out var key, out var value) || key.Length == 0)
                {
                    result.AddError($"Invalid {name} '{token.Value}'. Use name=value, e.g. {name} id=42.");
                    continue;
                }
                pairs.Add(new(key, value));
            }
            return [.. pairs];
        },
    };

    /// <summary>Rejects values outside [<paramref name="min"/>, <paramref name="max"/>].</summary>
    public static Option<int> Range(this Option<int> option, int min, int max)
    {
        Ranges.AddOrUpdate(option, new IntRange(min, max));
        option.Validators.Add(result =>
        {
            if (result.Errors.Any()) return;
            if (result.Tokens.Count == 1)
            {
                if (!int.TryParse(result.Tokens[0].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return;
                if (parsed < min || parsed > max) result.AddError($"{option.Name} must be between {min} and {max}.");
                return;
            }
            if (result.Tokens.Count == 0 && !result.Implicit) return;
            var value = result.GetValueOrDefault<int>();
            if (value < min || value > max) result.AddError($"{option.Name} must be between {min} and {max}.");
        });
        return option;
    }

    /// <summary>Rejects values smaller than <paramref name="min"/>.</summary>
    public static Option<int> Min(this Option<int> option, int min)
    {
        Ranges.AddOrUpdate(option, new IntRange(min, null));
        option.Validators.Add(result =>
        {
            if (result.Errors.Any()) return;
            if (result.Tokens.Count == 1)
            {
                if (!int.TryParse(result.Tokens[0].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return;
                if (parsed < min) result.AddError($"{option.Name} must be >= {min}.");
                return;
            }
            if (result.Tokens.Count == 0 && !result.Implicit) return;
            var value = result.GetValueOrDefault<int>();
            if (value < min) result.AddError($"{option.Name} must be >= {min}.");
        });
        return option;
    }

    /// <summary>Rejects the command line when both options are given.</summary>
    public static T Exclusive<T>(this T command, Option a, Option b) where T : Command
    {
        command.AddConstraint($"Use either {a.Name} or {b.Name}, not both.");
        command.Validators.Add(result =>
        {
            if (Given(result, a) && Given(result, b)) result.AddError($"Use either {a.Name} or {b.Name}, not both.");
        });
        return command;
    }

    /// <summary>Rejects the command line when <paramref name="trigger"/> is combined with any of <paramref name="others"/>.</summary>
    public static T ExclusiveWith<T>(this T command, Option trigger, params Option[] others) where T : Command
    {
        var names = string.Join(", ", others.Select(o => o.Name));
        command.AddConstraint($"{trigger.Name} cannot be combined with: {names}.");
        command.Validators.Add(result =>
        {
            if (!Given(result, trigger)) return;
            var conflicts = others.Where(o => Given(result, o)).Select(o => o.Name).ToList();
            if (conflicts.Count > 0)
                result.AddError($"{trigger.Name} cannot be combined with {string.Join(", ", conflicts)}.");
        });
        return command;
    }

    /// <summary>Rejects the command line when any of <paramref name="options"/> is given without <paramref name="required"/>.</summary>
    public static T Requires<T>(this T command, Option required, params Option[] options) where T : Command
    {
        var names = string.Join(", ", options.Select(o => o.Name));
        command.AddConstraint($"{names} require {required.Name}.");
        command.Validators.Add(result =>
        {
            if (Given(result, required)) return;
            var given = options.Where(o => Given(result, o)).Select(o => o.Name).ToList();
            if (given.Count > 0)
                result.AddError($"{string.Join(", ", given)} require {required.Name}.");
        });
        return command;
    }

    /// <summary>Rejects the command line when none of the options is given.</summary>
    public static T RequireOneOf<T>(this T command, params Option[] options) where T : Command
    {
        command.AddConstraint($"Require one of: {string.Join(", ", options.Select(o => o.Name))}.");
        command.Validators.Add(result =>
        {
            if (!options.Any(o => Given(result, o)))
                result.AddError($"Pass one of: {string.Join(", ", options.Select(o => o.Name))}.");
        });
        return command;
    }

    internal static bool Given(CommandResult result, Option option) => result.GetResult(option) is { Implicit: false };
}
