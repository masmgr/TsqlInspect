using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Features.Plans;

namespace TsqlInspect.Tests;

public class PlanDiffAndSpecTests
{
    [Fact]
    public void CachedPlans_OnlyUseSqlTopForBoundedRequests()
    {
        Assert.DoesNotContain("TOP", PlanCommands.CachedSql(null), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TOP (@top)", PlanCommands.CachedSql(1));
    }

    [Fact]
    public void PlanDiffer_NormalizesNumericEvidence_And_AlignsByQueryHash()
    {
        static JsonObject MakeAnalysis(params (string Hash, double Cost, string Evidence)[] stmts)
        {
            var stmtArr = new JsonArray();
            var issuesArr = new JsonArray();
            for (var i = 0; i < stmts.Length; i++)
            {
                stmtArr.Add(new JsonObject
                {
                    ["statementId"] = i + 1,
                    ["queryHash"] = stmts[i].Hash,
                    ["queryPlanHash"] = "0xAA",
                    ["estimatedCost"] = stmts[i].Cost,
                    ["tree"] = new JsonArray { $"#0 Select cost={stmts[i].Cost}" },
                });
                issuesArr.Add(new JsonObject
                {
                    ["severity"] = "medium",
                    ["kind"] = "udf_execution",
                    ["statementId"] = i + 1,
                    ["data"] = new JsonObject { ["object"] = "dbo.Orders", ["evidence"] = stmts[i].Evidence },
                });
            }
            return new JsonObject { ["kind"] = "actual", ["statements"] = stmtArr, ["issues"] = issuesArr };
        }

        // Statements reordered + minor numeric shift in evidence (120ms -> 115ms).
        var before = MakeAnalysis(("0x01", 10.0, "UDF 120ms elapsed"), ("0x02", 20.0, "UDF 50ms elapsed"));
        var after = MakeAnalysis(("0x02", 20.0, "UDF 48ms elapsed"), ("0x01", 5.0, "UDF 115ms elapsed"));

        var diff = PlanDiffer.Diff(before, after);
        Assert.Empty(diff["findings"]!["resolved"]!.AsArray());
        Assert.Empty(diff["findings"]!["introduced"]!.AsArray());
        Assert.Equal(2, diff["findings"]!["unchanged"]!.AsArray().Count);

        var s0 = diff["statements"]![0]!.AsObject();
        // Before[0] (0x01, cost 10) aligned with After[1] (0x01, cost 5).
        Assert.Equal(10.0, s0["metrics"]!["beforeEstimatedCost"]!.GetValue<double>());
        Assert.Equal(5.0, s0["metrics"]!["afterEstimatedCost"]!.GetValue<double>());
    }

    [Fact]
    public void PlanCommands_IsLivePlanSpec()
    {
        Assert.True(PlanCommands.IsLivePlanSpec("qs:123"));
        Assert.True(PlanCommands.IsLivePlanSpec("QS:456"));
        Assert.True(PlanCommands.IsLivePlanSpec("cache:0x0500"));
        Assert.False(PlanCommands.IsLivePlanSpec("before.sqlplan"));
        Assert.False(PlanCommands.IsLivePlanSpec(@"C:\temp\plan.sqlplan"));
    }

    [Fact]
    public void PlanCommands_ParsePlanSpec_ValidatesBeforeConnect()
    {
        var qs = PlanCommands.ParsePlanSpec("qs:123", "--before");
        Assert.Equal("qs", qs.Kind);
        Assert.Equal(123L, qs.QueryStorePlanId);
        Assert.True(qs.NeedsConnection);

        var cache = PlanCommands.ParsePlanSpec("cache:0x0500:10:20", "--after");
        Assert.Equal("cache", cache.Kind);
        Assert.Equal(10, cache.StartOffset);
        Assert.Equal(20, cache.EndOffset);

        Assert.Throws<CliException>(() => PlanCommands.ParsePlanSpec("qs:abc", "--before"));
        Assert.Throws<CliException>(() => PlanCommands.ParsePlanSpec("qs:0", "--before"));
        Assert.Throws<CliException>(() => PlanCommands.ParsePlanSpec("cache:not-hex", "--before"));
        Assert.Throws<CliException>(() => PlanCommands.ParsePlanSpec("cache:0x0500:10", "--before"));
    }
}
