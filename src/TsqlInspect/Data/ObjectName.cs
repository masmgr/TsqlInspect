using System.Text;
using TsqlInspect.Cli;

namespace TsqlInspect.Data;

/// <summary>A one- to four-part T-SQL name: [server.][database.][schema.]name.</summary>
public sealed record ObjectName(string? Server, string? Database, string? Schema, string Name)
{
    public static ObjectName Parse(string input)
    {
        var parts = SplitParts(input);
        if (parts.Count == 0 || parts.Count > 4 || string.IsNullOrEmpty(parts[^1]))
        {
            throw CliException.InvalidArgument($"Invalid object name '{input}'.", "Use name, schema.name or [schema].[name].");
        }
        string? Part(int fromEnd) => parts.Count >= fromEnd && parts[^fromEnd].Length > 0 ? parts[^fromEnd] : null;
        return new ObjectName(Part(4), Part(3), Part(2), parts[^1]);
    }

    /// <summary>Splits on dots that are not inside [] or "" quotes and removes the quotes.</summary>
    public static List<string> SplitParts(string input)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var i = 0;
        var s = input.Trim();
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '[')
            {
                i++;
                while (i < s.Length)
                {
                    if (s[i] == ']')
                    {
                        if (i + 1 < s.Length && s[i + 1] == ']') { sb.Append(']'); i += 2; continue; }
                        i++;
                        break;
                    }
                    sb.Append(s[i++]);
                }
            }
            else if (c == '"')
            {
                i++;
                while (i < s.Length)
                {
                    if (s[i] == '"')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    sb.Append(s[i++]);
                }
            }
            else if (c == '.')
            {
                parts.Add(sb.ToString().Trim());
                sb.Clear();
                i++;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        parts.Add(sb.ToString().Trim());
        return parts;
    }

    /// <summary>[schema].[name] (or [name] when the schema is unknown) for OBJECT_ID().</summary>
    public string ToTwoPart() => Schema is null ? SqlText.Quote(Name) : SqlText.Quote(Schema, Name);
}
