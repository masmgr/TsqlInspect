using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Features.Ddl;
using TsqlInspect.Features.Health;
using TsqlInspect.Features.Plans;
using TsqlInspect.Features.QueryStore;
using TsqlInspect.Features.Tuning;

namespace TsqlInspect.Tests;

[CollectionDefinition("Database CLI output", DisableParallelization = true)]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "xUnit collection definition convention.")]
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
        var success = await RunCliAsync("objects", "describe", "sys.objects");
        var item = Assert.Single(success["data"]!["objects"]!.AsArray());
        Assert.True(item!["ok"]!.GetValue<bool>());
        Assert.Equal("sys.objects", item["object"]!["fullName"]!.GetValue<string>());
    }

    [DatabaseFact]
    public async Task QueryPreservesDuplicateAndUnnamedColumns()
    {
        var response = await RunCliAsync("query", "--sql", "SELECT 1 AS x, 2 AS X, 3 AS x_2, 4");
        var set = response["data"]!["batches"]![0]!["resultSets"]![0]!;
        string[] names = ["x", "X_2", "x_2_2", "column4"];
        Assert.Equal(names, set["columns"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
        var row = Assert.Single(set["rows"]!.AsArray())!.AsObject();
        Assert.Equal(4, row.Count);
        Assert.Equal(new[] { 1, 2, 3, 4 }, names.Select(n => row[n]!.GetValue<int>()));
    }

    [DatabaseFact]
    public async Task QueryPreservesFractionalDecimalAndExplicitNull()
    {
        const string number = "-12345678901234567890.123456789012345678";
        var response = await RunCliAsync("query", "--sql",
            $"SELECT CAST('{number}' AS decimal(38,18)) AS v, CAST(NULL AS decimal(38,18)) AS missing");
        var row = Assert.Single(response["data"]!["batches"]![0]!["resultSets"]![0]!["rows"]!.AsArray())!.AsObject();
        Assert.Equal(JsonValueKind.Number, row["v"]!.GetValueKind());
        Assert.Equal(number, row["v"]!.ToJsonString());
        Assert.True(row.ContainsKey("missing"));
        Assert.Null(row["missing"]);
    }

    [DatabaseFact]
    public async Task QueryAggregatesAllSetsAcrossBatchesIncludingEmptySets()
    {
        var response = await RunCliAsync("query", "--max-rows", "2", "--sql",
            "SELECT n FROM (VALUES (1),(2),(3)) t(n); SELECT 1 AS n WHERE 1=0;\nGO\nSELECT 1 AS n");
        var batches = response["data"]!["batches"]!.AsArray();
        Assert.Equal(new[] { 2, 1 }, batches.Select(b => b!["resultSets"]!.AsArray().Count));
        var sets = batches.SelectMany(b => b!["resultSets"]!.AsArray()).ToArray();
        Assert.Equal(new[] { 2, 0, 1 }, sets.Select(s => s!["rows"]!.AsArray().Count));
        Assert.Equal(new[] { 3, 0, 1 }, sets.Select(s => s!["totalCount"]!.GetValue<int>()));
        Assert.Equal(new[] { true, false, false }, sets.Select(s => s!["truncated"]!.GetValue<bool>()));
        foreach (var field in new[] { "returnedCount", "rowCount" })
        {
            Assert.Equal(new[] { 2, 0, 1 }, sets.Select(s => s![field]!.GetValue<int>()));
            Assert.Equal(3, response["meta"]![field]!.GetValue<int>());
        }
        Assert.Equal(4, response["meta"]!["totalCount"]!.GetValue<int>());
    }

    [DatabaseFact]
    public async Task LimitedSystemViewOmitsUnknownTotal()
    {
        var response = await RunCliAsync("sys", "view", "sys.all_objects", "--max-rows", "1");
        Assert.Single(response["data"]!["rows"]!.AsArray());
        var meta = response["meta"]!.AsObject();
        Assert.True(meta["truncated"]!.GetValue<bool>());
        Assert.Equal(1, meta["returnedCount"]!.GetValue<int>());
        Assert.False(meta.ContainsKey("totalCount"));
    }

    [DatabaseFact]
    public async Task DdlScriptsCatalogObjectsWithTheirOriginalDefinitions()
    {
        await using var session = await OpenSessionAsync();
        var schema = $"ddl_{Guid.NewGuid():N}";
        var ct = CancellationToken.None;
        await session.ExecuteAsync("BEGIN TRANSACTION", ct);
        try
        {
            await session.ExecuteAsync($"CREATE SCHEMA [{schema}]", ct);
            await session.ExecuteAsync($"""
                CREATE TABLE [{schema}].Parent (id int PRIMARY KEY);
                CREATE TABLE [{schema}].Child (parent_id int CONSTRAINT fk_child REFERENCES [{schema}].Parent(id));
                CREATE SYNONYM [{schema}].Alias FOR [{schema}].Parent;
                CREATE SEQUENCE [{schema}].Seq AS bigint START WITH 13 INCREMENT BY 7;
                """, ct);
            await session.ExecuteAsync($"CREATE TYPE [{schema}].Items AS TABLE (amount decimal(19,4) NOT NULL)", ct);

            async Task<string> Script(string name)
            {
                var obj = await ObjectResolver.ResolveAsync(session, $"{schema}.{name}", ct);
                return (await DdlScripter.ScriptAsync(session, obj, new ScriptOptions(), ct)).Ddl!;
            }
            Assert.Equal($"CREATE SYNONYM [{schema}].[Alias] FOR [{schema}].[Parent];", await Script("Alias"));
            Assert.Contains("AS bigint START WITH 13 INCREMENT BY 7", await Script("Seq"));
            var tableType = await Script("Items");
            Assert.Contains($"CREATE TYPE [{schema}].[Items] AS TABLE", tableType);
            Assert.Contains("[amount] decimal(19,4) NOT NULL", tableType);
            var fk = await Script("fk_child");
            Assert.Contains($"ALTER TABLE [{schema}].[Child]", fk);
            Assert.Contains($"FOREIGN KEY ([parent_id]) REFERENCES [{schema}].[Parent] ([id])", fk);
        }
        finally { await session.ExecuteAsync("ROLLBACK TRANSACTION", ct); }
    }

    [DatabaseFact]
    public async Task HealthCheckContinuesAfterAnInaccessibleTable()
    {
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        var suffix = Guid.NewGuid().ToString("N");
        var parsed = CommandTree.Build().Parse("health check");
        var ctx = new CommandContext(parsed, "health check");
        var noRules = (System.CommandLine.Option<bool>)parsed.CommandResult.Command.Options.Single(o => o.Name == "--no-rules");
        await session.ExecuteAsync("BEGIN TRANSACTION", ct);
        try
        {
            await session.ExecuteAsync($"""
                CREATE TABLE dbo.[probe_{suffix}] (n int);
                CREATE USER [reader_{suffix}] WITHOUT LOGIN;
                DENY SELECT ON dbo.[probe_{suffix}] TO [reader_{suffix}];
                EXECUTE AS USER = 'reader_{suffix}';
                """, ct);
            var denied = HealthChecks.Find("duplicate-indexes")! with { Sql = $"SELECT n FROM dbo.[probe_{suffix}]" };
            var succeeds = HealthChecks.Find("unused-indexes")! with { Sql = "SELECT 'dbo.T' AS object_name" };
            var result = await HealthCommands.RunChecksAsync(ctx, session, [denied, succeeds], 10, noRules, ct);
            var skipped = Assert.Single(result["skipped"]!.AsArray())!;
            Assert.Equal(denied.Id, skipped["id"]!.GetValue<string>());
            Assert.Equal(229, skipped["sqlError"]!.GetValue<int>());
            Assert.Equal(succeeds.Id, Assert.Single(result["findings"]!.AsArray())!["id"]!.GetValue<string>());
            foreach (var key in new[] { "checksRun", "checksWithFindings", "skipped", "findings" })
                Assert.Equal(1, result["summary"]![key]!.GetValue<int>());
        }
        finally { await session.ExecuteAsync("REVERT; ROLLBACK TRANSACTION", ct); }
    }

    [DatabaseFact]
    public async Task TuneProcDistinguishesDisabledQueryStoreFromPermissionFailure()
    {
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        await session.ExecuteAsync("USE tempdb", ct); // Query Store is always off here.
        async Task<JsonNode> Coverage()
        {
            var ctx = new CommandContext(CommandTree.Build().Parse("tune proc dbo.P"), "tune proc");
            var now = DateTimeOffset.UtcNow;
            await TuneProcCommand.LoadQueryStoreStatementsAsync(session, ctx, 1, now.AddHours(-1), now, ct);
            Assert.Equal("partial", ctx.Coverage.Completeness);
            return ctx.Coverage.ToJson()["queryStore"]!;
        }
        var disabled = await Coverage();
        Assert.Equal("disabled", disabled["status"]!.GetValue<string>());
        Assert.Equal("QUERY_STORE_DISABLED", disabled["reason"]!.GetValue<string>());

        var user = $"qs_reader_{Guid.NewGuid():N}";
        // SQL Server accepts explicit permissions on this system view only in master.
        // The principal and its DENY exist only inside the rolled-back transaction.
        await session.ExecuteAsync("USE master", ct);
        await session.ExecuteAsync("BEGIN TRANSACTION", ct);
        try
        {
            await session.ExecuteAsync($"""
                CREATE USER [{user}] WITHOUT LOGIN;
                DENY SELECT ON OBJECT::sys.database_query_store_options TO [{user}];
                EXECUTE AS USER = '{user}';
                """, ct);
            var denied = await Coverage();
            Assert.Equal("permissionDenied", denied["status"]!.GetValue<string>());
            Assert.NotEqual("QUERY_STORE_DISABLED", denied["reason"]!.GetValue<string>());
        }
        finally { await session.ExecuteAsync("REVERT; ROLLBACK TRANSACTION", ct); }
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
            Server = db.DataSource,
            Database = db.InitialCatalog,
            Integrated = db.IntegratedSecurity,
            User = db.UserID,
            Password = db.Password,
            TrustServerCertificate = db.TrustServerCertificate,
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
