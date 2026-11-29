using System.CommandLine;
using System.CommandLine.Help;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Features.Ddl;
using TsqlInspect.Features.Objects;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Features.SystemViews;
using TsqlInspect.Output;

namespace TsqlInspect.Tests;

public class CliTests
{
    private static readonly RootCommand Root = CommandTree.Build();

    [Theory]
    [InlineData("xe read system_health")]
    [InlineData("xe deadlocks")]
    [InlineData("xe health")]
    [InlineData("ringbuffer read scheduler_monitor")]
    [InlineData("tune snapshot")]
    public void TopRejectsNegativeButKeepsExplicitZero(string command)
    {
        Assert.NotEmpty(Root.Parse(command + " --top -1").Errors);
        Assert.Empty(Root.Parse(command + " --top 0").Errors);
    }

    [Fact]
    public void EveryCommand_HasDocumentation()
    {
        var leaves = HelpBuilder.LeafCommands(Root).ToList();
        Assert.True(leaves.Count >= 20);
        foreach (var c in leaves)
        {
            var doc = c.GetDoc();
            Assert.True(doc is not null, $"{c.PathOf()} has no CommandDoc");
            Assert.False(string.IsNullOrWhiteSpace(c.Description), $"{c.PathOf()} has no description");
            Assert.False(string.IsNullOrWhiteSpace(doc!.Output), $"{c.PathOf()} has no output shape");
            Assert.NotEmpty(doc.Examples);
        }
    }

    [Fact]
    public void Examples_ParseWithoutErrors()
    {
        foreach (var c in HelpBuilder.LeafCommands(Root))
        {
            foreach (var example in c.GetDoc()!.Examples.Where(e => e.StartsWith("tsqlinspect ", StringComparison.Ordinal)))
            {
                var text = example.Split("   (")[0];
                var result = Root.Parse(text["tsqlinspect ".Length..]);
                Assert.True(result.Errors.Count == 0, $"'{example}': {string.Join("; ", result.Errors.Select(e => e.Message))}");
            }
        }
    }

