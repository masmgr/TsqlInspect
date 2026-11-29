using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Health;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.Tuning;
using TsqlInspect.Output;

namespace TsqlInspect.Tests;

public partial class RuleCatalogTests
{
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex KebabCase();

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    private static readonly string[] KnownPlaceholders = ["database", "object", "planHandle", "queryId"];

    [Fact]
    public void Rules_AreWellFormed()
    {
        var all = RuleCatalog.All;
        Assert.Equal(all.Count, all.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var r in all)
        {
            Assert.Matches(KebabCase(), r.Id);
            Assert.InRange(r.Priority, 1, 250);
            Assert.False(string.IsNullOrWhiteSpace(r.Title), r.Id);
            Assert.False(string.IsNullOrWhiteSpace(r.Fix), r.Id);
            Assert.False(string.IsNullOrWhiteSpace(r.Source), r.Id);
            foreach (var next in r.Next ?? [])
            {
                Assert.StartsWith("tsqlinspect ", next);
                foreach (Match m in Placeholder().Matches(next)) Assert.Contains(m.Groups[1].Value, KnownPlaceholders);
            }
        }
        Assert.All(HealthChecks.All, c => Assert.NotNull(RuleCatalog.Find(c.Id)));
        Assert.All(TuneRules.All, r => Assert.Contains(r.Category, TuneRules.Categories.Concat(HealthChecks.Categories)));
    }

    [Theory]
    [InlineData("implicit_conversion", "plan-implicit-conversion")]
    [InlineData("missing_index", "plan-missing-index")]
    [InlineData("eager_index_spool", "plan-eager-index-spool")]
    [InlineData("scalar_udf", "plan-scalar-udf")]
    [InlineData("table_variable", "plan-table-variable")]
    [InlineData("cardinality_misestimate", "plan-cardinality-misestimate")]
    [InlineData("spill", "plan-spill")]
    [InlineData("cursor", "plan-cursor")]
    [InlineData("parallel_skew", "plan-parallel-skew")]
    [InlineData("someNewWarning", "plan-warning")]
    public void PlanIssueKinds_MapToRules(string kind, string ruleId) => Assert.Equal(ruleId, ShowPlanAnalyzer.RuleIdFor(kind));

    [Fact]
    public void UnknownRule_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => new Finding("no-such-rule"));
        var ex = Assert.Throws<CliException>(() => RuleCatalog.EnsureKnown(["plan-implicit", "nope-nope"]));
        Assert.Equal(ErrorCodes.NotFound, ex.Code);
        Assert.Contains("plan-implicit-conversion", ex.Details!["candidates"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Theory]
    [InlineData("user_updates", "userUpdates")]
    [InlineData("last_full", "lastFull")]
    [InlineData("AvgCpu", "avgCpu")]
    [InlineData("rows", "rows")]
    public void MetricKey_IsCamelCase(string column, string key) => Assert.Equal(key, RuleCatalog.MetricKey(column));
}

public class FindingTests
{
    [Fact]
    public void ToJson_SeparatesTargetMetricsFactsAndEvidence()
    {
        var f = new Finding("duplicate-indexes")
            .At("database", "Sales").At("object", "dbo.Orders").At("index", null)
            .Metric("sizeMb", 12.346).Metric("reads", (long?)null).Value("writes", 10).Value("lastRead", new DateTime(2026, 11, 1))
            .WithEvidence("a   b\n c");
        var json = f.ToJson();
        Assert.Equal("duplicate-indexes", json["id"]!.GetValue<string>());
        Assert.Equal("low", json["severity"]!.GetValue<string>());
        Assert.Equal(2, json["target"]!.AsObject().Count);
        Assert.Equal(12.35, json["metrics"]!["sizeMb"]!.GetValue<double>());
        Assert.Equal(10, json["metrics"]!["writes"]!.GetValue<long>());
        Assert.Null(json["metrics"]!["reads"]);
        Assert.Equal("2026-11-01T00:00:00", json["facts"]!["lastRead"]!.GetValue<string>());
        Assert.Equal("a b c", json["evidence"]!.GetValue<string>());
        Assert.Equal(EvidenceLevels.MetadataObserved, json["evidenceLevel"]!.GetValue<string>());
        Assert.Equal(RuntimeImpacts.NotMeasured, json["runtimeImpact"]!.GetValue<string>());
        Assert.Equal(CausalStatuses.Unverified, json["causalStatus"]!.GetValue<string>());
        Assert.Contains("tsqlinspect tune table dbo.Orders -d Sales", json["next"]!.AsArray().Select(x => x!["command"]!.GetValue<string>()));
    }

    [Fact]
    public void Next_DropsTemplatesWithMissingPlaceholders()
    {
        var f = new Finding("percent-growth"); // next: tsqlinspect sys run db-files -d {database}
        Assert.Empty(f.NextCommands());
        f.At("database", "My Db");
        Assert.Equal(["tsqlinspect sys run db-files -d 'My Db'"], f.NextCommands());
        Assert.Equal(["sys", "run", "db-files", "-d", "My Db"], f.NextActionList()[0].Argv);
        Assert.Empty(new Finding("percent-growth").At("database", "x").SkipRuleNext().NextCommands());
    }

    [Fact]
    public void Evidence_IsLimited()
    {
        var f = new Finding("plan-scan").WithEvidence(new string('x', 1000));
        Assert.Equal(Finding.EvidenceLimit + 1, f.Evidence!.Length);
    }

    [Fact]
    public void Output_OrdersSummarizesAndListsOnlyUsedRules()
    {
        List<Finding> findings = [new("plan-sort"), new("plan-no-join-predicate"), new("plan-sort"), new Finding("plan-scan").WithPriority(5)];
        var ordered = FindingOutput.Ordered(findings);
        Assert.Equal(["plan-scan", "plan-no-join-predicate", "plan-sort", "plan-sort"], ordered.Select(f => f.Id));
        var summary = FindingOutput.Summary(findings);
        Assert.Equal(4, summary["total"]!.GetValue<int>());
        Assert.Equal(2, summary["byId"]!["plan-sort"]!.GetValue<int>());
        Assert.Equal(2, summary["bySeverity"]!["high"]!.GetValue<int>());
        var rules = FindingOutput.Rules(findings);
        Assert.Equal(3, rules.Count);
        Assert.NotNull(rules["plan-sort"]!["fix"]);
    }

    [Fact]
    public void HealthRow_BecomesFinding()
    {
        var row = new Row
        {
            ["database_name"] = "Sales",
            ["object_name"] = "dbo.Orders",
            ["details"] = "[IX_A]: 0 reads, 5000 writes since startup",
            ["user_updates"] = 5000L,
            ["last_full"] = new DateTime(2026, 1, 2),
        };
        var json = HealthCommands.ToFinding(HealthChecks.Find("unused-indexes")!, row).ToJson();
        Assert.Equal("Sales", json["target"]!["database"]!.GetValue<string>());
        Assert.Equal("dbo.Orders", json["target"]!["object"]!.GetValue<string>());
        Assert.Equal(5000, json["metrics"]!["userUpdates"]!.GetValue<long>());
        Assert.Equal("2026-01-02T00:00:00", json["facts"]!["lastFull"]!.GetValue<string>());
        Assert.StartsWith("[IX_A]", json["evidence"]!.GetValue<string>());
        Assert.Null(json["recommendation"]);
    }

    [Theory]
    [InlineData("SOS_SCHEDULER_YIELD", "cpu")]
    [InlineData("LCK_M_X", "lock")]
    [InlineData("PAGEIOLATCH_SH", "buffer-io")]
    [InlineData("PAGELATCH_EX", "buffer-latch")]
    [InlineData("CXPACKET", "parallelism")]
    [InlineData("CXSYNC_PORT", "parallelism")]
    [InlineData("WRITELOG", "tran-log-io")]
    [InlineData("RESOURCE_SEMAPHORE", "memory")]
    [InlineData("ASYNC_NETWORK_IO", "network-io")]
    [InlineData("THREADPOOL", "worker-thread")]
    [InlineData("WHATEVER", "other")]
    public void WaitCategories_Map(string wait, string category) => Assert.Equal(category, WaitCategories.Of(wait).Name);
}

