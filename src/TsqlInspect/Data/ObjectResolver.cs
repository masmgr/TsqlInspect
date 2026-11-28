using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Output;

namespace TsqlInspect.Data;

public sealed record ResolvedObject
{
    public required int ObjectId { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }
    /// <summary>sys.objects.type (U, V, P, FN ...), or "TT"/"UDT" for user-defined types.</summary>
    public required string TypeCode { get; init; }
    public required string TypeDesc { get; init; }
    public int ParentObjectId { get; init; }
    public bool IsMsShipped { get; init; }
    /// <summary>Set for user-defined types (sys.types.user_type_id).</summary>
    public int? UserTypeId { get; init; }

    public string Kind => ObjectKinds.KindOf(TypeCode);
    public string FullName => $"{Schema}.{Name}";
    public string Quoted => SqlText.Quote(Schema, Name);

    public JsonObject ToJson() => new()
    {
        ["schema"] = Schema,
        ["name"] = Name,
        ["fullName"] = FullName,
        ["type"] = Kind,
        ["typeCode"] = TypeCode,
        ["typeDesc"] = TypeDesc,
        ["objectId"] = ObjectId,
    };
}

public static class ObjectKinds
{
    public static readonly Dictionary<string, string[]> FriendlyToCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["table"] = ["U"],
        ["view"] = ["V"],
        ["procedure"] = ["P", "PC", "X", "RF"],
        ["function"] = ["FN", "IF", "TF", "FS", "FT", "AF"],
        ["trigger"] = ["TR", "TA"],
        ["synonym"] = ["SN"],
        ["sequence"] = ["SO"],
        ["constraint"] = ["PK", "UQ", "F", "C", "D", "EC"],
        ["type"] = ["TT"],
    };

    public static readonly string[] FriendlyNames = [.. FriendlyToCodes.Keys, "all"];

    /// <summary>Default for listings: programmable/schema objects, excluding constraints and internal tables.</summary>
    public static readonly string[] DefaultListCodes = ["U", "V", "P", "PC", "X", "RF", "FN", "IF", "TF", "FS", "FT", "AF", "TR", "TA", "SN", "SO"];

    public static string KindOf(string typeCode) => typeCode.Trim().ToUpperInvariant() switch
    {
        "U" => "TABLE",
        "V" => "VIEW",
        "P" or "PC" or "X" or "RF" => "PROCEDURE",
        "FN" or "IF" or "TF" or "FS" or "FT" or "AF" => "FUNCTION",
        "TR" or "TA" => "TRIGGER",
        "SN" => "SYNONYM",
        "SO" => "SEQUENCE",
        "TT" or "UDT" => "TYPE",
        "PK" or "UQ" or "F" or "C" or "D" or "EC" => "CONSTRAINT",
        "S" or "IT" => "SYSTEM_TABLE",
        "SQ" => "QUEUE",
        _ => "OTHER",
    };

    /// <summary>Expands friendly names (table, view ...) and raw type codes to sys.objects.type codes. null = no filter.</summary>
    public static string[]? Expand(IEnumerable<string>? inputs, string[]? defaultCodes = null)
    {
        var list = inputs?.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (list is null || list.Count == 0) return defaultCodes;
        if (list.Any(x => x.Equals("all", StringComparison.OrdinalIgnoreCase))) return null;
        var codes = new List<string>();
        foreach (var item in list)
        {
            if (FriendlyToCodes.TryGetValue(item, out var mapped)) codes.AddRange(mapped);
            else if (FriendlyToCodes.TryGetValue(item.TrimEnd('s'), out var plural)) codes.AddRange(plural);
            else if (item.Length <= 2) codes.Add(item.ToUpperInvariant());
            else
            {
                throw CliException.InvalidArgument($"Unknown object type '{item}'.",
                    $"Use one of: {string.Join(", ", FriendlyNames)} or a sys.objects type code (U, V, P, FN, IF, TF, TR ...).");
            }
        }
        return [.. codes.Distinct()];
    }

    /// <summary>Builds "AND alias.type IN (@t0,@t1)" and adds the parameters.</summary>
    public static string SqlFilter(string[]? codes, string column, Dictionary<string, object?> parameters)
    {
        if (codes is null || codes.Length == 0) return "";
        var names = new List<string>();
        for (var i = 0; i < codes.Length; i++)
        {
            parameters[$"@t{i}"] = codes[i];
            names.Add($"@t{i}");
        }
        return $" AND {column} IN ({string.Join(",", names)})";
    }
}

public static class ObjectResolver
{
    private const string SelectObject = """
        SELECT o.object_id, s.name AS schema_name, o.name, RTRIM(o.type) AS type_code, o.type_desc, o.parent_object_id, o.is_ms_shipped
        FROM sys.all_objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
        """;

