using Microsoft.Data.SqlClient;
using System.Text.Json;
using System.Text.Json.Nodes;
using TsqlInspect.Data;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Features.Tuning;

namespace TsqlInspect.Tests;

[CollectionDefinition("Database CLI output", DisableParallelization = true)]
public sealed class DatabaseCliCollection;

[Collection("Database CLI output"), Trait("Category", "Database")]
public class SqlDiagnosticsDatabaseTests
{
    private const string TestConnection = "TSQLINSPECT_TEST_CONNECTION";

    private static async Task<JsonObject> RunCliAsync(params string[] args)
    {
        var db = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection));
        var argv = new List<string>(args) { "-S", db.DataSource, "-d", db.InitialCatalog };
        if (db.TrustServerCertificate) argv.Add("-C");
        if (!db.IntegratedSecurity) argv.AddRange(["-U", db.UserID, "-P", db.Password]);
        var stdout = Console.Out;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            var code = await CliRunner.RunAsync([.. argv]);
            Assert.True(code == 0, capture.ToString());
            var response = JsonNode.Parse(capture.ToString())!.AsObject();
            Assert.Equal("3", response["meta"]!["schemaVersion"]!.GetValue<string>());
            return response;
        }
        finally
        {
            Console.SetOut(stdout);
        }
    }

    [DatabaseFact]
    public async Task QueryWritesExactDecimalNumbersAndSeparatesReturnedAndTotalRows()
    {
        const string digits = "99999999999999999999999999999999999999";
        var sql = $"SELECT v FROM (VALUES (0), (CAST('{digits}' AS decimal(38,0))), (NULL)) t(v) ORDER BY v DESC";
        var response = await RunCliAsync("query", "--sql", sql, "--max-rows", "2", "--max-chars", "4");
        var set = response["data"]!["batches"]![0]!["resultSets"]![0]!;
        var rows = set["rows"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(JsonValueKind.Number, r!["v"]!.GetValueKind()));
        Assert.Equal(digits, rows[0]!["v"]!.ToJsonString());
        foreach (var counts in new[] { set, response["meta"]! })
        {
            Assert.Equal(2, counts["returnedCount"]!.GetValue<int>());
            Assert.Equal(2, counts["rowCount"]!.GetValue<int>());
            Assert.Equal(3, counts["totalCount"]!.GetValue<int>());
        }
    }

    [DatabaseFact]
    public async Task DescribeKeepsPerItemResultsForOneOrManyInputs()
    {
        const string missing = "dbo.MissingContractTestObject";
        var single = await RunCliAsync("objects", "describe", missing);
        var many = await RunCliAsync("objects", "describe", missing, "sys.objects");
        Assert.True(JsonNode.DeepEquals(Assert.Single(single["data"]!["objects"]!.AsArray()), many["data"]!["objects"]![0]));
        Assert.Equal("NOT_FOUND", single["data"]!["objects"]![0]!["error"]!["code"]!.GetValue<string>());
        Assert.True(many["data"]!["objects"]![1]!["ok"]!.GetValue<bool>());
    }

    [DatabaseFact]
    public async Task PresetsKeepNamedResultSetArraysForOneOrManySets()
    {
        var single = await RunCliAsync("sys", "run", "active");
        var many = await RunCliAsync("sys", "run", "tempdb");
        Assert.Equal("resultSet0", Assert.Single(single["data"]!["resultSets"]!.AsArray())!["name"]!.GetValue<string>());
        var sets = many["data"]!["resultSets"]!.AsArray();
        Assert.Equal(new[] { "summary", "sessions" }, sets.Select(s => s!["name"]!.GetValue<string>()));
        Assert.All(sets, s => Assert.Equal(s!["returnedCount"]!.GetValue<int>(), s["rows"]!.AsArray().Count));
    }

    [DatabaseFact]
    public async Task TuneQueryDistinguishesEmptySkippedAndUnresolvedTables()
    {
        var empty = await RunCliAsync("tune", "query", "--sql", "SELECT 1");
        Assert.Equal("complete", empty["meta"]!["completeness"]!.GetValue<string>());
        var tables = empty["data"]!["coverage"]!["tables"]!;
        Assert.Equal("collected", tables["status"]!.GetValue<string>());
        Assert.Equal(0, tables["rowCount"]!.GetValue<int>());
        var skipped = await RunCliAsync("tune", "query", "--sql", "SELECT 1", "--no-tables");
        Assert.Equal("notRequested", skipped["data"]!["coverage"]!["tables"]!["status"]!.GetValue<string>());
        var db = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection));
        var otherDb = db.InitialCatalog.Equals("master", StringComparison.OrdinalIgnoreCase) ? "tempdb" : "master";
        var unresolved = await RunCliAsync("tune", "query", "--sql", $"SELECT COUNT(*) FROM {otherDb}.sys.objects");
        Assert.Equal("partial", unresolved["meta"]!["completeness"]!.GetValue<string>());
        Assert.Equal("omitted", unresolved["data"]!["coverage"]!["tables"]!["status"]!.GetValue<string>());
    }

    private sealed class DatabaseFactAttribute : FactAttribute
    {
        public DatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TestConnection)))
                Skip = $"Set {TestConnection} to a SQL Server test database connection string.";
        }
    }

    private static Task<SqlSession> OpenSessionAsync()
    {
        var db = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection));
        return SqlSession.OpenAsync(new ConnectionSettings
        {
            Server = db.DataSource, Database = db.InitialCatalog, Integrated = db.IntegratedSecurity,
            User = db.UserID, Password = db.Password, TrustServerCertificate = db.TrustServerCertificate,
        }, CancellationToken.None);
    }

    [DatabaseFact]
    public async Task CollectorPreservesModesParametersAndBatches()
    {
        await using var session = await OpenSessionAsync();
        await session.ExecuteAsync("CREATE TABLE #probe (n int)", CancellationToken.None);
        const string script = "INSERT #probe VALUES (@n)\nGO\nSELECT n FROM #probe";
        var parameters = new Dictionary<string, object?> { ["n"] = 42 };
        var estimated = await PlanCollector.CollectAsync(session, script, parameters, false, 1, CancellationToken.None);
        Assert.Equal(2, estimated.Plans.Count);
        Assert.Empty(estimated.Results);
        Assert.Equal(0, await session.ScalarAsync("SELECT COUNT(*) FROM #probe", null, CancellationToken.None));
        var actual = await PlanCollector.CollectAsync(session, script, parameters, true, 1, CancellationToken.None);
        Assert.Equal(2, actual.Plans.Count);
        Assert.Equal(42, Assert.Single(Assert.Single(actual.Results).Rows).Int("n"));
    }

    [DatabaseFact]
    public async Task CollectorRestoresSessionAfterErrorAndCancellation()
    {
        await using var session = await OpenSessionAsync();
        var parameters = new Dictionary<string, object?>();
        await Assert.ThrowsAsync<SqlException>(() => PlanCollector.CollectAsync(session,
            "SELECT * FROM #missing_plan_test_table", parameters, false, 0, CancellationToken.None));
        Assert.Equal(1, await session.ScalarAsync("SELECT 1", null, CancellationToken.None));

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlanCollector.CollectAsync(session,
            "WAITFOR DELAY '00:00:30'", parameters, true, 0, cancel.Token));
        var sets = await session.QueryAllAsync("SELECT 1 AS n", null, CancellationToken.None);
        Assert.Equal(1, Assert.Single(Assert.Single(sets).Rows).Int("n"));
    }

    [DatabaseFact]
    public async Task EstimatedCollectorCompilesTypedValuesAndQuotedText()
    {
        await using var session = await OpenSessionAsync();
        var parameters = new Dictionary<string, object?>();
        foreach (var (name, value) in new[] { ("text:nvarchar(40)", "O'Brien"), ("amount:decimal(9,2)", "34.56"),
                     ("day:date", "2026-01-01"), ("optional:decimal", "null"), ("binary:varbinary", "0xFF") })
        {
            var (parameter, binding) = SqlParamParser.Parse(name, value);
            parameters.Add(parameter, binding);
        }
        var plan = await PlanCollector.CollectAsync(session,
            "SELECT @text, @amount, @day, @optional, @binary", parameters, false, 0, CancellationToken.None);
        Assert.Single(plan.Plans);
        Assert.Empty(plan.Results);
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
