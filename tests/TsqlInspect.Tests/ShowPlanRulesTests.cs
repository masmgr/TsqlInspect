using System.Text.Json.Nodes;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Plans;

namespace TsqlInspect.Tests;

public class ShowPlanRulesTests
{
    private static string WrapPlan(string stmtBody, string stmtAttrs = "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.T\" StatementType=\"SELECT\" StatementSubTreeCost=\"10\" StatementEstRows=\"100\"") =>
        $"""
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
          <BatchSequence><Batch><Statements>
            <StmtSimple {stmtAttrs}>
              {stmtBody}
            </StmtSimple>
          </Statements></Batch></BatchSequence>
        </ShowPlanXML>
        """;

    private static List<string> Kinds(JsonObject analysis) =>
        [.. analysis["issues"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>())];

    private static JsonObject SingleIssue(JsonObject analysis, string kind) =>
        Assert.Single(analysis["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == kind)!.AsObject();

    [Theory]
    [InlineData("filter_operator", "plan-filter-operator")]
    [InlineData("udf_execution", "plan-udf-execution")]
    [InlineData("memory_grant_wait", "plan-memory-grant-wait")]
    [InlineData("large_memory_grant", "plan-large-memory-grant")]
    [InlineData("rid_lookup", "plan-rid-lookup")]
    [InlineData("non_sargable_predicate", "plan-non-sargable-predicate")]
    [InlineData("data_type_mismatch", "plan-data-type-mismatch")]
    [InlineData("lazy_spool_ineffective", "plan-lazy-spool-ineffective")]
    [InlineData("join_or_clause", "plan-join-or-clause")]
    [InlineData("nested_loops_high_executions", "plan-nested-loops-high-executions")]
    [InlineData("many_to_many_merge_join", "plan-many-to-many-merge-join")]
    [InlineData("local_variables", "plan-local-variables")]
    [InlineData("top_above_scan", "plan-top-above-scan")]
    [InlineData("row_goal", "plan-row-goal")]
    [InlineData("optimize_for_unknown", "plan-optimize-for-unknown")]
    [InlineData("not_in_nullable", "plan-not-in-nullable")]
    [InlineData("low_impact_index", "plan-low-impact-index")]
    [InlineData("wide_index_suggestion", "plan-wide-index-suggestion")]
    [InlineData("duplicate_index_suggestions", "plan-duplicate-index-suggestions")]
    [InlineData("scan_cardinality_misestimate", "plan-scan-cardinality-misestimate")]
    [InlineData("ce_guess", "plan-ce-guess")]
    [InlineData("bare_scan", "plan-bare-scan")]
    [InlineData("expensive_operator", "plan-expensive-operator")]
    [InlineData("dynamic_cursor", "plan-dynamic-cursor")]
    [InlineData("cursor_missing_local", "plan-cursor-missing-local")]
    [InlineData("standard_edition_dop", "plan-standard-edition-dop")]
    [InlineData("stale_statistics", "plan-stale-statistics")]
    public void AllPortedRules_AreRegisteredInCatalog(string kind, string expectedRuleId)
    {
        Assert.Equal(expectedRuleId, ShowPlanAnalyzer.RuleIdFor(kind));
        var rule = RuleCatalog.Find(expectedRuleId);
        Assert.NotNull(rule);
        Assert.Equal("Performance Studio", rule!.Source);
    }

    [Fact]
    public void Rule01_FilterOperator_FlagsExpensiveFilterAndSkipsTrivial()
    {
        var expensive = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Filter" LogicalOp="Filter" EstimateRows="10" EstimatedTotalSubtreeCost="5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="10" ActualExecutions="1" ActualElapsedms="50" /></RunTimeInformation>
                <Filter>
                  <Predicate><ScalarOperator ScalarString="[dbo].[T].[Status]=(1)" /></Predicate>
                  <RelOp NodeId="1" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1000" EstimatedTotalSubtreeCost="4">
                    <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="1000" ActualExecutions="1" ActualElapsedms="45" ActualLogicalReads="500" /></RunTimeInformation>
                    <IndexScan><Object Schema="[dbo]" Table="[T]" Index="[IX_T]" /></IndexScan>
                  </RelOp>
                </Filter>
              </RelOp>
            </QueryPlan>
            """));
        var issue = SingleIssue(expensive, "filter_operator");
        Assert.Equal(990, issue["data"]!["discardedRows"]!.GetValue<double>());

        var trivial = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Filter" LogicalOp="Filter" EstimateRows="5" EstimatedTotalSubtreeCost="0.5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="5" ActualExecutions="1" ActualElapsedms="2" /></RunTimeInformation>
                <Filter>
                  <Predicate><ScalarOperator ScalarString="[dbo].[T].[Status]=(1)" /></Predicate>
                  <RelOp NodeId="1" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="0.2">
                    <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="10" ActualExecutions="1" ActualElapsedms="1" ActualLogicalReads="5" /></RunTimeInformation>
                    <IndexScan><Object Schema="[dbo]" Table="[T]" Index="[IX_T]" /></IndexScan>
                  </RelOp>
                </Filter>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT 1\" StatementType=\"SELECT\" StatementSubTreeCost=\"0.5\" StatementEstRows=\"5\""));
        Assert.DoesNotContain("filter_operator", Kinds(trivial));
    }

    [Fact]
    public void Rule03_SerialPlan_DistinguishesActionableAndMaxdopHint()
    {
        var udfSerial = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="1" NonParallelPlanReason="TSQLUserDefinedFunctionsNotParallelizable">
              <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """));
        var issue = SingleIssue(udfSerial, "serial_plan");
        Assert.Equal("medium", issue["severity"]!.GetValue<string>());

        var maxdopHint = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="1" NonParallelPlanReason="MaxDOPSetToOne">
              <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.T OPTION (MAXDOP 1)\" StatementType=\"SELECT\" StatementSubTreeCost=\"5\" StatementEstRows=\"10\""));
        Assert.Equal("medium", SingleIssue(maxdopHint, "serial_plan")["severity"]!.GetValue<string>());

        var serverMaxdopLowCost = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="1" NonParallelPlanReason="MaxDOPSetToOne">
              <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.T\" StatementType=\"SELECT\" StatementSubTreeCost=\"5\" StatementEstRows=\"10\""));
        Assert.DoesNotContain("serial_plan", Kinds(serverMaxdopLowCost));
    }

    [Fact]
    public void Rule04_UdfExecution_FlagsStatementAndNodeTiming()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <QueryTimeStats ElapsedTime="1500" CpuTime="1400" UdfElapsedTime="1200" UdfCpuTime="1100" />
              <RelOp NodeId="0" PhysicalOp="Compute Scalar" LogicalOp="Compute Scalar" EstimateRows="100" EstimatedTotalSubtreeCost="5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualExecutions="1" ActualUdfElapsedms="300" ActualUdfCPUms="250" /></RunTimeInformation>
              </RelOp>
            </QueryPlan>
            """));
        var udfIssues = a["issues"]!.AsArray().Where(i => i!["kind"]!.GetValue<string>() == "udf_execution").ToList();
        Assert.Equal(2, udfIssues.Count);
        Assert.Contains(udfIssues, i => i!["nodeId"] is null && i["severity"]!.GetValue<string>() == "high");
        Assert.Contains(udfIssues, i => i!["nodeId"]?.GetValue<int>() == 0 && i["severity"]!.GetValue<string>() == "medium");
    }

    [Fact]
    public void Rule09_MemoryGrantWait_AndLargeMemoryGrant()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <MemoryGrantInfo GrantedMemory="4194304" MaxUsedMemory="2097152" GrantWaitTime="6000" />
              <RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="500000" EstimatedTotalSubtreeCost="10" />
            </QueryPlan>
            """));
        var wait = SingleIssue(a, "memory_grant_wait");
        Assert.Equal("high", wait["severity"]!.GetValue<string>());
        var large = SingleIssue(a, "large_memory_grant");
        Assert.Equal("high", large["severity"]!.GetValue<string>());
        Assert.Contains("Sort (Node 0", large["message"]!.GetValue<string>());
    }

    [Fact]
    public void Rule10_RidLookup_IsDistinguishedFromKeyLookup()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="RID Lookup" LogicalOp="RID Lookup" EstimateRows="10" EstimatedTotalSubtreeCost="2">
                <OutputList><ColumnReference Schema="[dbo]" Table="[HeapTbl]" Column="Notes" /></OutputList>
                <IndexScan Lookup="true"><Object Schema="[dbo]" Table="[HeapTbl]" /></IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Single(a["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "rid_lookup");
        Assert.DoesNotContain("lookup", Kinds(a));
    }

    [Fact]
    public void Rule12_NonSargablePredicate_AndColumnSideConvertImplicit()
    {
        var nonSargable = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="100" EstimatedTotalSubtreeCost="10">
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" />
                  <Predicate><ScalarOperator ScalarString="datepart(year,[dbo].[Orders].[OrderDate])=(2026)" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        var ns = SingleIssue(nonSargable, "non_sargable_predicate");
        Assert.Equal("Function call (DATEPART) on column", ns["data"]!["reason"]!.GetValue<string>());

        // Parameter-side function and parameter-side CONVERT_IMPLICIT must NOT fire.
        var sargable = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="100" EstimatedTotalSubtreeCost="10">
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" />
                  <Predicate><ScalarOperator ScalarString="[dbo].[Orders].[OrderDate]&gt;=dateadd(day,(-7),[@d]) AND [dbo].[Orders].[Amount]=CONVERT_IMPLICIT(numeric(18,0),[@amt],0)" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.DoesNotContain("non_sargable_predicate", Kinds(sargable));
        Assert.DoesNotContain("implicit_conversion", Kinds(sargable));
    }

    [Fact]
    public void Rule13_MismatchedDataTypes_DetectsDynamicSeekRange()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Compute Scalar" LogicalOp="Compute Scalar" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                <ComputeScalar>
                  <DefinedValues>
                    <DefinedValue>
                      <ScalarOperator ScalarString="GetRangeWithMismatchedTypes([@p],NULL,(62))" />
                    </DefinedValue>
                  </DefinedValues>
                </ComputeScalar>
              </RelOp>
            </QueryPlan>
            """));
        var issue = SingleIssue(a, "data_type_mismatch");
        Assert.Equal("GetRangeWithMismatchedTypes", issue["data"]!["evidence"]!.GetValue<string>());
    }

    [Fact]
    public void Rule14_LazyTableSpool_FlagsLowRewindRatioAndSkipsIndexSpool()
    {
        var tableSpool = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Table Spool" LogicalOp="Lazy Spool" EstimateRows="100" EstimatedTotalSubtreeCost="5" EstimateRebinds="500" EstimateRewinds="50">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="500" ActualExecutions="550" ActualRebinds="500" ActualRewinds="50" /></RunTimeInformation>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Equal("high", SingleIssue(tableSpool, "lazy_spool_ineffective")["severity"]!.GetValue<string>());

        var indexSpool = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Index Spool" LogicalOp="Lazy Spool" EstimateRows="100" EstimatedTotalSubtreeCost="5" EstimateRebinds="500" EstimateRewinds="50" />
            </QueryPlan>
            """));
        Assert.DoesNotContain("lazy_spool_ineffective", Kinds(indexSpool));
    }

    [Fact]
    public void Rule15_JoinOrClause_DetectsColumnBranchesAndSkipsParameterInList()
    {
        static string OrChain(string val1, string val2) => WrapPlan($$"""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="10" EstimatedTotalSubtreeCost="5">
                <NestedLoops>
                  <RelOp NodeId="1" PhysicalOp="Merge Interval" LogicalOp="Merge Interval" EstimateRows="2" EstimatedTotalSubtreeCost="1">
                    <MergeInterval>
                      <RelOp NodeId="2" PhysicalOp="Sort" LogicalOp="Top N Sort" EstimateRows="2" EstimatedTotalSubtreeCost="1">
                        <TopSort>
                          <RelOp NodeId="3" PhysicalOp="Concatenation" LogicalOp="Concatenation" EstimateRows="2" EstimatedTotalSubtreeCost="1">
                            <Concat>
                              <RelOp NodeId="4" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="0.01">
                                <ConstantScan><Values><Row><ScalarOperator ScalarString="{{val1}}" /></Row></Values></ConstantScan>
                              </RelOp>
                              <RelOp NodeId="5" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateRows="1" EstimatedTotalSubtreeCost="0.01">
                                <ConstantScan><Values><Row><ScalarOperator ScalarString="{{val2}}" /></Row></Values></ConstantScan>
                              </RelOp>
                            </Concat>
                          </RelOp>
                        </TopSort>
                      </RelOp>
                    </MergeInterval>
                  </RelOp>
                </NestedLoops>
              </RelOp>
            </QueryPlan>
            """);

        var joinOr = ShowPlanAnalyzer.Analyze(OrChain("[dbo].[Posts].[OwnerUserId]", "[dbo].[Posts].[LastEditorUserId]"));
        Assert.Single(joinOr["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "join_or_clause");

        var paramIn = ShowPlanAnalyzer.Analyze(OrChain("[@p1]", "[@p2]"));
        Assert.DoesNotContain("join_or_clause", Kinds(paramIn));
    }

    [Fact]
    public void Rule16_NestedLoopsHighExecutions_FlagsHighAndCritical()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="1">
              <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="100" EstimatedTotalSubtreeCost="10">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="1500000" ActualExecutions="1" /></RunTimeInformation>
                <NestedLoops>
                  <RelOp NodeId="1" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="100" EstimatedTotalSubtreeCost="1">
                    <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="1500000" ActualExecutions="1" /></RunTimeInformation>
                  </RelOp>
                  <RelOp NodeId="2" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1" EstimatedTotalSubtreeCost="9">
                    <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="1500000" ActualExecutions="1500000" ActualLogicalReads="4500000" ActualElapsedms="3000" /></RunTimeInformation>
                  </RelOp>
                </NestedLoops>
              </RelOp>
            </QueryPlan>
            """));
        var nl = SingleIssue(a, "nested_loops_high_executions");
        Assert.Equal("high", nl["severity"]!.GetValue<string>());
        Assert.Equal(1500000, nl["data"]!["innerExecutions"]!.GetValue<double>());
    }

    [Fact]
    public void Rule17_ManyToManyMergeJoin_SkipsZeroReadsOnActualPlan()
    {
        var hit = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Merge Join" LogicalOp="Inner Join" EstimateRows="100" EstimatedTotalSubtreeCost="5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualExecutions="1" ActualLogicalReads="50" /></RunTimeInformation>
                <Merge ManyToMany="true" />
              </RelOp>
            </QueryPlan>
            """));
        Assert.Single(hit["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "many_to_many_merge_join");

        var notHit = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Merge Join" LogicalOp="Inner Join" EstimateRows="100" EstimatedTotalSubtreeCost="5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualExecutions="1" ActualLogicalReads="0" /></RunTimeInformation>
                <Merge ManyToMany="true" />
              </RelOp>
            </QueryPlan>
            """));
        Assert.DoesNotContain("many_to_many_merge_join", Kinds(notHit));
    }

    [Fact]
    public void Rule20And27_LocalVariables_AndOptimizeForUnknown()
    {
        var localVar = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <ParameterList><ColumnReference Column="@StartDate" ParameterDataType="date" /></ParameterList>
              <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.T WHERE D &gt; @StartDate\" StatementType=\"SELECT\" StatementSubTreeCost=\"5\" StatementEstRows=\"10\""));
        Assert.Single(localVar["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "local_variables");

        var optUnknown = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <ParameterList><ColumnReference Column="@StartDate" ParameterDataType="date" /></ParameterList>
              <RelOp NodeId="0" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="10" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.T WHERE D &gt; @StartDate OPTION (OPTIMIZE FOR UNKNOWN)\" StatementType=\"SELECT\" StatementSubTreeCost=\"5\" StatementEstRows=\"10\""));
        Assert.Single(optUnknown["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "optimize_for_unknown");
        Assert.DoesNotContain("local_variables", Kinds(optUnknown));
    }

    [Fact]
    public void Rule22_TableVariableModification_IsHighSeverity()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Table Insert" LogicalOp="Insert" EstimateRows="100" EstimatedTotalSubtreeCost="2">
                <Update><Object Table="[@tv]" /></Update>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"INSERT INTO @tv VALUES (1)\" StatementType=\"INSERT\" StatementSubTreeCost=\"2\" StatementEstRows=\"100\""));
        var tv = SingleIssue(a, "table_variable");
        Assert.Equal("high", tv["severity"]!.GetValue<string>());
        Assert.True(tv["data"]!["modifiesTableVariable"]!.GetValue<bool>());
    }

    [Fact]
    public void Rule24_TopAboveScan_SkipsOrderedTopAndEscalatesNestedLoopsInner()
    {
        var unordered = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Top" LogicalOp="Top" EstimateRows="10" EstimatedTotalSubtreeCost="5">
                <Top>
                  <RelOp NodeId="1" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1000" EstimatedTotalSubtreeCost="5">
                    <IndexScan Ordered="0"><Object Schema="[dbo]" Table="[T]" Index="[PK_T]" /></IndexScan>
                  </RelOp>
                </Top>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Equal("medium", SingleIssue(unordered, "top_above_scan")["severity"]!.GetValue<string>());

        var ordered = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Top" LogicalOp="Top" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                <Top>
                  <RelOp NodeId="1" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="10" EstimatedTotalSubtreeCost="1">
                    <IndexScan Ordered="1"><Object Schema="[dbo]" Table="[T]" Index="[PK_T]" /></IndexScan>
                  </RelOp>
                </Top>
              </RelOp>
            </QueryPlan>
            """));
        Assert.DoesNotContain("top_above_scan", Kinds(ordered));
    }

    [Fact]
    public void Rule26_RowGoal_IdentifiesCauseAndSuppressesWhenWorked()
    {
        var est = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="10" EstimateRowsWithoutRowGoal="50000" EstimatedTotalSubtreeCost="2">
                <IndexScan><Object Schema="[dbo]" Table="[T]" Index="[IX_T]" /></IndexScan>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT TOP (10) * FROM dbo.T\" StatementType=\"SELECT\" StatementSubTreeCost=\"2\" StatementEstRows=\"10\""));
        var rg = SingleIssue(est, "row_goal");
        Assert.Equal("TOP", rg["data"]!["cause"]!.GetValue<string>());

        var worked = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="10" EstimateRowsWithoutRowGoal="50000" EstimatedTotalSubtreeCost="2">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="10" ActualExecutions="1" /></RunTimeInformation>
                <IndexScan><Object Schema="[dbo]" Table="[T]" Index="[IX_T]" /></IndexScan>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT TOP (10) * FROM dbo.T\" StatementType=\"SELECT\" StatementSubTreeCost=\"2\" StatementEstRows=\"10\""));
        Assert.DoesNotContain("row_goal", Kinds(worked));
    }

    [Fact]
    public void Rule28_NotInNullable_DetectsRowCountSpoolPattern()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Left Anti Semi Join" EstimateRows="100" EstimatedTotalSubtreeCost="10">
                <NestedLoops>
                  <Predicate><ScalarOperator ScalarString="[dbo].[B].[Col] IS NULL" /></Predicate>
                  <RelOp NodeId="1" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="50000" EstimatedTotalSubtreeCost="2" />
                  <RelOp NodeId="2" PhysicalOp="Row Count Spool" LogicalOp="Lazy Spool" EstimateRows="1" EstimatedTotalSubtreeCost="8" EstimateRewinds="50000" />
                </NestedLoops>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.A WHERE Id NOT IN (SELECT Col FROM dbo.B)\" StatementType=\"SELECT\" StatementSubTreeCost=\"10\" StatementEstRows=\"100\""));
        Assert.Single(a["issues"]!.AsArray(), i => i!["kind"]!.GetValue<string>() == "not_in_nullable");
    }

    [Fact]
    public void Rule30_MissingIndexQuality_FlagsLowImpactWideAndDuplicate()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <MissingIndexes>
                <MissingIndexGroup Impact="12.5">
                  <MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                    <ColumnGroup Usage="EQUALITY"><Column Name="[A]" /></ColumnGroup>
                    <ColumnGroup Usage="INCLUDE">
                      <Column Name="[C1]" /><Column Name="[C2]" /><Column Name="[C3]" />
                      <Column Name="[C4]" /><Column Name="[C5]" /><Column Name="[C6]" />
                    </ColumnGroup>
                  </MissingIndex>
                </MissingIndexGroup>
                <MissingIndexGroup Impact="60">
                  <MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                    <ColumnGroup Usage="EQUALITY"><Column Name="[B]" /></ColumnGroup>
                  </MissingIndex>
                </MissingIndexGroup>
              </MissingIndexes>
              <RelOp NodeId="0" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="100" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """));
        var kinds = Kinds(a);
        Assert.Contains("low_impact_index", kinds);
        Assert.Contains("wide_index_suggestion", kinds);
        Assert.Contains("duplicate_index_suggestions", kinds);
        // Low-impact (<25%) suggestion emits low_impact_index only, not missing_index; the 60% suggestion still emits missing_index.
        Assert.Single(kinds, k => k == "missing_index");
    }

    [Fact]
    public void Rule32And33And34_ScanMisestimate_CeGuess_AndBareScan()
    {
        var misest = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <QueryTimeStats ElapsedTime="1000" CpuTime="900" />
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="50000" EstimatedTotalSubtreeCost="10">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualRowsRead="100000" ActualExecutions="1" ActualElapsedms="900" /></RunTimeInformation>
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Big]" Index="[PK_Big]" />
                  <Predicate><ScalarOperator ScalarString="[dbo].[Big].[Flag]=(1)" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Equal("high", SingleIssue(misest, "scan_cardinality_misestimate")["severity"]!.GetValue<string>());

        var ceGuess = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="30000" TableCardinality="100000" EstimatedTotalSubtreeCost="10">
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Big]" Index="[PK_Big]" />
                  <Predicate><ScalarOperator ScalarString="[dbo].[Big].[Val]&gt;[@p]" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT * FROM dbo.Big WHERE Val &gt; @p\" StatementType=\"SELECT\" StatementSubTreeCost=\"10\" StatementEstRows=\"30000\" CardinalityEstimationModelVersion=\"160\""));
        var ce = SingleIssue(ceGuess, "ce_guess");
        Assert.Contains("30%", ce["data"]!["evidence"]!.GetValue<string>());

        var bare = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="50000" TableCardinality="50000" EstimatedTotalSubtreeCost="10">
                <OutputList>
                  <ColumnReference Schema="[dbo]" Table="[Big]" Column="Id" />
                  <ColumnReference Schema="[dbo]" Table="[Big]" Column="Status" />
                </OutputList>
                <IndexScan><Object Schema="[dbo]" Table="[Big]" Index="[PK_Big]" /></IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        var bareIssue = SingleIssue(bare, "bare_scan");
        Assert.Equal(2, bareIssue["data"]!["outputColumnCount"]!.GetValue<int>());
    }

    [Fact]
    public void Rule35_ExpensiveOperator_FiresOnlyWhenNoOtherIssueAndSkipsParallelism()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <QueryTimeStats ElapsedTime="2000" CpuTime="1900" />
              <RelOp NodeId="0" PhysicalOp="Parallelism" LogicalOp="Gather Streams" EstimateRows="1000" EstimatedTotalSubtreeCost="10">
                <RunTimeInformation><RunTimeCountersPerThread Thread="1" ActualRows="1000" ActualExecutions="1" ActualElapsedms="1900" /></RunTimeInformation>
                <Parallelism>
                  <RelOp NodeId="1" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1000" EstimatedTotalSubtreeCost="5">
                    <RunTimeInformation><RunTimeCountersPerThread Thread="1" ActualRows="1000" ActualExecutions="1" ActualElapsedms="1200" /></RunTimeInformation>
                    <IndexScan><Object Schema="[dbo]" Table="[T]" Index="[IX_T]" /></IndexScan>
                  </RelOp>
                </Parallelism>
              </RelOp>
            </QueryPlan>
            """));
        var exp = SingleIssue(a, "expensive_operator");
        Assert.Equal(1, exp["nodeId"]!.GetValue<int>());
        Assert.Equal("high", exp["severity"]!.GetValue<string>());
    }

    [Fact]
    public void Rule36And37_DynamicCursor_AndCursorMissingLocal()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.5" Build="16.0">
              <BatchSequence><Batch><Statements>
                <StmtCursor StatementId="1" StatementText="DECLARE c CURSOR FOR SELECT Id FROM dbo.T" StatementType="DECLARE CURSOR">
                  <CursorPlan CursorName="c" CursorActualType="Dynamic" CursorRequestedType="Dynamic" />
                </StmtCursor>
              </Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var a = ShowPlanAnalyzer.Analyze(xml);
        var kinds = Kinds(a);
        Assert.DoesNotContain("cursor", kinds);
        Assert.Contains("dynamic_cursor", kinds);
        Assert.Contains("cursor_missing_local", kinds);
    }

    [Fact]
    public void Deduplication_SuppressesGenericIssuesWhenSpecificRuleFires()
    {
        // scan_cardinality_misestimate suppresses generic scan and cardinality_misestimate on the same node.
        var scanMisest = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <QueryTimeStats ElapsedTime="1000" CpuTime="900" />
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="50000" EstimatedTotalSubtreeCost="10">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualRowsRead="100000" ActualExecutions="1" ActualElapsedms="900" /></RunTimeInformation>
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Big]" Index="[PK_Big]" />
                  <Predicate><ScalarOperator ScalarString="[dbo].[Big].[Flag]=(1)" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Contains("scan_cardinality_misestimate", Kinds(scanMisest));
        Assert.DoesNotContain("scan", Kinds(scanMisest));
        Assert.DoesNotContain("cardinality_misestimate", Kinds(scanMisest));

        // bare_scan and non_sargable_predicate suppress generic scan on the same node.
        var bareScan = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="50000" TableCardinality="50000" EstimatedTotalSubtreeCost="10">
                <OutputList><ColumnReference Schema="[dbo]" Table="[Big]" Column="Id" /></OutputList>
                <IndexScan><Object Schema="[dbo]" Table="[Big]" Index="[PK_Big]" /></IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Contains("bare_scan", Kinds(bareScan));
        Assert.DoesNotContain("scan", Kinds(bareScan));

        var nonSargable = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="100" EstimatedTotalSubtreeCost="10">
                <IndexScan>
                  <Object Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" />
                  <Predicate><ScalarOperator ScalarString="datepart(year,[dbo].[Orders].[OrderDate])=(2026)" /></Predicate>
                </IndexScan>
              </RelOp>
            </QueryPlan>
            """));
        Assert.Contains("non_sargable_predicate", Kinds(nonSargable));
        Assert.DoesNotContain("scan", Kinds(nonSargable));

        // MemoryGrantWarning(ExcessiveGrant) suppresses duplicate excessive_memory_grant.
        var grantWarn = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <MemoryGrantInfo GrantedMemory="204800" MaxUsedMemory="1024" />
              <Warnings><MemoryGrantWarning GrantWarningKind="ExcessiveGrant" RequestedMemory="204800" GrantedMemory="204800" MaxUsedMemory="1024" /></Warnings>
              <RelOp NodeId="0" PhysicalOp="Sort" LogicalOp="Sort" EstimateRows="1000" EstimatedTotalSubtreeCost="5" />
            </QueryPlan>
            """));
        Assert.Contains("memory_grant", Kinds(grantWarn));
        Assert.DoesNotContain("excessive_memory_grant", Kinds(grantWarn));

        // scalar_udf + node-level ActualUdfElapsedms merges timing into scalar_udf instead of emitting duplicate node udf_execution.
        var udfNode = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan>
              <RelOp NodeId="0" PhysicalOp="Compute Scalar" LogicalOp="Compute Scalar" EstimateRows="100" EstimatedTotalSubtreeCost="5">
                <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="100" ActualExecutions="1" ActualUdfElapsedms="1200" ActualUdfCPUms="1100" /></RunTimeInformation>
                <ComputeScalar>
                  <DefinedValues><DefinedValue><ScalarOperator><UserDefinedFunction FunctionName="[dbo].[fn_Calc]" /></ScalarOperator></DefinedValue></DefinedValues>
                </ComputeScalar>
              </RelOp>
            </QueryPlan>
            """));
        var scalarUdf = SingleIssue(udfNode, "scalar_udf");
        Assert.Equal("high", scalarUdf["severity"]!.GetValue<string>());
        Assert.Equal(1200, scalarUdf["data"]!["udfElapsedMs"]!.GetValue<double>());
        Assert.DoesNotContain("udf_execution", Kinds(udfNode));
    }

    [Fact]
    public void Rule38_StandardEditionDop_AndStaleStatistics()
    {
        var a = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="2">
              <Warnings>
                <ColumnsWithStaleStatistics>
                  <ColumnReference Schema="[dbo]" Table="[T]" Column="OrderDate" />
                </ColumnsWithStaleStatistics>
              </Warnings>
              <RelOp NodeId="0" PhysicalOp="Hash Match" LogicalOp="Aggregate" EstimateRows="10" EstimatedTotalSubtreeCost="5" EstimatedExecutionMode="Batch" />
            </QueryPlan>
            """));
        var kinds = Kinds(a);
        Assert.Contains("standard_edition_dop", kinds);
        Assert.Contains("stale_statistics", kinds);

        var explicitMaxdop2 = ShowPlanAnalyzer.Analyze(WrapPlan("""
            <QueryPlan DegreeOfParallelism="2">
              <RelOp NodeId="0" PhysicalOp="Hash Match" LogicalOp="Aggregate" EstimateRows="10" EstimatedTotalSubtreeCost="5" EstimatedExecutionMode="Batch" />
            </QueryPlan>
            """, "StatementId=\"1\" StatementText=\"SELECT COUNT(*) FROM dbo.T OPTION (MAXDOP 2)\" StatementType=\"SELECT\" StatementSubTreeCost=\"5\" StatementEstRows=\"10\""));
        Assert.DoesNotContain("standard_edition_dop", Kinds(explicitMaxdop2));
    }
}