public class PlanFindingTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", name));

    private static List<string> Kinds(JsonObject a) => [.. a["issues"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>())];

    [Fact]
    public void ProcedurePlan_DetectsTableVariable_ScalarUdf_Cursor()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("procedure-smells.sqlplan"));
        var kinds = Kinds(a);
        Assert.Contains("table_variable", kinds);
        Assert.Contains("scalar_udf", kinds);
        Assert.Contains("implicit_conversion", kinds);
        Assert.Single(kinds, k => k == "dynamic_cursor"); // dynamic cursor suppresses generic cursor; OPEN / FETCH / CLOSE do not fire
        Assert.DoesNotContain("cursor", kinds);
        var udf = a["issues"]!.AsArray().First(i => i!["kind"]!.GetValue<string>() == "scalar_udf")!;
        Assert.Equal("TsqlInspectSample.dbo.fn_AgeDays", udf["data"]!["evidence"]!.GetValue<string>());
    }

    [Fact]
    public void EagerIndexSpool_SuggestsTheIndex()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("eager-index-spool.sqlplan"));
        var findings = ShowPlanAnalyzer.Findings(a);
        var spool = Assert.Single(findings, f => f.Id == "plan-eager-index-spool");
        Assert.Equal("dbo.AuditLog", spool.Target["object"]!.GetValue<string>());
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_AuditLog_CustomerId] ON [dbo].[AuditLog] ([CustomerId]) INCLUDE ([LoggedAt]);", spool.Evidence);
        Assert.True(spool.Priority < 50, "high severity issues get a high priority");
        Assert.NotNull(spool.Metrics["costPercent"]);
    }

    [Fact]
    public void EagerIndexSpool_QuotesSpecialIdentifiersAndTruncatesIndexName()
    {
        var longCol = new string('A', 130);
        var xml = $$"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT ..." StatementType="SELECT" StatementSubTreeCost="1" StatementEstRows="10">
                  <QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Index Spool" LogicalOp="Eager Spool" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                      <OutputList><ColumnReference Schema="[my schema]" Table="[Order Details]" Column="Order Date" /></OutputList>
                      <Spool>
                        <SeekPredicateNew>
                          <SeekKeys>
                            <Prefix ScanType="EQ">
                              <RangeColumns><ColumnReference Schema="[my schema]" Table="[Order Details]" Column="{{longCol}}" /></RangeColumns>
                              <RangeExpressions><ScalarOperator ScalarString="[@p]" /></RangeExpressions>
                            </Prefix>
                          </SeekKeys>
                        </SeekPredicateNew>
                      </Spool>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var analysis = ShowPlanAnalyzer.Analyze(xml);
        var issue = Assert.Single(analysis["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "eager_index_spool")!;
        var expectedName = ("IX_Order Details_" + longCol)[..128];
        Assert.Equal($"CREATE NONCLUSTERED INDEX [{expectedName}] ON [my schema].[Order Details] ([{longCol}]) INCLUDE ([Order Date]);",
            issue["data"]!["evidence"]!.GetValue<string>());
    }

    [Fact]
    public void ExistingSamples_KeepTheirIssues_AndGainData()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("implicit-conversion.sqlplan"));
        var issue = a["issues"]!.AsArray().First(i => i!["kind"]!.GetValue<string>() == "implicit_conversion")!;
        Assert.NotNull(issue["message"]);
        Assert.StartsWith("CONVERT_IMPLICIT(", issue["data"]!["evidence"]!.GetValue<string>());
        var mi = ShowPlanAnalyzer.Findings(ShowPlanAnalyzer.Analyze(Sample("missing-index.sqlplan"))).First(f => f.Id == "plan-low-impact-index");
        Assert.Contains("impact", mi.Evidence);
        Assert.Equal("sales.Orders", mi.Target["object"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("WHERE CONVERT_IMPLICIT(int,[a].[b],0)=(1) AND x", "CONVERT_IMPLICIT(int,[a].[b],0)")]
    [InlineData("no conversion", null)]
    public void ConvertExpression_IsExtracted(string text, string? expected) => Assert.Equal(expected, ShowPlanAnalyzer.ConvertExpression(text));

    [Fact]
    public void PlanAffectingConvert_DeduplicatesWithOperatorImplicitConversion()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T WHERE Code = @1" StatementType="SELECT" StatementSubTreeCost="1" StatementEstRows="10">
                  <QueryPlan>
                    <Warnings>
                      <PlanAffectingConvert ConvertIssue="Seek Plan" Expression="CONVERT_IMPLICIT(nvarchar(10),[dbo].[T].[Code],0)" />
                    </Warnings>
                    <RelOp NodeId="1" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                      <IndexScan>
                        <Object Schema="[dbo]" Table="[T]" Index="[PK_T]" />
                        <Predicate><ScalarOperator ScalarString="CONVERT_IMPLICIT(nvarchar(10),[dbo].[T].[Code],0)=[@1]" /></Predicate>
                      </IndexScan>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var analysis = ShowPlanAnalyzer.Analyze(xml);
        var issue = Assert.Single(analysis["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "implicit_conversion")!;
        Assert.Equal(1, issue["nodeId"]!.GetValue<int>());
        Assert.Equal("high", issue["severity"]!.GetValue<string>());
        Assert.Equal("Seek Plan", issue["data"]!["convertIssue"]!.GetValue<string>());
    }
}

public class CacheRulesTests
{
    private static List<string> Ids(StatementStats s, bool qs = false) => [.. CacheRules.Evaluate(s, qs).Select(f => f.Id)];

    [Fact]
    public void ParameterSensitivity_NeedsRatioExecutionsAndDuration()
    {
        var s = new StatementStats { Executions = 50, AvgDurationMs = 20, MaxDurationMs = 250 };
        Assert.Contains("cache-parameter-sensitive", Ids(s));
        Assert.DoesNotContain("cache-parameter-sensitive", Ids(s with { MaxDurationMs = 150 }));   // < 10x
        Assert.DoesNotContain("cache-parameter-sensitive", Ids(s with { Executions = 5 }));        // too few executions
        Assert.DoesNotContain("cache-parameter-sensitive", Ids(s with { AvgDurationMs = 2, MaxDurationMs = 50 })); // max < 100 ms
    }

    [Fact]
    public void GrantSpillsFrequencyPlans()
    {
        var s = new StatementStats
        {
            Executions = 100000,
            AvgGrantKb = 200 * 1024,
            AvgUsedGrantKb = 1024,
            Spills = 3,
            ExecutionsPerMinute = 5000,
            PlanCount = 50,
            PlanGeneration = 500,
            AgeHours = 1,
            PctOfTotalCpu = 30,
            AvgDurationMs = 1500,
        };
        Assert.Equal(
            ["cache-spills", "cache-unused-grant", "cache-frequent-execution", "cache-many-plans", "cache-plan-recently-created", "cache-high-recompiles", "cache-dominant-cpu", "cache-long-running"],
            Ids(s));
        Assert.Empty(Ids(new StatementStats { Executions = 1, AvgDurationMs = 1, PlanCount = 1, AgeHours = 1, PctOfTotalCpu = 1 }));
    }

    [Fact]
    public void QueryStore_UsesPlanVariationInsteadOfCacheRules()
    {
        var ids = Ids(new StatementStats { Executions = 10, PlanCount = 3, AgeHours = 1, PctOfTotalCpu = 50 }, qs: true);
        Assert.Contains("qs-plan-variation", ids);
        Assert.DoesNotContain("cache-many-plans", ids);
        Assert.DoesNotContain("cache-plan-recently-created", ids);
    }
}

public class TableDiagnosticsTests
{
    private static TableIndex Ix(int id, string name, string[] keys, string type = "NONCLUSTERED", string[]? includes = null, bool unique = false, bool pk = false,
        long reads = 0, long writes = 0) => new()
        {
            IndexId = id,
            Name = name,
            Type = type,
            IsUnique = unique || pk,
            IsPrimaryKey = pk,
            Keys = [.. keys.Select(k => k.EndsWith(" DESC", StringComparison.Ordinal) ? new KeyColumn(k[..^5], true) : new KeyColumn(k))],
            Includes = [.. includes ?? []],
            Seeks = reads,
            Updates = writes,
            SizeMb = 10,
            Rows = 100000,
        };

    private static TableInventory Inventory() => new()
    {
        Database = "Sales",
        Table = "dbo.Orders",
        Rows = 100000,
        UptimeHours = 500,
        Indexes =
        [
            Ix(1, "PK_Orders", ["OrderId"], "CLUSTERED", pk: true, reads: 100),
            Ix(2, "IX_Customer", ["CustomerId", "OrderDate DESC"], includes: ["Total"], reads: 50, writes: 100),
            Ix(3, "IX_Customer_Dup", ["CustomerId", "OrderDate DESC"], reads: 1, writes: 100),
            Ix(4, "IX_CustomerOnly", ["CustomerId"], reads: 0, writes: 5000),
            Ix(5, "IX_Status", ["Status"], reads: 10, writes: 200000),
        ],
        MissingIndexes = [new(["CustomerId"], [], ["Status"], 250000, 100, 0, 90, null), new(["Code"], [], [], 10, 1, 0, 10, null)],
        Statistics =
        [
            new() { Name = "IX_Status", Rows = 100000, RowsSampled = 100000, Modifications = 20000, LastUpdated = DateTime.Now.AddDays(-30) },
            new() { Name = "_WA_Sys_Code", Rows = 5_000_000, RowsSampled = 50_000, Modifications = 10 },
            new() { Name = "small", Rows = 10, Modifications = 1000 },
        ],
        ForeignKeys = [new("FK_Orders_Customers", "dbo.Customers", ["CustomerId"]), new("FK_Orders_Shops", "dbo.Shops", ["ShopId"])],
    };

    [Fact]
    public void Analyze_FindsTheBlitzIndexClassics()
    {
        var findings = TableDiagnostics.Analyze(Inventory());
        var dup = Assert.Single(findings, f => f.Id == "duplicate-indexes");
        Assert.Equal("IX_Customer_Dup", dup.Target["index"]!.GetValue<string>());
        Assert.Equal("IX_Customer", dup.Facts["duplicateOf"]!.GetValue<string>());
        Assert.Equal("same-keys", dup.Facts["overlap"]!.GetValue<string>());

        var overlap = Assert.Single(findings, f => f.Id == "overlapping-indexes");
        Assert.Equal("IX_CustomerOnly", overlap.Target["index"]!.GetValue<string>());

        Assert.Equal("IX_CustomerOnly", Assert.Single(findings, f => f.Id == "unused-indexes").Target["index"]!.GetValue<string>());
        Assert.Equal("IX_Status", Assert.Single(findings, f => f.Id == "index-write-heavy").Target["index"]!.GetValue<string>());

        var missing = Assert.Single(findings, f => f.Id == "index-missing");
        Assert.Equal("IX_Customer", missing.Facts["extendsIndex"]!.GetValue<string>());
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Orders_CustomerId] ON [dbo].[Orders] ([CustomerId]) INCLUDE ([Status]);", missing.Evidence);
        Assert.Equal(100, missing.Priority);

        var fk = Assert.Single(findings, f => f.Id == "index-fk-not-indexed");
        Assert.Equal("FK_Orders_Shops", fk.Facts["foreignKey"]!.GetValue<string>());
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Orders_ShopId] ON [dbo].[Orders] ([ShopId]);", fk.Evidence);

        var stale = Assert.Single(findings, f => f.Id == "stale-statistics");
        Assert.Equal("IX_Status", stale.Target["statistic"]!.GetValue<string>());
        Assert.Equal("UPDATE STATISTICS [dbo].[Orders] ([IX_Status]);", stale.Evidence);
        Assert.Equal("_WA_Sys_Code", Assert.Single(findings, f => f.Id == "stats-low-sample").Target["statistic"]!.GetValue<string>());
        Assert.All(findings, f => Assert.Equal("dbo.Orders", f.Target["object"]!.GetValue<string>()));
    }

    [Fact]
    public void GeneratedDdl_QuotesSpacesReservedWordsAndEscapesBrackets()
    {
        var longCol = new string('X', 130);
        var mi = new MissingIndex(["Order Date", "Key"], ["a]b"], ["Select", "Group By"], 200_000, 10, 0, 90, null);
        var create = TableDiagnostics.CreateIndexStatement("my schema.Order Details", mi);
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Order Details_Order Date_Key_a]]b] ON [my schema].[Order Details] ([Order Date], [Key], [a]]b]) INCLUDE ([Select], [Group By]);", create);

        var fkDdl = TableDiagnostics.CreateFkIndexStatement("my schema.Order Details", ["Order Date", longCol]);
        var expectedFkName = ("IX_Order Details_Order Date_" + longCol)[..128];
        Assert.Equal($"CREATE NONCLUSTERED INDEX [{expectedFkName}] ON [my schema].[Order Details] ([Order Date], [{longCol}]);", fkDdl);

        var inv = new TableInventory
        {
            Database = "Sales",
            Table = "my schema.Order Details",
            Rows = 5000,
            Statistics = [new() { Name = "stat]1", Rows = 5000, RowsSampled = 5000, Modifications = 3000 }],
        };
        var stale = Assert.Single(TableDiagnostics.Analyze(inv), f => f.Id == "stale-statistics");
        Assert.Equal("UPDATE STATISTICS [my schema].[Order Details] ([stat]]1]);", stale.Evidence);
    }

    [Fact]
    public void Analyze_HandlesFilteredUniqueIndexesExtraIncludesTimezoneAndServerVersion()
    {
        var t = new TableInventory
        {
            Database = "Sales",
            Table = "dbo.Orders",
            Rows = 2_000_000,
            ServerMajorVersion = 13,
            Indexes =
            [
                new() { IndexId = 2, Name = "IX_Filtered", Type = "NONCLUSTERED", Filter = "([Active]=(1))", Keys = [new("CustomerId")] },
                new() { IndexId = 3, Name = "UX_Customer", Type = "NONCLUSTERED", IsUnique = true, Keys = [new("CustomerId")] },
                new() { IndexId = 4, Name = "IX_NarrowWithInc", Type = "NONCLUSTERED", Keys = [new("Status")], Includes = ["Notes", "Total"] },
                new() { IndexId = 5, Name = "IX_Wide", Type = "NONCLUSTERED", Keys = [new("Status"), new("OrderDate")], Includes = ["Total"] },
            ],
            MissingIndexes = [new(["CustomerId"], [], ["Total"], 200_000, 10, 0, 90, null)],
            ForeignKeys = [new("FK_Orders_Customers", "dbo.Customers", ["CustomerId"])],
            Statistics =
            [
                new() { Name = "IX_Wide", Rows = 2_000_000, RowsSampled = 2_000_000, Modifications = 100_000, DaysSinceUpdate = 4.5, LastUpdated = DateTime.Now.AddDays(-99) },
                new() { Name = "ST_LowSample", Rows = 2_000_000, RowsSampled = 10_000, Modifications = 0 },
            ],
        };
        var findings = TableDiagnostics.Analyze(t);

        // Filtered and unique indexes must not be suggested for extension.
        var missing = Assert.Single(findings, f => f.Id == "index-missing");
        Assert.Null(missing.Facts["extendsIndex"]);

        // Filtered index does not cover FK; unique unfiltered index (UX_Customer) does.
        Assert.DoesNotContain(findings, f => f.Id == "index-fk-not-indexed");
        var filteredOnlyFk = new TableInventory
        {
            Database = "Sales",
            Table = "dbo.Orders",
            Indexes = [new() { IndexId = 2, Name = "IX_Filtered", Type = "NONCLUSTERED", Filter = "([Active]=(1))", Keys = [new("CustomerId")] }],
            ForeignKeys = [new("FK_Orders_Customers", "dbo.Customers", ["CustomerId"])],
        };
        Assert.Single(TableDiagnostics.Analyze(filteredOnlyFk), f => f.Id == "index-fk-not-indexed");

        // Overlapping index with uncovered INCLUDE column flags extraIncludes.
        var overlap = Assert.Single(findings, f => f.Id == "overlapping-indexes");
        Assert.Equal("Notes", overlap.Facts["extraIncludes"]!.GetValue<string>());
        Assert.Contains("merge includes before dropping", overlap.Evidence);

        // Server-computed DaysSinceUpdate takes precedence over client DateTime.Now diff.
        var stale = Assert.Single(findings, f => f.Id == "stale-statistics");
        Assert.Equal(4.5, stale.Metrics["daysSinceUpdate"]!.GetValue<double>());

        // SQL Server 2016 (major 13) omits PERSIST_SAMPLE_PERCENT = ON.
        var lowSample = Assert.Single(findings, f => f.Id == "stats-low-sample");
        Assert.DoesNotContain("PERSIST_SAMPLE_PERCENT", lowSample.Evidence);
    }

    [Fact]
    public void HeapLockContention_OmitsIndexTargetAndKeepsFollowUpNext()
    {
        var t = new TableInventory
        {
            Database = "Sales",
            Table = "dbo.Staging",
            Rows = 500,
            Indexes = [new() { IndexId = 0, Type = "HEAP", RowLockWaitMs = 90_000, RowLockWaits = 3 }],
        };
        var lockFinding = Assert.Single(TableDiagnostics.Analyze(t), f => f.Id == "index-lock-contention");
        Assert.Null(lockFinding.Target["index"]);
        Assert.Contains("tsqlinspect sys run lock-waits", lockFinding.NextCommands());
    }

    [Fact]
    public void TuneTableCommand_Build_MapsAllResultSetsAndFragmentation()
    {
        var sets = new List<ResultSet>
        {
            new() { Rows = { new() { ["database_name"] = "Sales", ["table_name"] = "dbo.Orders", ["row_count"] = 5000L, ["size_mb"] = 12.5, ["uptime_hours"] = 48.0 } } },
            new() { Rows = { new() { ["index_id"] = 2, ["name"] = "IX_Orders_Customer", ["type_desc"] = "NONCLUSTERED", ["is_unique"] = false, ["is_primary_key"] = false, ["is_unique_constraint"] = false, ["is_disabled"] = false, ["is_hypothetical"] = false, ["fill_factor"] = 90, ["compression"] = "PAGE", ["row_count"] = 5000L, ["size_mb"] = 4.2, ["user_seeks"] = 100L, ["user_scans"] = 2L, ["user_lookups"] = 0L, ["user_updates"] = 50L } } },
            new()
            {
                Rows =
                {
                    new() { ["index_id"] = 2, ["name"] = "OrderDate", ["key_ordinal"] = 2, ["is_descending_key"] = true, ["is_included_column"] = false },
                    new() { ["index_id"] = 2, ["name"] = "CustomerId", ["key_ordinal"] = 1, ["is_descending_key"] = false, ["is_included_column"] = false },
                    new() { ["index_id"] = 2, ["name"] = "Total", ["key_ordinal"] = 0, ["is_descending_key"] = false, ["is_included_column"] = true },
                },
            },
            new() { Rows = { new() { ["equality_columns"] = "[Status]", ["inequality_columns"] = "[OrderDate]", ["included_columns"] = "[Total]", ["improvement"] = 150000.0, ["user_seeks"] = 20L, ["user_scans"] = 1L, ["avg_user_impact"] = 85.0 } } },
            new() { Rows = { new() { ["stats_id"] = 2, ["name"] = "IX_Orders_Customer", ["columns"] = "CustomerId, OrderDate", ["is_index_stat"] = true, ["auto_created"] = false, ["no_recompute"] = false, ["has_filter"] = false, ["days_since_update"] = 3.25, ["rows"] = 5000L, ["rows_sampled"] = 5000L, ["modification_counter"] = 200L, ["persisted_sample_percent"] = 25.0 } } },
            new() { Rows = { new() { ["name"] = "FK_Orders_Customers", ["referenced_table"] = "dbo.Customers", ["column_name"] = "CustomerId" } } },
        };
        var frag = new Dictionary<int, Row> { [2] = new() { ["index_id"] = 2, ["fragmentation_pct"] = 32.5, ["page_count"] = 2000L } };

        var inv = TuneTableCommand.Build(sets, frag, "dbo.Orders", serverMajorVersion: 15);
        Assert.Equal(15, inv.ServerMajorVersion);
        Assert.Equal("Sales", inv.Database);
        Assert.Equal(5000, inv.Rows);
        var ix = Assert.Single(inv.Indexes);
        Assert.Equal(["CustomerId", "OrderDate DESC"], ix.Keys.Select(k => k.ToString()));
        Assert.Equal(["Total"], ix.Includes);
        Assert.Equal(32.5, ix.FragmentationPct);
        Assert.Equal(2000, ix.PageCount);
        var mi = Assert.Single(inv.MissingIndexes);
        Assert.Equal(["Status"], mi.Equality);
        Assert.Equal(["OrderDate"], mi.Inequality);
        var stat = Assert.Single(inv.Statistics);
        Assert.Equal(3.25, stat.DaysSinceUpdate);
        Assert.Equal(25.0, stat.PersistedSamplePct);
        Assert.Single(inv.ForeignKeys);
    }

    [Fact]
    public void Analyze_HeapForwardedFragmentationAndContention()
    {
        var t = new TableInventory
        {
            Database = "Sales",
            Table = "dbo.Log",
            Rows = 50000,
            Indexes =
            [
                new() { IndexId = 0, Type = "HEAP", Rows = 50000, ForwardedFetches = 5000 },
                new() { IndexId = 2, Name = "IX_A", Type = "NONCLUSTERED", Keys = [new("A")], FragmentationPct = 45, PageCount = 5000,
                        RowLockWaitMs = 70_000, RowLockWaits = 7, LockEscalations = 2, FillFactor = 50 },
                new() { IndexId = 3, Name = "IX_B", Type = "NONCLUSTERED", Keys = [new("B")], FragmentationPct = 10, PageCount = 5000 },
                new() { IndexId = 4, Name = "IX_C", Type = "NONCLUSTERED", Keys = [new("C")], FragmentationPct = 90, PageCount = 10 },
            ],
        };
        var ids = TableDiagnostics.Analyze(t).Select(f => (f.Id, f.Target["index"]?.GetValue<string>())).ToList();
        Assert.Contains(("index-heap", null), ids);
        Assert.Contains(("heap-forwarded-fetches", null), ids);
        Assert.Contains(("index-fragmented-rebuild", "IX_A"), ids);
        Assert.Contains(("index-fragmented-reorganize", "IX_B"), ids);
        Assert.DoesNotContain(ids, x => x.Item2 == "IX_C" && x.Id.StartsWith("index-fragmented", StringComparison.Ordinal));
        Assert.Contains(("index-lock-contention", "IX_A"), ids);
        Assert.Contains(("index-lock-escalation", "IX_A"), ids);
        Assert.Contains(("low-fill-factor", "IX_A"), ids);
    }

    [Theory]
    [InlineData(1000, 700)]        // 500 + 20% = 700 < sqrt(1e6) = 1000
    [InlineData(1_000_000, 31623)] // sqrt(1e9) ~ 31623 < 200500
    public void StaleThreshold_IsDynamic(long rows, double expected) =>
        Assert.Equal(expected, Math.Round(Thresholds.StaleStatsModifications(rows)));

    [Fact]
    public void ParseColumnList_StripsBrackets()
    {
        Assert.Equal(["CustomerId", "Order Date"], TableDiagnostics.ParseColumnList("[CustomerId], [Order Date]"));
        Assert.Equal(["a]b"], TableDiagnostics.ParseColumnList("[a]]b]"));
    }
}