    [Fact]
    public void FullHelp_IsSerializableJson_WithConventions()
    {
        var summary = HelpBuilder.Full(Root, []);
        var summaryText = Json.Serialize(summary, pretty: false);
        Assert.True(summaryText.Length < 25_000, $"Summary help is unexpectedly large: {summaryText.Length} chars");
        var parsedSummary = JsonNode.Parse(summaryText)!.AsObject();
        Assert.NotNull(parsedSummary["conventions"]!["exitCodes"]);
        Assert.NotEmpty(parsedSummary["groups"]!.AsArray());
        Assert.Null(parsedSummary["conventions"]!["environment"]);
        Assert.Contains(parsedSummary["globalOptions"]!.AsArray(), o => o!["name"]!.GetValue<string>() == "--server"
            && o["environmentVariable"] is null);
        var summaryTop = parsedSummary["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "querystore top")!;
        Assert.NotNull(summaryTop["usage"]);
        Assert.Null(summaryTop["options"]);

        var full = HelpBuilder.Full(Root, [], all: true);
        var text = Json.Serialize(full, pretty: false);
        var parsed = JsonNode.Parse(text)!.AsObject();
        var top = parsed["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "querystore top")!;
        var metric = top["options"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--metric")!;
        Assert.Equal("duration", metric["default"]!.GetValue<string>());
        Assert.Contains("cpu", metric["allowedValues"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void Help_ForUnknownCommand_Throws()
    {
        var ex = Assert.Throws<CliException>(() => HelpBuilder.Full(Root, ["nope"]));
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
    }

    [Fact]
    public void Help_ForGroup_ListsOnlyItsCommands()
    {
        var help = HelpBuilder.Full(Root, ["ddl"]);
        var names = help["commands"]!.AsArray().Select(c => c!["command"]!.GetValue<string>()).ToList();
        Assert.Equal(["ddl get", "ddl search"], names);
    }

    [Fact]
    public void Presets_BindParameters()
    {
        var preset = Presets.Find("index-operational")!;
        var values = SysCommands.BindParams(preset, [new("order", "PAGE-SPLITS"), new("top", "5")]);
        Assert.Equal("page-splits", values["@order"]);
        Assert.Equal(5, values["@top"]);
        Assert.Null(values["@table"]);
        Assert.Throws<CliException>(() => SysCommands.BindParams(preset, [new("order", "bogus")]));
        Assert.Throws<CliException>(() => SysCommands.BindParams(preset, [new("nope", "1")]));
        Assert.Throws<CliException>(() => SysCommands.BindParams(preset, [new("top", "abc")]));
    }

    [Fact]
    public void Presets_AllParametersAreUsedInSql()
    {
        foreach (var p in Presets.All)
        {
            foreach (var param in p.Params) Assert.Contains("@" + param.Name, p.Sql);
            Assert.Equal(p.Name, Presets.Find(p.Name.ToUpperInvariant())!.Name);
        }
        Assert.Equal(Presets.All.Length, Presets.All.Select(p => p.Name).Distinct().Count());
    }

    [Theory]
    [InlineData("30m", -30)]
    [InlineData("2h", -120)]
    [InlineData("1d", -1440)]
    [InlineData("2w", -20160)]
    public void TimeSpec_Relative(string text, int minutes)
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        Assert.True(TimeSpec.TryParse(text, out var spec));
        Assert.Equal(now.AddMinutes(minutes), spec.Resolve(now));
        Assert.Equal(text, spec.ToString());
    }

    [Fact]
    public void TimeSpec_AbsoluteAndInvalid()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(TimeSpec.TryParse("2026-11-01T09:00:00+09:00", out var spec));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(9)), spec.Resolve(now));
        Assert.False(TimeSpec.TryParse("yesterday", out _));
        Assert.False(TimeSpec.TryParse("", out _));
        Assert.Throws<FormatException>(() => TimeSpec.Parse("yesterday"));
    }

    [Fact]
    public void CliOptions_List_SplitsNormalizesAndValidates()
    {
        var parse = Root.Parse("tune rules --category PLAN,Code --category index");
        Assert.Empty(parse.Errors);
        var opt = (Option<string[]>)parse.CommandResult.Command.Options.Single(o => o.Name == "--category");
        Assert.Equal(["plan", "code", "index"], parse.GetValue(opt)!);

        var bad = Root.Parse("tune rules --category bogus");
        Assert.NotEmpty(bad.Errors);
        Assert.Contains("bogus", bad.Errors[0].Message);
    }

    [Fact]
    public void CliOptions_TimeAndWindow_ValidateAtParseTime()
    {
        Assert.Empty(Root.Parse("querystore top --since 24h --until 1h").Errors);
        Assert.NotEmpty(Root.Parse("querystore top --since yesterday").Errors);

        var inverted = Root.Parse("querystore top --since 1h --until 2h");
        Assert.NotEmpty(inverted.Errors);
        Assert.Contains("--since must be earlier than --until", inverted.Errors[0].Message);
    }

    [Fact]
    public void CliOptions_Hex_ParsesAndRejectsInvalid()
    {
        var ok = Root.Parse("plan get 0x0500AB");
        Assert.Empty(ok.Errors);
        var arg = (Argument<byte[]>)ok.CommandResult.Command.Arguments.Single(a => a.Name == "plan-handle");
        Assert.Equal(new byte[] { 0x05, 0x00, 0xAB }, ok.GetValue(arg));

        var bad = Root.Parse("plan get zz");
        Assert.NotEmpty(bad.Errors);
        Assert.Contains("hex", bad.Errors[0].Message, StringComparison.OrdinalIgnoreCase);

        var help = HelpBuilder.Full(Root, ["plan", "get"]);
        var planHandle = help["commands"]![0]!["arguments"]!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "plan-handle")!.AsObject();
        Assert.Equal("hex", planHandle["type"]!.GetValue<string>());

        var cachedOk = Root.Parse("plan cached --query-hash 0x0102");
        Assert.Empty(cachedOk.Errors);
        var qh = (Option<byte[]?>)cachedOk.CommandResult.Command.Options.Single(o => o.Name == "--query-hash");
        Assert.Equal(new byte[] { 0x01, 0x02 }, cachedOk.GetValue(qh));
    }

    [Fact]
    public void CliOptions_NameValues_ParsesAndRejectsMalformed()
    {
        var q = Root.Parse("query --sql \"SELECT 1\" --param id=42 --param @name=alice", CommandTree.ParserConfig);
        Assert.Empty(q.Errors);
        var qOpt = (Option<KeyValuePair<string, string>[]>)q.CommandResult.Command.Options.Single(o => o.Name == "--param");
        Assert.Equal([new("id", "42"), new("name", "alice")], q.GetValue(qOpt));

        Assert.NotEmpty(Root.Parse("query --sql \"SELECT 1\" --param =x", CommandTree.ParserConfig).Errors);
        Assert.NotEmpty(Root.Parse("query --sql \"SELECT 1\" --param nope", CommandTree.ParserConfig).Errors);

        var s = Root.Parse("sys run waits --param top=10", CommandTree.ParserConfig);
        Assert.Empty(s.Errors);
        var sOpt = (Option<KeyValuePair<string, string>[]>)s.CommandResult.Command.Options.Single(o => o.Name == "--param");
        Assert.Equal([new("top", "10")], s.GetValue(sOpt));

        Assert.NotEmpty(Root.Parse("sys run waits --param bogus", CommandTree.ParserConfig).Errors);
    }

    [Fact]
    public void CliOptions_RangeAndCommandValidators()
    {
        Assert.Empty(Root.Parse("tune snapshot --seconds 30").Errors);

        var low = Root.Parse("tune snapshot --seconds 0");
        Assert.Single(low.Errors);
        Assert.Contains("between 1 and 60", low.Errors[0].Message);

        var high = Root.Parse("tune snapshot --seconds 61");
        Assert.Single(high.Errors);

        var nonInt = Root.Parse("tune snapshot --seconds abc");
        Assert.Single(nonInt.Errors);

        var both = Root.Parse("query --sql \"SELECT 1\" --file q.sql");
        Assert.NotEmpty(both.Errors);
        Assert.Contains("--sql", both.Errors[0].Message);

        var none = Root.Parse("plan analyze");
        Assert.NotEmpty(none.Errors);
        Assert.NotEmpty(Root.Parse("plan analyze --file a.sqlplan --xml <x/>").Errors);
        Assert.Empty(Root.Parse("plan analyze --file a.sqlplan --no-rules").Errors);

        Assert.NotEmpty(Root.Parse("plan get").Errors);
        Assert.Empty(Root.Parse("plan get 0x0500AB --start-offset 10 --end-offset 100 --no-operators").Errors);

        Assert.Empty(Root.Parse("plan diff --before a.sqlplan --after b.sqlplan").Errors);
        Assert.NotEmpty(Root.Parse("plan diff --before a.sqlplan").Errors);
    }

    [Fact]
    public void Help_IncludesAliasesConstraintsDefaultsRangesAndCompactShapes()
    {
        var overviewText = Json.Serialize(HelpBuilder.Overview(Root), pretty: false);
        Assert.True(overviewText.Length < 12_000, $"Overview is unexpectedly large: {overviewText.Length} chars");
        var overview = JsonNode.Parse(overviewText)!.AsObject();
        Assert.NotEmpty(overview["groups"]!.AsArray());

        var full = HelpBuilder.Full(Root, [], all: true);
        var fullText = Json.Serialize(full, pretty: false);
        Assert.True(fullText.Length < 85_000, $"Full help is unexpectedly large: {fullText.Length} chars");
        Assert.NotNull(full["conventions"]!["shapes"]!["$PlanAnalysis"]);

        var encrypt = full["globalOptions"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--encrypt")!;
        Assert.Equal("mandatory", encrypt["default"]!.GetValue<string>());

        var maxRows = full["globalOptions"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--max-rows")!;
        Assert.Equal(0, maxRows["min"]!.GetValue<int>());

        var qsTop = full["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "querystore top")!;
        Assert.Contains("qs top", qsTop["aliases"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("24h", qsTop["options"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--since")!["default"]!.GetValue<string>());

        var qsQuery = full["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "querystore query")!;
        Assert.Equal("7d", qsQuery["options"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--since")!["default"]!.GetValue<string>());

        var xeDeadlocks = full["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "xe deadlocks")!;
        Assert.Equal("7d", xeDeadlocks["options"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--since")!["default"]!.GetValue<string>());

        var snapshot = full["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "tune snapshot")!;
        var seconds = snapshot["options"]!.AsArray().Single(o => o!["name"]!.GetValue<string>() == "--seconds")!;
        Assert.Equal(1, seconds["min"]!.GetValue<int>());
        Assert.Equal(60, seconds["max"]!.GetValue<int>());

        var query = full["commands"]!.AsArray().Single(c => c!["command"]!.GetValue<string>() == "query")!;
        Assert.NotEmpty(query["constraints"]!.AsArray());
    }

    [Fact]
    public void CommandValidators_EnforceModeStdinAndRangeConstraints()
    {
        Assert.NotEmpty(Root.Parse("query").Errors);
        Assert.Empty(Root.Parse("query --file -").Errors);
        Assert.Empty(Root.Parse("query --sql -").Errors);

        Assert.NotEmpty(Root.Parse("plan cached --no-operators").Errors);
        Assert.Empty(Root.Parse("plan cached --search orders").Errors);
        Assert.Empty(Root.Parse("querystore top --search orders").Errors);
        Assert.Empty(Root.Parse("xe read system_health --search orders").Errors);
        Assert.NotEmpty(Root.Parse("querystore top --text-like orders").Errors);
        Assert.NotEmpty(Root.Parse("xe read system_health --contains orders").Errors);

        Assert.NotEmpty(Root.Parse("sys view sys.indexes --describe --where \"1=1\"").Errors);
        Assert.Empty(Root.Parse("sys view sys.indexes --describe").Errors);

        Assert.NotEmpty(Root.Parse("tune cache --since 1h").Errors);
        Assert.Empty(Root.Parse("tune cache --source querystore --since 1h").Errors);
        Assert.Empty(Root.Parse("tune cache --query-hash 0x0102").Errors);
        Assert.NotEmpty(Root.Parse("tune cache --source querystore --this-database").Errors);
        Assert.NotEmpty(Root.Parse("tune cache --source querystore --query-hash 0x0102").Errors);
        Assert.NotEmpty(Root.Parse("tune cache --source querystore --sort spills").Errors);

        Assert.NotEmpty(Root.Parse("deps get dbo.T --depth 11").Errors);
        Assert.NotEmpty(Root.Parse("tune pressure --minutes 300").Errors);
        Assert.NotEmpty(Root.Parse("tune cache --top 201").Errors);
        Assert.NotEmpty(Root.Parse("connect test --max-rows -1").Errors);
    }

    [Fact]
    public void ConnectionOptions_IgnoreEnvironmentVariables()
    {
        var vars = new (string Name, string Value)[]
        {
            ("TSQLINSPECT_SERVER", "env-test-host.local"),
            ("TSQLINSPECT_DATABASE", "EnvDb"),
            ("TSQLINSPECT_USER", "env_user"),
            ("TSQLINSPECT_PASSWORD", "SuperSecret_EnvOptionTest_Pw!"),
            ("TSQLINSPECT_INTEGRATED", "true"),
            ("TSQLINSPECT_AUTH", "sql"),
            ("TSQLINSPECT_TRUST_SERVER_CERTIFICATE", "true"),
            ("TSQLINSPECT_ENCRYPT", "optional"),
        };
        var previous = vars.ToDictionary(v => v.Name, v => Environment.GetEnvironmentVariable(v.Name));
        try
        {
            foreach (var (name, value) in vars) Environment.SetEnvironmentVariable(name, value);

            var parse = Root.Parse("connect test");
            Assert.Empty(parse.Errors);
            Assert.Null(parse.GetValue(GlobalOptions.Server));
            Assert.Null(parse.GetValue(GlobalOptions.Database));
            Assert.Null(parse.GetValue(GlobalOptions.User));
            Assert.Null(parse.GetValue(GlobalOptions.Password));
            Assert.False(parse.GetValue(GlobalOptions.Integrated));
            Assert.Null(parse.GetValue(GlobalOptions.Auth));
            Assert.False(parse.GetValue(GlobalOptions.TrustServerCertificate));
            Assert.Equal("mandatory", parse.GetValue(GlobalOptions.Encrypt));

            var ex = Assert.Throws<CliException>(() => TsqlInspect.Data.ConnectionSettings.From(parse));
            Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);

            var explicitParse = Root.Parse("connect test -S explicit-host -d ExplicitDb -U explicit-user -P explicit-pw -C --encrypt strict");
            Assert.Equal("explicit-host", explicitParse.GetValue(GlobalOptions.Server));
            Assert.Equal("ExplicitDb", explicitParse.GetValue(GlobalOptions.Database));
            Assert.Equal("explicit-user", explicitParse.GetValue(GlobalOptions.User));
            Assert.Equal("explicit-pw", explicitParse.GetValue(GlobalOptions.Password));
            Assert.True(explicitParse.GetValue(GlobalOptions.TrustServerCertificate));
            Assert.Equal("strict", explicitParse.GetValue(GlobalOptions.Encrypt));
        }
        finally
        {
            foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void HelpAction_HandlesHelpAndLiteralDoubleDash()
    {
        var withBogus = Root.Parse("ddl get --bogus --help");
        Assert.IsType<HelpAction>(withBogus.Action);
        Assert.Empty(withBogus.Errors);

        var literal = Root.Parse("ddl get -- --help");
        Assert.IsNotType<HelpAction>(literal.Action);
        Assert.Empty(literal.Errors);
    }

    [Fact]
    public void Json_ValueConversion()
    {
        Assert.Equal("0x0102FF", Json.From(new byte[] { 1, 2, 255 })!.GetValue<string>());
        Assert.Equal("2026-11-28T10:20:30.5", Json.From(new DateTime(2026, 11, 28, 10, 20, 30, 500))!.GetValue<string>());
        Assert.Equal("2.015", Json.Serialize(Json.From(2.015000000000m), false));
        Assert.Null(Json.From(DBNull.Value));
        Assert.Equal("abc", Json.From("abcdef", s => s[..3])!.GetValue<string>());
    }

    [Fact]
    public void TableScripter_ScriptsColumnsConstraintsAndIndexes()
    {
        var m = new TableMetadata { DatabaseCollation = "Japanese_CI_AS" };
        m.Columns.Add(new ColumnInfo { Name = "Id", DataType = "int", IsIdentity = true, IdentitySeed = "1", IdentityIncrement = "1" });
        m.Columns.Add(new ColumnInfo { Name = "Code", DataType = "varchar(10)", IsCharacterType = true, IsNullable = true, Collation = "Latin1_General_BIN" });
        m.Columns.Add(new ColumnInfo { Name = "Name", DataType = "nvarchar(50)", IsCharacterType = true, Collation = "Japanese_CI_AS", DefaultName = "DF_T_Name", DefaultDefinition = "(N'')" });
        m.Columns.Add(new ColumnInfo { Name = "Calc", DataType = "int", IsComputed = true, ComputedDefinition = "([Id]*(2))", IsPersisted = true });
        m.Indexes.Add(new IndexInfo { Name = "PK_T", TypeDesc = "CLUSTERED", IsPrimaryKey = true, IsUnique = true, Columns = [new("Id", false, false, 1)] });
        m.Indexes.Add(new IndexInfo { Name = "IX_T_Code", TypeDesc = "NONCLUSTERED", Filter = "([Code] IS NOT NULL)", Columns = [new("Code", true, false, 1), new("Name", false, true, 0)] });
        m.Checks.Add(new CheckInfo("CK_T_Id", "([Id]>(0))", false, false, "Id"));
        m.ForeignKeys.Add(new ForeignKeyInfo
        {
            Name = "FK_T_P",
            ParentSchema = "dbo",
            ParentTable = "T",
            RefSchema = "dbo",
            RefTable = "P",
            Columns = ["Id"],
            RefColumns = ["PId"],
            OnDelete = "CASCADE",
            OnUpdate = "NO_ACTION",
        });

        var notes = new List<string>();
        var ddl = TableScripter.ScriptTable("dbo", "T", m, new ScriptOptions(), notes);

        Assert.Contains("CREATE TABLE [dbo].[T] (", ddl);
        Assert.Contains("[Id] int IDENTITY(1,1) NOT NULL", ddl);
        Assert.Contains("[Code] varchar(10) COLLATE Latin1_General_BIN NULL", ddl);
        Assert.Contains("[Name] nvarchar(50) NOT NULL CONSTRAINT [DF_T_Name] DEFAULT (N'')", ddl);
        Assert.Contains("[Calc] AS ([Id]*(2)) PERSISTED NOT NULL", ddl);
        Assert.Contains("CONSTRAINT [PK_T] PRIMARY KEY CLUSTERED ([Id] ASC)", ddl);
        Assert.Contains("CONSTRAINT [CK_T_Id] CHECK ([Id]>(0))", ddl);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_T_Code] ON [dbo].[T] ([Code] DESC) INCLUDE ([Name]) WHERE ([Code] IS NOT NULL);", ddl);
        Assert.Contains("ALTER TABLE [dbo].[T] WITH CHECK ADD CONSTRAINT [FK_T_P] FOREIGN KEY ([Id]) REFERENCES [dbo].[P] ([PId]) ON DELETE CASCADE;", ddl);
        Assert.DoesNotContain("COLLATE Japanese_CI_AS", ddl);

        var noIndexes = TableScripter.ScriptTable("dbo", "T", m, new ScriptOptions { Indexes = false, ForeignKeys = false }, notes);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", noIndexes);
        Assert.DoesNotContain("FOREIGN KEY", noIndexes);
    }

    [Fact]
    public void DefinitionSearch_ReportsLinesAndContext()
    {
        var re = new System.Text.RegularExpressions.Regex("orders", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var r = DdlCommands.SearchDefinition("CREATE VIEW v AS\nSELECT *\nFROM dbo.Orders o\nJOIN dbo.Orders o2 ON 1=1", re, 1, 1)!;
        Assert.Equal(2, r["matchCount"]!.GetValue<int>());
        var hit = r["hits"]![0]!;
        Assert.Equal(3, hit["line"]!.GetValue<int>());
        Assert.Equal(3, hit["context"]!.AsArray().Count);
        Assert.Null(DdlCommands.SearchDefinition("select 1", re, 0, 10));
    }
}
