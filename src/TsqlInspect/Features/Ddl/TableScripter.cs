using System.Globalization;
using System.Text;
using TsqlInspect.Data;
using TsqlInspect.Features.Objects;

namespace TsqlInspect.Features.Ddl;

public sealed record ScriptOptions
{
    public bool Indexes { get; init; } = true;
    public bool ForeignKeys { get; init; } = true;
    public bool Triggers { get; init; } = true;
}

/// <summary>Generates CREATE TABLE / CREATE TYPE ... AS TABLE scripts from catalog metadata.</summary>
public static class TableScripter
{
    public const string Go = "\nGO\n";

    public static string ScriptTable(string schema, string name, TableMetadata m, ScriptOptions o, List<string> notes)
    {
        var target = SqlText.Quote(schema, name);
        var parts = new List<string> { CreateBody($"CREATE TABLE {target}", m, isTableType: false, notes) };

        foreach (var c in m.Checks.Where(c => c.IsDisabled))
            parts.Add($"ALTER TABLE {target} NOCHECK CONSTRAINT {SqlText.Quote(c.Name)};");

        if (o.Indexes)
        {
            foreach (var ix in m.Indexes.Where(i => !i.IsConstraint))
            {
                parts.Add(ScriptIndex(target, ix, notes));
                if (ix.IsDisabled) parts.Add($"ALTER INDEX {SqlText.Quote(ix.Name!)} ON {target} DISABLE;");
            }
        }

        if (o.ForeignKeys)
        {
            foreach (var fk in m.ForeignKeys) parts.Add(ScriptForeignKey(fk));
        }

        if (o.Triggers)
        {
            foreach (var t in m.Triggers)
            {
                if (t.Definition is null)
                {
                    notes.Add($"Trigger {t.Name}: definition is encrypted or not visible.");
                    continue;
                }
                parts.Add(t.Definition.Trim());
                if (t.IsDisabled) parts.Add($"DISABLE TRIGGER {SqlText.Quote(schema, t.Name)} ON {target};");
            }
        }

        return string.Join(Go, parts) + Go.TrimEnd('\n');
    }

    public static string ScriptTableType(string schema, string name, TableMetadata m, List<string> notes) =>
        CreateBody($"CREATE TYPE {SqlText.Quote(schema, name)} AS TABLE", m, isTableType: true, notes) + Go.TrimEnd('\n');

    private static string CreateBody(string header, TableMetadata m, bool isTableType, List<string> notes)
    {
        var lines = new List<string>();
        foreach (var c in m.Columns) lines.Add("    " + ColumnDefinition(c, m.DatabaseCollation, isTableType));

        foreach (var ix in m.Indexes.Where(i => i.IsConstraint))
        {
            var kind = ix.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
            var clustered = ix.TypeDesc.StartsWith("CLUSTERED", StringComparison.Ordinal) ? "CLUSTERED" : "NONCLUSTERED";
            var name = isTableType ? "" : $"CONSTRAINT {SqlText.Quote(ix.Name!)} ";
            var with = !isTableType && ix.FillFactor > 0 ? $" WITH (FILLFACTOR = {ix.FillFactor})" : "";
            lines.Add($"    {name}{kind} {clustered} ({KeyList(ix)}){with}");
        }

        foreach (var c in m.Checks)
        {
            var name = isTableType ? "" : $"CONSTRAINT {SqlText.Quote(c.Name)} ";
            lines.Add($"    {name}CHECK {c.Definition}");
        }

        if (isTableType)
        {
            foreach (var ix in m.Indexes.Where(i => !i.IsConstraint))
            {
                var clustered = ix.TypeDesc.StartsWith("CLUSTERED", StringComparison.Ordinal) ? "CLUSTERED" : "NONCLUSTERED";
                lines.Add($"    INDEX {SqlText.Quote(ix.Name!)} {clustered} ({KeyList(ix)})");
            }
        }

        return $"{header} (\n{string.Join(",\n", lines)}\n);";
    }

