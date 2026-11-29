using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;

namespace TsqlInspect.Data;

/// <summary>An open connection plus helpers for parameterized queries.</summary>
public sealed class SqlSession : IAsyncDisposable
{
    private SqlSession(SqlConnection connection, int commandTimeout)
    {
        Connection = connection;
        CommandTimeout = commandTimeout;
        connection.InfoMessage += (_, e) =>
        {
            foreach (SqlError err in e.Errors) Messages.Add(err.Message);
        };
    }

    /// <summary>Column name of the result sets produced by SET SHOWPLAN_XML / SET STATISTICS XML.</summary>
    public const string ShowPlanColumn = "Microsoft SQL Server 2005 XML Showplan";

    public SqlConnection Connection { get; }
    public int CommandTimeout { get; set; }
    /// <summary>PRINT / informational messages received from the server.</summary>
    public List<string> Messages { get; } = [];

    public string ServerName => Connection.DataSource;
    public string Database => Connection.Database;
    public int MajorVersion => int.TryParse(Connection.ServerVersion?.Split('.')[0], out var v) ? v : 0;

    public static async Task<SqlSession> OpenAsync(ConnectionSettings settings, CancellationToken ct)
    {
        var connection = new SqlConnection(settings.BuildConnectionString());
        try
        {
            await connection.OpenAsync(ct);
        }
        catch (SqlException ex)
        {
            await connection.DisposeAsync();
            var hint = ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                ? "The server certificate is not trusted. For dev/local servers add --trust-server-certificate (-C)."
                : ex.Number == 18456
                    ? "Login failed. Check --user/--password, or use --integrated (-E)."
                    : "Check --server (host\\instance or host,port), network reachability and credentials.";
            throw new CliException(ErrorCodes.ConnectionFailed, ex.Message, hint, inner: ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            await connection.DisposeAsync();
            throw new CliException(ErrorCodes.ConnectionFailed, ex.Message, "Check the connection options.", inner: ex);
        }
        return new SqlSession(connection, settings.CommandTimeout);
    }

    /// <summary>
    /// Comment prepended to the tool's own SQL so plan-cache analysis (`tune cache`) can leave it out.
    /// User SQL (query / plan actual) is sent unchanged.
    /// </summary>
    public const string InternalTag = "/*tsqlinspect*/ ";

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Centralized SQL command factory; internal queries use parameterized templates and userSql executes user-supplied SQL by design.")]
    public SqlCommand CreateCommand(string sql, IReadOnlyDictionary<string, object?>? parameters = null, bool userSql = false)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = userSql || sql.StartsWith("SET SHOWPLAN", StringComparison.OrdinalIgnoreCase)
                                  || sql.StartsWith("SET STATISTICS", StringComparison.OrdinalIgnoreCase) ? sql : InternalTag + sql;
        cmd.CommandTimeout = CommandTimeout;
        if (parameters is not null)
        {
            foreach (var (name, value) in parameters)
            {
                var paramName = name.StartsWith('@') ? name : "@" + name;
                if (value is TypedSqlParam tp)
                {
                    var p = cmd.Parameters.Add(paramName, tp.DbType);
                    p.Value = tp.Value ?? DBNull.Value;
                    if (tp.Size is { } size) p.Size = size;
                    if (tp.Precision is { } prec) p.Precision = prec;
                    if (tp.Scale is { } scale) p.Scale = scale;
                    continue;
                }
                var param = cmd.Parameters.AddWithValue(paramName, value ?? DBNull.Value);
                if (value is string s)
                {
                    param.SqlDbType = SqlDbType.NVarChar;
                    param.Size = s.Length > 4000 ? -1 : 4000;
                }
            }
        }
        return cmd;
    }

