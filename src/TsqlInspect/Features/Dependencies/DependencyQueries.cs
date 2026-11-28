using TsqlInspect.Data;

namespace TsqlInspect.Features.Dependencies;

/// <summary>Catalog queries that find the direct neighbours of an object.</summary>
internal static class DependencyQueries
{
    private static string KeyOf(string? server, string? database, string? schema, string name) =>
        string.Join('.', new[] { server, database, schema, name }.Where(x => x is not null));

    private const string ReferencedBatchSql = """
        SELECT d.referenced_server_name, d.referenced_database_name, d.referenced_schema_name, d.referenced_entity_name,
               d.referenced_id, d.referenced_class_desc, d.is_ambiguous, d.is_caller_dependent,
               CASE WHEN d.referenced_minor_id > 0 THEN COL_NAME(d.referenced_id, d.referenced_minor_id) END AS column_name,
               OBJECT_SCHEMA_NAME(d.referenced_id) AS resolved_schema, RTRIM(o.type) AS type_code
        FROM sys.sql_expression_dependencies d
        LEFT JOIN sys.objects o ON o.object_id = d.referenced_id AND d.referenced_class = 1
        WHERE d.referencing_id = @id AND d.referencing_class = 1;

        SELECT fk.name, fk.referenced_object_id, OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS s, OBJECT_NAME(fk.referenced_object_id) AS n
        FROM sys.foreign_keys fk WHERE fk.parent_object_id = @id AND fk.referenced_object_id <> @id;

        SELECT TOP (1) t.parent_id AS id, OBJECT_SCHEMA_NAME(t.parent_id) AS s, OBJECT_NAME(t.parent_id) AS n, RTRIM(o.type) AS type_code
        FROM sys.triggers t JOIN sys.objects o ON o.object_id = t.parent_id
        WHERE t.object_id = @id AND t.parent_class = 1;

        SELECT TOP (1) sy.base_object_name, o.object_id, OBJECT_SCHEMA_NAME(o.object_id) AS s, o.name AS n, RTRIM(o.type) AS type_code
        FROM sys.synonyms sy LEFT JOIN sys.objects o ON o.object_id = OBJECT_ID(sy.base_object_name)
        WHERE sy.object_id = @id;
        """;

    private const string ReferencingBatchSql = """
        SELECT d.referencing_id, OBJECT_SCHEMA_NAME(d.referencing_id) AS s, o.name AS n, RTRIM(o.type) AS type_code,
               d.is_ambiguous, d.is_caller_dependent,
               CASE WHEN d.referenced_minor_id > 0 THEN COL_NAME(@id, d.referenced_minor_id) END AS column_name,
               CASE WHEN d.referenced_id IS NULL THEN 0 ELSE 1 END AS resolved
        FROM sys.sql_expression_dependencies d
        JOIN sys.objects o ON o.object_id = d.referencing_id
        WHERE d.referencing_class = 1 AND d.referencing_id <> @id
          AND (d.referenced_id = @id
               OR (d.referenced_id IS NULL AND d.referenced_server_name IS NULL AND d.referenced_database_name IS NULL
                   AND d.referenced_entity_name = @name AND (d.referenced_schema_name IS NULL OR d.referenced_schema_name = @schema)));

        SELECT fk.name, fk.parent_object_id, OBJECT_SCHEMA_NAME(fk.parent_object_id) AS s, OBJECT_NAME(fk.parent_object_id) AS n
        FROM sys.foreign_keys fk WHERE fk.referenced_object_id = @id AND fk.parent_object_id <> @id;

        SELECT t.object_id, OBJECT_SCHEMA_NAME(t.object_id) AS s, t.name AS n, RTRIM(o.type) AS type_code
        FROM sys.triggers t JOIN sys.objects o ON o.object_id = t.object_id
        WHERE t.parent_id = @id AND t.parent_class = 1;

        SELECT sy.object_id, SCHEMA_NAME(sy.schema_id) AS s, sy.name AS n
        FROM sys.synonyms sy WHERE OBJECT_ID(sy.base_object_name) = @id;
        """;

