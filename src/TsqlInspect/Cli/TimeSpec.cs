using System.Globalization;

namespace TsqlInspect.Cli;

/// <summary>A point in time given on the command line: an absolute ISO date/time or a relative value (30m, 6h, 7d, 2w).</summary>
public sealed record TimeSpec
{
    private TimeSpec(DateTimeOffset? absolute, TimeSpan? ago, string text)
    {
        Absolute = absolute;
        Ago = ago;
        Text = text;
    }

    /// <summary>The value as written on the command line (shown as the default in help).</summary>
    public string Text { get; }

    public DateTimeOffset? Absolute { get; }
    /// <summary>For relative values: how far back from the anchor.</summary>
    public TimeSpan? Ago { get; }

    public override string ToString() => Text;

    /// <summary>Absolute values as given; relative values counted back from <paramref name="anchor"/>.</summary>
    public DateTimeOffset Resolve(DateTimeOffset anchor) => Absolute ?? anchor - Ago!.Value;

    public static bool TryParse(string? text, out TimeSpec value)
    {
        value = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (text.Length >= 2 && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            TimeSpan? ago = char.ToLowerInvariant(text[^1]) switch
            {
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                'd' => TimeSpan.FromDays(n),
                'w' => TimeSpan.FromDays(7 * n),
                _ => null,
            };
            if (ago is not null)
            {
                value = new TimeSpec(null, ago, text);
                return true;
            }
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
        {
            value = new TimeSpec(dto, null, text);
            return true;
        }
        return false;
    }

    public static TimeSpec Parse(string text) =>
        TryParse(text, out var v) ? v : throw new FormatException($"Invalid time value '{text}'.");

    public const string FormatHint = "Use ISO-8601 (2026-11-01T09:00:00) or a relative value like 30m, 6h, 7d.";
}
