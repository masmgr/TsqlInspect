using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using TsqlInspect.Cli;
using TsqlInspect.Features.Plans;

namespace TsqlInspect.Tests;

public class ShowPlanAnalyzerTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", name));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RepeatedWarningsAlwaysContainObjectsWithColumnArrays(int count)
    {
        var plan = XDocument.Parse(Sample("missing-index.sqlplan"));
        var ns = plan.Root!.Name.Namespace;
        var warnings = new XElement(ns + "Warnings");
        plan.Descendants(ns + "QueryPlan").First().AddFirst(warnings);
        for (var i = 0; i < count; i++)
            warnings.Add(new XElement(ns + "ColumnsWithNoStatistics", new XElement(ns + "ColumnReference", new XAttribute("Column", "c"))));
        var result = ShowPlanAnalyzer.Analyze(plan.ToString());
        var items = result["statements"]![0]!["warnings"]!["columnsWithNoStatistics"];
        if (count == 0) Assert.Null(items);
        else
        {
            Assert.Equal(count, items!.AsArray().Count);
            Assert.All(items.AsArray(), item => Assert.Single(item!["columns"]!.AsArray()));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4000)]
    public void PlanStatementTextHonorsOutputContract(int limit)
    {
        var text = new string('x', 4500);
        var plan = XDocument.Parse(Sample("missing-index.sqlplan"));
        plan.Descendants().First(e => e.Name.LocalName == "StmtSimple").SetAttributeValue("StatementText", text);
        var parse = CommandTree.Build().Parse(["plan", "analyze", "--xml", plan.ToString(), "--max-chars", limit.ToString(CultureInfo.InvariantCulture)]);
        var ctx = new CommandContext(parse, "plan analyze");
        var result = ShowPlanAnalyzer.Analyze(plan.ToString(), PlanOutput.AnalyzeOptionsFor(ctx, false));
        Assert.Equal(limit == 0 ? text : text[..limit] + "…", result["statements"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(limit > 0, ctx.Truncations.Any(reason => reason.Contains("statements[].text")));
    }

    private static IEnumerable<string> Kinds(JsonObject analysis) =>
        analysis["issues"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>());

    [Fact]
    public void ActualPlan_DetectsImplicitConversion_AndRuntimeCounters()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("implicit-conversion.sqlplan"));
        Assert.Equal("actual", a["kind"]!.GetValue<string>());
        Assert.Contains("implicit_conversion", Kinds(a));

        var stmt = a["statements"]![0]!.AsObject();
        Assert.Equal("SELECT", stmt["statementType"]!.GetValue<string>());
        var op = stmt["operators"]![0]!.AsObject();
        Assert.Equal("Clustered Index Scan", op["physicalOp"]!.GetValue<string>());
        Assert.Equal("dbo.Customers.PK_Customers", op["object"]!.GetValue<string>());
        Assert.NotNull(op["actualRows"]);
        Assert.Contains("CONVERT_IMPLICIT", op["predicate"]!.GetValue<string>());
        Assert.Single(stmt["tree"]!.AsArray());
    }

    [Fact]
    public void EstimatedPlan_MissingIndex_GeneratesCreateStatement()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("missing-index.sqlplan"));
        Assert.Equal("estimated", a["kind"]!.GetValue<string>());
        var mi = a["statements"]![0]!["missingIndexes"]![0]!.AsObject();
        Assert.Equal("[sales].[Orders]", mi["table"]!.GetValue<string>());
        var create = mi["createStatement"]!.GetValue<string>();
        Assert.StartsWith("CREATE NONCLUSTERED INDEX [IX_Orders_OrderDate] ON [sales].[Orders] ([OrderDate])", create);
        Assert.Contains("low_impact_index", Kinds(a));
        Assert.DoesNotContain("missing_index", Kinds(a));
    }

    [Fact]
    public void OperatorTree_ParentChildAndCostPercentages()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("missing-index.sqlplan"));
        var ops = a["statements"]![0]!["operators"]!.AsArray().Select(o => o!.AsObject()).ToList();
        Assert.True(ops.Count > 2);
        Assert.Null(ops[0]["parentNodeId"]);
        var ids = ops.Select(o => o["nodeId"]!.GetValue<int>()).ToHashSet();
        Assert.All(ops.Skip(1), o => Assert.Contains(o["parentNodeId"]!.GetValue<int>(), ids));
        var total = ops.Sum(o => o["costPercent"]?.GetValue<double>() ?? 0);
        Assert.InRange(total, 95, 105);
        Assert.NotEmpty(a["statements"]![0]!["hotspots"]!.AsArray());
    }

    [Fact]
    public void NoOperators_OmitsOperatorList()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("missing-index.sqlplan"), new AnalyzeOptions { IncludeOperators = false });
        var stmt = a["statements"]![0]!.AsObject();
        Assert.False(stmt.ContainsKey("operators"));
        Assert.True(stmt.ContainsKey("tree"));
    }

    [Fact]
    public void SyntheticPlan_SpillAndMisestimate()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT ..." StatementType="SELECT" StatementSubTreeCost="10" StatementEstRows="10" StatementOptmEarlyAbortReason="TimeOut">
                  <QueryPlan DegreeOfParallelism="1">
                    <RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="10" EstimatedTotalSubtreeCost="10">
                      <Warnings><SpillToTempDb SpillLevel="2" SpilledThreadCount="1" /></Warnings>
                      <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" ActualExecutions="1" /></RunTimeInformation>
                      <Sort>
                        <RelOp NodeId="1" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="10" EstimatedTotalSubtreeCost="2" TableCardinality="50000">
                          <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" ActualExecutions="1" /></RunTimeInformation>
                          <TableScan><Object Database="[db]" Schema="[dbo]" Table="[T]" /></TableScan>
                        </RelOp>
                      </Sort>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var a = ShowPlanAnalyzer.Analyze(xml);
        var kinds = Kinds(a).ToList();
        Assert.Contains("spill", kinds);
        Assert.Contains("cardinality_misestimate", kinds);
        Assert.Contains("optimizer_early_abort", kinds);
        var ops = a["statements"]![0]!["operators"]!.AsArray();
        Assert.Equal(80, ops[0]!["costPercent"]!.GetValue<double>());
        Assert.Equal(20, ops[1]!["costPercent"]!.GetValue<double>());
        Assert.Equal("dbo.T", ops[1]!["object"]!.GetValue<string>());
    }

    [Fact]
    public void GoodEnoughPlanFound_IsNotAnIssue()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("implicit-conversion.sqlplan"));
        Assert.DoesNotContain("optimizer_early_abort", Kinds(a));
    }

    [Fact]
    public void InvalidXml_Throws()
    {
        Assert.ThrowsAny<XmlException>(() => ShowPlanAnalyzer.Analyze("<NotAPlan/>"));
        Assert.ThrowsAny<XmlException>(() => ShowPlanAnalyzer.Analyze("not xml"));
    }

    [Fact]
    public void StatsUsage_AndOperatorColumns_AreExtracted()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("missing-index.sqlplan"));
        var stmt = a["statements"]![0]!.AsObject();
        var stats = stmt["statsUsage"]!.AsArray();
        Assert.Equal(5, stats.Count);
        var first = stats[0]!.AsObject();
        Assert.Equal("sales.Orders", first["table"]!.GetValue<string>());
        Assert.Equal("IX_Orders_Customer", first["statistics"]!.GetValue<string>());
        Assert.Equal(100, first["samplingPercent"]!.GetValue<double>());

        var ops = stmt["operators"]!.AsArray().Select(x => x!.AsObject()).ToList();
        var hash = ops.Single(o => o["nodeId"]!.GetValue<int>() == 1);
        Assert.Contains("o.Status", hash["hashKeysBuild"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("o.Status", hash["outputColumns"]!.AsArray().Select(x => x!.GetValue<string>()));

        var merge = ops.Single(o => o["nodeId"]!.GetValue<int>() == 2);
        Assert.Contains("o.OrderId", merge["outerJoinColumns"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("i.OrderId", merge["innerJoinColumns"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("OrderId", merge["residualPredicate"]!.GetValue<string>());
    }

    [Fact]
    public void SeekPredicate_IncludesColumnAndOperator_IncludingSpoolAndRanges()
    {
        var spool = ShowPlanAnalyzer.Analyze(Sample("eager-index-spool.sqlplan"));
        var spoolOps = spool["statements"]![0]!["operators"]!.AsArray().Select(x => x!.AsObject()).ToList();
        var spoolNode = spoolOps.Single(o => o["nodeId"]!.GetValue<int>() == 3);
        Assert.StartsWith("a.CustomerId = ", spoolNode["seekPredicate"]!.GetValue<string>());

        var sortNode = spoolOps.Single(o => o["nodeId"]!.GetValue<int>() == 2);
        Assert.Equal(["a.LoggedAt DESC"], sortNode["orderBy"]!.AsArray().Select(x => x!.GetValue<string>()));
        var nlNode = spoolOps.Single(o => o["nodeId"]!.GetValue<int>() == 0);
        Assert.Equal(["c.CustomerId"], nlNode["outerReferences"]!.AsArray().Select(x => x!.GetValue<string>()));
        // Tree shows estExecs when > 1 on estimated plans.
        Assert.Contains(spool["statements"]![0]!["tree"]!.AsArray().Select(x => x!.GetValue<string>()), line => line.Contains("estExecs=2000"));

        const string rangeXml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT ..." StatementType="SELECT" StatementSubTreeCost="1" StatementEstRows="10">
                  <QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                      <IndexScan>
                        <Object Schema="[dbo]" Table="[Orders]" Index="[IX_Orders]" Alias="[o]" />
                        <SeekPredicates>
                          <SeekPredicateNew>
                            <SeekKeys>
                              <Prefix ScanType="EQ">
                                <RangeColumns><ColumnReference Schema="[dbo]" Table="[Orders]" Alias="[o]" Column="TenantId" /></RangeColumns>
                                <RangeExpressions><ScalarOperator ScalarString="[@TenantId]" /></RangeExpressions>
                              </Prefix>
                              <StartRange ScanType="GE">
                                <RangeColumns><ColumnReference Schema="[dbo]" Table="[Orders]" Alias="[o]" Column="OrderDate" /></RangeColumns>
                                <RangeExpressions><ScalarOperator ScalarString="[@From]" /></RangeExpressions>
                              </StartRange>
                              <EndRange ScanType="LT">
                                <RangeColumns><ColumnReference Schema="[dbo]" Table="[Orders]" Alias="[o]" Column="OrderDate" /></RangeColumns>
                                <RangeExpressions><ScalarOperator ScalarString="[@To]" /></RangeExpressions>
                              </EndRange>
                            </SeekKeys>
                          </SeekPredicateNew>
                        </SeekPredicates>
                      </IndexScan>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var r = ShowPlanAnalyzer.Analyze(rangeXml);
        var op = r["statements"]![0]!["operators"]![0]!.AsObject();
        Assert.Equal("o.TenantId = [@TenantId] AND o.OrderDate >= [@From] AND o.OrderDate < [@To]", op["seekPredicate"]!.GetValue<string>());
    }

    [Fact]
    public void ActualPlan_ComputesSelfTimes_RanksRuntimeHotspots_AndDetectsParallelSkew()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT ..." StatementType="SELECT" StatementSubTreeCost="100" StatementEstRows="10">
                  <QueryPlan DegreeOfParallelism="4">
                    <QueryTimeStats ElapsedTime="1000" CpuTime="1200" />
                    <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="10" EstimatedTotalSubtreeCost="100" Parallel="1" EstimatedExecutionMode="Row">
                      <RunTimeInformation>
                        <RunTimeCountersPerThread Thread="1" ActualRows="10" ActualExecutions="1" ActualElapsedms="1000" ActualCPUms="1200" ActualExecutionMode="Row" />
                      </RunTimeInformation>
                      <NestedLoops>
                        <RelOp NodeId="1" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="10000" EstimatedTotalSubtreeCost="95" Parallel="1" EstimatedExecutionMode="Row">
                          <RunTimeInformation>
                            <RunTimeCountersPerThread Thread="1" ActualRows="9000" ActualExecutions="1" ActualElapsedms="100" ActualCPUms="100" ActualLogicalReads="50" ActualExecutionMode="Row" />
                            <RunTimeCountersPerThread Thread="2" ActualRows="500" ActualExecutions="1" ActualElapsedms="10" ActualCPUms="10" ActualLogicalReads="10" ActualExecutionMode="Row" />
                            <RunTimeCountersPerThread Thread="3" ActualRows="300" ActualExecutions="1" ActualElapsedms="5" ActualCPUms="5" ActualLogicalReads="5" ActualExecutionMode="Row" />
                            <RunTimeCountersPerThread Thread="4" ActualRows="200" ActualExecutions="1" ActualElapsedms="5" ActualCPUms="5" ActualLogicalReads="5" ActualExecutionMode="Row" />
                          </RunTimeInformation>
                          <IndexScan><Object Schema="[dbo]" Table="[A]" Index="[IX_A]" /></IndexScan>
                        </RelOp>
                        <RelOp NodeId="2" PhysicalOp="Clustered Index Seek" LogicalOp="Clustered Index Seek" EstimateRows="1" EstimatedTotalSubtreeCost="1" Parallel="1" EstimatedExecutionMode="Row">
                          <RunTimeInformation>
                            <RunTimeCountersPerThread Thread="1" ActualRows="10" ActualRowsRead="50000" ActualExecutions="10000" ActualElapsedms="850" ActualCPUms="1050" ActualLogicalReads="40000" ActualPhysicalReads="12" ActualExecutionMode="Row" />
                          </RunTimeInformation>
                          <IndexScan><Object Schema="[dbo]" Table="[B]" Index="[PK_B]" /></IndexScan>
                        </RelOp>
                      </NestedLoops>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;

        var a = ShowPlanAnalyzer.Analyze(xml);
        var stmt = a["statements"]![0]!.AsObject();
        Assert.Equal(40070, stmt["actualLogicalReads"]!.GetValue<double>());

        var ops = stmt["operators"]!.AsArray().Select(x => x!.AsObject()).ToList();
        var nl = ops.Single(o => o["nodeId"]!.GetValue<int>() == 0);
        var scan = ops.Single(o => o["nodeId"]!.GetValue<int>() == 1);
        var seek = ops.Single(o => o["nodeId"]!.GetValue<int>() == 2);

        // Node 0 selfCpu = 1200 - (120 + 1050) = 30; selfElapsed = 1000 - (100 + 850) = 50.
        Assert.Equal(30, nl["selfCpuMs"]!.GetValue<double>());
        Assert.Equal(50, nl["selfElapsedMs"]!.GetValue<double>());
        Assert.Equal(1050, seek["selfCpuMs"]!.GetValue<double>());
        Assert.Equal(12, seek["actualPhysicalReads"]!.GetValue<double>());

        // Hotspot #1 must be Node 2 (low estimated cost 1%, huge actual CPU & logical reads), not Node 1 (95% estimated cost).
        var topHotspot = stmt["hotspots"]![0]!.AsObject();
        Assert.Equal(2, topHotspot["nodeId"]!.GetValue<int>());
        Assert.NotEqual("estimatedCost", topHotspot["basis"]!.GetValue<string>());
        Assert.Equal(40000, topHotspot["actualLogicalReads"]!.GetValue<double>());

        // Tree line for Node 2 includes execs, rowsRead, reads, selfCpu, selfMs.
        var seekLine = stmt["tree"]!.AsArray().Select(x => x!.GetValue<string>()).Single(l => l.Contains("#2 "));
        Assert.Contains("execs=10000", seekLine);
        Assert.Contains("rowsRead=50000", seekLine);
        Assert.Contains("reads=40000", seekLine);
        Assert.Contains("selfCpu=1050ms", seekLine);
        Assert.Contains("selfMs=850ms", seekLine);

        // Parallel skew detected on Node 1 (9000 / 10000 = 90% on 1 of 4 threads).
        Assert.NotNull(scan["threadSkew"]);
        Assert.Equal(90, scan["threadSkew"]!["maxThreadPct"]!.GetValue<double>());
        Assert.Contains("parallel_skew", Kinds(a));
        var skewIssue = a["issues"]!.AsArray().First(i => i!["kind"]!.GetValue<string>() == "parallel_skew")!;
        Assert.Equal("plan-parallel-skew", skewIssue["ruleId"]!.GetValue<string>());
    }

    [Fact]
    public void BatchMode_SelfTimes_AreNotSubtractedByChildren()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT ..." StatementType="SELECT" StatementSubTreeCost="5" StatementEstRows="100">
                  <QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Hash Match" LogicalOp="Aggregate" EstimateRows="10" EstimatedTotalSubtreeCost="5" EstimatedExecutionMode="Batch">
                      <RunTimeInformation>
                        <RunTimeCountersPerThread Thread="1" ActualRows="10" ActualExecutions="1" ActualElapsedms="40" ActualCPUms="35" ActualExecutionMode="Batch" />
                      </RunTimeInformation>
                      <Hash>
                        <RelOp NodeId="1" PhysicalOp="Columnstore Index Scan" LogicalOp="Columnstore Index Scan" EstimateRows="1000" EstimatedTotalSubtreeCost="2" EstimatedExecutionMode="Batch">
                          <RunTimeInformation>
                            <RunTimeCountersPerThread Thread="1" ActualRows="1000" ActualExecutions="1" ActualElapsedms="60" ActualCPUms="55" ActualExecutionMode="Batch" />
                          </RunTimeInformation>
                          <IndexScan><Object Schema="[dbo]" Table="[Fact]" Index="[CCI]" /></IndexScan>
                        </RelOp>
                      </Hash>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var a = ShowPlanAnalyzer.Analyze(xml);
        var hash = a["statements"]![0]!["operators"]![0]!.AsObject();
        Assert.Equal("Batch", hash["actualExecutionMode"]!.GetValue<string>());
        Assert.Equal(35, hash["selfCpuMs"]!.GetValue<double>());
        Assert.Equal(40, hash["selfElapsedMs"]!.GetValue<double>());
    }

    [Fact]
    public void PlanOutput_Combine_AttachesMatchingRules_AndRespectsNoRules()
    {
        var a = ShowPlanAnalyzer.Analyze(Sample("implicit-conversion.sqlplan"));
        var combined = PlanOutput.Combine([a.DeepClone().AsObject()], includeRules: true);
        Assert.NotNull(combined["rules"]!["plan-implicit-conversion"]);
        Assert.NotNull(combined["rules"]!["plan-implicit-conversion"]!["fix"]);

        var withoutRules = PlanOutput.Combine([a.DeepClone().AsObject()], includeRules: false);
        Assert.False(withoutRules.ContainsKey("rules"));
    }

    [Fact]
    public void PlanDiffer_ComparesRuntimeMetricsAndIssues()
    {
        const string beforeXml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T WHERE Code = @1" StatementType="SELECT" StatementSubTreeCost="10" StatementEstRows="1" QueryPlanHash="0xAAA1">
                  <QueryPlan>
                    <QueryTimeStats ElapsedTime="500" CpuTime="480" />
                    <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" EstimatedTotalSubtreeCost="10" TableCardinality="50000">
                      <RunTimeInformation>
                        <RunTimeCountersPerThread Thread="0" ActualRows="1" ActualExecutions="1" ActualElapsedms="500" ActualCPUms="480" ActualLogicalReads="5000" ActualExecutionMode="Row" />
                      </RunTimeInformation>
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
        const string afterXml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T WHERE Code = @1" StatementType="SELECT" StatementSubTreeCost="0.0033" StatementEstRows="1" QueryPlanHash="0xBBB2">
                  <QueryPlan>
                    <QueryTimeStats ElapsedTime="2" CpuTime="1" />
                    <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1" EstimatedTotalSubtreeCost="0.0033">
                      <RunTimeInformation>
                        <RunTimeCountersPerThread Thread="0" ActualRows="1" ActualExecutions="1" ActualElapsedms="2" ActualCPUms="1" ActualLogicalReads="4" ActualExecutionMode="Row" />
                      </RunTimeInformation>
                      <IndexScan>
                        <Object Schema="[dbo]" Table="[T]" Index="[IX_T_Code]" />
                      </IndexScan>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;

        var before = ShowPlanAnalyzer.Analyze(beforeXml);
        var after = ShowPlanAnalyzer.Analyze(afterXml);

        var improved = PlanDiffer.Diff(before, after);
        Assert.Equal("improved", improved["summary"]!["verdict"]!.GetValue<string>());
        Assert.Equal(-498, improved["summary"]!["elapsedMsDelta"]!.GetValue<double>());
        Assert.Equal(-4996, improved["summary"]!["logicalReadsDelta"]!.GetValue<double>());
        Assert.True(improved["statements"]![0]!["planChanged"]!.GetValue<bool>());
        Assert.Contains(improved["findings"]!["resolved"]!.AsArray(), i => i!["id"]!.GetValue<string>() == "plan-implicit-conversion");
        Assert.Empty(improved["findings"]!["introduced"]!.AsArray());

        var regressed = PlanDiffer.Diff(after, before);
        Assert.Equal("regressed", regressed["summary"]!["verdict"]!.GetValue<string>());
        Assert.Contains(regressed["findings"]!["introduced"]!.AsArray(), i => i!["id"]!.GetValue<string>() == "plan-implicit-conversion");

        var unchanged = PlanDiffer.Diff(after, after);
        Assert.Equal("unchanged", unchanged["summary"]!["verdict"]!.GetValue<string>());
        Assert.False(unchanged["statements"]![0]!["planChanged"]!.GetValue<bool>());
    }

    [Fact]
    public void ZeroStatementCost_NullCostPercent_DoesNotTriggerLookupScanOrSort()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T ORDER BY C1" StatementType="SELECT" StatementSubTreeCost="0" StatementEstRows="1">
                  <QueryPlan>
                    <RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="1" EstimatedTotalSubtreeCost="0">
                      <Sort>
                        <RelOp NodeId="1" PhysicalOp="Key Lookup" LogicalOp="Key Lookup" EstimateRows="1" EstimatedTotalSubtreeCost="0">
                          <IndexScan Lookup="1">
                            <Object Schema="[dbo]" Table="[T]" Index="[PK_T]" />
                            <RelOp NodeId="2" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="1" EstimatedRowsRead="50000" EstimatedTotalSubtreeCost="0">
                              <TableScan>
                                <Object Schema="[dbo]" Table="[T]" />
                              </TableScan>
                            </RelOp>
                          </IndexScan>
                        </RelOp>
                      </Sort>
                    </RelOp>
                  </QueryPlan>
                </StmtSimple>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;

        var analysis = ShowPlanAnalyzer.Analyze(xml);
        var kinds = analysis["issues"]!.AsArray()
            .Select(i => i!["kind"]!.GetValue<string>())
            .ToList();

        Assert.DoesNotContain("lookup", kinds);
        Assert.DoesNotContain("scan", kinds);
        Assert.DoesNotContain("sort", kinds);
    }
}