    /// <summary>Objects that <paramref name="n"/> uses.</summary>
    public static async Task<List<DependencyLink>> ReferencedAsync(SqlSession s, DependencyNode n, int level, CancellationToken ct)
    {
        const string direction = "referenced";
        var result = new List<DependencyLink>();
        var p = new Dictionary<string, object?> { ["@id"] = n.ObjectId };
        var sets = await s.QueryAllAsync(ReferencedBatchSql, p, ct);

        foreach (var r in sets[0].Rows)
        {
            var cls = r.Str("referenced_class_desc");
            var isObject = cls == "OBJECT_OR_COLUMN";
            var server = r.Str("referenced_server_name");
            var db = r.Str("referenced_database_name");
            var local = server is null && db is null;
            var objectId = isObject && local ? r.IntN("referenced_id") : null;
            var typeCode = r.Str("type_code");
            var schema = (objectId is not null && typeCode is not null ? r.Str("resolved_schema") : null) ?? r.Str("referenced_schema_name");
            var entity = r.Str("referenced_entity_name")!;
            var key = isObject ? KeyOf(server, db, schema, entity) : $"{cls}:{KeyOf(null, null, schema, entity)}";
            var node = new DependencyNode
            {
                Key = key,
                ObjectId = typeCode is null ? null : objectId,
                Server = server,
                Database = db,
                Schema = schema,
                Name = entity,
                TypeCode = typeCode,
                Class = isObject ? null : cls,
                Direction = direction,
                Level = level,
            };
            result.Add(DependencyLink.SqlReference(node, r, resolved: r.IntN("referenced_id") is not null));
        }

        foreach (var r in sets[1].Rows)
        {
            var fkName = r.Str("name");
            result.Add(new(DependencyNode.FromRow(r, "referenced_object_id", "U", direction, level), "foreign_key", e => e.Via = fkName));
        }

        if (sets[2].Rows.FirstOrDefault() is { } parent)
        {
            result.Add(new(DependencyNode.FromRow(parent, "id", parent.Str("type_code"), direction, level), "trigger_on"));
        }

        if (sets[3].Rows.FirstOrDefault() is { } synonym)
        {
            var baseName = synonym.Str("base_object_name")!;
            var resolved = synonym.IntN("object_id") is not null;
            var node = resolved
                ? DependencyNode.FromRow(synonym, "object_id", synonym.Str("type_code"), direction, level)
                : new DependencyNode { Key = string.Join('.', ObjectName.SplitParts(baseName)), Name = baseName, Direction = direction, Level = level };
            result.Add(new(node, "synonym_for", e => e.Resolved = resolved));
        }
        return result;
    }

    /// <summary>Objects that use <paramref name="n"/>.</summary>
    public static async Task<List<DependencyLink>> ReferencingAsync(SqlSession s, DependencyNode n, int level, CancellationToken ct)
    {
        const string direction = "referencing";
        var result = new List<DependencyLink>();
        var p = new Dictionary<string, object?> { ["@id"] = n.ObjectId, ["@name"] = n.Name, ["@schema"] = n.Schema };
        var sets = await s.QueryAllAsync(ReferencingBatchSql, p, ct);

        foreach (var r in sets[0].Rows)
        {
            var node = DependencyNode.FromRow(r, "referencing_id", r.Str("type_code"), direction, level);
            result.Add(DependencyLink.SqlReference(node, r, resolved: r.Bool("resolved")));
        }

        foreach (var r in sets[1].Rows)
        {
            var fkName = r.Str("name");
            result.Add(new(DependencyNode.FromRow(r, "parent_object_id", "U", direction, level), "foreign_key", e => e.Via = fkName));
        }

        foreach (var r in sets[2].Rows)
        {
            result.Add(new(DependencyNode.FromRow(r, "object_id", r.Str("type_code"), direction, level), "trigger_on"));
        }

        foreach (var r in sets[3].Rows)
        {
            result.Add(new(DependencyNode.FromRow(r, "object_id", "SN", direction, level), "synonym_for"));
        }
        return result;
    }
}