    public static string ColumnDefinition(ColumnInfo c, string? dbCollation, bool isTableType)
    {
        var sb = new StringBuilder(SqlText.Quote(c.Name));
        if (c.IsComputed)
        {
            sb.Append(" AS ").Append(c.ComputedDefinition);
            if (c.IsPersisted)
            {
                sb.Append(" PERSISTED");
                if (!c.IsNullable) sb.Append(" NOT NULL");
            }
            return sb.ToString();
        }

        sb.Append(' ').Append(c.DataType);
        if (c.IsSparse) sb.Append(" SPARSE");
        if (c.IsCharacterType && c.Collation is not null && c.Collation != dbCollation) sb.Append(" COLLATE ").Append(c.Collation);
        if (c.IsIdentity) sb.Append(CultureInfo.InvariantCulture, $" IDENTITY({c.IdentitySeed},{c.IdentityIncrement})");
        if (c.IsRowGuidCol) sb.Append(" ROWGUIDCOL");
        sb.Append(c.IsNullable ? " NULL" : " NOT NULL");
        if (c.DefaultDefinition is not null)
        {
            if (!isTableType && c.DefaultName is not null) sb.Append(" CONSTRAINT ").Append(SqlText.Quote(c.DefaultName));
            sb.Append(" DEFAULT ").Append(c.DefaultDefinition);
        }
        return sb.ToString();
    }

    private static string KeyList(IndexInfo ix) =>
        string.Join(", ", ix.KeyColumns.Select(k => $"{SqlText.Quote(k.Name)} {(k.Descending ? "DESC" : "ASC")}"));

    public static string ScriptIndex(string target, IndexInfo ix, List<string> notes)
    {
        var name = SqlText.Quote(ix.Name!);
        switch (ix.TypeDesc)
        {
            case "CLUSTERED COLUMNSTORE":
                return $"CREATE CLUSTERED COLUMNSTORE INDEX {name} ON {target};";
            case "NONCLUSTERED COLUMNSTORE":
                {
                    var cols = string.Join(", ", ix.Columns.Select(c => SqlText.Quote(c.Name)));
                    var where = ix.Filter is null ? "" : $" WHERE {ix.Filter}";
                    return $"CREATE NONCLUSTERED COLUMNSTORE INDEX {name} ON {target} ({cols}){where};";
                }
            case "CLUSTERED":
            case "NONCLUSTERED":
                {
                    var sb = new StringBuilder("CREATE ");
                    if (ix.IsUnique) sb.Append("UNIQUE ");
                    sb.Append(ix.TypeDesc).Append(" INDEX ").Append(name).Append(" ON ").Append(target)
                      .Append(" (").Append(KeyList(ix)).Append(')');
                    var included = ix.IncludedColumns.Select(c => SqlText.Quote(c.Name)).ToList();
                    if (included.Count > 0) sb.Append(" INCLUDE (").Append(string.Join(", ", included)).Append(')');
                    if (ix.Filter is not null) sb.Append(" WHERE ").Append(ix.Filter);
                    var with = new List<string>();
                    if (ix.FillFactor > 0) with.Add($"FILLFACTOR = {ix.FillFactor}");
                    if (ix.IgnoreDupKey) with.Add("IGNORE_DUP_KEY = ON");
                    if (with.Count > 0) sb.Append(" WITH (").Append(string.Join(", ", with)).Append(')');
                    return sb.Append(';').ToString();
                }
            default:
                notes.Add($"Index {ix.Name} ({ix.TypeDesc}) is not scripted.");
                return $"-- {ix.TypeDesc} index {name} is not scripted by tsqlinspect";
        }
    }

    public static string ScriptForeignKey(ForeignKeyInfo fk)
    {
        var parent = SqlText.Quote(fk.ParentSchema, fk.ParentTable);
        var sb = new StringBuilder($"ALTER TABLE {parent} WITH {(fk.IsNotTrusted ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {SqlText.Quote(fk.Name)} FOREIGN KEY (");
        sb.Append(string.Join(", ", fk.Columns.Select(SqlText.Quote)));
        sb.Append(") REFERENCES ").Append(SqlText.Quote(fk.RefSchema, fk.RefTable)).Append(" (");
        sb.Append(string.Join(", ", fk.RefColumns.Select(SqlText.Quote))).Append(')');
        if (fk.OnDelete != "NO_ACTION") sb.Append(" ON DELETE ").Append(fk.OnDelete.Replace('_', ' '));
        if (fk.OnUpdate != "NO_ACTION") sb.Append(" ON UPDATE ").Append(fk.OnUpdate.Replace('_', ' '));
        sb.Append(';');
        if (fk.IsDisabled) sb.Append(CultureInfo.InvariantCulture, $"\nALTER TABLE {parent} NOCHECK CONSTRAINT {SqlText.Quote(fk.Name)};");
        return sb.ToString();
    }
}
