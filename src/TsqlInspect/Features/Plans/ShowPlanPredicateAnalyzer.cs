using System.Text.RegularExpressions;

namespace TsqlInspect.Features.Plans;

/// <summary>
/// SQL predicate, column-reference, and SARGability analysis helpers for ShowPlan operator predicates and statement text.
/// </summary>
internal static class ShowPlanPredicateAnalyzer
{
    private static readonly Regex FunctionInPredicateRegex = new(
        @"\b(CONVERT_IMPLICIT|CONVERT|CAST|isnull|coalesce|datepart|datediff|dateadd|year|month|day|upper|lower|ltrim|rtrim|trim|substring|left|right|charindex|replace|len|datalength|abs|floor|ceiling|round|reverse|stuff|format)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingWildcardLikeRegex = new(
        @"\blike\b[^'""]*?N?'%",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex CaseInPredicateRegex = new(
        @"\bCASE\s+(WHEN\b|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConvertImplicitRegex = new(
        @"\bCONVERT_IMPLICIT\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ColumnReferenceRegex = new(
        @"\[[^\]]+\]\.\[",
        RegexOptions.NonBacktracking);

    private static readonly Regex ExpressionColumnRegex = new(
        @"^\[Expr\d+\]$",
        RegexOptions.Compiled);

    private static readonly Regex NamePartRegex = new(
        @"\[(?:[^\]]|\]\])*\]",
        RegexOptions.NonBacktracking);

    private static readonly Regex ComparisonOperatorRegex = new(
        @"(?<![<>])([<>=!]{1,2})(?![<>=])|\s(like)\s",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LogicalOperatorRegex = new(
        @"'(?:[^']|'')*'|\[(?:[^\]]|\]\])*\]|\s(AND|OR)\s",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex IsnullCoalesceRegex = new(
        @"\b(isnull|coalesce)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BracketedNameRegex = new(
        @"'(?:[^']|'')*'|(?<name>\[(?:[^\]]|\]\])*\](?:\.\[(?:[^\]]|\]\])*\])*)(?<call>\s*\()?",
        RegexOptions.NonBacktracking);

    private static readonly Regex ProbeRegex = new(
        @"PROBE\s*\([^()]*(?:\([^()]*\)[^()]*)*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LogicalWordRegex = new(
        @"\b(AND|OR)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TempTableSuffixRegex = new(
        @"_{3,}[0-9A-Fa-f]{8,}$",
        RegexOptions.Compiled);

    public static bool IsProbeOnly(string predicate)
    {
        var stripped = ProbeRegex.Replace(predicate, "").Trim();
        stripped = LogicalWordRegex.Replace(stripped, "").Trim();
        return stripped.Length == 0;
    }

    public static bool ConvertImplicitWrapsColumn(string predicate, ScanIdentity? identity = null)
    {
        var readUpTo = 0;
        foreach (Match match in ConvertImplicitRegex.Matches(predicate))
        {
            if (match.Index < readUpTo) continue;
            var openParen = match.Index + match.Length - 1;
            var args = ExtractBalancedArguments(predicate, openParen);
            if (args is null || IsColumnReference(args, identity))
                return true;
            readUpTo = openParen + args.Length + 1;
        }
        return false;
    }

    public static string? DetectNonSargablePattern(string predicate, ScanIdentity? identity = null, bool includeConvertImplicit = true)
    {
        if (CaseInPredicateRegex.IsMatch(predicate))
            return "CASE expression in predicate";

        if (includeConvertImplicit && ConvertImplicitWrapsColumn(predicate, identity))
            return "Implicit conversion (CONVERT_IMPLICIT)";

        var comparisons = new PredicateComparisons(predicate, identity);

        foreach (Match m in IsnullCoalesceRegex.Matches(predicate))
        {
            if (comparisons.IsFunctionOnColumnSide(m.Index))
                return "ISNULL/COALESCE wrapping column";
        }

        foreach (Match m in FunctionInPredicateRegex.Matches(predicate))
        {
            var funcName = m.Groups[1].Value.ToUpperInvariant();
            if (funcName != "CONVERT_IMPLICIT" && comparisons.IsFunctionOnColumnSide(m.Index))
                return $"Function call ({funcName}) on column";
        }

        if (LeadingWildcardLikeRegex.IsMatch(predicate))
            return "Leading wildcard LIKE pattern";

        return null;
    }

    public static ScanIdentity? BuildScanIdentity(PlanNodeInfo node)
    {
        if (string.IsNullOrEmpty(node.TableName)) return null;
        return new ScanIdentity(node.Alias, CleanTempTableName(node.TableName), node.IsTableVariable, CollectBareOuterReferences(node));
    }

    public static string CleanTempTableName(string name) =>
        name.StartsWith('#') ? TempTableSuffixRegex.Replace(name, "") : name;

    public static bool ReadsAnotherInput(string scalarString)
    {
        foreach (Match match in BracketedNameRegex.Matches(scalarString))
        {
            if (!match.Groups["name"].Success || match.Groups["call"].Success) continue;
            var name = match.Groups["name"].Value;
            if (name.StartsWith("[@", StringComparison.Ordinal) && !name.Contains("].[", StringComparison.Ordinal))
                continue;
            return true;
        }
        return false;
    }

    public static string MaskCommentsAndLiterals(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var chars = text.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var c = chars[i];
            if (c is '\'' or '"' or '[')
                i = SkipQuotedOrMaskLiteral(chars, i, c);
            else if (c == '-' && i + 1 < chars.Length && chars[i + 1] == '-')
                i = MaskLineComment(chars, i);
            else if (c == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
                i = MaskBlockComment(chars, i);
            else
                i++;
        }
        return new string(chars);
    }

    private static int SkipQuotedOrMaskLiteral(char[] chars, int start, char quote)
    {
        var close = quote == '[' ? ']' : quote;
        var end = start + 1;
        while (end < chars.Length)
        {
            if (chars[end] == close)
            {
                if (end + 1 < chars.Length && chars[end + 1] == close) { end += 2; continue; }
                break;
            }
            end++;
        }
        if (quote == '\'')
        {
            for (var k = start + 1; k < end && k < chars.Length; k++) chars[k] = ' ';
        }
        return end + 1;
    }

    private static int MaskLineComment(char[] chars, int start)
    {
        var i = start;
        while (i < chars.Length && chars[i] is not ('\n' or '\r')) chars[i++] = ' ';
        return i;
    }

    private static int MaskBlockComment(char[] chars, int start)
    {
        var i = start;
        var depth = 0;
        while (i < chars.Length)
        {
            if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '*') { depth++; chars[i++] = ' '; chars[i++] = ' '; continue; }
            if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/') { depth--; chars[i++] = ' '; chars[i++] = ' '; if (depth == 0) break; continue; }
            if (chars[i] is not ('\n' or '\r')) chars[i] = ' ';
            i++;
        }
        return i;
    }

    private static HashSet<string> CollectBareOuterReferences(PlanNodeInfo node)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var child = node;
        var ancestor = node.Parent;
        while (ancestor is not null)
        {
            if (ancestor.PhysicalOp == "Nested Loops"
                && !string.IsNullOrEmpty(ancestor.OuterReferences)
                && ancestor.Children.Count > 1
                && ancestor.Children[1] == child)
            {
                foreach (var r in ancestor.OuterReferences.Split(", ", StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!r.Contains('.')) names.Add(r);
                }
            }
            child = ancestor;
            ancestor = ancestor.Parent;
        }
        return names;
    }

    private static bool IsColumnReference(string text, ScanIdentity? identity)
    {
        if (identity is null)
            return ColumnReferenceRegex.IsMatch(text);

        var scan = identity.Value;
        foreach (Match match in BracketedNameRegex.Matches(text))
        {
            if (!match.Groups["name"].Success || match.Groups["call"].Success) continue;
            var name = match.Groups["name"].Value;
            if (FollowedByAsBracket(text, match.Index + match.Length)) continue;

            var parts = NamePartRegex.Matches(name);
            if (parts.Count >= 2)
            {
                var owner = StripBrackets(parts[^2].Value);
                if (PrecededByAs(text, match.Index))
                {
                    if (!string.IsNullOrEmpty(scan.Alias) && string.Equals(owner, scan.Alias, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else
                {
                    if (string.IsNullOrEmpty(scan.Alias) && !string.IsNullOrEmpty(scan.Table)
                        && string.Equals(CleanTempTableName(owner), scan.Table, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                continue;
            }

            if (name.StartsWith("[@", StringComparison.Ordinal)) continue;
            if (ExpressionColumnRegex.IsMatch(name)) continue;
            if (scan.IsTableVariable && string.IsNullOrEmpty(scan.Alias) && !scan.BareOuterReferences.Contains(StripBrackets(name)))
                return true;
        }
        return false;
    }

    private static bool FollowedByAsBracket(string text, int index) =>
        index >= 0 && index + 5 <= text.Length && text.AsSpan(index, 5).Equals(" as [", StringComparison.OrdinalIgnoreCase);

    private static bool PrecededByAs(string text, int index) =>
        index >= 4 && text.AsSpan(index - 4, 4).Equals(" as ", StringComparison.OrdinalIgnoreCase);

    private static string StripBrackets(string s) => s.Replace("[", "").Replace("]", "");

    private static string? ExtractBalancedArguments(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return text[(openParenIndex + 1)..i];
        }
        return null;
    }

    private sealed class PredicateComparisons(string predicate, ScanIdentity? identity)
    {
        private List<(int Start, int End)>? _logicalOperators;
        private readonly Dictionary<int, (string Text, Match Operator)> _comparisons = [];
        private readonly Dictionary<(int Start, bool BeforeOperator), bool> _sideHasColumn = [];

        public bool IsFunctionOnColumnSide(int functionIndex)
        {
            var (start, end) = ComparisonAround(functionIndex);
            if (!_comparisons.TryGetValue(start, out var comparison))
            {
                var text = predicate[start..end];
                comparison = (text, ComparisonOperatorRegex.Match(text));
                _comparisons.Add(start, comparison);
            }
            if (!comparison.Operator.Success) return true;

            var before = functionIndex - start < comparison.Operator.Index;
            if (!_sideHasColumn.TryGetValue((start, before), out var hasCol))
            {
                var side = before
                    ? comparison.Text[..comparison.Operator.Index]
                    : comparison.Text[(comparison.Operator.Index + comparison.Operator.Length)..];
                hasCol = IsColumnReference(side, identity);
                _sideHasColumn.Add((start, before), hasCol);
            }
            return hasCol;
        }

        private (int Start, int End) ComparisonAround(int position)
        {
            _logicalOperators ??= FindLogicalOperators(predicate);
            var low = 0;
            var high = _logicalOperators.Count;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (_logicalOperators[mid].End <= position) low = mid + 1;
                else high = mid;
            }
            var start = low > 0 ? _logicalOperators[low - 1].End : 0;
            var end = low < _logicalOperators.Count ? _logicalOperators[low].Start : predicate.Length;
            return (start, end);
        }

        private static List<(int Start, int End)> FindLogicalOperators(string predicate)
        {
            var ops = new List<(int, int)>();
            foreach (Match m in LogicalOperatorRegex.Matches(predicate))
            {
                if (m.Groups[1].Success) ops.Add((m.Index, m.Index + m.Length));
            }
            return ops;
        }
    }
}
