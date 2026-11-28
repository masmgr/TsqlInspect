using TsqlInspect.Cli;
using TsqlInspect.Data;

namespace TsqlInspect.Tests;

public class SqlTextTests
{
    [Theory]
    [InlineData("Orders", null, null, "Orders")]
    [InlineData("dbo.Orders", null, "dbo", "Orders")]
    [InlineData("[sales].[Order Items]", null, "sales", "Order Items")]
    [InlineData("\"sales\".\"x.y\"", null, "sales", "x.y")]
    [InlineData("Db.sales.Orders", "Db", "sales", "Orders")]
    [InlineData("[a]]b].c", null, "a]b", "c")]
    public void ObjectName_Parse(string input, string? db, string? schema, string name)
    {
        var n = ObjectName.Parse(input);
        Assert.Equal(db, n.Database);
        Assert.Equal(schema, n.Schema);
        Assert.Equal(name, n.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b.c.d.e")]
    [InlineData("dbo.")]
    public void ObjectName_Parse_Invalid(string input)
    {
        var ex = Assert.Throws<CliException>(() => ObjectName.Parse(input));
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
    }

    [Fact]
    public void ObjectName_ToTwoPart_Quotes()
    {
        Assert.Equal("[dbo].[a]]b]", ObjectName.Parse("dbo.[a]]b]").ToTwoPart());
        Assert.Equal("[Orders]", ObjectName.Parse("Orders").ToTwoPart());
    }

    [Theory]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("varchar", 20, 0, 0, "varchar(20)")]
    [InlineData("decimal", 9, 18, 2, "decimal(18,2)")]
    [InlineData("datetime2", 8, 27, 7, "datetime2(7)")]
    [InlineData("float", 8, 53, 0, "float")]
    [InlineData("float", 4, 24, 0, "float(24)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void FormatType_System(string type, int maxLength, int precision, int scale, string expected) =>
        Assert.Equal(expected, SqlText.FormatType(type, "sys", false, maxLength, precision, scale));

    [Fact]
    public void FormatType_UserDefined() =>
        Assert.Equal("[dbo].[Phone]", SqlText.FormatType("Phone", "dbo", true, 20, 0, 0));

    [Fact]
    public void SplitBatches_OnGoLines()
    {
        var batches = SqlText.SplitBatches("select 1\nGO\nselect 2\r\n  go  \nselect 3\nGO 2\n-- only comment\n");
        Assert.Equal(["select 1\n", "select 2\r\n", "select 3\n", "select 3\n", "-- only comment\n"], batches);
    }

    [Fact]
    public void SplitBatches_DoesNotSplitOnGoInsideLine() =>
        Assert.Single(SqlText.SplitBatches("select 'GO' as go_col\nfrom t"));

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("2147483648")]
    [InlineData("2 3")]
    [InlineData("abc")]
    public void SplitBatches_RejectsInvalidRepeatBeforeReturningBatches(string count)
    {
        var ex = Assert.Throws<CliException>(() => SqlText.SplitBatches($"SELECT 1\nGO\nSELECT 2\nGO {count}\nSELECT 3"));
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
        Assert.Contains("line 4", ex.Message);
    }

    [Fact]
    public void SplitBatches_DoesNotSplitOnGoInsideMultilineStringOrComment()
    {
        Assert.Single(SqlText.SplitBatches("SELECT 'line1\nGO\nline2' AS s;\n/*\nGO\n*/\nSELECT 1;"));
        var withComment = SqlText.SplitBatches("SELECT 1 AS GO\nGO -- trailing comment\nSELECT 2");
        Assert.Equal(["SELECT 1 AS GO\n", "SELECT 2"], withComment);
    }

    [Theory]
    [InlineData("Orders", "%Orders%")]
    [InlineData("query_store", "%query_store%")]
    [InlineData("dm_%index%", "dm_%index%")]
    [InlineData(null, null)]
    public void ToLikePattern(string? input, string? expected) => Assert.Equal(expected, SqlText.ToLikePattern(input));

    [Theory]
    [InlineData(new[] { "table" }, new[] { "U" })]
    [InlineData(new[] { "procedures" }, new[] { "P", "PC", "X", "RF" })]
    [InlineData(new[] { "view,U" }, new[] { "V", "U" })]
    public void ObjectKinds_Expand(string[] input, string[] expected) => Assert.Equal(expected, ObjectKinds.Expand(input));

    [Fact]
    public void Suggest_FindsTyposAndSubstrings()
    {
        string[] names = ["Orders", "OrderItems", "Customers", "Products", "vw_OrderSummary"];
        Assert.Equal(["Orders"], ObjectResolver.Suggest("Ordr", names, x => x).Take(1));
        Assert.Contains("Customers", ObjectResolver.Suggest("custmers", names, x => x));
        Assert.Equal(["Orders", "OrderItems", "vw_OrderSummary"], ObjectResolver.Suggest("order", names, x => x));
        Assert.Empty(ObjectResolver.Suggest("zzzzzz", names, x => x));
    }

    [Fact]
    public void ObjectKinds_Expand_AllAndDefault()
    {
        Assert.Null(ObjectKinds.Expand(["all"]));
        Assert.Same(ObjectKinds.DefaultListCodes, ObjectKinds.Expand([], ObjectKinds.DefaultListCodes));
        Assert.Throws<CliException>(() => ObjectKinds.Expand(["bogus"]));
    }
}
