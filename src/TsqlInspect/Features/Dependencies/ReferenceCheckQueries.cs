using System.Data;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;

namespace TsqlInspect.Features.Dependencies;

internal sealed record ReferenceModule(ResolvedObject Object, bool Encrypted, bool CanViewDefinition);

internal sealed record ReferenceRead(List<ReferencedEntity> Rows, List<ReferenceError> Errors);

internal sealed class ReferenceCheckQueries
{
    private readonly SqlSession _session;
    internal bool CanInferCatalogAbsence { get; }

    private const string ModuleSelect = """
        SELECT o.object_id, s.name AS schema_name, o.name, RTRIM(o.type) AS type_code, o.type_desc, o.is_ms_shipped,
               OBJECTPROPERTY(o.object_id, 'IsEncrypted') AS is_encrypted,
               HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'VIEW DEFINITION') AS can_view_definition
        FROM sys.all_objects o
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        JOIN sys.all_sql_modules m ON m.object_id = o.object_id
        WHERE (o.type IN ('P', 'RF', 'V', 'FN', 'IF', 'TF', 'TR') OR o.is_ms_shipped = 1)
        """;

    private readonly Dictionary<(string ModuleSchema, ReferenceName Name), ReferenceCandidates> _candidates = [];

    private ReferenceCheckQueries(SqlSession session, bool canInferCatalogAbsence)
    {
        _session = session;
        CanInferCatalogAbsence = canInferCatalogAbsence;
    }

    internal static async Task<ReferenceCheckQueries> CreateAsync(SqlSession session, CancellationToken ct)
    {
        // Object-level DENY can hide catalog rows even with database-level VIEW DEFINITION.
        var isDbo = await session.ScalarAsync("SELECT CASE WHEN USER_ID() = DATABASE_PRINCIPAL_ID(N'dbo') THEN 1 ELSE 0 END", null, ct) is 1;
        return new ReferenceCheckQueries(session, isDbo);
    }

    internal async Task<List<ReferenceModule>> ListAsync(
        string? schema, string? nameLike, string[]? types, bool includeSystem, CancellationToken ct)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["@schema"] = schema,
            ["@like"] = SqlText.ToLikePattern(nameLike),
            ["@system"] = includeSystem,
        };
        var filter = ObjectKinds.SqlFilter(types, "o.type", parameters);
        var rows = await _session.RowsAsync($"""
            {ModuleSelect}
            AND (@system = 1 OR o.is_ms_shipped = 0)
              AND (@schema IS NULL OR s.name = @schema)
              AND (@like IS NULL OR o.name LIKE @like)
              {filter}
            ORDER BY s.name, o.name
            """, parameters, ct);
        return rows.ConvertAll(ToModule);
    }

    internal async Task<ReferenceModule?> FindAsync(ResolvedObject obj, CancellationToken ct)
    {
        if (obj.UserTypeId is not null) return null;
        var row = await _session.FirstRowAsync(ModuleSelect + "\nAND o.object_id = @id",
            new Dictionary<string, object?> { ["@id"] = obj.ObjectId }, ct);
        return row is null ? null : ToModule(row);
    }

    private static ReferenceModule ToModule(Row row) => new(new ResolvedObject
    {
        ObjectId = row.Int("object_id"),
        Schema = row.Str("schema_name")!,
        Name = row.Str("name")!,
        TypeCode = row.Str("type_code")!,
        TypeDesc = row.Str("type_desc")!,
        IsMsShipped = row.Bool("is_ms_shipped"),
    }, row.Bool("is_encrypted"), row.Bool("can_view_definition"));

    internal async Task<ReferenceRead> ReadAsync(ResolvedObject module, CancellationToken ct)
    {
        var result = new ReferenceRead([], []);
        await using var command = _session.CreateCommand("""
            SELECT referenced_class_desc, referenced_schema_name, referenced_entity_name,
                   referenced_database_name, referenced_server_name, referenced_id,
                   is_caller_dependent, is_ambiguous
            FROM sys.dm_sql_referenced_entities(@name, 'OBJECT')
            """, new Dictionary<string, object?> { ["@name"] = module.Quoted });
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                result.Rows.Add(ReadEntity(reader));
            // Drain the response. SQL Server can send Msg 2020 after the entity rows.
            while (await reader.NextResultAsync(ct)) { }
        }
        catch (SqlException ex) when (_session.Connection.State == ConnectionState.Open && !ct.IsCancellationRequested)
        {
            var errors = ex.Errors.Cast<SqlError>().ToArray();
            if (errors.Any(e => e.Class >= 20 || !IsHandled(e.Number))) throw;
            result.Errors.AddRange(errors.Select(e => new ReferenceError(e.Number, e.Message)));
        }
        return result;
    }

    private static bool IsHandled(int number) =>
        ReferenceCheck.IsBindingError(number) || number is -2 or 229 or 297 or 300;

    private static ReferencedEntity ReadEntity(SqlDataReader reader) => new(
        new ReferenceName(reader.GetString(0), NullableString(reader, 1), reader.GetString(2),
            NullableString(reader, 3), NullableString(reader, 4)),
        !reader.IsDBNull(5), reader.GetBoolean(6), reader.GetBoolean(7));

    private static string? NullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    internal async Task<Dictionary<ReferenceName, ReferenceCandidates>> CandidatesAsync(
        string moduleSchema, IEnumerable<ReferencedEntity> rows, CancellationToken ct)
    {
        var candidates = new Dictionary<ReferenceName, ReferenceCandidates>();
        foreach (var name in rows.Where(ReferenceCheck.NeedsCandidates).Select(row => row.Name).Distinct())
        {
            var key = (moduleSchema, name);
            if (!_candidates.TryGetValue(key, out var value))
            {
                value = await FindCandidatesAsync(moduleSchema, name, ct);
                _candidates.Add(key, value);
            }
            candidates.Add(name, value);
        }
        return candidates;
    }

    private async Task<ReferenceCandidates> FindCandidatesAsync(string moduleSchema, ReferenceName name, CancellationToken ct)
    {
        var rows = await _session.RowsAsync("""
            SELECT DISTINCT s.name AS schema_name, o.is_ms_shipped
            FROM sys.all_objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.name = @name
              AND (s.name = @schema OR (@schema IS NULL AND s.name IN (N'sys', @moduleSchema, N'dbo')))
              AND o.type IN ('P', 'PC', 'X', 'RF', 'FN', 'FS', 'SN')
            """, new Dictionary<string, object?> { ["@name"] = name.Name, ["@schema"] = name.Schema, ["@moduleSchema"] = moduleSchema }, ct);
        var schemas = rows.Where(row => !row.Bool("is_ms_shipped")).Select(row => row.Str("schema_name")!)
            .Order(StringComparer.Ordinal).ToArray();
        return new ReferenceCandidates(rows.Any(row => row.Bool("is_ms_shipped")), schemas, CanInferCatalogAbsence);
    }
}
