using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;

namespace TsqlInspect.Features.Tuning;

/// <summary>
/// Static checks of a module definition (procedure / function / trigger) using Microsoft.SqlServer.TransactSql.ScriptDom.
/// </summary>
public static class CodeSmells
{
    /// <summary>XML / spatial / CLR type methods and other dotted calls that are not user-defined scalar functions.</summary>
    private static readonly HashSet<string> NotFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "query", "nodes", "exist", "modify",
        "STAsText", "STDistance", "STIntersects",
        "ToString", "GetAncestor", "GetLevel", "IsDescendantOf",
        "NEXTVAL", "Parse",
    };

    /// <summary>Built-in scalar functions that prevent index seeks when wrapping a column in WHERE / ON predicates.</summary>
    private static readonly HashSet<string> NonSargableFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ISNULL", "YEAR", "MONTH", "DAY", "UPPER", "LOWER", "LTRIM", "RTRIM", "TRIM",
        "SUBSTRING", "LEN", "DATALENGTH", "ABS", "FLOOR", "CEILING", "ROUND", "REPLACE",
        "DATEPART", "DATENAME", "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATETRUNC", "EOMONTH",
        "CHARINDEX", "PATINDEX", "REVERSE", "STUFF", "FORMAT", "CONCAT", "CONCAT_WS",
    };

    public sealed record ParseDiagnostic(int Line, int Column, int Number, string Message);

    public static List<Finding> Analyze(string definition, string? database = null, string? objectName = null) =>
        AnalyzeWithDiagnostics(definition, database, objectName).Findings;

    public static (List<Finding> Findings, List<ParseDiagnostic> ParseErrors) AnalyzeWithDiagnostics(
        string definition,
        string? database = null,
        string? objectName = null)
    {
        var list = new List<Finding>();
        var parseDiagnostics = new List<ParseDiagnostic>();
        if (string.IsNullOrWhiteSpace(definition)) return (list, parseDiagnostics);

        TSqlFragment? fragment;
        IList<ParseError> errors;
        using (var reader = new StringReader(definition))
        {
            fragment = SqlText.CreateParser().Parse(reader, out errors);
        }
        if ((fragment is not TSqlScript script || script.Batches.Count == 0) && errors.Count > 0)
        {
            using var fallbackReader = new StringReader(definition);
            var fallback = new TSql180Parser(initialQuotedIdentifiers: false).Parse(fallbackReader, out var fallbackErrors);
            if (fallbackErrors.Count < errors.Count)
            {
                fragment = fallback;
                errors = fallbackErrors;
            }
        }
        foreach (var e in errors)
            parseDiagnostics.Add(new ParseDiagnostic(e.Line, e.Column, e.Number, e.Message));

        if (fragment is null) return (list, parseDiagnostics);

        var lines = LineStarts(definition);
        var visitor = new SmellVisitor(definition, lines, database, objectName, list);
        fragment.Accept(visitor);

        if (visitor.IsProcedure && !visitor.HasSetNoCountOn)
            list.Add(new Finding("code-missing-set-nocount").At("database", database).At("object", objectName).At("line", 1));

        return (list, parseDiagnostics);
    }

    /// <summary>Extracts non-temp, non-variable table names referenced in a SQL script via ScriptDom AST.</summary>
    public static List<string> ExtractReferencedTables(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return [];
        TSqlFragment? fragment;
        using (var reader = new StringReader(sql))
            fragment = SqlText.CreateParser().Parse(reader, out _);
        if (fragment is null) return [];

        var visitor = new TableReferenceVisitor();
        fragment.Accept(visitor);
        return [.. visitor.Tables.Where(t => !visitor.IsCte(t)).OrderBy(t => t, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Replaces comments and string literal contents with spaces using ScriptDom lexing, keeping line breaks and positions.</summary>
    public static string Mask(string sql)
    {
        var sb = new StringBuilder(sql);
        foreach (var token in SqlText.Tokenize(sql))
        {
            if (token.TokenType == TSqlTokenType.EndOfFile) break;

            var start = token.Offset;
            var end = Math.Min(sb.Length, start + token.Text.Length);

            if (token.TokenType is TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
            {
                for (var i = start; i < end; i++) Blank(i);
            }
            else if (token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral)
            {
                // Keep the quotes (and N prefix) so LIKE '%...' stays recognizable, but blank the contents except a leading %.
                var quoteStart = token.Text.IndexOf('\'');
                if (quoteStart < 0) continue;
                var innerStart = start + quoteStart + 1;
                var innerEnd = end > innerStart && sb[end - 1] == '\'' ? end - 1 : end;
                var first = true;
                for (var i = innerStart; i < innerEnd; i++)
                {
                    if (!(first && sb[i] == '%')) Blank(i);
                    first = false;
                }
            }
        }
        return sb.ToString();

        void Blank(int at)
        {
            if (at < sb.Length && sb[at] is not ('\n' or '\r')) sb[at] = ' ';
        }
    }

    public static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') starts.Add(i + 1);
        }
        return starts;
    }

    /// <summary>1-based line of a character offset.</summary>
    public static int LineOf(List<int> lineStarts, int offset)
    {
        var idx = lineStarts.BinarySearch(offset);
        return (idx >= 0 ? idx : ~idx - 1) + 1;
    }

    /// <summary>1-based line of a character offset in <paramref name="text"/>.</summary>
    public static int LineOf(string text, int offset) => LineOf(LineStarts(text), Math.Clamp(offset, 0, text.Length));

    private static string LineText(string text, List<int> starts, int line)
    {
        if (line < 1 || line > starts.Count) return "";
        var start = starts[line - 1];
        var end = line < starts.Count ? starts[line] : text.Length;
        return text[start..end].Trim();
    }

    private sealed class SmellVisitor(
        string definition,
        List<int> lines,
        string? database,
        string? objectName,
        List<Finding> findings) : TSqlFragmentVisitor
    {
        private readonly HashSet<(string, int)> _seen = [];
        private readonly HashSet<SelectStarExpression> _existsSelectStars = [];
        private PredicateVisitor? _predicateVisitor;
        private CountSubqueryVisitor? _countSubqueryVisitor;

        public bool IsProcedure { get; private set; }
        public bool HasSetNoCountOn { get; private set; }

        private void Report(string ruleId, TSqlFragment node)
        {
            var line = node.StartLine;
            if (line < 1 || !_seen.Add((ruleId, line))) return;
            findings.Add(new Finding(ruleId)
                .At("database", database)
                .At("object", objectName)
                .At("line", line)
                .WithEvidence(LineText(definition, lines, line)));
        }

        public override void Visit(ProcedureStatementBodyBase node) => IsProcedure = true;

        public override void Visit(PredicateSetStatement node)
        {
            if (node.IsOn && node.Options.HasFlag(SetOptions.NoCount))
                HasSetNoCountOn = true;
        }

        public override void Visit(DeclareCursorStatement node) => Report("code-cursor", node);

        public override void Visit(WhileStatement node) => Report("code-while-loop", node);

        public override void Visit(DeclareTableVariableStatement node) => Report("code-table-variable", node);

        public override void Visit(TableHint node)
        {
            if (node.HintKind is TableHintKind.NoLock or TableHintKind.ReadUncommitted)
                Report("code-nolock", node);
        }

        public override void Visit(SetTransactionIsolationLevelStatement node)
        {
            if (node.Level == IsolationLevel.ReadUncommitted)
                Report("code-nolock", node);
        }

        public override void Visit(ExistsPredicate node)
        {
            MarkExistsSelectStars(node.Subquery?.QueryExpression);
        }

        private void MarkExistsSelectStars(QueryExpression? expr)
        {
            switch (expr)
            {
                case QuerySpecification qs:
                    foreach (var star in qs.SelectElements.OfType<SelectStarExpression>())
                        _existsSelectStars.Add(star);
                    break;
                case QueryParenthesisExpression paren:
                    MarkExistsSelectStars(paren.QueryExpression);
                    break;
                case BinaryQueryExpression bin:
                    MarkExistsSelectStars(bin.FirstQueryExpression);
                    MarkExistsSelectStars(bin.SecondQueryExpression);
                    break;
            }
        }

        public override void Visit(SelectStarExpression node)
        {
            if (!_existsSelectStars.Contains(node))
                Report("code-select-star", node);
        }

        public override void Visit(WhereClause node)
        {
            if (node.SearchCondition is not null)
                node.SearchCondition.Accept(_predicateVisitor ??= new PredicateVisitor(Report));
        }

        public override void Visit(QualifiedJoin node)
        {
            if (node.SearchCondition is not null)
                node.SearchCondition.Accept(_predicateVisitor ??= new PredicateVisitor(Report));
        }

        public override void Visit(LikePredicate node)
        {
            if (StartsWithWildcard(node.SecondExpression))
                Report("code-leading-wildcard", node);
        }

        private static bool StartsWithWildcard(ScalarExpression? expr) => expr switch
        {
            StringLiteral lit => lit.Value.StartsWith('%'),
            ParenthesisExpression paren => StartsWithWildcard(paren.Expression),
            BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } bin => StartsWithWildcard(bin.FirstExpression),
            _ => false,
        };

        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget && !NotFunctions.Contains(node.FunctionName.Value))
                Report("code-scalar-udf", node);
        }

        public override void Visit(ExecuteStatement node)
        {
            var entity = node.ExecuteSpecification?.ExecutableEntity;
            if (entity is ExecutableStringList)
            {
                Report("code-dynamic-sql", node);
            }
            else if (entity is ExecutableProcedureReference procRef
                && string.Equals(procRef.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value,
                    "sp_executesql", StringComparison.OrdinalIgnoreCase))
            {
                Report("code-dynamic-sql", node);
            }
        }

        public override void Visit(OptimizerHint node)
        {
            if (node.HintKind == OptimizerHintKind.Recompile)
                Report("code-recompile-hint", node);
        }

        public override void Visit(ProcedureOption node)
        {
            if (node.OptionKind == ProcedureOptionKind.Recompile)
                Report("code-recompile-hint", node);
        }

        public override void Visit(ExecuteOption node)
        {
            if (node.OptionKind == ExecuteOptionKind.Recompile)
                Report("code-recompile-hint", node);
        }

        public override void Visit(IfStatement node)
        {
            if (node.Predicate is null) return;
            var check = _countSubqueryVisitor ??= new CountSubqueryVisitor();
            check.Reset();
            node.Predicate.Accept(check);
            if (check.Found) Report("code-count-for-existence", node);
        }

        public override void Visit(InPredicate node)
        {
            if (node.NotDefined && node.Subquery is not null)
                Report("code-not-in-subquery", node);
        }

        public override void Visit(BinaryQueryExpression node)
        {
            if (node.BinaryQueryExpressionType == BinaryQueryExpressionType.Union && !node.All)
                Report("code-union-without-all", node);
        }

        public override void Visit(OrderByClause node)
        {
            foreach (var elem in node.OrderByElements)
            {
                if (elem.Expression is IntegerLiteral)
                {
                    Report("code-order-by-ordinal", elem);
                    break;
                }
            }
        }

        public override void Visit(SelectStatement node)
        {
            var intoName = node.Into?.BaseIdentifier?.Value;
            if (!string.IsNullOrEmpty(intoName) && !intoName.StartsWith('#'))
                Report("code-select-into-permanent", node.Into!);
        }

        public override void Visit(DeleteSpecification node)
        {
            if (node.WhereClause is null && node.TopRowFilter is null && !HasJoin(node.FromClause) && IsPermanentTarget(node.Target, node.FromClause))
                Report("code-delete-update-no-where", node);
        }

        public override void Visit(UpdateSpecification node)
        {
            if (node.WhereClause is null && node.TopRowFilter is null && !HasJoin(node.FromClause) && IsPermanentTarget(node.Target, node.FromClause))
                Report("code-delete-update-no-where", node);
        }

        private static bool HasJoin(FromClause? from) =>
            from is not null && from.TableReferences.Any(ContainsJoin);

        private static bool ContainsJoin(TableReference? tr) => tr switch
        {
            JoinTableReference => true,
            JoinParenthesisTableReference p => ContainsJoin(p.Join),
            _ => false,
        };

        private static bool IsPermanentTarget(TableReference? target, FromClause? from)
        {
            if (target is VariableTableReference) return false;
            if (target is not NamedTableReference named) return false;
            var baseName = named.SchemaObject?.BaseIdentifier?.Value;
            if (string.IsNullOrEmpty(baseName) || baseName.StartsWith('#')) return false;

            // If target is an alias defined in FROM (e.g. UPDATE t SET ... FROM #Temp t), resolve the underlying table reference.
            if (named.SchemaObject?.SchemaIdentifier is null && from is not null)
            {
                foreach (var tr in from.TableReferences)
                {
                    if (tr is TableReferenceWithAlias aliased
                        && string.Equals(aliased.Alias?.Value, baseName, StringComparison.OrdinalIgnoreCase))
                    {
                        return tr switch
                        {
                            VariableTableReference => false,
                            NamedTableReference n => n.SchemaObject?.BaseIdentifier?.Value is { Length: > 0 } realName && !realName.StartsWith('#'),
                            _ => false,
                        };
                    }
                }
            }
            return true;
        }
    }

    private sealed class PredicateVisitor(Action<string, TSqlFragment> report) : TSqlFragmentVisitor
    {
        private readonly ColumnDetector _detector = new();

        // Do not descend into subqueries; their own WHERE / ON clauses are visited by the outer SmellVisitor.
        public override void ExplicitVisit(ScalarSubquery node) { }
        public override void ExplicitVisit(QuerySpecification node) { }
        public override void ExplicitVisit(BinaryQueryExpression node) { }
        public override void ExplicitVisit(ExistsPredicate node) { }

        public override void Visit(BooleanBinaryExpression node)
        {
            if (node.BinaryExpressionType == BooleanBinaryExpressionType.Or
                && IsCatchAllOr(node.FirstExpression, node.SecondExpression))
            {
                report("code-catch-all-predicate", node);
            }
        }

        private static bool IsCatchAllOr(BooleanExpression? left, BooleanExpression? right)
        {
            if (TryGetNullCheckedVariable(left, out var v1) && ReferencesVariableAndColumn(right, v1)) return true;
            if (TryGetNullCheckedVariable(right, out var v2) && ReferencesVariableAndColumn(left, v2)) return true;
            return false;
        }

        private static bool TryGetNullCheckedVariable(BooleanExpression? expr, out string varName)
        {
            while (expr is BooleanParenthesisExpression p) expr = p.Expression;
            if (expr is BooleanIsNullExpression { IsNot: false, Expression: VariableReference vr })
            {
                varName = vr.Name;
                return true;
            }
            varName = "";
            return false;
        }

        private static bool ReferencesVariableAndColumn(BooleanExpression? expr, string varName)
        {
            while (expr is BooleanParenthesisExpression p) expr = p.Expression;
            if (expr is BooleanComparisonExpression cmp)
            {
                return (cmp.FirstExpression is ColumnReferenceExpression && cmp.SecondExpression is VariableReference v1 && v1.Name.Equals(varName, StringComparison.OrdinalIgnoreCase))
                    || (cmp.SecondExpression is ColumnReferenceExpression && cmp.FirstExpression is VariableReference v2 && v2.Name.Equals(varName, StringComparison.OrdinalIgnoreCase));
            }
            if (expr is LikePredicate like)
            {
                return like.FirstExpression is ColumnReferenceExpression
                    && ContainsVariable(like.SecondExpression, varName);
            }
            return false;
        }

        private static bool ContainsVariable(ScalarExpression? expr, string varName) => expr switch
        {
            VariableReference vr => vr.Name.Equals(varName, StringComparison.OrdinalIgnoreCase),
            ParenthesisExpression p => ContainsVariable(p.Expression, varName),
            BinaryExpression b => ContainsVariable(b.FirstExpression, varName) || ContainsVariable(b.SecondExpression, varName),
            _ => false,
        };

        public override void Visit(CastCall node)
        {
            if (ContainsColumn(node.Parameter)) report("code-non-sargable", node);
        }

        public override void Visit(ConvertCall node)
        {
            if (ContainsColumn(node.Parameter)) report("code-non-sargable", node);
        }

        public override void Visit(TryCastCall node)
        {
            if (ContainsColumn(node.Parameter)) report("code-non-sargable", node);
        }

        public override void Visit(TryConvertCall node)
        {
            if (ContainsColumn(node.Parameter)) report("code-non-sargable", node);
        }

        public override void Visit(CoalesceExpression node)
        {
            if (node.Expressions.Any(ContainsColumn)) report("code-non-sargable", node);
        }

        public override void Visit(LeftFunctionCall node)
        {
            if (node.Parameters.Any(ContainsColumn)) report("code-non-sargable", node);
        }

        public override void Visit(RightFunctionCall node)
        {
            if (node.Parameters.Any(ContainsColumn)) report("code-non-sargable", node);
        }

        public override void Visit(NullIfExpression node)
        {
            if (ContainsColumn(node.FirstExpression) || ContainsColumn(node.SecondExpression))
                report("code-non-sargable", node);
        }

        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is null
                && NonSargableFunctions.Contains(node.FunctionName.Value)
                && node.Parameters.Any(ContainsColumn))
            {
                report("code-non-sargable", node);
            }
        }

        private bool ContainsColumn(TSqlFragment? fragment)
        {
            if (fragment is null) return false;
            _detector.Reset();
            fragment.Accept(_detector);
            return _detector.Found;
        }
    }

    private sealed class ColumnDetector : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public void Reset() => Found = false;

        public override void ExplicitVisit(QuerySpecification node) { }
        public override void ExplicitVisit(BinaryQueryExpression node) { }

        public override void Visit(ColumnReferenceExpression node) => Found = true;
    }

    private sealed class CountSubqueryVisitor : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public void Reset() => Found = false;

        public override void Visit(ScalarSubquery node)
        {
            if (node.QueryExpression is QuerySpecification qs
                && qs.SelectElements.OfType<SelectScalarExpression>().Any(e =>
                    e.Expression is FunctionCall fc
                    && fc.CallTarget is null
                    && (fc.FunctionName.Value.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                        || fc.FunctionName.Value.Equals("COUNT_BIG", StringComparison.OrdinalIgnoreCase))))
            {
                Found = true;
            }
        }
    }

    private sealed class TableReferenceVisitor : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsCte(string tableName) => ObjectName.SplitParts(tableName) is [var name] && _cteNames.Contains(name);

        public override void Visit(CommonTableExpression node)
        {
            if (node.ExpressionName?.Value is { Length: > 0 } cte) _cteNames.Add(cte);
        }

        public override void Visit(NamedTableReference node)
        {
            var obj = node.SchemaObject;
            var baseName = obj?.BaseIdentifier?.Value;
            if (string.IsNullOrWhiteSpace(baseName) || baseName.StartsWith('#')) return;
            Tables.Add(string.Join('.', obj!.Identifiers.Select(id =>
                id.QuoteType == QuoteType.NotQuoted ? id.Value : SqlText.Quote(id.Value))));
        }
    }
}
