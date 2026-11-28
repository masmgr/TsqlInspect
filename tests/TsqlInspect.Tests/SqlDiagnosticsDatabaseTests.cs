using Microsoft.Data.SqlClient;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Features.Tuning;

namespace TsqlInspect.Tests;

[Trait("Category", "Database")]
public class SqlDiagnosticsDatabaseTests
{
    private const string TestConnection = "TSQLINSPECT_TEST_CONNECTION";

    private sealed class DatabaseFactAttribute : FactAttribute
    {
        public DatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TestConnection)))
                Skip = $"Set {TestConnection} to a SQL Server test database connection string.";
        }
    }

    [DatabaseFact]
    public async Task ThisDatabase_ReturnsAdHocStatementWithItsDatabaseName()
    {
        await using var connection = new SqlConnection(Environment.GetEnvironmentVariable(TestConnection));
        await connection.OpenAsync();
        var marker = $"cache_regression_{Guid.NewGuid():N}";
        using var probe = connection.CreateCommand();
        probe.CommandText = $"SELECT COUNT_BIG(*) AS [{marker}] FROM sys.objects";
        await probe.ExecuteScalarAsync();
        await probe.ExecuteScalarAsync(); // Also materialize the plan when optimize for ad hoc workloads is enabled.

        using var lookup = connection.CreateCommand();
        lookup.CommandText = StatementSql.Stats([], TuneCacheCommand.CacheFilter, "qs.total_worker_time");
        lookup.Parameters.AddWithValue("@search", $"%{marker}%");
        lookup.Parameters.AddWithValue("@top", 10);
        lookup.Parameters.AddWithValue("@len", 500);
        lookup.Parameters.AddWithValue("@min", 1);
        lookup.Parameters.AddWithValue("@thisdb", true);
        lookup.Parameters.AddWithValue("@object", DBNull.Value);
        lookup.Parameters.AddWithValue("@qh", System.Data.SqlTypes.SqlBinary.Null);
        using var reader = await lookup.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(connection.Database, reader["database_name"]);
        Assert.Contains(marker, (string)reader["statement_text"]);
    }

    [DatabaseFact]
    public async Task QueryWaits_WeightsExecutionsWithoutMultiplyingActiveIntervalRows()
    {
        await using var connection = new SqlConnection(Environment.GetEnvironmentVariable(TestConnection));
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        // Exercise the production query against deterministic Query Store rows, including an out-of-window interval.
        cmd.CommandText = """
            DECLARE @id int = 7, @from int = 1, @to int = 3;
            DECLARE @plans TABLE (plan_id int, query_id int);
            DECLARE @intervals TABLE (runtime_stats_interval_id int, start_time int, end_time int);
            DECLARE @runtime TABLE (plan_id int, runtime_stats_interval_id int, count_executions bigint);
            DECLARE @waits TABLE (plan_id int, runtime_stats_interval_id int, wait_category_desc varchar(20),
                                  total_query_wait_time_ms bigint, avg_query_wait_time_ms float);
            INSERT @plans VALUES (1,7), (2,8);
            INSERT @intervals VALUES (1,1,2), (2,2,3), (3,3,4);
            INSERT @runtime VALUES (1,1,1), (1,2,40), (1,2,59), (1,3,500), (2,1,300);
            INSERT @waits VALUES (1,1,'Lock',100,100), (1,2,'Lock',40,1), (1,2,'Lock',59,1),
                                 (1,1,'CPU',10,10), (1,3,'Lock',500,1), (2,1,'Lock',900,3);
            """ + "\n" + QueryStoreSql.QueryWaits
                .Replace("sys.query_store_runtime_stats_interval", "@intervals")
                .Replace("sys.query_store_plan", "@plans")
                .Replace("sys.query_store_runtime_stats", "@runtime")
                .Replace("sys.query_store_wait_stats", "@waits");
        using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Lock", reader["wait_category"]);
        Assert.Equal(199L, reader["total_wait_ms"]);
        Assert.Equal(1.99m, reader["avg_wait_ms"]);
        Assert.True(await reader.ReadAsync());
        Assert.Equal("CPU", reader["wait_category"]);
        Assert.Equal(0.10m, reader["avg_wait_ms"]);
        Assert.False(await reader.ReadAsync());
    }
}