public class CodeSmellsTests
{
    private const string Definition = """
        CREATE PROCEDURE dbo.usp_Test @Code nvarchar(10)
        AS
        BEGIN
            -- SELECT * FROM dbo.T WITH (NOLOCK)   (comment: ignored)
            DECLARE @t TABLE (Id int);
            DECLARE c CURSOR LOCAL FOR SELECT Id FROM @t;
            SELECT * FROM dbo.Orders o WITH (NOLOCK)
            WHERE YEAR(o.OrderDate) = 2026 AND o.Note LIKE '%x%';
            IF EXISTS (SELECT * FROM dbo.Orders) PRINT 'SELECT * in a string';
            IF (SELECT COUNT(*) FROM dbo.Orders) > 0 SELECT dbo.fn_Total(1);
            EXEC sp_executesql N'SELECT 1';
            SELECT x.value('(a)[1]', 'int') FROM dbo.T;
        END
        """;

    [Fact]
    public void Analyze_ReportsLines_AndIgnoresCommentsAndStrings()
    {
        var found = CodeSmells.Analyze(Definition, null, "dbo.usp_Test")
            .Select(f => (f.Id, Line: f.Target["line"]!.GetValue<int>())).ToList();
        Assert.Contains(("code-table-variable", 5), found);
        Assert.Contains(("code-cursor", 6), found);
        Assert.Contains(("code-select-star", 7), found);
        Assert.Contains(("code-nolock", 7), found);
        Assert.Contains(("code-non-sargable", 8), found);
        Assert.Contains(("code-leading-wildcard", 8), found);
        Assert.Contains(("code-count-for-existence", 10), found);
        Assert.Contains(("code-scalar-udf", 10), found);
        Assert.Contains(("code-dynamic-sql", 11), found);
        Assert.Contains(("code-missing-set-nocount", 1), found);
        Assert.DoesNotContain(found, f => f.Line == 4);                              // comment
        Assert.DoesNotContain(found, f => f.Id == "code-select-star" && f.Line == 9); // EXISTS (SELECT *) and string
        Assert.DoesNotContain(found, f => f.Id == "code-scalar-udf" && f.Line == 12); // xml .value()
        Assert.DoesNotContain(found, f => f.Id == "code-scalar-udf" && f.Line == 1);  // procedure name
    }

