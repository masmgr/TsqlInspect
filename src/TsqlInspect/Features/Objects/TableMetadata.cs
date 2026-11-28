using Microsoft.Data.SqlClient;
using TsqlInspect.Data;

namespace TsqlInspect.Features.Objects;

public sealed record ColumnInfo
{
    public int ColumnId { get; init; }
    public required string Name { get; init; }
    /// <summary>Type as written in DDL, e.g. nvarchar(50), [dbo].[Phone].</summary>
    public required string DataType { get; init; }
    public bool IsCharacterType { get; init; }
    public bool IsNullable { get; init; }
    public bool IsIdentity { get; init; }
    public string? IdentitySeed { get; init; }
    public string? IdentityIncrement { get; init; }
    public bool IsComputed { get; init; }
    public string? ComputedDefinition { get; init; }
    public bool IsPersisted { get; init; }
    public string? Collation { get; init; }
    public string? DefaultName { get; init; }
    public string? DefaultDefinition { get; init; }
    public bool IsRowGuidCol { get; init; }
    public bool IsSparse { get; init; }
    public string? Description { get; init; }
}

public sealed record IndexColumn(string Name, bool Descending, bool Included, int KeyOrdinal);

public sealed record IndexInfo
{
    public int IndexId { get; init; }
    public string? Name { get; init; }
    public required string TypeDesc { get; init; }
    public bool IsUnique { get; init; }
    public bool IsPrimaryKey { get; init; }
    public bool IsUniqueConstraint { get; init; }
    public string? Filter { get; init; }
    public int FillFactor { get; init; }
    public bool IsDisabled { get; init; }
    public bool IgnoreDupKey { get; init; }
    public string? DataSpace { get; init; }
    public List<IndexColumn> Columns { get; init; } = [];

    public IEnumerable<IndexColumn> KeyColumns => Columns.Where(c => c.KeyOrdinal > 0).OrderBy(c => c.KeyOrdinal);
    public IEnumerable<IndexColumn> IncludedColumns => Columns.Where(c => c.Included);
    public bool IsConstraint => IsPrimaryKey || IsUniqueConstraint;
}

public sealed record ForeignKeyInfo
{
    public required string Name { get; init; }
    public required string ParentSchema { get; init; }
    public required string ParentTable { get; init; }
    public required string RefSchema { get; init; }
    public required string RefTable { get; init; }
    public List<string> Columns { get; init; } = [];
    public List<string> RefColumns { get; init; } = [];
    public required string OnDelete { get; init; }
    public required string OnUpdate { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsNotTrusted { get; init; }
}

public sealed record CheckInfo(string Name, string Definition, bool IsDisabled, bool IsNotTrusted, string? ColumnName);

public sealed record TriggerInfo(string Name, bool IsDisabled, bool IsInsteadOf, string? Definition);

/// <summary>Everything needed to describe or script a table (or a table type).</summary>
public sealed class TableMetadata
{
    public List<ColumnInfo> Columns { get; } = [];
    public List<IndexInfo> Indexes { get; } = [];
    public List<ForeignKeyInfo> ForeignKeys { get; } = [];
    public List<ForeignKeyInfo> ReferencedBy { get; } = [];
    public List<CheckInfo> Checks { get; } = [];
    public List<TriggerInfo> Triggers { get; } = [];
    public string? DatabaseCollation { get; set; }
    public long? RowCount { get; set; }
    public long? ReservedKB { get; set; }
    public long? UsedKB { get; set; }
    public string? Description { get; set; }

