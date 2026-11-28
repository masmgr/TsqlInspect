using System.Data;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;

namespace TsqlInspect.Tests;

public class ConnectionAndParamTests
{
    [Fact]
    public void SqlParamParser_Untyped_StaysString()
    {
        var (name, value) = SqlParamParser.Parse("id", "42");
        Assert.Equal("@id", name);
        Assert.Equal("42", value);
    }

    [Fact]
    public void SqlParamParser_TypedValues_ParseCorrectly()
    {
        var (n1, v1) = SqlParamParser.Parse("id:int", "42");
        Assert.Equal("@id", n1);
        var p1 = Assert.IsType<TypedSqlParam>(v1);
        Assert.Equal(SqlDbType.Int, p1.DbType);
        Assert.Equal(42, p1.Value);

        var (_, v2) = SqlParamParser.Parse("amt:decimal(10,2)", "123.45");
        var p2 = Assert.IsType<TypedSqlParam>(v2);
        Assert.Equal(SqlDbType.Decimal, p2.DbType);
        Assert.Equal(123.45m, p2.Value);
        Assert.Equal((byte)10, p2.Precision);
        Assert.Equal((byte)2, p2.Scale);

        var (_, v3) = SqlParamParser.Parse("code:varchar(10)", "ABC");
        var p3 = Assert.IsType<TypedSqlParam>(v3);
        Assert.Equal(SqlDbType.VarChar, p3.DbType);
        Assert.Equal(10, p3.Size);
        Assert.Equal("ABC", p3.Value);

        var (_, v4) = SqlParamParser.Parse("d:date", "2026-11-28");
        var p4 = Assert.IsType<TypedSqlParam>(v4);
        Assert.Equal(SqlDbType.Date, p4.DbType);
        Assert.Equal(new DateTime(2026, 11, 28), p4.Value);

        var (_, v5) = SqlParamParser.Parse("opt:int", "null");
        var p5 = Assert.IsType<TypedSqlParam>(v5);
        Assert.Equal(SqlDbType.Int, p5.DbType);
        Assert.Null(p5.Value);

        var (_, v6) = SqlParamParser.Parse("flag:bit", "true");
        var p6 = Assert.IsType<TypedSqlParam>(v6);
        Assert.Equal(SqlDbType.Bit, p6.DbType);
        Assert.Equal(true, p6.Value);

        var (_, v7) = SqlParamParser.Parse("bin:varbinary(max)", "0x0102");
        var p7 = Assert.IsType<TypedSqlParam>(v7);
        Assert.Equal(SqlDbType.VarBinary, p7.DbType);
        Assert.Equal(-1, p7.Size);
        Assert.Equal(new byte[] { 1, 2 }, p7.Value);
    }

    [Theory]
    [InlineData("id:int", "abc")]
    [InlineData("id:bogus", "1")]
    [InlineData("id:varchar(9999)", "a")]
    [InlineData(":int", "1")]
    public void SqlParamParser_InvalidInput_Throws(string spec, string val)
    {
        var ex = Assert.Throws<CliException>(() => SqlParamParser.Parse(spec, val));
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
    }

    [Fact]
    public void SqlParamParser_DecimalNull_SetsDefaultPrecisionAndScale()
    {
        var (_, v) = SqlParamParser.Parse("amt:decimal", "null");
        var p = Assert.IsType<TypedSqlParam>(v);
        Assert.Equal(SqlDbType.Decimal, p.DbType);
        Assert.Null(p.Value);
        Assert.Equal((byte)18, p.Precision);
        Assert.Equal((byte)4, p.Scale);
    }

    [Fact]
    public void ConnectionSettings_EntraAuthModes()
    {
        var root = CommandTree.Build();

        var p1 = root.Parse("connect test -S my.database.windows.net -d Sales --auth entra-default");
        var cs1 = new SqlConnectionStringBuilder(ConnectionSettings.From(p1).BuildConnectionString());
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryDefault, cs1.Authentication);
        Assert.False(cs1.IntegratedSecurity);

        var p2 = root.Parse("connect test -S my.database.windows.net --auth entra-msi -U 11111111-1111-1111-1111-111111111111");
        var cs2 = new SqlConnectionStringBuilder(ConnectionSettings.From(p2).BuildConnectionString());
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryManagedIdentity, cs2.Authentication);
        Assert.Equal("11111111-1111-1111-1111-111111111111", cs2.UserID);

        var p3 = root.Parse("connect test -S my.database.windows.net --auth entra-sp -U client -P secret");
        var cs3 = new SqlConnectionStringBuilder(ConnectionSettings.From(p3).BuildConnectionString());
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryServicePrincipal, cs3.Authentication);
        Assert.Equal("client", cs3.UserID);
        Assert.Equal("secret", cs3.Password);

        var pConflict = root.Parse("connect test -S my.database.windows.net -E --auth entra-default");
        Assert.Throws<CliException>(() => ConnectionSettings.From(pConflict));

        var pMissingSecret = root.Parse("connect test -S my.database.windows.net --auth entra-sp -U client");
        Assert.Throws<CliException>(() => ConnectionSettings.From(pMissingSecret).BuildConnectionString());
    }

    [Fact]
    public void ConnectionSettings_UnknownAuth_ThrowsInvalidArgument()
    {
        var settings = new ConnectionSettings { Server = "localhost", Auth = "typo-mode" };
        var ex = Assert.Throws<CliException>(() => settings.BuildConnectionString());
        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
    }
}
