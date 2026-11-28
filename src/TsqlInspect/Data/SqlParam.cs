using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using TsqlInspect.Cli;

namespace TsqlInspect.Data;

/// <summary>An explicitly typed SQL parameter value (e.g. from <c>--param id:int=42</c>).</summary>
public sealed record TypedSqlParam(
    SqlDbType DbType,
    object? Value,
    int? Size = null,
    byte? Precision = null,
    byte? Scale = null);

/// <summary>Parses <c>name[:type]=value</c> pairs into SQL parameter bindings.</summary>
public static partial class SqlParamParser
{
    public const string SupportedTypesHint =
        "Supported types: int, bigint, smallint, tinyint, bit, decimal[(p,s)], money, float, real, date, datetime, datetime2, datetimeoffset, time, uniqueidentifier (guid), varchar[(n|max)], nvarchar[(n|max)], char[(n)], nchar[(n)], varbinary[(n|max)]. Use value 'null' with a type for SQL NULL.";

    public static (string Name, object? Value) Parse(string nameAndType, string rawValue)
    {
        var colon = nameAndType.IndexOf(':');
        if (colon < 0)
            return (NormalizeName(nameAndType), rawValue);

        var name = NormalizeName(nameAndType[..colon]);
        var typeSpec = nameAndType[(colon + 1)..].Trim();
        if (name.Length <= 1)
            throw CliException.InvalidArgument($"Missing parameter name in '{nameAndType}'.", "Use name:type=value, e.g. --param id:int=42.");
        if (typeSpec.Length == 0)
            throw CliException.InvalidArgument($"Missing parameter type in '{nameAndType}'.", SupportedTypesHint);

        return (name, ParseTypedValue(name, typeSpec, rawValue));
    }

    private static string NormalizeName(string name)
    {
        var trimmed = name.Trim().TrimStart('@');
        return "@" + trimmed;
    }

    private static TypedSqlParam ParseTypedValue(string name, string typeSpec, string rawValue)
    {
        var match = TypePattern().Match(typeSpec);
        if (!match.Success)
            throw CliException.InvalidArgument($"Invalid parameter type '{typeSpec}' for {name}.", SupportedTypesHint);

        var baseType = match.Groups["type"].Value.ToLowerInvariant();
        var arg1 = match.Groups["arg1"].Success ? match.Groups["arg1"].Value : null;
        var arg2 = match.Groups["arg2"].Success ? match.Groups["arg2"].Value : null;
        var isNull = rawValue.Equals("null", StringComparison.OrdinalIgnoreCase);

        switch (baseType)
        {
            case "int" or "integer":
                return new TypedSqlParam(SqlDbType.Int, isNull ? null : ParseInt(name, rawValue));
            case "bigint":
                return new TypedSqlParam(SqlDbType.BigInt, isNull ? null : ParseLong(name, rawValue));
            case "smallint":
                return new TypedSqlParam(SqlDbType.SmallInt, isNull ? null : ParseShort(name, rawValue));
            case "tinyint":
                return new TypedSqlParam(SqlDbType.TinyInt, isNull ? null : ParseByte(name, rawValue));
            case "bit" or "bool" or "boolean":
                return new TypedSqlParam(SqlDbType.Bit, isNull ? null : ParseBool(name, rawValue));
            case "decimal" or "numeric":
                {
                    byte? p = arg1 is not null ? ParseByteArg(name, typeSpec, arg1, 1, 38) : (isNull ? (byte)18 : null);
                    byte? s = arg2 is not null ? ParseByteArg(name, typeSpec, arg2, 0, p ?? 38) : (isNull && arg1 is null ? (byte)4 : null);
                    return new TypedSqlParam(SqlDbType.Decimal, isNull ? null : ParseDecimal(name, rawValue), Precision: p, Scale: s);
                }
            case "money":
                return new TypedSqlParam(SqlDbType.Money, isNull ? null : ParseDecimal(name, rawValue));
            case "float":
                return new TypedSqlParam(SqlDbType.Float, isNull ? null : ParseDouble(name, rawValue));
            case "real":
                return new TypedSqlParam(SqlDbType.Real, isNull ? null : ParseFloat(name, rawValue));
            case "date":
                return new TypedSqlParam(SqlDbType.Date, isNull ? null : ParseDateTime(name, rawValue).Date);
            case "datetime":
                return new TypedSqlParam(SqlDbType.DateTime, isNull ? null : ParseDateTime(name, rawValue));
            case "datetime2":
                return new TypedSqlParam(SqlDbType.DateTime2, isNull ? null : ParseDateTime(name, rawValue));
            case "datetimeoffset":
                return new TypedSqlParam(SqlDbType.DateTimeOffset, isNull ? null : ParseDateTimeOffset(name, rawValue));
            case "time":
                return new TypedSqlParam(SqlDbType.Time, isNull ? null : ParseTimeSpan(name, rawValue));
            case "uniqueidentifier" or "guid":
                return new TypedSqlParam(SqlDbType.UniqueIdentifier, isNull ? null : ParseGuid(name, rawValue));
            case "varchar":
                return StringParam(SqlDbType.VarChar, name, typeSpec, arg1, rawValue, isNull, maxNonLob: 8000);
            case "nvarchar":
                return StringParam(SqlDbType.NVarChar, name, typeSpec, arg1, rawValue, isNull, maxNonLob: 4000);
            case "char":
                return StringParam(SqlDbType.Char, name, typeSpec, arg1, rawValue, isNull, maxNonLob: 8000, allowMax: false);
            case "nchar":
                return StringParam(SqlDbType.NChar, name, typeSpec, arg1, rawValue, isNull, maxNonLob: 4000, allowMax: false);
            case "varbinary":
                {
                    int? size = ParseSizeArg(name, typeSpec, arg1, maxNonLob: 8000, allowMax: true);
                    var bytes = isNull ? null : ValueParsers.ParseHex(rawValue, name);
                    size ??= bytes is not null && bytes.Length > 8000 ? -1 : 8000;
                    return new TypedSqlParam(SqlDbType.VarBinary, bytes, Size: size);
                }
            default:
                throw CliException.InvalidArgument($"Unsupported parameter type '{typeSpec}' for {name}.", SupportedTypesHint);
        }
    }