    [Fact]
    public void Mask_KeepsPositionsAndLineBreaks()
    {
        const string sql = "SELECT 'a\nb' -- x\n/* y\n */ 1";
        var masked = CodeSmells.Mask(sql);
        Assert.Equal(sql.Length, masked.Length);
        Assert.Equal(sql.Count(c => c == '\n'), masked.Count(c => c == '\n'));
        Assert.DoesNotContain("x", masked);
        Assert.EndsWith(" 1", masked);
        Assert.Equal(3, CodeSmells.LineOf(sql, sql.IndexOf("/*", StringComparison.Ordinal)));
    }

    [Fact]
    public void SetNoCount_Present_NoFinding() =>
        Assert.DoesNotContain(CodeSmells.Analyze("CREATE PROC p AS SET NOCOUNT ON; SELECT 1;"), f => f.Id == "code-missing-set-nocount");

    [Fact]
    public void Analyze_HandlesParensDateAddSelectStarVariantsDeleteHintAndQuotedIdentifiers()
    {
        const string proc = """
            CREATE PROCEDURE dbo.usp_Edge @n int, @d date
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT TOP (@n) [o].* FROM dbo.Orders o WHERE (YEAR(o.OrderDate) = 2026) AND DATEADD(day, 1, o.OrderDate) = @d;
                SELECT a, o.* FROM dbo.Orders o WHERE DATEADD(day, 1, @d) = o.OrderDate AND CONVERT(date, @d) = o.OrderDate;
                SELECT COUNT(*) FROM dbo.Orders;
                DELETE dbo.Orders WITH (ROWLOCK) WHERE [a]]--b] = "c""--d";
                SELECT 1 FROM dbo.Orders (ROWLOCK);
            END
            """;
        var found = CodeSmells.Analyze(proc, null, "dbo.usp_Edge")
            .Select(f => (f.Id, Line: f.Target["line"]!.GetValue<int>())).ToList();

        Assert.Contains(("code-select-star", 5), found);
        Assert.Contains(("code-non-sargable", 5), found);
        Assert.Contains(("code-select-star", 6), found);
        Assert.DoesNotContain(("code-non-sargable", 6), found); // DATEADD wraps @d, not a column
        Assert.DoesNotContain(("code-select-star", 7), found);  // COUNT(*) is not SELECT *
        Assert.DoesNotContain(("code-scalar-udf", 8), found);   // DELETE dbo.Orders WITH (ROWLOCK) is a table hint
        Assert.DoesNotContain(("code-scalar-udf", 9), found);   // FROM dbo.Orders (ROWLOCK) is a table hint
        Assert.Equal(proc.Length, CodeSmells.Mask(proc).Length);
        Assert.Contains("[a]]--b]", CodeSmells.Mask(proc));
        Assert.Contains("\"c\"\"--d\"", CodeSmells.Mask(proc));
    }

