namespace TsqlInspect.Cli;

/// <summary>Shared parsers and file readers used by <see cref="CliOptions"/> and handlers.</summary>
public static class ValueParsers
{
    /// <summary>Parses a hex value with or without the 0x prefix.</summary>
    public static byte[] ParseHex(string value, string option)
    {
        var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { throw CliException.InvalidArgument($"{option} must be a hex value like 0x0500..."); }
    }

    /// <summary>Splits <c>name=value</c>; the name is trimmed and a leading @ removed. False when there is no name.</summary>
    public static bool TrySplitNameValue(string item, out string name, out string value)
    {
        var eq = item.IndexOf('=');
        if (eq <= 0)
        {
            name = item;
            value = "";
            return false;
        }
        name = item[..eq].Trim().TrimStart('@');
        value = item[(eq + 1)..];
        return true;
    }

    /// <summary>Reads a text file (or stdin for <c>-</c> when <paramref name="allowStdin"/>). Missing files raise FILE_NOT_FOUND.</summary>
    public static async Task<string> ReadTextAsync(FileInfo file, CancellationToken ct, bool allowStdin = false)
    {
        if (allowStdin && file.Name == "-") return await Console.In.ReadToEndAsync(ct);
        if (!file.Exists) throw new CliException(ErrorCodes.FileNotFound, $"File not found: {file.FullName}");
        return await File.ReadAllTextAsync(file.FullName, ct);
    }
}
