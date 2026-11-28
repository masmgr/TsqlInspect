using System.Text.Json.Nodes;
using TsqlInspect.Data;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Dependencies;

internal sealed class DependencyNode
{
    public required string Key { get; init; }
    public int? ObjectId { get; init; }
    public string? Server { get; init; }
    public string? Database { get; init; }
    public string? Schema { get; init; }
    public required string Name { get; init; }
    public string? TypeCode { get; init; }
    public string? Class { get; init; }
    public required string Direction { get; init; }
    public int Level { get; init; }

    /// <summary>An object in the current database, keyed as schema.name.</summary>
    public static DependencyNode Local(string? schema, string name, int objectId, string? typeCode, string direction, int level) => new()
    {
        Key = $"{schema}.{name}",
        ObjectId = objectId,
        Schema = schema,
        Name = name,
        TypeCode = typeCode,
        Direction = direction,
        Level = level,
    };

    /// <summary>A local object from a row with columns <c>s</c> (schema), <c>n</c> (name) and <paramref name="idColumn"/>.</summary>
    public static DependencyNode FromRow(Row r, string idColumn, string? typeCode, string direction, int level) =>
        Local(r.Str("s"), r.Str("n")!, r.Int(idColumn), typeCode, direction, level);

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Key, ["name"] = Name };
        if (Schema is not null) o["schema"] = Schema;
        if (Database is not null) o["database"] = Database;
        if (Server is not null) o["server"] = Server;
        o["type"] = TypeCode is not null ? ObjectKinds.KindOf(TypeCode) : Class ?? "UNRESOLVED";
        if (TypeCode is not null) o["typeCode"] = TypeCode;
        if (ObjectId is not null) o["objectId"] = ObjectId;
        o["direction"] = Direction;
        o["level"] = Level;
        return o;
    }
}

/// <summary>A dependency edge; always points from the user to the used object.</summary>
internal sealed record DependencyEdge(string From, string To, string Kind)
{
    public SortedSet<string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Resolved { get; set; } = true;
    public bool IsAmbiguous { get; set; }
    public bool IsCallerDependent { get; set; }
    public string? Via { get; set; }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["from"] = From, ["to"] = To, ["kind"] = Kind };
        if (Columns.Count > 0) o["columns"] = Json.Strings(Columns);
        o["resolved"] = Resolved;
        if (IsAmbiguous) o["isAmbiguous"] = true;
        if (IsCallerDependent) o["isCallerDependent"] = true;
        if (Via is not null) o["via"] = Via;
        return o;
    }
}

/// <summary>A neighbour found by a dependency query, the edge kind, and how to fill in the edge's details.</summary>
internal sealed record DependencyLink(DependencyNode Node, string Kind, Action<DependencyEdge> Apply)
{
    private static readonly Action<DependencyEdge> NoDetails = _ => { };

    public DependencyLink(DependencyNode node, string kind) : this(node, kind, NoDetails) { }

    /// <summary>A sys.sql_expression_dependencies reference; the row has column_name, is_ambiguous and is_caller_dependent.</summary>
    public static DependencyLink SqlReference(DependencyNode node, Row r, bool resolved)
    {
        var column = r.Str("column_name");
        var ambiguous = r.Bool("is_ambiguous");
        var callerDependent = r.Bool("is_caller_dependent");
        return new(node, "sql_reference", e =>
        {
            if (column is not null) e.Columns.Add(column);
            e.Resolved = resolved;
            e.IsAmbiguous |= ambiguous;
            e.IsCallerDependent |= callerDependent;
        });
    }
}

/// <summary>Nodes and edges collected by breadth-first expansion from a root object.</summary>
internal sealed class DependencyGraph(DependencyNode root)
{
    private readonly Dictionary<string, DependencyNode> _nodes = new(StringComparer.OrdinalIgnoreCase) { [root.Key] = root };
    private readonly Dictionary<(string, string, string), DependencyEdge> _edges = [];

    public DependencyNode Root { get; } = root;
    public IEnumerable<DependencyNode> Nodes => _nodes.Values;
    public IEnumerable<DependencyEdge> Edges => _edges.Values;

    /// <summary>
    /// Follows links up to <paramref name="maxDepth"/> levels. Each node is expanded once, so cycles terminate.
    /// <paramref name="outgoing"/> = true: edges point from the expanded node to its neighbours (referenced); false: the reverse (referencing).
    /// </summary>
    public async Task ExpandAsync(int maxDepth, bool outgoing, Func<DependencyNode, int, Task<List<DependencyLink>>> neighbours)
    {
        var frontier = new List<DependencyNode> { Root };
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var level = 1; level <= maxDepth && frontier.Count > 0; level++)
        {
            var next = new List<DependencyNode>();
            foreach (var n in frontier.Where(n => n.ObjectId is not null && expanded.Add(n.Key)))
            {
                foreach (var link in (await neighbours(n, level)).Where(x => !x.Node.Key.Equals(n.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!_nodes.TryGetValue(link.Node.Key, out var existing))
                    {
                        _nodes[link.Node.Key] = existing = link.Node;
                        next.Add(link.Node);
                    }
                    link.Apply(outgoing ? AddEdge(n.Key, existing.Key, link.Kind) : AddEdge(existing.Key, n.Key, link.Kind));
                }
            }
            frontier = next;
        }
    }

    public DependencyEdge? FindEdge(string from, string to) =>
        _edges.Values.FirstOrDefault(e => e.From.Equals(from, StringComparison.OrdinalIgnoreCase) && e.To.Equals(to, StringComparison.OrdinalIgnoreCase));

    private DependencyEdge AddEdge(string from, string to, string kind)
    {
        if (!_edges.TryGetValue((from, to, kind), out var e)) _edges[(from, to, kind)] = e = new DependencyEdge(from, to, kind);
        return e;
    }
}
