using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Features.Query;

namespace TsqlInspect.Features.Plans;

internal sealed record CollectedPlans(List<string> Plans, List<ResultSet> Results);

internal static class PlanCollector
{
    internal const string EstimatedParameterNote = "Estimated mode declares --param values as typed local variables. Estimates can differ from a parameter-sniffed plan, and the plan text can contain the supplied values.";

    public static async Task<CollectedPlans> CollectAsync(SqlSession session, string sql,
        IReadOnlyDictionary<string, object?> parameters, bool actual, int resultRows, CancellationToken ct)
    {
        var setting = actual ? "SET STATISTICS XML" : "SET SHOWPLAN_XML";
        var batches = SqlText.SplitBatches(sql);
        IReadOnlyDictionary<string, object?>? bindings = parameters;
        if (!actual && parameters.Count > 0)
        {
            // A parameterized SqlCommand is an RPC. SHOWPLAN_XML does not return the inner RPC's plan.
            // Send a text batch with typed locals so SQL Server compiles the user's statements.
            using var bound = session.CreateCommand("", parameters);
            var declarations = bound.Parameters.Cast<SqlParameter>()
                .ToDictionary(p => p.ParameterName, DeclareParameter);
            for (var i = 0; i < batches.Count; i++)
            {
                var used = SqlText.Tokenize(batches[i]).Where(t => t.TokenType == TSqlTokenType.Variable)
                    .Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var prefix = string.Join("\n", declarations.Where(p => used.Contains(p.Key)).Select(p => p.Value));
                if (prefix.Length > 0) batches[i] = prefix + "\n" + batches[i];
            }
            bindings = null;
        }
        var exec = await BatchExecutor.ExecuteAsync(session, batches, bindings, actual ? resultRows : null, ct,
            beforeBatches: setting + " ON", afterBatches: setting + " OFF");
        var plans = new List<string>();
        var results = new List<ResultSet>();
        foreach (var rs in exec.Batches.SelectMany(batch => batch.ResultSets))
        {
            if (PlanOutput.IsPlanResultSet(rs)) plans.AddRange(PlanOutput.PlansIn(rs));
            else if (actual) results.Add(rs);
        }
        return new CollectedPlans(plans, results);
    }

    private static string DeclareParameter(SqlParameter parameter)
    {
        var name = parameter.ParameterName;
        var tokens = SqlText.Tokenize(name);
        if (tokens.Count < 1 || tokens[0].TokenType != TSqlTokenType.Variable || tokens[0].Text != name)
            throw CliException.InvalidArgument($"Invalid SQL parameter name '{name}'.");

        var value = parameter.Value;
        var type = parameter.SqlDbType.ToString().ToLowerInvariant();
        switch (parameter.SqlDbType)
        {
            case SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.Char or SqlDbType.NChar or SqlDbType.VarBinary:
                type += parameter.Size < 0 ? "(max)" : $"({Math.Max(parameter.Size, 1)})";
                break;
            case SqlDbType.Decimal:
                var number = value is decimal d ? new SqlDecimal(d) : SqlDecimal.Null;
                var precision = parameter.Precision > 0 ? parameter.Precision : number.Precision;
                type += $"({precision},{parameter.Scale})";
                break;
        }
        var literal = value switch
        {
            null or DBNull => "NULL",
            byte[] bytes => "0x" + Convert.ToHexString(bytes),
            bool flag => flag ? "1" : "0",
            DateTime date => "'" + date.ToString(parameter.SqlDbType == SqlDbType.DateTime ? "yyyy-MM-ddTHH:mm:ss.fff" : "yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "'",
            DateTimeOffset date => "'" + date.ToString("O", CultureInfo.InvariantCulture) + "'",
            TimeSpan time => "'" + time.ToString("c", CultureInfo.InvariantCulture) + "'",
            _ => "N'" + Convert.ToString(value, CultureInfo.InvariantCulture)!.Replace("'", "''") + "'",
        };
        return $"DECLARE {name} {type} = {literal};";
    }
}