    [Fact]
    public void Analyze_ScriptDomAstRulesAndExclusions()
    {
        const string proc = """
            CREATE PROCEDURE dbo.usp_Ast @p nvarchar(10), @sql nvarchar(max)
            WITH RECOMPILE
            AS
            BEGIN
                SET NOCOUNT ON;
                SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
                WHILE 1 = 0 BREAK;
                SELECT t.Id FROM dbo.tvf_Items(1) t
                JOIN dbo.Orders o ON UPPER(o.Code) = @p
                WHERE CAST(o.Id AS varchar(10)) = @p
                  AND o.Note LIKE '%' + @p
                  AND o.Id IN (SELECT YEAR(x.OrderDate) FROM dbo.Orders x)
                OPTION (MAXDOP 1, RECOMPILE);
                EXEC (@sql);
                EXEC dbo.usp_Other WITH RECOMPILE;
            END
            """;
        var found = CodeSmells.Analyze(proc, null, "dbo.usp_Ast")
            .Select(f => (f.Id, Line: f.Target["line"]!.GetValue<int>())).ToList();

        Assert.Contains(("code-recompile-hint", 2), found);
        Assert.Contains(("code-nolock", 6), found);
        Assert.Contains(("code-while-loop", 7), found);
        Assert.DoesNotContain(("code-scalar-udf", 8), found);    // table-valued function in FROM
        Assert.Contains(("code-non-sargable", 9), found);        // UPPER(o.Code) in JOIN ON
        Assert.Contains(("code-non-sargable", 10), found);       // CAST(o.Id ...) in WHERE
        Assert.Contains(("code-leading-wildcard", 11), found);   // LIKE '%' + @p
        Assert.DoesNotContain(("code-non-sargable", 12), found); // YEAR(...) is in subquery SELECT list, not predicate
        Assert.Contains(("code-recompile-hint", 13), found);     // OPTION (MAXDOP 1, RECOMPILE)
        Assert.Contains(("code-dynamic-sql", 14), found);        // EXEC (@sql)
        Assert.Contains(("code-recompile-hint", 15), found);     // EXEC ... WITH RECOMPILE
    }

    [Fact]
    public void CodeSmells_DetectsNewRules_And_ParseErrors()
    {
        var sql = """
            SELECT a, b FROM dbo.Orders
            WHERE (CustomerId = @cid OR @cid IS NULL)
              AND OrderId NOT IN (SELECT OrderId FROM dbo.CancelledOrders)
            UNION
            SELECT a, b FROM dbo.ArchiveOrders
            ORDER BY 1;

            SELECT * INTO dbo.BackupOrders FROM dbo.Orders;
            SELECT * INTO #TempOrders FROM dbo.Orders;
            DELETE FROM dbo.OldLogs;
            UPDATE dbo.Orders SET Status = 'X';
            DELETE FROM #TempOrders;
            """;

        var (findings, errors) = CodeSmells.AnalyzeWithDiagnostics(sql);
        Assert.Empty(errors);
        var ids = findings.Select(f => f.Id).ToHashSet();
        Assert.Contains("code-catch-all-predicate", ids);
        Assert.Contains("code-not-in-subquery", ids);
        Assert.Contains("code-union-without-all", ids);
        Assert.Contains("code-order-by-ordinal", ids);
        Assert.Contains("code-select-into-permanent", ids);
        Assert.Contains("code-delete-update-no-where", ids);
        // Only permanent tables should trigger select-into-permanent and delete-update-no-where.
        Assert.Single(findings, f => f.Id == "code-select-into-permanent");
        Assert.Equal(2, findings.Count(f => f.Id == "code-delete-update-no-where"));

        var (_, parseErrors) = CodeSmells.AnalyzeWithDiagnostics("SELECT FROM WHERE");
        Assert.NotEmpty(parseErrors);
    }

    [Fact]
    public void CodeSmells_ExtractReferencedTables_IgnoresCtesAndTempTables()
    {
        var sql = """
            WITH Recent AS (SELECT * FROM sales.Orders)
            SELECT r.OrderId, c.Name
            FROM Recent r
            JOIN dbo.Customers c ON c.CustomerId = r.CustomerId
            LEFT JOIN #Scratch s ON s.Id = r.OrderId;
            """;
        var tables = CodeSmells.ExtractReferencedTables(sql);
        Assert.Equal(["dbo.Customers", "sales.Orders"], tables);
    }

