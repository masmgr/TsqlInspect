using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Features.Objects;

namespace TsqlInspect.Features.Ddl;

public sealed record DdlResult(string? Ddl, List<string> Notes);

public static class DdlScripter
{
    public static async Task<DdlResult> ScriptAsync(SqlSession s, ResolvedObject obj, ScriptOptions options, CancellationToken ct)
    {
        var notes = new List<string>();
        var p = new Dictionary<string, object?> { ["@id"] = obj.ObjectId };

        switch (obj.Kind)
        {
            case "TABLE":
                {
                    var m = await TableMetadata.LoadAsync(s, obj.ObjectId, ct, withStorage: false);
                    notes.Add("Generated from catalog views: partitioning, compression, filegroups, temporal/ledger settings and permissions are not included.");
                    return new DdlResult(TableScripter.ScriptTable(obj.Schema, obj.Name, m, options, notes), notes);
                }
            case "VIEW" or "PROCEDURE" or "FUNCTION" or "TRIGGER":
                {
                    var row = await s.FirstRowAsync("SELECT definition, uses_ansi_nulls, uses_quoted_identifier FROM sys.all_sql_modules WHERE object_id = @id", p, ct);
                    if (row is null)
                    {
                        notes.Add($"{obj.TypeDesc} has no T-SQL module (CLR or extended object).");
                        return new DdlResult(null, notes);
                    }
                    var definition = row.Str("definition");
                    if (definition is null)
                    {
                        notes.Add("Definition is encrypted (WITH ENCRYPTION) or not visible: VIEW DEFINITION permission is required.");
                        return new DdlResult(null, notes);
                    }
                    if (!row.Bool("uses_ansi_nulls")) notes.Add("Created with SET ANSI_NULLS OFF.");
                    if (!row.Bool("uses_quoted_identifier")) notes.Add("Created with SET QUOTED_IDENTIFIER OFF.");
                    return new DdlResult(ScriptModule(definition), notes);
                }
            case "SYNONYM":
                {
                    var baseName = await s.ScalarAsync("SELECT base_object_name FROM sys.synonyms WHERE object_id = @id", p, ct) as string;
                    return new DdlResult($"CREATE SYNONYM {obj.Quoted} FOR {baseName};", notes);
                }
            case "SEQUENCE":
                {
                    var r = (await s.FirstRowAsync("""
                    SELECT TYPE_NAME(user_type_id) AS data_type, precision, scale,
                           CAST(start_value AS nvarchar(50)) AS start_value, CAST(increment AS nvarchar(50)) AS increment,
                           CAST(minimum_value AS nvarchar(50)) AS minimum_value, CAST(maximum_value AS nvarchar(50)) AS maximum_value,
                           is_cycling, is_cached, cache_size
                    FROM sys.sequences WHERE object_id = @id
                    """, p, ct))!;
                    var type = r.Str("data_type")!;
                    if (type is "decimal" or "numeric") type += $"({r.Int("precision")},{r.Int("scale")})";
                    var cache = !r.Bool("is_cached") ? "NO CACHE" : r.IntN("cache_size") is { } size ? $"CACHE {size}" : "CACHE";
                    return new DdlResult(
                        $"CREATE SEQUENCE {obj.Quoted} AS {type} START WITH {r.Str("start_value")} INCREMENT BY {r.Str("increment")} " +
                        $"MINVALUE {r.Str("minimum_value")} MAXVALUE {r.Str("maximum_value")} {(r.Bool("is_cycling") ? "CYCLE" : "NO CYCLE")} {cache};", notes);
                }
            case "TYPE" when obj.TypeCode == "TT":
                {
                    var m = await TableMetadata.LoadAsync(s, obj.ObjectId, ct, withStorage: false);
                    return new DdlResult(TableScripter.ScriptTableType(obj.Schema, obj.Name, m, notes), notes);
                }
            case "TYPE":
                {
                    var r = (await s.FirstRowAsync("SELECT TYPE_NAME(system_type_id) AS base_type, max_length, precision, scale, is_nullable FROM sys.types WHERE user_type_id = @uid",
                        new Dictionary<string, object?> { ["@uid"] = obj.UserTypeId }, ct))!;
                    var baseType = SqlText.FormatType(r.Str("base_type")!, null, false, r.Int("max_length"), r.Int("precision"), r.Int("scale"));
                    return new DdlResult($"CREATE TYPE {obj.Quoted} FROM {baseType} {(r.Bool("is_nullable") ? "NULL" : "NOT NULL")};", notes);
                }
            case "CONSTRAINT":
                return await ScriptConstraintAsync(s, obj, notes, ct);
            default:
                throw new CliException(ErrorCodes.NotSupported, $"DDL generation is not supported for {obj.TypeDesc} ({obj.FullName}).");
        }
    }

    internal static string ScriptModule(string definition) => definition.TrimEnd() + TableScripter.Go.TrimEnd('\n');

    private static async Task<DdlResult> ScriptConstraintAsync(SqlSession s, ResolvedObject obj, List<string> notes, CancellationToken ct)
    {
        var parent = await s.FirstRowAsync("SELECT OBJECT_SCHEMA_NAME(@pid) AS s, OBJECT_NAME(@pid) AS n",
            new Dictionary<string, object?> { ["@pid"] = obj.ParentObjectId }, ct);
        var target = SqlText.Quote(parent!.Str("s")!, parent.Str("n")!);
        var m = await TableMetadata.LoadAsync(s, obj.ParentObjectId, ct, withStorage: false);
        var quoted = SqlText.Quote(obj.Name);

        switch (obj.TypeCode)
        {
            case "D":
                var col = m.Columns.FirstOrDefault(c => c.DefaultName == obj.Name);
                return new DdlResult($"ALTER TABLE {target} ADD CONSTRAINT {quoted} DEFAULT {col?.DefaultDefinition} FOR {SqlText.Quote(col?.Name ?? "?")};", notes);
            case "C":
                var check = m.Checks.First(c => c.Name == obj.Name);
                return new DdlResult($"ALTER TABLE {target} WITH {(check.IsNotTrusted ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {quoted} CHECK {check.Definition};", notes);
            case "F":
                return new DdlResult(TableScripter.ScriptForeignKey(m.ForeignKeys.First(f => f.Name == obj.Name)), notes);
            case "PK" or "UQ":
                var ix = m.Indexes.First(i => i.Name == obj.Name);
                var kind = ix.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
                var clustered = ix.TypeDesc.StartsWith("CLUSTERED", StringComparison.Ordinal) ? "CLUSTERED" : "NONCLUSTERED";
                var keys = string.Join(", ", ix.KeyColumns.Select(k => $"{SqlText.Quote(k.Name)} {(k.Descending ? "DESC" : "ASC")}"));
                return new DdlResult($"ALTER TABLE {target} ADD CONSTRAINT {quoted} {kind} {clustered} ({keys});", notes);
            default:
                throw new CliException(ErrorCodes.NotSupported, $"DDL generation is not supported for {obj.TypeDesc}.");
        }
    }
}
