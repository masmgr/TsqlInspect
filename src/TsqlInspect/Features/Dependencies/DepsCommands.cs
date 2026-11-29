using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Dependencies;

public static class DepsCommands
{
    public static Command Create()
    {
        var group = new Command("deps", "Explore object dependencies and check reference resolution.")
        {
            CreateGet(),
            DepsCheckCommand.Create(),
        };
        return group;
    }

    private static DocumentedCommand CreateGet()
    {
        var name = new Argument<string>("name") { Description = "Object name (name, schema.name)." };
        var direction = new Option<string>("--direction")
        {
            Description = "referenced = objects this object uses (downstream); referencing = objects that use this object (upstream / impact analysis); both.",
            DefaultValueFactory = _ => "both",
        }.AcceptOnlyFromAmong("both", "referenced", "referencing");
        var depth = new Option<int>("--depth") { Description = "How many levels to follow (1-10).", DefaultValueFactory = _ => 1 }.Range(1, 10);
        var noColumns = new Option<bool>("--no-columns") { Description = "Do not resolve column-level references for the root object (sys.dm_sql_referenced_entities)." };

        var cmd = new DocumentedCommand("get", "Dependency graph of an object from sys.sql_expression_dependencies, foreign keys, triggers and synonyms. Edges always point from the user to the used object (from uses to).")
        {
            name, direction, depth, noColumns,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{root:{id, schema, name, type, ...}, direction, depth, nodes:[{id, schema, name, database?, server?, type, typeCode, objectId, direction:root|referenced|referencing, level}], edges:[{from, to, kind:sql_reference|foreign_key|trigger_on|synonym_for, columns[], resolved, isAmbiguous, isCallerDependent, via?}], summary:{referenced, referencing, edges}}",
            Examples =
            [
                "tsqlinspect deps get dbo.Orders --direction referencing --depth 3",
                "tsqlinspect deps get dbo.usp_PlaceOrder --direction referenced",
            ],
            Notes =
            [
                "resolved=false means SQL Server could not bind the reference at creation time (deferred name resolution, missing object or caller-dependent schema). Such edges are matched by name.",
                "Dynamic SQL and references from application code are not visible to SQL Server's dependency tracking.",
                "Each node is expanded once, so cycles terminate.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var maxDepth = Math.Clamp(ctx.Get(depth), 1, 10);
            var dir = ctx.Get(direction);
            await using var s = await ctx.OpenAsync(ct);
            var root = await ObjectResolver.ResolveAsync(s, ctx.Get(name), ct);
            if (root.TypeCode is "TT" or "UDT")
                throw new CliException(ErrorCodes.NotSupported, "Dependencies of user-defined types are not supported; use `tsqlinspect ddl search <type name>`.");

            var graph = new DependencyGraph(new DependencyNode
            {
                Key = root.FullName,
                ObjectId = root.ObjectId,
                Schema = root.Schema,
                Name = root.Name,
                TypeCode = root.TypeCode,
                Direction = "root",
                Level = 0,
            });

            if (dir is "both" or "referenced")
            {
                await graph.ExpandAsync(maxDepth, outgoing: true, (n, level) => DependencyQueries.ReferencedAsync(s, n, level, ct));
                if (!ctx.Get(noColumns) && root.Kind is "VIEW" or "PROCEDURE" or "FUNCTION" or "TRIGGER")
                    await AddRootColumnsAsync(ctx, s, root, graph, ct);
            }

            if (dir is "both" or "referencing")
                await graph.ExpandAsync(maxDepth, outgoing: false, (n, level) => DependencyQueries.ReferencingAsync(s, n, level, ct));

            var nodeList = graph.Nodes.OrderBy(n => n.Direction == "root" ? 0 : n.Direction == "referenced" ? 1 : 2).ThenBy(n => n.Level).ThenBy(n => n.Key).ToList();
            var edgeList = graph.Edges.OrderBy(e => e.From).ThenBy(e => e.To).ToList();
            ctx.TotalCount = nodeList.Count;
            ctx.RowCount = Math.Min(nodeList.Count, ctx.RowLimit ?? nodeList.Count);
            return new JsonObject
            {
                ["root"] = graph.Root.ToJson(),
                ["direction"] = dir,
                ["depth"] = maxDepth,
                ["summary"] = new JsonObject
                {
                    ["referenced"] = nodeList.Count(n => n.Direction == "referenced"),
                    ["referencing"] = nodeList.Count(n => n.Direction == "referencing"),
                    ["edges"] = edgeList.Count,
                },
                ["nodes"] = Json.Array(ctx.Limit(nodeList, "nodes").Select(n => (JsonNode?)n.ToJson())),
                ["edges"] = Json.Array(ctx.Limit(edgeList, "edges").Select(e => (JsonNode?)e.ToJson())),
            };
        });
        return cmd;
    }

    /// <summary>Adds column-level references of the root module (sys.dm_sql_referenced_entities) to its outgoing edges.</summary>
    private static async Task AddRootColumnsAsync(CommandContext ctx, SqlSession s, ResolvedObject root, DependencyGraph graph, CancellationToken ct)
    {
        try
        {
            var rows = await s.RowsAsync("""
                SELECT referenced_schema_name, referenced_entity_name, referenced_minor_name
                FROM sys.dm_sql_referenced_entities(@n, 'OBJECT')
                WHERE referenced_minor_id > 0 AND referenced_database_name IS NULL AND referenced_server_name IS NULL
                """, new Dictionary<string, object?> { ["@n"] = root.Quoted }, ct);
            foreach (var r in rows)
            {
                var key = $"{r.Str("referenced_schema_name") ?? root.Schema}.{r.Str("referenced_entity_name")}";
                var edge = graph.FindEdge(root.FullName, key);
                if (edge is not null && r.Str("referenced_minor_name") is { } col) edge.Columns.Add(col);
            }
        }
        catch (SqlException ex)
        {
            ctx.Warn($"Column-level references could not be resolved: {ex.Message}");
        }
    }
}