    [Fact]
    public void CodeSmells_DeleteUpdate_IgnoresJoinsAndTempAliases_AndDetectsLikeCatchAll()
    {
        var sql = """
            UPDATE t SET Status = 'Closed' FROM dbo.Orders t INNER JOIN #Ids i ON i.Id = t.Id;
            DELETE t FROM dbo.Orders t JOIN #Ids i ON i.Id = t.Id;
            UPDATE t SET Val = 1 FROM #TempOrders t;
            DELETE t FROM @TempVar t;
            SELECT Name FROM dbo.Customers WHERE (Name LIKE @p OR @p IS NULL);
            """;

        var findings = CodeSmells.Analyze(sql);
        Assert.DoesNotContain(findings, f => f.Id == "code-delete-update-no-where");
        Assert.Contains(findings, f => f.Id == "code-catch-all-predicate");
    }
}

public class SnapshotAnalyzerTests
{
    private static SnapshotInput Input() => new()
    {
        Seconds = 10,
        Waits =
        [
            new("LCK_M_X", 5, 40_000, 100),
            new("THREADPOOL", 2, 500, 0),
            new("SOS_SCHEDULER_YIELD", 1000, 5000, 5000),
        ],
        Counters =
        [
            new("Batch Requests/sec", 1000, 2000, true),     // 100/s
            new("SQL Compilations/sec", 100, 400, true),     // 30/s = 30%
            new("SQL Re-Compilations/sec", 0, 50, true),     // 5/s
            new("Number of Deadlocks/sec", 3, 4, true),
            new("Page life expectancy", 0, 250, false),
        ],
        Files = [new("Sales", "Sales_log", "LOG", 0, 0, 0, 100, 1_000_000, 20_000)],
        Requests =
        [
            new() { SessionId = 60, BlockingSessionId = 55, WaitMs = 45_000, WaitType = "LCK_M_X", Text = "UPDATE dbo.T ..." },
            new() { SessionId = 61, Command = "BACKUP DATABASE", ElapsedMs = 90_000, PercentComplete = 42 },
            new() { SessionId = 62, Command = "SELECT", ElapsedMs = 60_000, PlanHandle = "0x01" },
        ],
        Server = new() { SqlCpuPct = 95, IdlePct = 3, AvgRunnableTasks = 2, GrantsWaiting = 1 },
    };

    [Fact]
    public void Analyze_ReportsBlitzFirstStyleFindings()
    {
        var findings = SnapshotAnalyzer.Analyze(Input());
        var ids = findings.Select(f => f.Id).ToList();
        foreach (var id in new[] { "poison-waits", "cpu-runnable-tasks", "cpu-high", "snapshot-high-compilations",
                                   "snapshot-high-recompilations", "deadlocks", "slow-file-io", "snapshot-blocking",
                                   "snapshot-maintenance-running", "snapshot-long-query", "memory-grants-pending", "snapshot-top-wait" })
        {
            Assert.Contains(id, ids);
        }
        Assert.Equal(62, Assert.Single(findings, f => f.Id == "snapshot-long-query").Target["sessionId"]!.GetValue<int>());
        var top = Assert.Single(findings, f => f.Id == "snapshot-top-wait");
        Assert.Equal("lock", top.Facts["category"]!.GetValue<string>());
        Assert.Contains("tsqlinspect sys run blocking-tree", top.NextCommands());
        var slowIo = Assert.Single(findings, f => f.Id == "slow-file-io");
        Assert.Equal(200, slowIo.Metrics["avgWriteMs"]!.GetValue<double>());
        Assert.Equal("sample", slowIo.Facts["scope"]!.GetValue<string>());
        Assert.Equal("sample", Assert.Single(findings, f => f.Id == "deadlocks").Facts["scope"]!.GetValue<string>());
    }

    [Fact]
    public void Counters_RatesAndCurrentValues()
    {
        var s = Input();
        Assert.Equal(100, SnapshotAnalyzer.Counter(s, "Batch Requests/sec"));
        Assert.Equal(250, SnapshotAnalyzer.Counter(s, "Page life expectancy"));
        var json = SnapshotAnalyzer.CountersJson(s);
        Assert.Equal(100, json["batchRequestsPerSec"]!.GetValue<double>());
        Assert.Equal(5, json["sqlReCompilationsPerSec"]!.GetValue<double>());
        Assert.Equal(250, json["pageLifeExpectancy"]!.GetValue<double>());
    }

    [Fact]
    public void QuietServer_HasOnlyTheTopWait()
    {
        var quiet = new SnapshotInput { Seconds = 5, Waits = [new("PAGEIOLATCH_SH", 3, 30, 0)], Server = new() { SqlCpuPct = 5 } };
        Assert.Equal(["snapshot-top-wait"], SnapshotAnalyzer.Analyze(quiet).Select(f => f.Id));
        Assert.Empty(SnapshotAnalyzer.Analyze(new SnapshotInput()));
    }

    [Fact]
    public void DeadlocksCounter_MatchesCaseInsensitively()
    {
        var s = new SnapshotInput { Counters = [new("number of deadlocks/sec", 1, 2, true)] };
        Assert.Single(SnapshotAnalyzer.Analyze(s), f => f.Id == "deadlocks");
    }

    [Fact]
    public void TuneSnapshotCommand_Build_MapsAllResultSets()
    {
        var sets = new List<ResultSet>
        {
            new() { Rows = { new() { ["wait_type"] = "WRITELOG", ["tasks"] = 10L, ["wait_ms"] = 200L, ["signal_ms"] = 5L } } },
            new()
            {
                Rows =
                {
                    new() { ["counter_name"] = "Batch Requests/sec", ["cntr_type"] = 272696576L, ["before_value"] = 100L, ["after_value"] = 350L },
                    new() { ["counter_name"] = "Page life expectancy", ["cntr_type"] = 65792L, ["before_value"] = 400L, ["after_value"] = 405L },
                },
            },
            new() { Rows = { new() { ["database_name"] = "Sales", ["file_name"] = "Sales_log", ["type_desc"] = "LOG", ["reads"] = 0L, ["read_bytes"] = 0L, ["read_stall_ms"] = 0L, ["writes"] = 20L, ["write_bytes"] = 163840L, ["write_stall_ms"] = 50L } } },
            new() { Rows = { new() { ["session_id"] = 64, ["status"] = "running", ["command"] = "SELECT", ["wait_type"] = "CXPACKET", ["wait_time"] = 100L, ["blocking_session_id"] = 0, ["total_elapsed_time"] = 5000L, ["cpu_in_sample"] = 800L, ["reads_in_sample"] = 120L, ["database_name"] = "Sales", ["statement_text"] = "SELECT 1", ["plan_handle"] = "0x01", ["percent_complete"] = 0.0, ["login_name"] = "sa", ["program_name"] = "app" } } },
            new() { Rows = { new() { ["sql_cpu_pct"] = 42.0, ["idle_pct"] = 55.0, ["avg_runnable"] = 0.25, ["schedulers"] = 8, ["current_workers"] = 40, ["max_workers"] = 576, ["threadpool_waiters"] = 0, ["grants_waiting"] = 0, ["grants_granted"] = 2 } } },
        };
        var input = TuneSnapshotCommand.Build(sets, 5);
        Assert.Equal(5, input.Seconds);
        Assert.Equal("WRITELOG", Assert.Single(input.Waits).WaitType);
        Assert.True(input.Counters.Single(c => c.Name == "Batch Requests/sec").IsRate);
        Assert.False(input.Counters.Single(c => c.Name == "Page life expectancy").IsRate);
        Assert.Equal(50, SnapshotAnalyzer.Counter(input, "Batch Requests/sec"));
        Assert.Equal(405, SnapshotAnalyzer.Counter(input, "Page life expectancy"));
        Assert.Equal("Sales_log", Assert.Single(input.Files).File);
        var req = Assert.Single(input.Requests);
        Assert.Equal(64, req.SessionId);
        Assert.Null(req.PercentComplete); // 0% becomes null
        Assert.Equal(42, input.Server.SqlCpuPct);
        Assert.Equal(576, input.Server.MaxWorkers);
    }
}