    private static TypedSqlParam StringParam(SqlDbType dbType, string name, string typeSpec, string? arg, string rawValue, bool isNull, int maxNonLob, bool allowMax = true)
    {
        var size = ParseSizeArg(name, typeSpec, arg, maxNonLob, allowMax);
        if (size is null)
        {
            size = !isNull && rawValue.Length > maxNonLob ? -1 : maxNonLob;
        }
        return new TypedSqlParam(dbType, isNull ? null : rawValue, Size: size);
    }

    private static int? ParseSizeArg(string name, string typeSpec, string? arg, int maxNonLob, bool allowMax)
    {
        if (arg is null) return null;
        if (arg.Equals("max", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowMax) throw CliException.InvalidArgument($"Type '{typeSpec}' for {name} does not support MAX.");
            return -1;
        }
        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 1 || n > maxNonLob)
            throw CliException.InvalidArgument($"Invalid length '{arg}' in '{typeSpec}' for {name} (expected 1..{maxNonLob}{(allowMax ? " or max" : "")}).");
        return n;
    }

    private static byte ParseByteArg(string name, string typeSpec, string arg, int min, int max)
    {
        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw CliException.InvalidArgument($"Invalid precision/scale '{arg}' in '{typeSpec}' for {name} (expected {min}..{max}).");
        return (byte)n;
    }

    private static int ParseInt(string name, string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "int", s);

    private static long ParseLong(string name, string s) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "bigint", s);

    private static short ParseShort(string name, string s) =>
        short.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "smallint", s);

    private static byte ParseByte(string name, string s) =>
        byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "tinyint", s);

    private static bool ParseBool(string name, string s) => s.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw BadValue(name, "bit", s),
    };

    private static decimal ParseDecimal(string name, string s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "decimal", s);

    private static double ParseDouble(string name, string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "float", s);

    private static float ParseFloat(string name, string s) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "real", s);

    private static DateTime ParseDateTime(string name, string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? v : throw BadValue(name, "datetime", s);

    private static DateTimeOffset ParseDateTimeOffset(string name, string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var v) ? v : throw BadValue(name, "datetimeoffset", s);

    private static TimeSpan ParseTimeSpan(string name, string s) =>
        TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var v) ? v : throw BadValue(name, "time", s);

    private static Guid ParseGuid(string name, string s) =>
        Guid.TryParse(s, out var v) ? v : throw BadValue(name, "uniqueidentifier", s);

    private static CliException BadValue(string name, string type, string value) =>
        CliException.InvalidArgument($"Parameter {name} value '{value}' is not a valid {type}.");

    [GeneratedRegex(@"^(?<type>[a-zA-Z][a-zA-Z0-9]*)(?:\(\s*(?<arg1>[a-zA-Z0-9]+)(?:\s*,\s*(?<arg2>[0-9]+))?\s*\))?$")]
    private static partial Regex TypePattern();
}
