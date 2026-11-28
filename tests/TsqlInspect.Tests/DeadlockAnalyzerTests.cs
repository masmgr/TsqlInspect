using System.Xml.Linq;
using TsqlInspect.Features.ExtendedEvents;

namespace TsqlInspect.Tests;

public class DeadlockAnalyzerTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RelatedIndexesAlwaysUseSameArray(int count)
    {
        var resources = new XElement("resource-list", Enumerable.Range(0, count)
            .Select(i => new XElement("keylock", new XAttribute("indexname", $"ix{i}"))));
        var graph = new XElement("deadlock", new XElement("process-list", new XElement("process", new XAttribute("id", "p1"))), resources);
        var finding = Assert.Single(DeadlockAnalyzer.Analyze(XeEventParser.ParseDeadlock(graph)));
        Assert.Equal(count, finding.Facts["indexes"]!.AsArray().Count);
        Assert.Null(finding.Target["index"]);
    }

    [Fact]
    public void DeadlockAnalyzer_ClassifiesPatterns_And_GeneratesNextCommands()
    {
        var keyLookupXml = XElement.Parse("""
            <deadlock>
              <victim-list><victimProcess id="p1" /></victim-list>
              <process-list>
                <process id="p1" spid="51" currentdbname="Sales" isolationlevel="read committed (2)">
                  <executionStack><frame procname="Sales.dbo.usp_GetOrder" line="42">SELECT ...</frame></executionStack>
                </process>
                <process id="p2" spid="52" currentdbname="Sales" isolationlevel="read committed (2)" />
              </process-list>
              <resource-list>
                <keylock objectname="Sales.dbo.Orders" indexname="PK_Orders" mode="X">
                  <owner-list><owner id="p2" mode="X" /></owner-list>
                  <waiter-list><waiter id="p1" mode="S" /></waiter-list>
                </keylock>
                <keylock objectname="Sales.dbo.Orders" indexname="IX_Orders_Customer" mode="S">
                  <owner-list><owner id="p1" mode="S" /></owner-list>
                  <waiter-list><waiter id="p2" mode="X" /></waiter-list>
                </keylock>
              </resource-list>
            </deadlock>
            """);

        var parsed = XeEventParser.ParseDeadlock(keyLookupXml);
        var findings = DeadlockAnalyzer.Analyze(parsed, "2026-11-28T10:00:00Z");
        var f = Assert.Single(findings);
        Assert.Equal("deadlock-key-lookup", f.Id);
        Assert.Equal("dbo.Orders", f.Target["object"]!.GetValue<string>());
        var next = f.NextCommands();
        Assert.Contains("tsqlinspect tune table dbo.Orders -d Sales", next);
        Assert.Contains("tsqlinspect ddl get dbo.usp_GetOrder --lines 37-47 --line-numbers -d Sales", next);
        Assert.Contains("tsqlinspect tune proc dbo.usp_GetOrder -d Sales", next);

        // Serializable range lock
        var rangeXml = XElement.Parse("""
            <deadlock>
              <process-list>
                <process id="p1" spid="61" isolationlevel="serializable (4)" />
                <process id="p2" spid="62" isolationlevel="serializable (4)" />
              </process-list>
              <resource-list>
                <keylock objectname="Sales.dbo.Orders" indexname="PK_Orders" mode="RangeS-U" />
              </resource-list>
            </deadlock>
            """);
        Assert.Equal("deadlock-serializable-range", DeadlockAnalyzer.Analyze(XeEventParser.ParseDeadlock(rangeXml))[0].Id);

        // Conversion deadlock
        var convXml = XElement.Parse("""
            <deadlock>
              <process-list>
                <process id="p1" spid="71" isolationlevel="read committed (2)" />
                <process id="p2" spid="72" isolationlevel="read committed (2)" />
              </process-list>
              <resource-list>
                <pagelock objectname="Sales.dbo.Orders" indexname="PK_Orders" mode="S">
                  <owner-list><owner id="p1" mode="S" /><owner id="p2" mode="S" /></owner-list>
                  <waiter-list><waiter id="p1" mode="X" requestType="convert" /></waiter-list>
                </pagelock>
              </resource-list>
            </deadlock>
            """);
        Assert.Equal("deadlock-conversion", DeadlockAnalyzer.Analyze(XeEventParser.ParseDeadlock(convXml))[0].Id);

        // Parallel exchange deadlock
        var parallelXml = XElement.Parse("""
            <deadlock>
              <process-list><process id="p1" spid="81" /></process-list>
              <resource-list><exchangeEvent id="Pipe1" WaitType="e_waitPipeGetRow" /></resource-list>
            </deadlock>
            """);
        Assert.Equal("deadlock-parallel-exchange", DeadlockAnalyzer.Analyze(XeEventParser.ParseDeadlock(parallelXml))[0].Id);

        // Split conversion deadlock (single owner per resource element, waiter with requestType="convert")
        var splitConvXml = XElement.Parse("""
            <deadlock>
              <process-list><process id="p1" spid="91" /><process id="p2" spid="92" /></process-list>
              <resource-list>
                <keylock objectname="Sales.dbo.Orders" indexname="PK_Orders" mode="S">
                  <owner-list><owner id="p1" mode="S" /></owner-list>
                  <waiter-list><waiter id="p2" mode="X" requestType="convert" /></waiter-list>
                </keylock>
              </resource-list>
            </deadlock>
            """);
        Assert.Equal("deadlock-conversion", DeadlockAnalyzer.Analyze(XeEventParser.ParseDeadlock(splitConvXml))[0].Id);
    }
}