public class PressureRulesTests
{
    [Fact]
    public void Cpu_Rules()
    {
        var ids = PressureRules.Cpu(new CpuState
        {
            MaxWorkers = 100,
            CurrentWorkers = 95,
            ThreadpoolWaiters = 3,
            AvgRunnableTasks = 1.5,
            AvgSqlCpuPct = 90,
            AvgOtherCpuPct = 30,
            SignalWaitPctSinceStartup = 40,
            CpuSamples = 10,
        }).Select(f => f.Id).ToList();
        Assert.Equal(["poison-waits", "cpu-worker-exhaustion", "cpu-runnable-tasks", "cpu-high", "cpu-other-process", "signal-wait-pressure"], ids);
        var signal = Assert.Single(PressureRules.Cpu(new CpuState { SignalWaitPctSinceStartup = 40 }), f => f.Id == "signal-wait-pressure");
        Assert.DoesNotContain(signal.NextCommands(), n => n.Contains("tune pressure", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("tsqlinspect tune cache --sort cpu", signal.NextCommands());
        Assert.Empty(PressureRules.Cpu(new CpuState { MaxWorkers = 100, CurrentWorkers = 10, AvgSqlCpuPct = 10 }));
    }

    [Fact]
    public void Memory_Rules()
    {
        var m = new MemoryState
        {
            GrantWaiters = 2,
            GrantTimeouts = 1,
            LowMemoryEvents24h = 3,
            PageLifeExpectancy = 500,
            BufferPoolMb = 64 * 1024,
            TotalPhysicalMb = 100_000,
            AvailablePhysicalMb = 1000,
            SingleUsePlanMb = 2000,
            PlanCacheMb = 4000,
            Grants = [new(55, 300_000, 300_000, 1000, 300_000, 0, "0x01", "SELECT ...")],
        };
        var ids = PressureRules.Memory(m).Select(f => f.Id).ToList();
        Assert.Equal(["memory-grants-pending", "memory-grant-timeouts", "memory-oversized-grants", "memory-low-notification", "low-page-life-expectancy", "memory-os-low", "ad-hoc-plan-bloat"], ids);
        Assert.Equal(4800, Thresholds.MinPageLifeExpectancy(64 * 1024));
        Assert.Equal(300, Thresholds.MinPageLifeExpectancy(1024));
    }

    [Fact]
    public void Memory_OversizedGrantAndCumulativeTimeouts()
    {
        var m = new MemoryState
        {
            GrantWaiters = 0,
            GrantTimeouts = 2,
            Grants =
            [
                new(51, 300_000, 300_000, 1000, 300_000, 0, "0x01", "just started", MaxUsedKb: 1000, GrantElapsedMs: 500),
                new(52, 300_000, 300_000, 1000, 300_000, 0, "0x02", "already peaked", MaxUsedKb: 250_000, GrantElapsedMs: 20_000),
                new(53, 300_000, 300_000, 1000, 300_000, 0, "0x03", "genuinely oversized", MaxUsedKb: 2000, GrantElapsedMs: 10_000),
            ],
        };
        var findings = PressureRules.Memory(m);
        var timeout = Assert.Single(findings, f => f.Id == "memory-grant-timeouts");
        Assert.Equal(150, timeout.Priority); // low when no current waiters
        Assert.Equal("since-startup", timeout.Facts["scope"]!.GetValue<string>());

        var oversized = Assert.Single(findings, f => f.Id == "memory-oversized-grants");
        Assert.Equal(53, oversized.Target["sessionId"]!.GetValue<int>());
        Assert.Equal(2000, oversized.Metrics["maxUsedKb"]!.GetValue<double>());

        // When queries are actively waiting, grant timeouts remain medium priority (50).
        var active = Assert.Single(PressureRules.Memory(m with { GrantWaiters = 1 }), f => f.Id == "memory-grant-timeouts");
        Assert.Equal(50, active.Priority);
    }
}

public class TuneCommandTests
{
    [Fact]
    public void Help_ListsTuneCommands()
    {
        var root = CommandTree.Build();
        var cmds = HelpBuilder.Full(root, ["tune"])["commands"]!.AsArray().Select(c => c!.AsObject()).ToList();
        Assert.Equal(["tune cache", "tune table", "tune proc", "tune query", "tune lint", "tune snapshot", "tune pressure", "tune rules"], cmds.Select(c => c["command"]!.GetValue<string>()));
        foreach (var name in new[] { "tune cache", "tune table", "tune proc", "tune query", "tune lint", "tune snapshot" })
            Assert.Contains("summary:{", cmds.Single(c => c["command"]!.GetValue<string>() == name)["output"]!.GetValue<string>());
        Assert.NotNull(JsonNode.Parse(Json.Serialize(HelpBuilder.Full(root, ["tune"]), false)));
    }

    [Fact]
    public void SnapshotSql_UsesLeftJoinForWaitDelta()
    {
        Assert.Contains("FROM sys.dm_os_wait_stats w2", TuneSnapshotCommand.Sql);
        Assert.Contains("LEFT JOIN #w w ON w.wait_type = w2.wait_type", TuneSnapshotCommand.Sql);
        Assert.Contains("ISNULL(w.wait_time_ms, 0)", TuneSnapshotCommand.Sql);
        Assert.Contains("RTRIM(object_name) LIKE N'%:Databases'", TuneSnapshotCommand.Sql);
        Assert.Contains("RTRIM(object_name) LIKE N'%:SQL Statistics'", TuneSnapshotCommand.Sql);
        Assert.DoesNotContain("@ms_ticks", TuneSnapshotCommand.Sql);
    }

    [Fact]
    public void PressureMemorySql_SelectsStatementOffsetAndMaxUsedMemory()
    {
        Assert.Contains("g.max_used_memory_kb", TunePressureCommand.MemorySql);
        Assert.Contains("grant_elapsed_ms", TunePressureCommand.MemorySql);
        Assert.Contains("r.statement_start_offset", TunePressureCommand.MemorySql);
        Assert.Contains("FROM sys.dm_exec_cached_plans) cp", TunePressureCommand.MemorySql);
    }

    [Fact]
    public void TuneProc_TablesSql_UsesCteWithoutTempTable()
    {
        Assert.Contains("WITH t AS", TuneProcCommand.TablesSql);
        Assert.DoesNotContain("#t", TuneProcCommand.TablesSql);
    }

    [Fact]
    public void TuneProc_StatementText_ExtractsByteOffsetsAndClips()
    {
        const string def = "CREATE PROC p AS SELECT 1; SELECT 2;";
        // "SELECT 1;" starts at char 17 (byte 34) and ends at char 25 (byte 50).
        Assert.Equal("SELECT 1;", TuneProcCommand.StatementText(def, 34, 50));
        // endByte = -1 reads to the end.
        Assert.Equal("SELECT 2;", TuneProcCommand.StatementText(def, 54, -1));
        // Long statements are clipped to 300 chars + ellipsis.
        var longDef = "SELECT " + new string('a', 400);
        var clipped = TuneProcCommand.StatementText(longDef, 0, -1);
        Assert.Equal(301, clipped.Length);
        Assert.EndsWith("…", clipped);
    }

    [Fact]
    public void StatementSql_SkipsGlobalJoinsWhenDisabled()
    {
        var withGlobal = StatementSql.Stats([], "1=1", "qs.total_worker_time", includeGlobalStats: true);
        Assert.Contains("SUM(total_worker_time)", withGlobal);
        Assert.Contains("COUNT(DISTINCT plan_handle)", withGlobal);

        var withoutGlobal = StatementSql.Stats([], "1=1", "qs.total_worker_time", includeGlobalStats: false);
        Assert.DoesNotContain("SUM(total_worker_time)", withoutGlobal);
        Assert.DoesNotContain("COUNT(DISTINCT plan_handle)", withoutGlobal);
    }

    [Fact]
    public void QueryStoreTopSql_FiltersMinExecutionsInSql()
    {
        var sql = TsqlInspect.Features.QueryStore.QueryStoreSql.Top(TsqlInspect.Features.QueryStore.QueryStoreSql.TopOrderBy("duration", "avg"));
        Assert.Contains("agg.executions >= @min", sql);
    }

    [Fact]
    public void TuneProc_QueryStoreSql_RespectsUntilWindow()
    {
        Assert.Contains("i.end_time > @from AND i.start_time < @to", TuneProcCommand.QueryStoreSql);
        Assert.Contains("AS total_cpu_ms", TuneProcCommand.QueryStoreSql);
    }

    [Fact]
    public void TuneProc_BuildStatements_AggregatesMultipleCachedPlansAndKeepsAllQueryStoreIds()
    {
        var cacheRows = new List<Row>
        {
            new()
            {
                ["plan_handle"] = "0x01",
                ["statement_start_offset"] = 10,
                ["statement_end_offset"] = 50,
                ["execution_count"] = 10L,
                ["total_cpu_ms"] = 60.0,
                ["total_duration_ms"] = 100.0,
                ["min_duration_ms"] = 5.0,
                ["max_duration_ms"] = 20.0,
                ["total_logical_reads"] = 1000L,
                ["total_spills"] = 0L,
                ["age_seconds"] = 3600L,
                ["statement_text"] = "SELECT 1",
            },
            new()
            {
                ["plan_handle"] = "0x02",
                ["statement_start_offset"] = 10,
                ["statement_end_offset"] = 50,
                ["execution_count"] = 20L,
                ["total_cpu_ms"] = 40.0,
                ["total_duration_ms"] = 300.0,
                ["min_duration_ms"] = 2.0,
                ["max_duration_ms"] = 250.0,
                ["total_logical_reads"] = 2000L,
                ["total_spills"] = 3L,
                ["age_seconds"] = 7200L,
                ["statement_text"] = "SELECT 1",
            },
            new()
            {
                ["plan_handle"] = "0x01",
                ["statement_start_offset"] = 60,
                ["statement_end_offset"] = 100,
                ["execution_count"] = 5L,
                ["total_cpu_ms"] = 100.0,
                ["total_duration_ms"] = 100.0,
                ["total_logical_reads"] = 500L,
                ["statement_text"] = "SELECT 2",
            },
        };
        var qsRows = new List<Row>
        {
            new()
            {
                ["query_id"] = 101L,
                ["offset_start"] = 10,
                ["offset_end"] = 50,
                ["plan_count"] = 2,
                ["executions"] = 30L,
                ["total_cpu_ms"] = 90.0,
                ["total_duration_ms"] = 400.0,
                ["avg_cpu_ms"] = 3.0,
                ["avg_duration_ms"] = 13.33,
            },
            new()
            {
                ["query_id"] = 102L, // second query_id at the same offset (e.g. different context_settings_id)
                ["offset_start"] = 10,
                ["offset_end"] = 50,
                ["plan_count"] = 1,
                ["executions"] = 5L,
                ["total_cpu_ms"] = 25.0,
                ["total_duration_ms"] = 50.0,
                ["avg_cpu_ms"] = 5.0,
                ["avg_duration_ms"] = 10.0,
            },
        };

        var stmts = TuneProcCommand.BuildStatements(cacheRows, qsRows, null, v => Json.From(v));
        Assert.Equal(3, stmts.Count);

        var offset10 = stmts.Single(s => s.StartOffset == 10 && s.Json["source"]!.GetValue<string>() == "both");
        var m = offset10.Json["metrics"]!.AsObject();
        Assert.Equal(30, m["executions"]!.GetValue<long>());
        Assert.Equal(100, m["totalCpuMs"]!.GetValue<double>());
        Assert.Equal(400, m["totalDurationMs"]!.GetValue<double>());
        Assert.Equal(2, m["minDurationMs"]!.GetValue<double>());
        Assert.Equal(250, m["maxDurationMs"]!.GetValue<double>());
        Assert.Equal(3, m["spills"]!.GetValue<long>());
        Assert.Equal(2, m["planCount"]!.GetValue<long>());
        Assert.Equal(50, m["pctOfProcCpu"]!.GetValue<double>());
        Assert.Equal("0x01", offset10.PlanHandle); // highest-CPU plan chosen for plan analysis
        Assert.Contains(offset10.Findings, f => f.Id == "cache-spills"); // spill from second plan is not lost
        Assert.Contains(offset10.Findings, f => f.Id == "qs-plan-variation");

        // Total pctOfProcCpu across cached statements adds up to 100%.
        var cachedPctSum = stmts.Where(s => s.Json["metrics"] is not null).Sum(s => s.Json["metrics"]!["pctOfProcCpu"]!.GetValue<double>());
        Assert.Equal(100, cachedPctSum);

        // Second query_id at offset 10 is preserved as its own Query Store entry rather than overwriting query 101.
        var extraQs = Assert.Single(stmts, s => s.Json["source"]!.GetValue<string>() == "querystore");
        Assert.Equal(102, extraQs.Json["queryStore"]!["queryId"]!.GetValue<long>());
    }

    [Fact]
    public void TuneProc_BuildStatements_RanksQueryStoreOnlyByCost()
    {
        var qsRows = new List<Row>
        {
            new() { ["query_id"] = 1L, ["offset_start"] = 10, ["offset_end"] = 30, ["executions"] = 10L, ["total_cpu_ms"] = 20.0, ["total_duration_ms"] = 50.0, ["avg_cpu_ms"] = 2.0, ["avg_duration_ms"] = 5.0 },
            new() { ["query_id"] = 2L, ["offset_start"] = 40, ["offset_end"] = 60, ["executions"] = 10L, ["total_cpu_ms"] = 500.0, ["total_duration_ms"] = 800.0, ["avg_cpu_ms"] = 50.0, ["avg_duration_ms"] = 80.0 },
        };
        var stmts = TuneProcCommand.BuildStatements([], qsRows, null, v => Json.From(v));
        Assert.Equal([2L, 1L], stmts.Select(s => s.Json["queryStore"]!["queryId"]!.GetValue<long>()));
    }

    [Fact]
    public void TuneProc_CorrelateCodeFindings_LinksStatementAndConfirmsMatchingPlanRule()
    {
        var st1 = new TuneProcCommand.ProcStatement(0, 100, "0x01", null,
            new JsonObject
            {
                ["rank"] = 1,
                ["statementKey"] = "offset:0:100",
                ["line"] = 5,
                ["endLine"] = 9,
            },
            [new Finding("plan-non-sargable-predicate"), new Finding("plan-scalar-udf")], 100, 100)
        {
            Rank = 1,
        };
        var st2 = new TuneProcCommand.ProcStatement(102, 200, "0x01", null,
            new JsonObject
            {
                ["rank"] = 2,
                ["statementKey"] = "offset:102:200",
                ["line"] = 12,
                ["endLine"] = 14,
            },
            [new Finding("plan-dynamic-cursor")], 50, 50)
        {
            Rank = 2,
        };

        List<Finding> codeFindings =
        [
            new Finding("code-missing-set-nocount").At("line", 1),
            new Finding("code-non-sargable").At("line", 7),
            new Finding("code-select-star").At("line", 6),
            new Finding("code-cursor").At("line", 12),
            new Finding("code-table-variable").At("line", 20), // unexecuted branch outside any cached statement
        ];

        TuneProcCommand.CorrelateCodeFindings(codeFindings, [st1, st2]);

        Assert.Null(codeFindings[0].Target["statementKey"]);
        Assert.Null(codeFindings[0].Facts["confirmedInPlan"]);

        Assert.Equal("offset:0:100", codeFindings[1].Target["statementKey"]!.GetValue<string>());
        Assert.Equal(1, codeFindings[1].Target["rank"]!.GetValue<int>());
        Assert.Equal("plan-non-sargable-predicate", codeFindings[1].Facts["confirmedInPlan"]!.GetValue<string>());
        Assert.Equal(CausalStatuses.Corroborated, codeFindings[1].CausalStatus);

        Assert.Equal("offset:0:100", codeFindings[2].Target["statementKey"]!.GetValue<string>());
        Assert.Null(codeFindings[2].Facts["confirmedInPlan"]);
        Assert.Equal(CausalStatuses.Unverified, codeFindings[2].CausalStatus);

        Assert.Equal("offset:102:200", codeFindings[3].Target["statementKey"]!.GetValue<string>());
        Assert.Equal(2, codeFindings[3].Target["rank"]!.GetValue<int>());
        Assert.Equal("plan-dynamic-cursor", codeFindings[3].Facts["confirmedInPlan"]!.GetValue<string>());
        Assert.Equal(CausalStatuses.Corroborated, codeFindings[3].CausalStatus);

        Assert.Null(codeFindings[4].Target["statementKey"]);
        Assert.Null(codeFindings[4].Facts["confirmedInPlan"]);
    }
}
