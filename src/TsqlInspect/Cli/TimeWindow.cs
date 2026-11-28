using System.CommandLine;
using System.Text.Json.Nodes;

namespace TsqlInspect.Cli;

/// <summary>--since / --until options (Query Store, Extended Events, ring buffers).</summary>
public sealed class TimeWindow
{
    public TimeWindow(string defaultSince = "24h")
    {
        DefaultSince = defaultSince;
        Since = CliOptions.Time("--since", $"Start of the time window: ISO date/time (2026-11-01T09:00) or relative like 30m, 6h, 7d. Default: {defaultSince}.", defaultSince);
        Until = CliOptions.Time("--until", "End of the time window (same formats). Default: now.");
    }

    public string DefaultSince { get; }
    public Option<TimeSpec?> Since { get; }
    public Option<TimeSpec?> Until { get; }

    public void AddTo(Command c)
    {
        c.Add(Since);
        c.Add(Until);
        c.Validators.Add(result =>
        {
            var s = result.GetResult(Since);
            var u = result.GetResult(Until);
            if (s is not { Implicit: false } || u is not { Implicit: false }) return;
            if (s.Errors.Any() || u.Errors.Any()) return;
            var now = DateTimeOffset.UtcNow;
            var from = s.GetValueOrDefault<TimeSpec?>()?.Resolve(now);
            var to = u.GetValueOrDefault<TimeSpec?>()?.Resolve(now);
            if (from is not null && to is not null && from >= to)
                result.AddError("--since must be earlier than --until.");
        });
    }

    public (DateTimeOffset From, DateTimeOffset To) Resolve(CommandContext ctx, string? defaultSince = null)
    {
        var now = DateTimeOffset.UtcNow;
        var from = (ctx.Get(Since) ?? TimeSpec.Parse(defaultSince ?? DefaultSince)).Resolve(now);
        var to = ctx.Get(Until)?.Resolve(now) ?? now;
        if (from >= to) throw CliException.InvalidArgument("--since must be earlier than --until.");
        return (from, to);
    }

    /// <summary>The <c>{since, until}</c> object echoed in the output.</summary>
    public static JsonObject ToJson(CommandContext ctx, DateTimeOffset from, DateTimeOffset to) =>
        new() { ["since"] = ctx.Value(from), ["until"] = ctx.Value(to) };
}