    public static async Task<TableMetadata> LoadAsync(SqlSession s, int objectId, CancellationToken ct, bool withStorage = true)
    {
        var m = new TableMetadata();
        var p = new Dictionary<string, object?> { ["@id"] = objectId };

        var sets = await s.QueryAllAsync(withStorage ? BatchWithRowCountSql : BatchSql, p, ct);

        if (sets[0].Rows.FirstOrDefault() is { } header)
        {
            m.DatabaseCollation = header.Str("db_collation");
            m.Description = header.Str("description");
            if (withStorage) m.RowCount = header.LongN("row_count");
        }

        foreach (var r in sets[1].Rows)
        {
            var typeName = r.Str("type_name")!;
            var baseType = (r.Str("base_type") ?? typeName).ToLowerInvariant();
            m.Columns.Add(new ColumnInfo
            {
                ColumnId = r.Int("column_id"),
                Name = r.Str("name")!,
                DataType = SqlText.FormatType(typeName, r.Str("type_schema"), r.Bool("is_user_defined"), r.Int("max_length"), r.Int("precision"), r.Int("scale")),
                IsCharacterType = baseType is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext",
                IsNullable = r.Bool("is_nullable"),
                IsIdentity = r.Bool("is_identity"),
                IdentitySeed = r.Str("seed_value"),
                IdentityIncrement = r.Str("increment_value"),
                IsComputed = r.Bool("is_computed"),
                ComputedDefinition = r.Str("computed_definition"),
                IsPersisted = r.Bool("is_persisted"),
                Collation = r.Str("collation_name"),
                DefaultName = r.Str("default_name"),
                DefaultDefinition = r.Str("default_definition"),
                IsRowGuidCol = r.Bool("is_rowguidcol"),
                IsSparse = r.Bool("is_sparse"),
                Description = r.Str("description"),
            });
        }

        var indexColumns = sets[2].Rows.ToLookup(r => r.Int("index_id"));
        foreach (var r in sets[3].Rows)
        {
            var id = r.Int("index_id");
            m.Indexes.Add(new IndexInfo
            {
                IndexId = id,
                Name = r.Str("name"),
                TypeDesc = r.Str("type_desc")!,
                IsUnique = r.Bool("is_unique"),
                IsPrimaryKey = r.Bool("is_primary_key"),
                IsUniqueConstraint = r.Bool("is_unique_constraint"),
                Filter = r.Str("filter_definition"),
                FillFactor = r.Int("fill_factor"),
                IsDisabled = r.Bool("is_disabled"),
                IgnoreDupKey = r.Bool("ignore_dup_key"),
                DataSpace = r.Str("data_space"),
                Columns = [.. indexColumns[id].Select(c => new IndexColumn(c.Str("name")!, c.Bool("is_descending_key"), c.Bool("is_included_column"), c.Int("key_ordinal")))],
            });
        }

        m.ForeignKeys.AddRange(BuildForeignKeys(sets[4].Rows, sets[5].Rows));
        m.ReferencedBy.AddRange(BuildForeignKeys(sets[6].Rows, sets[7].Rows));

        foreach (var r in sets[8].Rows)
        {
            m.Checks.Add(new CheckInfo(r.Str("name")!, r.Str("definition")!, r.Bool("is_disabled"), r.Bool("is_not_trusted"), r.Str("column_name")));
        }

        foreach (var r in sets[9].Rows)
        {
            m.Triggers.Add(new TriggerInfo(r.Str("name")!, r.Bool("is_disabled"), r.Bool("is_instead_of_trigger"), r.Str("definition")));
        }

        if (withStorage)
        {
            try
            {
                var size = await s.FirstRowAsync(
                    "SELECT SUM(reserved_page_count) * 8 AS reserved_kb, SUM(used_page_count) * 8 AS used_kb FROM sys.dm_db_partition_stats WHERE object_id = @id", p, ct);
                m.ReservedKB = size?.LongN("reserved_kb");
                m.UsedKB = size?.LongN("used_kb");
            }
            catch (SqlException)
            {
                // Needs VIEW DATABASE STATE; size is optional.
            }
        }
        return m;
    }

    private static List<ForeignKeyInfo> BuildForeignKeys(List<Row> columnRows, List<Row> fkRows)
    {
        var columns = columnRows.ToLookup(r => r.Int("constraint_object_id"));
        var list = new List<ForeignKeyInfo>(fkRows.Count);
        foreach (var r in fkRows)
        {
            var cols = columns[r.Int("object_id")];
            var parentCols = new List<string>();
            var refCols = new List<string>();
            foreach (var c in cols)
            {
                parentCols.Add(c.Str("parent_column")!);
                refCols.Add(c.Str("ref_column")!);
            }
            list.Add(new ForeignKeyInfo
            {
                Name = r.Str("name")!,
                ParentSchema = r.Str("parent_schema")!,
                ParentTable = r.Str("parent_table")!,
                RefSchema = r.Str("ref_schema")!,
                RefTable = r.Str("ref_table")!,
                Columns = parentCols,
                RefColumns = refCols,
                OnDelete = r.Str("delete_referential_action_desc")!,
                OnUpdate = r.Str("update_referential_action_desc")!,
                IsDisabled = r.Bool("is_disabled"),
                IsNotTrusted = r.Bool("is_not_trusted"),
            });
        }
        return list;
    }

