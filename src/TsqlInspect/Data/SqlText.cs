using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlInspect.Cli;

namespace TsqlInspect.Data;

public static class SqlText
{
    /// <summary>Creates a T-SQL ScriptDom parser configured with QUOTED_IDENTIFIER ON.</summary>
    internal static TSql180Parser CreateParser() => new(initialQuotedIdentifiers: true);

    /// <summary>Tokenizes T-SQL text using ScriptDom.</summary>
    internal static IList<TSqlParserToken> Tokenize(string sql)
    {
        using var reader = new StringReader(sql);
        return CreateParser().GetTokenStream(reader, out _);
    }

    /// <summary>[name] quoting with ] escaped.</summary>
    public static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    public static string Quote(string schema, string name) => Quote(schema) + "." + Quote(name);

    /// <summary>Removes one level of [] or "" around a name.</summary>
    public static string Unquote(string name)
    {
        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']') return name[1..^1].Replace("]]", "]");
        if (name.Length >= 2 && name[0] == '"' && name[^1] == '"') return name[1..^1].Replace("\"\"", "\"");
        return name;
    }

    /// <summary>"[db].[dbo].[T]" → "db.dbo.T".</summary>
    public static string StripBrackets(string? text) =>
        text is null ? "" : string.Join('.', ObjectName.SplitParts(text).Select(p => p));

    /// <summary>Splits a script into batches on GO batch separators (optionally GO n), using ScriptDom tokenization.</summary>
    public static List<string> SplitBatches(string script)
    {
        var batches = new List<string>();
        if (string.IsNullOrWhiteSpace(script)) return batches;

        var tokens = Tokenize(script);
        var batchStart = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType != TSqlTokenType.Go) continue;

            var goLine = tokens[i].Line;
            var batchEnd = tokens[i].Offset;
            for (var k = i - 1; k >= 0 && tokens[k].Line == goLine; k--)
            {
                if (tokens[k].TokenType == TSqlTokenType.WhiteSpace)
                    batchEnd = tokens[k].Offset;
                else
                    break;
            }
            if (batchEnd < batchStart) batchEnd = batchStart;

            var count = 1;
            var seenCount = false;
            var nextStart = tokens[i].Offset + tokens[i].Text.Length;
            var j = i + 1;
            while (j < tokens.Count && tokens[j].TokenType != TSqlTokenType.EndOfFile && tokens[j].Line == goLine)
            {
                var t = tokens[j];
                if (t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
                {
                    if (seenCount || t.TokenType != TSqlTokenType.Integer || !int.TryParse(t.Text, out count) || count < 1)
                        throw CliException.InvalidArgument($"Invalid GO repeat count on line {goLine}. Use GO or GO followed by a positive integer.");
                    seenCount = true;
                }
                if (t.TokenType == TSqlTokenType.WhiteSpace)
                {
                    var nl = t.Text.IndexOf('\n');
                    if (nl >= 0)
                    {
                        nextStart = t.Offset + nl + 1;
                        break;
                    }
                    var cr = t.Text.IndexOf('\r');
                    if (cr >= 0)
                    {
                        nextStart = t.Offset + cr + 1;
                        break;
                    }
                }
                nextStart = t.Offset + t.Text.Length;
                j++;
            }

            var text = script[batchStart..batchEnd];
            if (!string.IsNullOrWhiteSpace(text))
            {
                for (var c = 0; c < count; c++) batches.Add(text);
            }

            batchStart = nextStart;
            i = j;
        }

        if (batchStart < script.Length)
        {
            var tail = script[batchStart..];
            if (!string.IsNullOrWhiteSpace(tail)) batches.Add(tail);
        }

        return batches;
    }

    /// <summary>Replaces comments, string literals and quoted identifiers with spaces (keeps keywords and unquoted tokens).</summary>
    public static string StripCommentsAndLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        foreach (var token in Tokenize(sql))
        {
            if (token.TokenType == TSqlTokenType.EndOfFile) break;
            switch (token.TokenType)
            {
                case TSqlTokenType.SingleLineComment:
                case TSqlTokenType.MultilineComment:
                case TSqlTokenType.AsciiStringLiteral:
                case TSqlTokenType.UnicodeStringLiteral:
                case TSqlTokenType.AsciiStringOrQuotedIdentifier:
                case TSqlTokenType.QuotedIdentifier:
                    sb.Append(' ');
                    break;
                default:
                    sb.Append(token.Text);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Wraps a plain search term in % wildcards unless it already contains LIKE wildcards.</summary>
    public static string? ToLikePattern(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // '_' is common in object names, so only an explicit % marks a user supplied LIKE pattern.
        return text.Contains('%') ? text : "%" + text + "%";
    }

    /// <summary>Formats a CREATE NONCLUSTERED INDEX statement with [brackets] and a 128-char index name cap.</summary>
    public static string FormatCreateNonClusteredIndex(
        string quotedTable,
        string shortTableName,
        IEnumerable<string> keyColumns,
        IEnumerable<string>? includeColumns = null)
    {
        var keys = keyColumns.ToList();
        var ixName = $"IX_{shortTableName}_{string.Join("_", keys)}";
        if (ixName.Length > 128) ixName = ixName[..128];
        var includes = includeColumns?.ToList();
        var includeClause = includes is { Count: > 0 }
            ? $" INCLUDE ({string.Join(", ", includes.Select(Quote))})"
            : "";
        return $"CREATE NONCLUSTERED INDEX {Quote(ixName)} ON {quotedTable} ({string.Join(", ", keys.Select(Quote))}){includeClause};";
    }

    /// <summary>SQL expression that slices the active statement from sys.dm_exec_sql_text using statement_start_offset / statement_end_offset.</summary>
    public static string StatementTextSql(string textAlias, string offsetAlias, string lenParam = "@len") =>
        $"LEFT(SUBSTRING({textAlias}.text, {offsetAlias}.statement_start_offset / 2 + 1, (CASE {offsetAlias}.statement_end_offset WHEN -1 THEN DATALENGTH({textAlias}.text) ELSE {offsetAlias}.statement_end_offset END - {offsetAlias}.statement_start_offset) / 2 + 1), {lenParam})";

    /// <summary>Formats a column/parameter data type the way it is written in DDL.</summary>
    public static string FormatType(string typeName, string? typeSchema, bool isUserDefined, int maxLength, int precision, int scale, bool quote = true)
    {
        if (isUserDefined)
        {
            return quote ? Quote(typeSchema ?? "dbo", typeName) : $"{typeSchema}.{typeName}";
        }
        var t = typeName.ToLowerInvariant();
        return t switch
        {
            "varchar" or "char" or "varbinary" or "binary" => maxLength == -1 ? $"{t}(max)" : $"{t}({maxLength})",
            "nvarchar" or "nchar" => maxLength == -1 ? $"{t}(max)" : $"{t}({maxLength / 2})",
            "decimal" or "numeric" => $"{t}({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{t}({scale})",
            "float" => precision == 53 ? "float" : $"float({precision})",
            _ => t,
        };
    }
}
