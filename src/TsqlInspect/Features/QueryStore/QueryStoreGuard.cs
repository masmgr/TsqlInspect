using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;

namespace TsqlInspect.Features.QueryStore;

/// <summary>Checks that Query Store exists on the server and is enabled for the current database.</summary>
internal static class QueryStoreGuard
{
    /// <summary>Reads sys.database_query_store_options; NOT_SUPPORTED when the view does not exist (before SQL Server 2016).</summary>
    public static async Task<Row?> ReadOptionsAsync(SqlSession s, string columns, CancellationToken ct)
    {
        try
        {
            return await s.FirstRowAsync($"SELECT {columns} FROM sys.database_query_store_options", null, ct);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new CliException(ErrorCodes.NotSupported, "Query Store is not available on this server (SQL Server 2016+ required).");
        }
    }

    /// <summary>QUERY_STORE_OFF unless Query Store is READ_WRITE or READ_ONLY (the latter adds a warning).</summary>
    public static async Task EnsureEnabledAsync(SqlSession s, CommandContext ctx, CancellationToken ct)
    {
        var row = await ReadOptionsAsync(s, "actual_state_desc, readonly_reason", ct);
        var state = row?.Str("actual_state_desc");
        if (state is null or "OFF" or "ERROR")
        {
            throw new CliException(ErrorCodes.QueryStoreOff, $"Query Store is {state ?? "OFF"} for database '{s.Database}'.",
                "Use --database to select a database with Query Store on (`tsqlinspect sys run databases` shows is_query_store_on), or enable it: ALTER DATABASE CURRENT SET QUERY_STORE = ON.");
        }
        if (state == "READ_ONLY") ctx.Warn($"Query Store is READ_ONLY (readonly_reason={row!.Str("readonly_reason")}); new data is not being captured.");
    }

    /// <summary>Returns true when Query Store is available and active (READ_WRITE or READ_ONLY) in the current database.</summary>
    public static async Task<bool> IsEnabledAsync(SqlSession s, CancellationToken ct)
    {
        try
        {
            var state = await s.ScalarAsync("SELECT actual_state_desc FROM sys.database_query_store_options", null, ct) as string;
            return state is not (null or "OFF" or "ERROR");
        }
        catch (SqlException)
        {
            return false;
        }
    }
}
