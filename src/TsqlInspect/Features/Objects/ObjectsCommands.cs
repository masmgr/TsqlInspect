using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.Objects;

public static class ObjectsCommands
{
    public static Command Create()
    {
        var group = new Command("objects", "List and describe database objects (tables, views, procedures, functions, triggers, synonyms, sequences, types).")
        {
            CreateList(),
            CreateDescribe()
        };
        return group;
    }

    public static Option<string[]> TypeOption() => CliOptions.List("--type",
        $"Object type filter, repeatable or comma separated: {string.Join(", ", ObjectKinds.FriendlyNames)}, or raw sys.objects type codes (U, V, P, FN, IF, TF, TR, SN, SO ...).");

    private static Command CreateList()
    {
        var type = TypeOption();
        var schema = new Option<string?>("--schema") { Description = "Only objects in this schema." };
        var like = new Option<string?>("--name-like") { Description = "Name filter. Plain text matches anywhere in the name; text containing % is used as a LIKE pattern." };
        var includeSystem = new Option<bool>("--include-system") { Description = "Include Microsoft-shipped objects." };

        var cmd = new DocumentedCommand("list", "List objects in the current database with type, schema and dates.")
        {
            type, schema, like, includeSystem,
        };
        cmd.Doc(new CommandDoc
        {
            Execution = NextExecution.Metadata,
            Output = "{objects:[{schema, name, fullName, type, typeCode, typeDesc, objectId, parent, createDate, modifyDate}], counts:{<type>: n}}",
            Examples =
            [
                "tsqlinspect objects list -S . -d Sales",
                "tsqlinspect objects list --type table --schema dbo",
                "tsqlinspect objects list --type procedure,function --name-like order",
            ],
            Notes = ["Without --type, constraints and internal tables are excluded. Use --type all to include them."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var p = new Dictionary<string, object?>
            {
                ["@schema"] = ctx.Get(schema),
                ["@like"] = SqlText.ToLikePattern(ctx.Get(like)),
                ["@sys"] = ctx.Get(includeSystem),
            };
            var codes = ObjectKinds.Expand(ctx.Get(type), ObjectKinds.DefaultListCodes);
            var filter = ObjectKinds.SqlFilter(codes, "o.type", p);
            var rs = await s.QueryAsync($"""
                SELECT s.name AS [schema], o.name, RTRIM(o.type) AS typeCode, o.type_desc AS typeDesc, o.object_id AS objectId,
                       CASE WHEN o.parent_object_id > 0 THEN OBJECT_SCHEMA_NAME(o.parent_object_id) + '.' + OBJECT_NAME(o.parent_object_id) END AS parent,
                       o.create_date AS createDate, o.modify_date AS modifyDate
                FROM sys.all_objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE (@sys = 1 OR o.is_ms_shipped = 0)
                  AND (@schema IS NULL OR s.name = @schema)
                  AND (@like IS NULL OR o.name LIKE @like)
                  {filter}
                ORDER BY s.name, o.name
                """, p, ct);

            var counts = new SortedDictionary<string, int>();
            var all = rs.Rows.Select(r =>
            {
                var kind = ObjectKinds.KindOf(r.Str("typeCode")!);
                counts[kind] = counts.GetValueOrDefault(kind) + 1;
                return r;
            }).ToList();
            var rows = ctx.Limit(all, "objects");
            ctx.RowCount = all.Count;
            return new JsonObject
            {
                ["objects"] = Json.Array(rows.Select(r =>
                {
                    var o = new JsonObject
                    {
                        ["schema"] = r.Str("schema"),
                        ["name"] = r.Str("name"),
                        ["fullName"] = $"{r.Str("schema")}.{r.Str("name")}",
                        ["type"] = ObjectKinds.KindOf(r.Str("typeCode")!),
                        ["typeCode"] = r.Str("typeCode"),
                        ["typeDesc"] = r.Str("typeDesc"),
                        ["objectId"] = r.Int("objectId"),
                    };
                    if (r.Str("parent") is { } parent) o["parent"] = parent;
                    o["createDate"] = ctx.Value(r.Get("createDate"));
                    o["modifyDate"] = ctx.Value(r.Get("modifyDate"));
                    return (JsonNode?)o;
                })),
                ["counts"] = new JsonObject(counts.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            };
        });
        return cmd;
    }

    private static Command CreateDescribe()
    {
        var names = new Argument<string[]>("names")
        {
            Description = "One or more object names: name, schema.name or [schema].[name].",
            Arity = ArgumentArity.OneOrMore,
        };
        var cmd = new DocumentedCommand("describe", "Structured description of one or more objects: columns (type, nullability, identity, default, computed), indexes, keys, foreign keys (both directions), check constraints, triggers, parameters, row count and size.")
        {
            names,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "Single name: {object:{schema,name,fullName,type,typeCode,typeDesc,objectId,description,createDate,modifyDate}, columns:[...], indexes:[...], foreignKeys:[...], referencedBy:[...], checkConstraints:[], triggers:[], parameters:[] (modules), firstResultSet:[] (procedures), rowCount, reservedKB, usedKB}. Multiple names: {objects:[{input, ok:true, object, ...} | {input, ok:false, error:{...}}]}",
            Execution = NextExecution.Metadata,
            Examples =
            [
                "tsqlinspect objects describe dbo.Orders",
                "tsqlinspect objects describe dbo.Orders dbo.Customers dbo.OrderItems",
                "tsqlinspect objects describe usp_GetOrders",
            ],
            Notes =
            [
                "With a single name, returns the object description directly (and lookup failure is returned as the command error).",
                "With several names, returns {objects:[...]} where each item has its own ok/error.",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var inputs = ctx.Get(names);
            if (inputs.Length == 1)
            {
                var obj = await ObjectResolver.ResolveAsync(s, inputs[0], ct);
                ctx.RowCount = 1;
                return await DescribeAsync(s, obj, ctx, ct);
            }

            var items = new JsonArray();
            foreach (var input in inputs)
            {
                try
                {
                    var obj = await ObjectResolver.ResolveAsync(s, input, ct);
                    var described = await DescribeAsync(s, obj, ctx, ct);
                    var item = new JsonObject { ["input"] = input, ["ok"] = true };
                    Json.Merge(item, described);
                    items.Add(item);
                }
                catch (CliException ex)
                {
                    items.Add(new JsonObject { ["input"] = input, ["ok"] = false, ["error"] = Handler.ToError(ex) });
                }
            }
            ctx.RowCount = items.Count;
            return new JsonObject { ["objects"] = items };
        });
        return cmd;
    }

    public static async Task<JsonObject> DescribeAsync(SqlSession s, ResolvedObject obj, CommandContext ctx, CancellationToken ct)
    {
        var objJson = obj.ToJson();
        var result = new JsonObject { ["object"] = objJson };
        var p = new Dictionary<string, object?> { ["@id"] = obj.ObjectId };

        if (obj.TypeCode != "UDT")
        {
            var info = await s.FirstRowAsync("SELECT create_date, modify_date FROM sys.all_objects WHERE object_id = @id", p, ct);
            if (info is not null)
            {
                objJson["createDate"] = ctx.Value(info.Get("create_date"));
                objJson["modifyDate"] = ctx.Value(info.Get("modify_date"));
            }
        }

        switch (obj.Kind)
        {
            case "TABLE":
            case "TYPE" when obj.TypeCode == "TT":
                await DescribeTableAsync(s, obj, objJson, result, ct);
                break;
            case "VIEW":
            case "FUNCTION":
            case "PROCEDURE":
            case "TRIGGER":
                await DescribeModuleAsync(s, obj, objJson, result, p, ct);
                break;
            case "SYNONYM":
                await DescribeSynonymAsync(s, result, p, ct);
                break;
            case "SEQUENCE":
                await DescribeSequenceAsync(s, ctx, result, p, ct);
                break;
            case "TYPE":
                await DescribeUserTypeAsync(s, obj, result, ct);
                break;
        }
        return result;
    }

    private static async Task DescribeTableAsync(SqlSession s, ResolvedObject obj, JsonObject objJson, JsonObject result, CancellationToken ct)
    {
        var m = await TableMetadata.LoadAsync(s, obj.ObjectId, ct, withStorage: obj.Kind == "TABLE");
        if (m.Description is not null) objJson["description"] = m.Description;
        result["columns"] = ColumnsJson(m.Columns, m.DatabaseCollation);
        result["indexes"] = Json.Array(m.Indexes.Select(i => (JsonNode?)IndexJson(i)));
        if (obj.Kind == "TABLE")
        {
            result["foreignKeys"] = Json.Array(m.ForeignKeys.Select(f => (JsonNode?)ForeignKeyJson(f, outgoing: true)));
            result["referencedBy"] = Json.Array(m.ReferencedBy.Select(f => (JsonNode?)ForeignKeyJson(f, outgoing: false)));
            result["triggers"] = Json.Array(m.Triggers.Select(t => (JsonNode?)new JsonObject
            {
                ["name"] = $"{obj.Schema}.{t.Name}",
                ["disabled"] = t.IsDisabled,
                ["insteadOf"] = t.IsInsteadOf,
            }));
            result["rowCount"] = m.RowCount;
            result["reservedKB"] = m.ReservedKB;
            result["usedKB"] = m.UsedKB;
        }
        result["checkConstraints"] = Json.Array(m.Checks.Select(c => (JsonNode?)new JsonObject
        {
            ["name"] = c.Name,
            ["definition"] = c.Definition,
            ["column"] = c.ColumnName,
            ["disabled"] = c.IsDisabled,
            ["notTrusted"] = c.IsNotTrusted,
        }));
    }

    private static async Task DescribeModuleAsync(
        SqlSession s,
        ResolvedObject obj,
        JsonObject objJson,
        JsonObject result,
        Dictionary<string, object?> p,
        CancellationToken ct)
    {
        var m = await TableMetadata.LoadAsync(s, obj.ObjectId, ct, withStorage: false);
        if (m.Description is not null) objJson["description"] = m.Description;
        if (m.Columns.Count > 0) result["columns"] = ColumnsJson(m.Columns, m.DatabaseCollation);
        if (obj.Kind == "VIEW" && m.Indexes.Count > 0) result["indexes"] = Json.Array(m.Indexes.Select(i => (JsonNode?)IndexJson(i)));
        if (obj.Kind is "FUNCTION" or "PROCEDURE") result["parameters"] = await ParametersAsync(s, obj.ObjectId, ct);
        if (obj.Kind == "TRIGGER" && obj.ParentObjectId > 0)
        {
            objJson["parent"] = await s.ScalarAsync("SELECT OBJECT_SCHEMA_NAME(@id) + '.' + OBJECT_NAME(@id)",
                new Dictionary<string, object?> { ["@id"] = obj.ParentObjectId }, ct) as string;
        }
        var module = await s.FirstRowAsync("SELECT uses_ansi_nulls, uses_quoted_identifier, is_schema_bound, CASE WHEN definition IS NULL THEN 1 ELSE 0 END AS is_hidden FROM sys.sql_modules WHERE object_id = @id", p, ct);
        if (module is not null)
        {
            result["module"] = new JsonObject
            {
                ["usesAnsiNulls"] = module.Bool("uses_ansi_nulls"),
                ["usesQuotedIdentifier"] = module.Bool("uses_quoted_identifier"),
                ["isSchemaBound"] = module.Bool("is_schema_bound"),
                ["definitionVisible"] = !module.Bool("is_hidden"),
            };
        }
        if (obj.Kind == "PROCEDURE")
            await DescribeFirstResultSetAsync(s, result, p, ct);
    }

    private static async Task DescribeFirstResultSetAsync(SqlSession s, JsonObject result, Dictionary<string, object?> p, CancellationToken ct)
    {
        try
        {
            var shape = await s.RowsAsync("""
                SELECT column_ordinal, name, system_type_name, is_nullable, error_message
                FROM sys.dm_exec_describe_first_result_set_for_object(@id, 0)
                ORDER BY column_ordinal
                """, p, ct);
            var error = shape.FirstOrDefault(r => r.Str("error_message") is not null)?.Str("error_message");
            if (error is not null) result["firstResultSetError"] = error;
            else result["firstResultSet"] = Json.Array(shape.Select(r => (JsonNode?)new JsonObject
            {
                ["name"] = r.Str("name"),
                ["dataType"] = r.Str("system_type_name"),
                ["nullable"] = r.Bool("is_nullable"),
            }));
        }
        catch (SqlException ex)
        {
            result["firstResultSetError"] = ex.Message;
        }
    }

    private static async Task DescribeSynonymAsync(SqlSession s, JsonObject result, Dictionary<string, object?> p, CancellationToken ct)
    {
        var syn = await s.FirstRowAsync("SELECT base_object_name, OBJECT_ID(base_object_name) AS base_id FROM sys.synonyms WHERE object_id = @id", p, ct);
        result["baseObject"] = syn?.Str("base_object_name");
        result["baseObjectExists"] = syn?.IntN("base_id") is not null;
    }

    private static async Task DescribeSequenceAsync(SqlSession s, CommandContext ctx, JsonObject result, Dictionary<string, object?> p, CancellationToken ct)
    {
        var seq = await s.FirstRowAsync("""
            SELECT TYPE_NAME(user_type_id) AS data_type, CAST(start_value AS nvarchar(50)) AS start_value, CAST(increment AS nvarchar(50)) AS increment,
                   CAST(minimum_value AS nvarchar(50)) AS minimum_value, CAST(maximum_value AS nvarchar(50)) AS maximum_value,
                   CAST(current_value AS nvarchar(50)) AS current_value, is_cycling, is_cached, cache_size
            FROM sys.sequences WHERE object_id = @id
            """, p, ct);
        if (seq is not null) result["sequence"] = ctx.RowToJson(seq);
    }

    private static async Task DescribeUserTypeAsync(SqlSession s, ResolvedObject obj, JsonObject result, CancellationToken ct)
    {
        var t = await s.FirstRowAsync("""
            SELECT TYPE_NAME(system_type_id) AS base_type, max_length, precision, scale, is_nullable
            FROM sys.types WHERE user_type_id = @uid
            """, new Dictionary<string, object?> { ["@uid"] = obj.UserTypeId }, ct);
        if (t is not null)
        {
            result["baseType"] = SqlText.FormatType(t.Str("base_type")!, null, false, t.Int("max_length"), t.Int("precision"), t.Int("scale"));
            result["nullable"] = t.Bool("is_nullable");
        }
    }

    private static JsonArray ColumnsJson(List<ColumnInfo> columns, string? dbCollation) => Json.Array(columns.Select(c =>
    {
        var o = new JsonObject
        {
            ["name"] = c.Name,
            ["dataType"] = c.IsComputed ? null : SqlText.Unquote(c.DataType.Replace("].[", ".")),
            ["nullable"] = c.IsNullable,
        };
        if (c.IsIdentity) o["identity"] = new JsonObject { ["seed"] = c.IdentitySeed, ["increment"] = c.IdentityIncrement };
        if (c.IsComputed) o["computed"] = new JsonObject { ["definition"] = c.ComputedDefinition, ["persisted"] = c.IsPersisted };
        if (c.DefaultDefinition is not null) o["default"] = new JsonObject { ["name"] = c.DefaultName, ["definition"] = c.DefaultDefinition };
        if (c.Collation is not null && c.Collation != dbCollation) o["collation"] = c.Collation;
        if (c.IsRowGuidCol) o["rowGuidCol"] = true;
        if (c.IsSparse) o["sparse"] = true;
        if (c.Description is not null) o["description"] = c.Description;
        return (JsonNode?)o;
    }));

    private static JsonObject IndexJson(IndexInfo i)
    {
        var o = new JsonObject
        {
            ["name"] = i.Name,
            ["type"] = i.TypeDesc,
            ["unique"] = i.IsUnique,
            ["primaryKey"] = i.IsPrimaryKey,
            ["uniqueConstraint"] = i.IsUniqueConstraint,
            ["keyColumns"] = Json.Strings(i.KeyColumns.Select(c => c.Descending ? c.Name + " DESC" : c.Name)),
        };
        var included = i.IncludedColumns.Select(c => c.Name).ToList();
        if (i.TypeDesc.Contains("COLUMNSTORE")) o["columns"] = Json.Strings(i.Columns.Select(c => c.Name));
        if (included.Count > 0) o["includedColumns"] = Json.Strings(included);
        if (i.Filter is not null) o["filter"] = i.Filter;
        if (i.IsDisabled) o["disabled"] = true;
        if (i.FillFactor > 0) o["fillFactor"] = i.FillFactor;
        return o;
    }

    private static JsonObject ForeignKeyJson(ForeignKeyInfo f, bool outgoing)
    {
        var o = new JsonObject { ["name"] = f.Name };
        if (outgoing)
        {
            o["columns"] = Json.Strings(f.Columns);
            o["references"] = $"{f.RefSchema}.{f.RefTable}";
            o["referencedColumns"] = Json.Strings(f.RefColumns);
        }
        else
        {
            o["table"] = $"{f.ParentSchema}.{f.ParentTable}";
            o["columns"] = Json.Strings(f.Columns);
            o["referencedColumns"] = Json.Strings(f.RefColumns);
        }
        o["onDelete"] = f.OnDelete;
        o["onUpdate"] = f.OnUpdate;
        if (f.IsDisabled) o["disabled"] = true;
        if (f.IsNotTrusted) o["notTrusted"] = true;
        return o;
    }

    private static async Task<JsonArray> ParametersAsync(SqlSession s, int objectId, CancellationToken ct)
    {
        var rows = await s.RowsAsync("""
            SELECT p.parameter_id, p.name, t.name AS type_name, SCHEMA_NAME(t.schema_id) AS type_schema, t.is_user_defined,
                   p.max_length, p.precision, p.scale, p.is_output, p.has_default_value, p.is_readonly
            FROM sys.parameters p JOIN sys.types t ON t.user_type_id = p.user_type_id
            WHERE p.object_id = @id
            ORDER BY p.parameter_id
            """, new Dictionary<string, object?> { ["@id"] = objectId }, ct);
        return Json.Array(rows.Select(r =>
        {
            var type = SqlText.FormatType(r.Str("type_name")!, r.Str("type_schema"), r.Bool("is_user_defined"), r.Int("max_length"), r.Int("precision"), r.Int("scale"), quote: false);
            var o = new JsonObject();
            if (r.Int("parameter_id") == 0)
            {
                o["name"] = "(return value)";
                o["dataType"] = type;
                o["isReturnValue"] = true;
                return (JsonNode?)o;
            }
            o["name"] = r.Str("name");
            o["dataType"] = type;
            o["output"] = r.Bool("is_output");
            if (r.Bool("is_readonly")) o["readOnly"] = true;
            if (r.Bool("has_default_value")) o["hasDefault"] = true;
            return o;
        }));
    }
}
