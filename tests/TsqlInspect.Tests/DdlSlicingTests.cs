using TsqlInspect.Cli;
using TsqlInspect.Features.Ddl;

namespace TsqlInspect.Tests;

public class DdlSlicingTests
{
    [Fact]
    public void StoredModule_LeadingBlankLinesPreserveFindingLocation()
    {
        var definition = "\r\n\r\nCREATE PROCEDURE dbo.P AS\r\n    SELECT 42;\r\n";
        var ddl = DdlScripter.ScriptModule(definition);
        Assert.Equal("\n\nCREATE PROCEDURE dbo.P AS", DdlCommands.SliceDdl(ddl, (1, 3), false).Text);
        Assert.Equal("4:     SELECT 42;", DdlCommands.SliceDdl(ddl, (4, 4), true).Text);
        Assert.EndsWith("\nGO", ddl);
    }

    [Fact]
    public void Ddl_ParseLineRange_And_SliceDdl()
    {
        Assert.Equal((10, 40), DdlCommands.ParseLineRange("10-40"));
        Assert.Equal((25, 25), DdlCommands.ParseLineRange("25"));
        Assert.Equal((10, (int?)null), DdlCommands.ParseLineRange("10-"));
        Assert.Equal(((int?)null, 40), DdlCommands.ParseLineRange("-40"));
        Assert.Throws<CliException>(() => DdlCommands.ParseLineRange("40-10"));
        Assert.Throws<CliException>(() => DdlCommands.ParseLineRange("0-5"));
        Assert.Throws<CliException>(() => DdlCommands.ParseLineRange("-"));

        var ddl = "LINE1\nLINE2\nLINE3\nLINE4\nLINE5";
        var (sliced, total, range) = DdlCommands.SliceDdl(ddl, (2, 4), lineNumbers: true);
        Assert.Equal(5, total);
        Assert.Equal((2, 4), range);
        Assert.Equal("2: LINE2\n3: LINE3\n4: LINE4", sliced);

        var (numbered, _, noRange) = DdlCommands.SliceDdl(ddl, null, lineNumbers: true);
        Assert.Null(noRange);
        Assert.StartsWith("1: LINE1\n2: LINE2", numbered);
    }
}
