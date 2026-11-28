using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.Tuning;
using TsqlInspect.Output;

namespace TsqlInspect.Tests;

public class OutputContractTests
{
    [Theory]
    [InlineData(300, "permissionDenied")]
    [InlineData(-2, "timeout")]
    [InlineData(208, "error")]
    public void TableDiagnosticFailureHasMachineReadableCoverage(int number, string expected)
    {
        var ctx = new CommandContext(CommandTree.Build().Parse("tune query --sql test"), "tune query");
        TuneQueryCommand.RecordTableError(ctx, number, "diagnostic failed");
        var data = new JsonObject { ["coverage"] = ctx.Coverage.ToJson() };
        var envelope = Handler.Success(ctx, data);
        Assert.Equal("partial", envelope["meta"]!["completeness"]!.GetValue<string>());
        Assert.Equal(expected, data["coverage"]!["tables"]!["status"]!.GetValue<string>());
        Assert.Null(data["coverage"]!["tables"]!["absenceMeaning"]);
    }

    [Fact]
    public void CacheFindingsLinkToStatementsThroughRank()
    {
        var ctx = new CommandContext(CommandTree.Build().Parse("tune cache"), "tune cache");
        var data = new JsonObject();
        TuneCacheCommand.AddStatementResults(ctx, data, [
            (new JsonObject { ["rank"] = 1 }, []),
            (new JsonObject { ["rank"] = 2 }, [new Finding("cache-long-running")]),
        ]);
        var finding = Assert.Single(data["findings"]!.AsArray())!;
        Assert.Equal(2, finding["target"]!["rank"]!.GetValue<int>());
        Assert.Empty(data["statements"]![0]!["findingIds"]!.AsArray());
        Assert.Equal(finding["id"]!.GetValue<string>(), Assert.Single(data["statements"]![1]!["findingIds"]!.AsArray())!.GetValue<string>());
        Assert.Equal(1, data["summary"]!["total"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("--unknown-option")]
    [InlineData("tune")]
    [InlineData("connect test")]
    public async Task InvalidArgumentsShareFailureEnvelope(string arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(CliRunner).Assembly.Location);
        foreach (var arg in arguments.Split(' ')) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        var json = JsonNode.Parse(output)!;
        Assert.Equal(1, process.ExitCode);
        Assert.False(json["ok"]!.GetValue<bool>());
        Assert.Equal(ErrorCodes.InvalidArgument, json["error"]!["code"]!.GetValue<string>());
        Assert.False(json["error"]!["retryable"]!.GetValue<bool>());
        Assert.Equal(Handler.SchemaVersion, json["meta"]!["schemaVersion"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(18456, false)]
    [InlineData(-2, true)]
    [InlineData(10054, true)]
    public void SqlRetryabilityDependsOnCause(int number, bool expected)
    {
        Assert.Equal(expected, Handler.IsRetryableSql(number));
        Assert.False(Handler.ToError(new CliException(ErrorCodes.ConnectionFailed, "Invalid settings"))["retryable"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("tune query --sql test", false, true, "compile")]
    [InlineData("tune query --sql test --mode actual", true, true, "execute")]
    [InlineData("tune lint --file test.sql", false, false, "existingData")]
    [InlineData("tune lint --object dbo.P", true, true, "metadata")]
    [InlineData("plan diff --before a --after b", false, false, "existingData")]
    [InlineData("plan diff --before a --after qs:1", true, true, "existingData")]
    public void FollowUpMatchesDocumentedExecution(string command, bool usesOverride, bool connects, string mode)
    {
        var argv = NextActions.SplitArgs(command);
        var parsed = CommandTree.Build().Parse(argv.ToArray(), CommandTree.ParserConfig);
        var help = HelpBuilder.DescribeCommand(parsed.CommandResult.Command);
        var expected = usesOverride ? help["executionOverride"]! : help;
        var action = NextActions.FromArgv(argv).ToJson();
        Assert.Equal(connects, action["requiresConnection"]!.GetValue<bool>());
        Assert.Equal(mode, action["execution"]!["mode"]!.GetValue<string>());
        Assert.Equal(mode == "execute", action["execution"]!["executesUserSql"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(expected["requiresConnection"], action["requiresConnection"]));
        Assert.True(JsonNode.DeepEquals(expected["execution"], action["execution"]));
    }

    [Fact]
    public void PlanOutput_Combine_EmitsUnifiedFindingsWithPlanIndexAndEvidenceLevel()
    {
        var estimated = new JsonObject
        {
            ["kind"] = "estimated",
            ["statements"] = new JsonArray(),
            ["issues"] = new JsonArray
            {
                new JsonObject
                {
                    ["severity"] = "medium",
                    ["kind"] = "bare_scan",
                    ["statementId"] = 1,
                    ["nodeId"] = 3,
                    ["message"] = "Full scan on dbo.Orders",
                    ["data"] = new JsonObject { ["object"] = "dbo.Orders", ["estimatedRows"] = 50000.0 },
                },
            },
        };
        var actual = new JsonObject
        {
            ["kind"] = "actual",
            ["statements"] = new JsonArray(),
            ["issues"] = new JsonArray
            {
                new JsonObject
                {
                    ["severity"] = "medium",
                    ["kind"] = "implicit_conversion",
                    ["statementId"] = 2,
                    ["nodeId"] = 5,
                    ["message"] = "CONVERT_IMPLICIT",
                    ["data"] = new JsonObject { ["object"] = "dbo.Customers" },
                },
            },
        };

        var combined = PlanOutput.Combine([estimated, actual], includeRules: true, database: "Sales");
        Assert.Null(combined["issues"]);
        Assert.Null(combined["issueCount"]);
        Assert.Equal(2, combined["planCount"]!.GetValue<int>());
        Assert.Equal(2, combined["summary"]!["total"]!.GetValue<int>());

        var findings = combined["findings"]!.AsArray();
        Assert.Equal(2, findings.Count);

        // Priority-sorted: plan-implicit-conversion (50, medium) before plan-bare-scan (100, low).
        var f0 = findings[0]!.AsObject();
        Assert.Equal("plan-implicit-conversion", f0["id"]!.GetValue<string>());
        Assert.Equal("medium", f0["severity"]!.GetValue<string>());
        Assert.Equal(1, f0["target"]!["planIndex"]!.GetValue<int>());
        Assert.Equal("Sales", f0["target"]!["database"]!.GetValue<string>());
        Assert.Equal(EvidenceLevels.RuntimeObserved, f0["evidenceLevel"]!.GetValue<string>());
        Assert.Equal(RuntimeImpacts.Measured, f0["runtimeImpact"]!.GetValue<string>());
        Assert.Contains("plan:node:5", f0["evidenceRefs"]!.AsArray().Select(x => x!.GetValue<string>()));

        var f1 = findings[1]!.AsObject();
        Assert.Equal("plan-bare-scan", f1["id"]!.GetValue<string>());
        Assert.Equal("low", f1["severity"]!.GetValue<string>()); // consistent with RuleCatalog priority 100
        Assert.Equal(0, f1["target"]!["planIndex"]!.GetValue<int>());
        Assert.Equal(EvidenceLevels.PlanObserved, f1["evidenceLevel"]!.GetValue<string>());
        Assert.Equal(RuntimeImpacts.EstimatedOnly, f1["runtimeImpact"]!.GetValue<string>());

        // Rules dictionary includes verification/caveats/alternatives for plan-implicit-conversion.
        var rule = combined["rules"]!["plan-implicit-conversion"]!.AsObject();
        Assert.NotNull(rule["verification"]);
        Assert.NotNull(rule["caveats"]);
        Assert.NotNull(rule["alternatives"]);
    }

    [Fact]
    public void NextAction_HandlesSpecialCharactersAndDatabaseScoping()
    {
        var action = NextActions.TuneTable("dbo.Order$Items", "My \"Prod\" DB");
        Assert.Equal(["tune", "table", "dbo.Order$Items", "-d", "My \"Prod\" DB"], action.Argv);
        Assert.Contains("'dbo.Order$Items'", action.Command);
        Assert.Contains("'My \"Prod\" DB'", action.Command);
        Assert.Equal("metadata", action.Execution.Mode);
        Assert.False(action.Execution.ExecutesUserSql);

        var parsed = NextActions.FromCommandString("tsqlinspect querystore query 42", "Sales");
        Assert.Equal(["querystore", "query", "42", "-d", "Sales"], parsed.Argv);
        Assert.Equal("tsqlinspect querystore query 42 -d Sales", parsed.Command);

        // Single quotes survive both Finding template resolution and SplitArgs round-trip.
        var f = new Finding("duplicate-indexes").At("database", "O'Brien DB").At("object", "dbo.O'Orders");
        var resolved = Assert.Single(f.NextActionList(), a => a.Id == "inspect-table-tuning");
        Assert.Equal(["tune", "table", "dbo.O'Orders", "-d", "O'Brien DB"], resolved.Argv);
        Assert.Equal(["tsqlinspect", "tune", "table", "dbo.O'Orders", "-d", "O'Brien DB"], NextActions.SplitArgs(resolved.Command));
    }

    [Fact]
    public void TuneProc_FinalizeStatements_DeduplicatesStatementKeysAndSkipsEvictedCachePlanHandle()
    {
        var st1 = new TuneProcCommand.ProcStatement(10, 50, "0x01DEAD", 101L,
            new JsonObject { ["source"] = "both", ["plan"] = new JsonObject { ["source"] = "querystore", ["planId"] = 501L } },
            [new Finding("plan-scan")], 100, 100)
        {
            CachePlanFailed = true,
            QueryStorePlanId = 501L,
        };
        var st2 = new TuneProcCommand.ProcStatement(10, 50, null, 102L,
            new JsonObject { ["source"] = "querystore" },
            [new Finding("qs-plan-variation")], 50, 50);

        var allFindings = new List<Finding>();
        var arr = TuneProcCommand.FinalizeStatements([st1, st2], "dbo.usp_Dup", "Sales", allFindings);

        // Duplicate offset gets disambiguated with :q<queryId>.
        Assert.Equal("offset:10:50", arr[0]!["statementKey"]!.GetValue<string>());
        Assert.Equal("offset:10:50:q102", arr[1]!["statementKey"]!.GetValue<string>());

        // Evicted cache planHandle is omitted from next; QS fallback plan is used instead.
        var st1Next = arr[0]!["next"]!.AsArray().Select(n => n!["command"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain(st1Next, c => c.Contains("0x01DEAD"));
        Assert.Contains("tsqlinspect querystore plan 501 --no-operators -d Sales", st1Next);
        Assert.Contains("tsqlinspect querystore plan 501 --no-operators -d Sales", allFindings[0].NextCommands());
    }

    [Fact]
    public void TuneProc_FinalizeStatements_EmitsRankStatementKeyOffsetsAndStructuredNext()
    {
        var cacheRows = new List<Row>
        {
            new()
            {
                ["plan_handle"] = "0x0500AABB",
                ["statement_start_offset"] = 120,
                ["statement_end_offset"] = 480,
                ["execution_count"] = 10L,
                ["total_cpu_ms"] = 250.0,
                ["total_duration_ms"] = 500.0,
                ["total_logical_reads"] = 1000L,
                ["statement_text"] = "SELECT * FROM dbo.Orders",
            },
        };
        var qsRows = new List<Row>
        {
            new()
            {
                ["query_id"] = 20L,
                ["offset_start"] = 500,
                ["offset_end"] = 700,
                ["executions"] = 5L,
                ["plan_count"] = 2,
                ["total_cpu_ms"] = 50.0,
                ["total_duration_ms"] = 100.0,
                ["avg_cpu_ms"] = 10.0,
                ["avg_duration_ms"] = 20.0,
            },
        };

        var stmts = TuneProcCommand.BuildStatements(cacheRows, qsRows, null, v => Json.From(v));
        stmts[1].QueryStorePlanId = 99L;
        var allFindings = new List<Finding>();
        var arr = TuneProcCommand.FinalizeStatements(stmts, "dbo.usp_Test", "TsqlInspectSample", allFindings);

        var s0 = arr[0]!.AsObject();
        Assert.Equal(1, s0["rank"]!.GetValue<int>());
        Assert.Equal("offset:120:480", s0["statementKey"]!.GetValue<string>());
        Assert.Equal("0x0500AABB", s0["planHandle"]!.GetValue<string>());
        Assert.Equal(120, s0["startOffset"]!.GetValue<int>());
        Assert.Equal(480, s0["endOffset"]!.GetValue<int>());
        var s0Next = s0["next"]!.AsArray()[0]!.AsObject();
        Assert.Equal("tsqlinspect plan get 0x0500AABB --start-offset 120 --end-offset 480 --no-operators -d TsqlInspectSample", s0Next["command"]!.GetValue<string>());

        var s1 = arr[1]!.AsObject();
        Assert.Equal(2, s1["rank"]!.GetValue<int>());
        Assert.Equal("offset:500:700", s1["statementKey"]!.GetValue<string>());
        var s1NextCmds = s1["next"]!.AsArray().Select(n => n!["command"]!.GetValue<string>()).ToList();
        Assert.Contains("tsqlinspect querystore query 20 -d TsqlInspectSample", s1NextCmds);
        Assert.Contains("tsqlinspect querystore plan 99 --no-operators -d TsqlInspectSample", s1NextCmds);

        // qs-plan-variation finding carries statementKey/rank and database-scoped next.
        var qsFinding = Assert.Single(allFindings, f => f.Id == "qs-plan-variation");
        Assert.Equal("offset:500:700", qsFinding.Target["statementKey"]!.GetValue<string>());
        Assert.Equal(2, qsFinding.Target["rank"]!.GetValue<int>());
        Assert.Contains("tsqlinspect querystore query 20 -d TsqlInspectSample", qsFinding.NextCommands());
    }

    [Fact]
    public void CoverageTracker_DistinguishesCompleteAndPartial()
    {
        var tracker = new CoverageTracker();
        tracker.Collected("planCache", rowCount: 0, absenceMeaning: "NO_MATCH_IN_CURRENT_CACHE");
        tracker.NotRequested("tables");
        Assert.Equal("complete", tracker.Completeness);

        var json = tracker.ToJson();
        Assert.Equal("collected", json["planCache"]!["status"]!.GetValue<string>());
        Assert.Equal("NO_MATCH_IN_CURRENT_CACHE", json["planCache"]!["absenceMeaning"]!.GetValue<string>());

        tracker.Unavailable("queryStore", CoverageStatus.Disabled, "QUERY_STORE_DISABLED");
        Assert.Equal("partial", tracker.Completeness);
    }

    [Fact]
    public void CommandContext_RowToJson_NormalizesCamelCase()
    {
        var root = CommandTree.Build();
        var ctx = new CommandContext(root.Parse(["help"]), "test");
        var row = new Row
        {
            ["query_id"] = 42L,
            ["value_in_use"] = 1,
            ["avg_duration_ms"] = 12.5,
        };
        var json = ctx.RowToJson(row, camelCase: true);
        Assert.Equal(42L, json["queryId"]!.GetValue<long>());
        Assert.Equal(1, json["valueInUse"]!.GetValue<int>());
        Assert.Equal(12.5, json["avgDurationMs"]!.GetValue<double>());
    }
}
