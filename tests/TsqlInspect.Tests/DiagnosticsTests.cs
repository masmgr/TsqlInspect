using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TsqlInspect.Cli;
using TsqlInspect.Features.ExtendedEvents;
using TsqlInspect.Features.Health;
using TsqlInspect.Features.SystemViews;
using TsqlInspect.Output;

namespace TsqlInspect.Tests;

public class XeEventParserTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", name));

    [Fact]
    public void RingBuffer_ParsesEventsWithDataAndActions()
    {
        var events = XeEventParser.ParseRingBuffer(Sample("ring-buffer-target.xml"));
        Assert.Equal(["error_reported", "wait_info", "xml_deadlock_report"], events.Select(e => e.Name));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 1, 0, 0, 123, TimeSpan.Zero), events[0].Timestamp);

        var json = XeEventParser.ToJson(events[0]);
        Assert.Equal("2026-11-28T01:00:00.123Z", json["timestamp"]!.GetValue<string>());
        Assert.Equal(823, json["data"]!["error_number"]!.GetValue<long>());
        Assert.Equal("SERVER", json["data"]!["category"]!["text"]!.GetValue<string>());
        Assert.Equal(2, json["data"]!["category"]!["value"]!.GetValue<long>());
        Assert.StartsWith("The operating system", json["data"]!["message"]!.GetValue<string>());
        Assert.Equal(57, json["actions"]!["session_id"]!.GetValue<long>());
        // unicode_string values stay strings even when they look numeric.
        Assert.Equal("0123", json["actions"]!["database_name"]!.GetValue<string>());
    }

    [Fact]
    public void Select_FiltersByNameTimeAndText_NewestFirst()
    {
        var events = XeEventParser.ParseRingBuffer(Sample("ring-buffer-target.xml"));
        var (all, matched) = XeEventParser.Select(events, XeFilter.None, 2);
        Assert.Equal(3, matched);
        Assert.Equal(["xml_deadlock_report", "wait_info"], all.Select(e => e.Name));

        var from = new DateTimeOffset(2026, 11, 28, 1, 30, 0, TimeSpan.Zero);
        var (timed, _) = XeEventParser.Select(events, new XeFilter([], from, null, null), 0);
        Assert.Equal(["xml_deadlock_report", "wait_info"], timed.Select(e => e.Name));

        var (named, _) = XeEventParser.Select(events, new XeFilter(["WAIT_INFO"], null, null, null), 0);
        Assert.Single(named);

        var (text, _) = XeEventParser.Select(events, new XeFilter([], null, null, "lck_m_x"), 0);
        Assert.Equal("wait_info", Assert.Single(text).Name);
    }

    [Fact]
    public void XmlValues_AreReturnedAsXmlText()
    {
        var e = XeEventParser.ParseRingBuffer(Sample("ring-buffer-target.xml"))[2];
        var xml = XeEventParser.ToJson(e)["data"]!["xml_report"]!.GetValue<string>();
        Assert.StartsWith("<deadlock>", xml);
        Assert.Equal("72057594043039744", XElement.Parse(xml).Descendants("keylock").Single().Attribute("hobtid")!.Value);
    }

    [Fact]
    public void Deadlock_ParsesVictimsProcessesAndResources()
    {
        var e = XeEventParser.ParseRingBuffer(Sample("ring-buffer-target.xml"))[2];
        var graph = XeEventParser.DataXml(e, "xml_report")!;
        var d = XeEventParser.ParseDeadlock(graph);

        Assert.Equal(55, d["victims"]![0]!.GetValue<int>());
        var p1 = d["processes"]![0]!;
        Assert.True(p1["isVictim"]!.GetValue<bool>());
        Assert.Equal("web01", p1["host"]!.GetValue<string>());
        Assert.Equal("Sales", p1["database"]!.GetValue<string>());
        Assert.Equal(4000, p1["waitTimeMs"]!.GetValue<int>());
        Assert.Equal("Sales.dbo.usp_UpdateOrder", p1["frames"]![0]!["procedure"]!.GetValue<string>());
        Assert.Equal(12, p1["frames"]![0]!["line"]!.GetValue<int>());
        Assert.Contains("UPDATE dbo.Orders", p1["frames"]![0]!["text"]!.GetValue<string>());
        Assert.False(d["processes"]![1]!["isVictim"]!.GetValue<bool>());

        var r = d["resources"]![0]!;
        Assert.Equal("keylock", r["type"]!.GetValue<string>());
        Assert.Equal("Sales.dbo.Orders", r["object"]!.GetValue<string>());
        Assert.Equal("PK_Orders", r["index"]!.GetValue<string>());
        Assert.Equal(61, r["owners"]![0]!["spid"]!.GetValue<int>());
        Assert.Equal(55, r["waiters"]![0]!["spid"]!.GetValue<int>());
        Assert.Equal("wait", r["waiters"]![0]!["requestType"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(@"C:\Log\system_health_0_133467890123456789.xel", @"C:\Log\system_health*.xel")]
    [InlineData(@"C:\Log\system_health.xel", @"C:\Log\system_health*.xel")]
    [InlineData("system_health.xel", "system_health*.xel")]
    [InlineData(@"D:\xe\trace*.xel", @"D:\xe\trace*.xel")]
    [InlineData(@"D:\xe\my_trace", @"D:\xe\my_trace*.xel")]
    public void FilePattern_CoversRolloverFiles(string file, string expected) =>
        Assert.Equal(expected, XeEventParser.FilePattern(file));

    [Fact]
    public void Scope_RewritesForAzureSqlDatabase()
    {
        var sql = XeReader.Scope(XeReader.TargetsSql, databaseScoped: true);
        Assert.DoesNotContain("sys.server_event_session", sql);
        Assert.DoesNotContain("sys.dm_xe_sessions", sql);
        Assert.Contains("sys.database_event_session_targets", sql);
        Assert.Contains("sys.dm_xe_database_session_targets", sql);
        Assert.Equal(XeReader.TargetsSql, XeReader.Scope(XeReader.TargetsSql, databaseScoped: false));
    }
}

public class XmlJsonTests
{
    [Fact]
    public void Convert_AttributesChildrenArraysAndScalars()
    {
        var x = XElement.Parse("<r id='7' name='a'><v>1.5</v><item>x</item><item>y</item><flag>true</flag><code>007</code><e kind='k'>text</e></r>");
        var o = XmlJson.Convert(x)!.AsObject();
        Assert.Equal(7, o["id"]!.GetValue<long>());
        Assert.Equal("a", o["name"]!.GetValue<string>());
        Assert.Equal(1.5m, o["v"]![0]!.GetValue<decimal>());
        Assert.Equal(["x", "y"], o["item"]!.AsArray().Select(i => i!.GetValue<string>()));
        Assert.True(o["flag"]![0]!.GetValue<bool>());
        Assert.Equal("007", o["code"]![0]!.GetValue<string>());
        Assert.Equal("text", o["e"]![0]!["#text"]!.GetValue<string>());
        Assert.Equal("k", o["e"]![0]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void SchedulerMonitorRecord_ConvertsToNestedJson()
    {
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", "scheduler-monitor-record.xml"));
        var o = XmlJson.Parse(xml)!;
        Assert.Equal("RING_BUFFER_SCHEDULER_MONITOR", o["type"]!.GetValue<string>());
        var health = o["SchedulerMonitorEvent"]![0]!["SystemHealth"]![0]!;
        Assert.Equal(12, health["ProcessUtilization"]![0]!.GetValue<long>());
        Assert.Equal(80, health["SystemIdle"]![0]!.GetValue<long>());
    }

    [Fact]
    public void Parse_InvalidXml_ReturnsText()
    {
        Assert.Equal("<not xml", XmlJson.Parse("<not xml")!.GetValue<string>());
    }
}

public partial class HealthChecksTests
{
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex KebabCase();

    [Fact]
    public void Checks_AreWellFormed()
    {
        Assert.True(HealthChecks.All.Length >= 40);
        Assert.Equal(HealthChecks.All.Length, HealthChecks.All.Select(c => c.Id).Distinct().Count());
        foreach (var c in HealthChecks.All)
        {
            Assert.Matches(KebabCase(), c.Id);
            Assert.Contains(c.Category, HealthChecks.Categories);
            Assert.Contains(c.Scope, new[] { HealthChecks.Server, HealthChecks.Database });
            Assert.InRange(c.Priority, 1, 250);
            Assert.False(string.IsNullOrWhiteSpace(c.Title), c.Id);
            Assert.False(string.IsNullOrWhiteSpace(c.Recommendation), c.Id);
            foreach (var col in new[] { "database_name", "object_name", "details" }) Assert.Contains(col, c.Sql);
            Assert.DoesNotContain("@", c.Sql.Replace("@@SPID", ""));
        }
        Assert.All(HealthChecks.Categories, cat => Assert.Contains(HealthChecks.All, c => c.Category == cat));
    }

    [Fact]
    public void Select_FiltersByCategoryIdAndPriority()
    {
        Assert.All(HealthChecks.Select(["index"], [], null), c => Assert.Equal("index", c.Category));
        Assert.All(HealthChecks.Select([], [], 49), c => Assert.True(c.Priority <= 49));
        Assert.Equal("no-full-backup", Assert.Single(HealthChecks.Select([], ["NO-FULL-BACKUP"], null)).Id);
        Assert.Equal(HealthChecks.All.Length, HealthChecks.Select([], [], null).Count);
    }

    [Theory]
    [InlineData(1, "high")]
    [InlineData(50, "medium")]
    [InlineData(150, "low")]
    [InlineData(200, "info")]
    public void Severity_FromPriority(int priority, string severity) => Assert.Equal(severity, HealthCheck.SeverityOf(priority));
}

public class DiagnosticPresetTests
{
    [Fact]
    public void RequiredParameter_IsEnforced()
    {
        var preset = Presets.Find("stats-histogram")!;
        var ex = Assert.Throws<CliException>(() => SysCommands.BindParams(preset, []));
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
        Assert.Contains("table", ex.Message);
        Assert.Equal("dbo.T", SysCommands.BindParams(preset, [new("table", "dbo.T")])["@table"]);
    }

    [Fact]
    public void NewPresets_AreRegistered()
    {
        foreach (var name in new[] { "index-operational", "duplicate-indexes", "heaps", "stats-histogram", "volumes", "log-usage", "backups",
                                     "autogrowth-events", "blocking-tree", "waiting-tasks", "lock-waits", "memory-grants", "active",
                                     "cpu-history", "memory-pressure", "schedulers", "perf-counters-delta" })
        {
            Assert.NotNull(Presets.Find(name));
        }
        Assert.Equal(["grants", "semaphores"], Presets.Find("memory-grants")!.ResultNames!);
    }

    [Fact]
    public void Help_ListsNewGroups()
    {
        var root = CommandTree.Build();
        var names = HelpBuilder.Full(root, []).AsObject()["commands"]!.AsArray().Select(c => c!["command"]!.GetValue<string>()).ToList();
        foreach (var cmd in new[] { "xe sessions", "xe read", "xe deadlocks", "xe health", "ringbuffer list", "ringbuffer read", "health check", "health list" })
        {
            Assert.Contains(cmd, names);
        }
        var serialized = Json.Serialize(HelpBuilder.Full(root, ["health"]), false);
        Assert.NotNull(JsonNode.Parse(serialized));
    }
}