    private const string BatchBodySql = """
        SELECT c.column_id, c.name, t.name AS type_name, SCHEMA_NAME(t.schema_id) AS type_schema, t.is_user_defined,
               TYPE_NAME(c.system_type_id) AS base_type, c.max_length, c.precision, c.scale, c.is_nullable,
               c.is_identity, CAST(ic.seed_value AS nvarchar(100)) AS seed_value, CAST(ic.increment_value AS nvarchar(100)) AS increment_value,
               c.is_computed, cc.definition AS computed_definition, ISNULL(cc.is_persisted, 0) AS is_persisted,
               c.collation_name, dc.name AS default_name, dc.definition AS default_definition,
               c.is_rowguidcol, c.is_sparse,
               CAST(ep.value AS nvarchar(4000)) AS description
        FROM sys.columns c
        JOIN sys.types t ON t.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
        LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
        WHERE c.object_id = @id
        ORDER BY c.column_id;

        SELECT ic.index_id, c.name, ic.is_descending_key, ic.is_included_column, ic.key_ordinal
        FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = @id
        ORDER BY ic.index_id, ic.key_ordinal, ic.index_column_id;

        SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
               i.filter_definition, i.fill_factor, i.is_disabled, i.ignore_dup_key, ds.name AS data_space
        FROM sys.indexes i LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
        WHERE i.object_id = @id AND i.type > 0
        ORDER BY i.index_id;

        SELECT fkc.constraint_object_id, pc.name AS parent_column, rc.name AS ref_column
        FROM sys.foreign_key_columns fkc
        JOIN sys.foreign_keys fk ON fk.object_id = fkc.constraint_object_id
        JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        WHERE fk.parent_object_id = @id
        ORDER BY fkc.constraint_object_id, fkc.constraint_column_id;

        SELECT fk.object_id, fk.name,
               OBJECT_SCHEMA_NAME(fk.parent_object_id) AS parent_schema, OBJECT_NAME(fk.parent_object_id) AS parent_table,
               OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS ref_schema, OBJECT_NAME(fk.referenced_object_id) AS ref_table,
               fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_disabled, fk.is_not_trusted
        FROM sys.foreign_keys fk
        WHERE fk.parent_object_id = @id
        ORDER BY fk.name;

        SELECT fkc.constraint_object_id, pc.name AS parent_column, rc.name AS ref_column
        FROM sys.foreign_key_columns fkc
        JOIN sys.foreign_keys fk ON fk.object_id = fkc.constraint_object_id
        JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        WHERE fk.referenced_object_id = @id AND fk.parent_object_id <> @id
        ORDER BY fkc.constraint_object_id, fkc.constraint_column_id;

        SELECT fk.object_id, fk.name,
               OBJECT_SCHEMA_NAME(fk.parent_object_id) AS parent_schema, OBJECT_NAME(fk.parent_object_id) AS parent_table,
               OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS ref_schema, OBJECT_NAME(fk.referenced_object_id) AS ref_table,
               fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_disabled, fk.is_not_trusted
        FROM sys.foreign_keys fk
        WHERE fk.referenced_object_id = @id AND fk.parent_object_id <> @id
        ORDER BY fk.name;

        SELECT name, definition, is_disabled, is_not_trusted,
               CASE WHEN parent_column_id > 0 THEN COL_NAME(parent_object_id, parent_column_id) END AS column_name
        FROM sys.check_constraints WHERE parent_object_id = @id ORDER BY name;

        SELECT name, is_disabled, is_instead_of_trigger, OBJECT_DEFINITION(object_id) AS definition
        FROM sys.triggers WHERE parent_id = @id ORDER BY name;
        """;

    private const string BatchSql = """
        SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS db_collation,
               (SELECT TOP (1) CAST(value AS nvarchar(4000)) FROM sys.extended_properties WHERE class = 1 AND major_id = @id AND minor_id = 0 AND name = 'MS_Description') AS description;
        """ + "\n" + BatchBodySql;

    private const string BatchWithRowCountSql = """
        SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS db_collation,
               (SELECT TOP (1) CAST(value AS nvarchar(4000)) FROM sys.extended_properties WHERE class = 1 AND major_id = @id AND minor_id = 0 AND name = 'MS_Description') AS description,
               (SELECT SUM(rows) FROM sys.partitions WHERE object_id = @id AND index_id IN (0, 1)) AS row_count;
        """ + "\n" + BatchBodySql;
}