    public static async Task<ResolvedObject> ResolveAsync(SqlSession session, string input, CancellationToken ct)
    {
        var name = ObjectName.Parse(input);
        if (name.Server is not null)
        {
            throw CliException.InvalidArgument($"Four-part names are not supported: '{input}'.", "Connect to that server with --server instead.");
        }
        if (name.Database is not null && !name.Database.Equals(session.Database, StringComparison.OrdinalIgnoreCase))
        {
            throw CliException.InvalidArgument(
                $"'{input}' is in database '{name.Database}' but the connection is on '{session.Database}'.",
                $"Add --database {name.Database} and pass schema.name.");
        }

        var row = await session.FirstRowAsync($"{SelectObject} WHERE o.object_id = OBJECT_ID(@n)",
            new Dictionary<string, object?> { ["@n"] = name.ToTwoPart() }, ct);
        if (row is not null) return FromRow(row);

        if (name.Schema is null)
        {
            var all = await session.RowsAsync($"{SelectObject} WHERE o.name = @name AND o.type NOT IN ('IT','S') ORDER BY s.name",
                new Dictionary<string, object?> { ["@name"] = name.Name }, ct);
            // Prefer real objects over constraints that happen to share the name.
            var rows = all.Where(r => ObjectKinds.KindOf(r.Str("type_code")!) != "CONSTRAINT").ToList();
            if (rows.Count == 0) rows = all;
            if (rows.Count == 1) return FromRow(rows[0]);
            if (rows.Count > 1)
            {
                throw new CliException(ErrorCodes.Ambiguous, $"'{input}' exists in several schemas.", "Qualify the name as schema.name.",
                    new JsonObject { ["candidates"] = Json.Strings(rows.Select(r => $"{r.Str("schema_name")}.{r.Str("name")} ({ObjectKinds.KindOf(r.Str("type_code")!)})")) });
            }
        }

        // User-defined types are not in sys.objects (table types have an internal TT_ object).
        var type = await session.FirstRowAsync("""
            SELECT t.user_type_id, SCHEMA_NAME(t.schema_id) AS schema_name, t.name, t.is_table_type,
                   tt.type_table_object_id
            FROM sys.types t LEFT JOIN sys.table_types tt ON tt.user_type_id = t.user_type_id
            WHERE t.is_user_defined = 1 AND t.name = @name AND (@schema IS NULL OR SCHEMA_NAME(t.schema_id) = @schema)
            """, new Dictionary<string, object?> { ["@name"] = name.Name, ["@schema"] = name.Schema }, ct);
        if (type is not null)
        {
            var isTable = type.Bool("is_table_type");
            return new ResolvedObject
            {
                ObjectId = type.IntN("type_table_object_id") ?? 0,
                Schema = type.Str("schema_name")!,
                Name = type.Str("name")!,
                TypeCode = isTable ? "TT" : "UDT",
                TypeDesc = isTable ? "TABLE_TYPE" : "USER_DEFINED_TYPE",
                UserTypeId = type.Int("user_type_id"),
            };
        }

        var names = await session.RowsAsync("""
            SELECT s.name AS schema_name, o.name, RTRIM(o.type) AS type_code
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type NOT IN ('IT','S')
            """, null, ct);
        var candidates = Suggest(name.Name, names, r => r.Str("name")!);
        throw CliException.NotFound(
            $"Object '{input}' was not found in database '{session.Database}'.",
            candidates.Count > 0 ? "Did you mean one of details.candidates?" : "Check the name and --database. `tsqlinspect objects list --name-like <text>` lists objects.",
            new JsonObject { ["candidates"] = Json.Strings(candidates.Select(r => $"{r.Str("schema_name")}.{r.Str("name")} ({ObjectKinds.KindOf(r.Str("type_code")!)})")) });
    }

    /// <summary>Up to 10 similar names: substring matches first, then small edit distance (typos).</summary>
    public static List<T> Suggest<T>(string input, IEnumerable<T> items, Func<T, string> nameOf)
    {
        var target = input.ToLowerInvariant();
        var maxDistance = Math.Max(2, target.Length / 3);
        return [.. items
            .Select(item =>
            {
                var n = nameOf(item).ToLowerInvariant();
                var score = n.Contains(target) || target.Contains(n) ? 0 : Levenshtein(n, target);
                return (item, score, n.Length);
            })
            .Where(x => x.score <= maxDistance)
            .OrderBy(x => x.score).ThenBy(x => x.Length)
            .Take(10)
            .Select(x => x.item)];
    }

    public static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static ResolvedObject FromRow(Row r) => new()
    {
        ObjectId = r.Int("object_id"),
        Schema = r.Str("schema_name")!,
        Name = r.Str("name")!,
        TypeCode = r.Str("type_code")!,
        TypeDesc = r.Str("type_desc")!,
        ParentObjectId = r.Int("parent_object_id"),
        IsMsShipped = r.Bool("is_ms_shipped"),
    };
}