    /// <summary>Executes and returns the first result set. <paramref name="maxRows"/>: null = all rows, 0 = keep none (count only).</summary>
    public async Task<ResultSet> QueryAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct, int? maxRows = null)
    {
        var sets = await QueryAllAsync(sql, parameters, ct, maxRows);
        return sets.Count > 0 ? sets[0] : new ResultSet();
    }

    public async Task<List<ResultSet>> QueryAllAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct, int? maxRows = null, bool userSql = false)
    {
        await using var cmd = CreateCommand(sql, parameters, userSql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadAllResultSetsAsync(reader, maxRows, ct);
    }

    /// <summary>Reads every remaining result set of <paramref name="reader"/> (statements without columns are skipped).</summary>
    public static async Task<List<ResultSet>> ReadAllResultSetsAsync(SqlDataReader reader, int? maxRows, CancellationToken ct)
    {
        var sets = new List<ResultSet>();
        do
        {
            if (reader.FieldCount == 0) continue;
            sets.Add(await ReadResultSetAsync(reader, maxRows, ct));
        } while (await reader.NextResultAsync(ct));
        return sets;
    }

    public async Task<List<Row>> RowsAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct) =>
        (await QueryAsync(sql, parameters, ct)).Rows;

    public async Task<Row?> FirstRowAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct)
    {
        await using var cmd = CreateCommand(sql, parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        do
        {
            if (reader.FieldCount == 0) continue;
            if (!await reader.ReadAsync(ct)) return null;
            var fieldCount = reader.FieldCount;
            var names = UniqueColumnNames(reader);
            var isDecimal = DetectDecimalColumns(reader, fieldCount);
            var row = new Row(fieldCount);
            for (var i = 0; i < fieldCount; i++) row[names[i]] = ReadValue(reader, i, isDecimal[i]);
            return row;
        } while (await reader.NextResultAsync(ct));
        return null;
    }

    public async Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct)
    {
        await using var cmd = CreateCommand(sql, parameters);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }

    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var cmd = CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<ResultSet> ReadResultSetAsync(SqlDataReader reader, int? maxRows, CancellationToken ct)
    {
        var rs = new ResultSet();
        var fieldCount = reader.FieldCount;
        var names = UniqueColumnNames(reader);
        // Execution plan result sets (SET STATISTICS XML) are never limited.
        if (fieldCount == 1 && names[0] == ShowPlanColumn) maxRows = null;
        var isDecimal = DetectDecimalColumns(reader, fieldCount);
        for (var i = 0; i < fieldCount; i++)
        {
            string type;
            try { type = reader.GetDataTypeName(i); } catch { type = "unknown"; }
            rs.Columns.Add(new ColumnMeta(names[i], type));
        }

        while (await reader.ReadAsync(ct))
        {
            rs.TotalRows++;
            if (maxRows is { } max && rs.Rows.Count >= max)
            {
                rs.Truncated = true;
                continue;
            }
            var row = new Row(fieldCount);
            for (var i = 0; i < fieldCount; i++) row[names[i]] = ReadValue(reader, i, isDecimal[i]);
            rs.Rows.Add(row);
        }
        return rs;
    }

    private static bool[] DetectDecimalColumns(SqlDataReader reader, int fieldCount)
    {
        var flags = new bool[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            try { flags[i] = reader.GetFieldType(i) == typeof(decimal); } catch { flags[i] = false; }
        }
        return flags;
    }

    private static string[] UniqueColumnNames(SqlDataReader reader)
    {
        var names = new string[reader.FieldCount];
        var seen = new HashSet<string>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var baseName = reader.GetName(i);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = $"column{i + 1}";
            var name = baseName;
            for (var n = 2; !seen.Add(name); n++) name = $"{baseName}_{n}";
            names[i] = name;
        }
        return names;
    }

    private static object? ReadValue(SqlDataReader reader, int i, bool isDecimal)
    {
        try
        {
            if (reader.IsDBNull(i)) return null;
            if (isDecimal)
            {
                var sd = reader.GetSqlDecimal(i);
                try { return sd.Value; } catch (OverflowException) { return sd; }
            }
            return reader.GetValue(i);
        }
        catch (Exception)
        {
            // CLR UDTs (geometry, geography, hierarchyid) need extra assemblies: return their binary form.
            try { return reader.GetSqlBytes(i).Value; }
            catch { return $"<unreadable {SafeTypeName(reader, i)}>"; }
        }
    }

    private static string SafeTypeName(SqlDataReader reader, int i)
    {
        try { return reader.GetDataTypeName(i); } catch { return "value"; }
    }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
