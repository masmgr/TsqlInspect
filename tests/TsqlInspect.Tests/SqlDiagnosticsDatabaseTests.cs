using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Features.Dependencies;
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

    private static Task<JsonObject> RunCliAsync(params string[] args) =>
        RunCliAsync(new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection)), 0, args);

    private static async Task<JsonObject> RunCliAsync(SqlConnectionStringBuilder db, int expectedExitCode, params string[] args)
    {
        var argv = new List<string>(args) { "-S", db.DataSource, "-d", db.InitialCatalog };
        if (db.TrustServerCertificate) argv.Add("-C");
        if (!db.IntegratedSecurity) argv.AddRange(["-U", db.UserID, "-P", db.Password]);
        var stdout = Console.Out;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            var code = await CliRunner.RunAsync([.. argv]);
            Assert.True(code == expectedExitCode, capture.ToString());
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

    [DatabaseFact]
    public async Task DepsCheckContinuesAfterBrokenAndEncryptedModules()
    {
        await using var session = await OpenSessionAsync();
        var prefix = "DepsCheck_" + Guid.NewGuid().ToString("N") + "_";
        var table = $"dbo.{prefix}Table";
        var broken = $"dbo.{prefix}Broken";
        var healthy = $"dbo.{prefix}Healthy";
        var missing = $"dbo.{prefix}Missing";
        var caller = $"dbo.{prefix}Caller";
        var callee = $"dbo.{prefix}Callee";
        var encrypted = $"dbo.{prefix}Encrypted";
        try
        {
            await session.ExecuteAsync($"CREATE TABLE {table} (keepColumn int, removedColumn int)", CancellationToken.None);
            await session.ExecuteAsync($"CREATE VIEW {broken} AS SELECT removedColumn FROM {table}", CancellationToken.None);
            await session.ExecuteAsync($"CREATE VIEW {healthy} AS SELECT keepColumn FROM {table}", CancellationToken.None);
            await session.ExecuteAsync($"ALTER TABLE {table} DROP COLUMN removedColumn", CancellationToken.None);
            await session.ExecuteAsync($"CREATE PROCEDURE {missing} AS SELECT missingColumn FROM dbo.{prefix}Absent", CancellationToken.None);
            await session.ExecuteAsync($"CREATE PROCEDURE {callee} AS SELECT 42", CancellationToken.None);
            await session.ExecuteAsync($"CREATE PROCEDURE {caller} AS EXEC {prefix}Callee", CancellationToken.None);
            await session.ExecuteAsync($"CREATE PROCEDURE {encrypted} WITH ENCRYPTION AS SELECT 42", CancellationToken.None);

            var response = await RunCliAsync("deps", "check", broken, missing, encrypted, caller, healthy, healthy, table, $"dbo.{prefix}Absent");
            var data = response["data"]!;
            Assert.Equal("partial", response["meta"]!["completeness"]!.GetValue<string>());
            Assert.Equal(7, data["summary"]!["modulesTargeted"]!.GetValue<int>());
            Assert.Equal(4, data["summary"]!["modulesChecked"]!.GetValue<int>());
            Assert.Equal(3, data["summary"]!["modulesWithFindings"]!.GetValue<int>());
            Assert.Collection(data["skipped"]!.AsArray(),
                skip => Assert.Equal("NOT_SUPPORTED", skip!["code"]!.GetValue<string>()),
                skip => Assert.Equal("NOT_FOUND", skip!["code"]!.GetValue<string>()),
                skip => Assert.Equal("encrypted", skip!["code"]!.GetValue<string>()));
            var findings = data["findings"]!.AsArray();
            Assert.Contains(findings, f => f!["id"]!.GetValue<string>() == "deps-broken-reference"
                && f["target"]!["object"]!.GetValue<string>() == $"[dbo].[{prefix}Broken]");
            Assert.Contains(findings, f => f!["facts"]!["referencedEntity"]?.GetValue<string>() == prefix + "Absent"
                && f["id"]!.GetValue<string>() == "deps-unresolved-reference");
            Assert.Contains(findings, f => f!["id"]!.GetValue<string>() == "deps-caller-dependent"
                && f["facts"]!["candidateSchemas"]?[0]?.GetValue<string>() == "dbo");

            var filtered = await RunCliAsync("deps", "check", "--schema", "dbo", "--type", "view", "--name-like", prefix + "Healthy");
            Assert.Equal(1, filtered["data"]!["summary"]!["modulesChecked"]!.GetValue<int>());
            Assert.Empty(filtered["data"]!["findings"]!.AsArray());
        }
        finally
        {
            await session.ExecuteAsync($"DROP VIEW IF EXISTS {healthy}, {broken}", CancellationToken.None);
            await session.ExecuteAsync($"DROP PROCEDURE IF EXISTS {caller}, {callee}, {missing}, {encrypted}", CancellationToken.None);
            await session.ExecuteAsync($"DROP TABLE IF EXISTS {table}", CancellationToken.None);
        }
    }

    [DatabaseFact]
    public async Task DepsCheckUsesCatalogCollationForUnqualifiedCalls()
    {
        await using var session = await OpenSessionAsync();
        var prefix = "DepsCollation_" + Guid.NewGuid().ToString("N") + "_";
        var call = prefix + "callee";
        var callee = $"dbo.{prefix}Callee";
        var caller = $"dbo.{prefix}Caller";
        try
        {
            await session.ExecuteAsync($"CREATE PROCEDURE {callee} AS THROW 51000, 'Unexpected execution', 1", CancellationToken.None);
            await session.ExecuteAsync($"CREATE PROCEDURE {caller} AS EXEC {call}; EXEC sp_executesql N'SELECT 1'", CancellationToken.None);
            var matchingName = await session.ScalarAsync("""
                SELECT name FROM sys.all_objects
                WHERE object_id = OBJECT_ID(@callee) AND name = @call
                """, new Dictionary<string, object?> { ["@callee"] = callee, ["@call"] = call }, CancellationToken.None);
            var response = await RunCliAsync("deps", "check", caller);
            var findings = response["data"]!["findings"]!.AsArray();
            var callFinding = Assert.Single(findings, f => f!["facts"]!["referencedEntity"]?.GetValue<string>() == call);
            Assert.Equal(matchingName is null ? "deps-unresolved-reference" : "deps-caller-dependent",
                callFinding!["id"]!.GetValue<string>());
            Assert.DoesNotContain(findings, f => f!["facts"]!["referencedEntity"]?.GetValue<string>() == "sp_executesql");
        }
        finally
        {
            await session.ExecuteAsync($"DROP PROCEDURE IF EXISTS {caller}, {callee}", CancellationToken.None);
        }
    }

    [DatabaseFact]
    public async Task DepsCheckReportsBothViewColumnCountErrorsAndContinues()
    {
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        var prefix = "DepsColumns_" + Guid.NewGuid().ToString("N") + "_";
        var growTable = $"dbo.{prefix}Grow";
        var shrinkTable = $"dbo.{prefix}Shrink";
        var tooMany = $"dbo.{prefix}TooMany";
        var tooFew = $"dbo.{prefix}TooFew";
        var healthy = $"dbo.{prefix}Healthy";
        try
        {
            await session.ExecuteAsync($"CREATE TABLE {growTable} (a int); CREATE TABLE {shrinkTable} (a int, b int)", ct);
            await session.ExecuteAsync($"CREATE VIEW {tooMany} (a) AS SELECT * FROM {growTable}", ct);
            await session.ExecuteAsync($"CREATE VIEW {tooFew} (a,b) AS SELECT * FROM {shrinkTable}", ct);
            await session.ExecuteAsync($"CREATE VIEW {healthy} AS SELECT a FROM {growTable}", ct);
            await session.ExecuteAsync($"ALTER TABLE {growTable} ADD b int; ALTER TABLE {shrinkTable} DROP COLUMN b", ct);

            var response = await RunCliAsync("deps", "check", tooMany, tooFew, healthy);
            var data = response["data"]!;
            Assert.Equal("partial", response["meta"]!["completeness"]!.GetValue<string>());
            Assert.Equal(3, data["summary"]!["modulesChecked"]!.GetValue<int>());
            Assert.Equal(2, data["summary"]!["modulesWithFindings"]!.GetValue<int>());
            Assert.Empty(data["skipped"]!.AsArray());
            var findings = data["findings"]!.AsArray();
            Assert.Contains(findings, f => f!["id"]!.GetValue<string>() == "deps-broken-reference"
                && f["facts"]!["sqlErrorNumbers"]!.AsArray().Any(n => n!.GetValue<int>() == 8158));
            Assert.Contains(findings, f => f!["id"]!.GetValue<string>() == "deps-broken-reference"
                && f["facts"]!["sqlErrorNumbers"]!.AsArray().Any(n => n!.GetValue<int>() == 8159));
        }
        finally
        {
            await session.ExecuteAsync($"DROP VIEW IF EXISTS {tooMany}, {tooFew}, {healthy}", ct);
            await session.ExecuteAsync($"DROP TABLE IF EXISTS {growTable}, {shrinkTable}", ct);
        }
    }

    [DatabaseFact]
    public async Task DepsCheckScopesAndCachesCandidatesByCallingModuleSchema()
    {
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        var schema = "DepsScope_" + Guid.NewGuid().ToString("N");
        var callee = schema + "_Callee";
        var caller = schema + "_Caller";
        try
        {
            await session.ExecuteAsync($"CREATE SCHEMA {schema} AUTHORIZATION dbo", ct);
            await session.ExecuteAsync($"CREATE PROCEDURE {schema}.{callee} AS SELECT 42", ct);
            await session.ExecuteAsync($"CREATE PROCEDURE dbo.{caller} AS EXEC {callee}", ct);
            await session.ExecuteAsync($"CREATE PROCEDURE {schema}.{caller} AS EXEC {callee}", ct);

            var response = await RunCliAsync("deps", "check", $"dbo.{caller}", $"{schema}.{caller}");
            var findings = response["data"]!["findings"]!.AsArray();
            var unreachable = Assert.Single(findings, f => f!["target"]!["object"]!.GetValue<string>() == $"[dbo].[{caller}]");
            Assert.Equal("deps-unresolved-reference", unreachable!["id"]!.GetValue<string>());
            Assert.Null(unreachable["facts"]!["candidateSchemas"]);
            var reachable = Assert.Single(findings, f => f!["target"]!["object"]!.GetValue<string>() == $"[{schema}].[{caller}]");
            Assert.Equal("deps-caller-dependent", reachable!["id"]!.GetValue<string>());
            Assert.Equal(schema, Assert.Single(reachable["facts"]!["candidateSchemas"]!.AsArray())!.GetValue<string>());
        }
        finally
        {
            await session.ExecuteAsync($"DROP PROCEDURE IF EXISTS dbo.{caller}, {schema}.{caller}, {schema}.{callee}; DROP SCHEMA IF EXISTS {schema}", ct);
        }
    }

    [DatabaseFact]
    public async Task DepsCheckKeepsHiddenCandidateUnverifiedDespiteDatabaseViewDefinition()
    {
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        var user = "DepsReader_" + Guid.NewGuid().ToString("N");
        var callee = user + "_Callee";
        var caller = $"dbo.{user}_Caller";
        await session.ExecuteAsync("BEGIN TRANSACTION", ct);
        try
        {
            await session.ExecuteAsync($"CREATE PROCEDURE dbo.{callee} AS SELECT 42", ct);
            await session.ExecuteAsync($"CREATE PROCEDURE {caller} AS EXEC {callee}", ct);
            await session.ExecuteAsync($"""
                CREATE USER {user} WITHOUT LOGIN;
                GRANT VIEW DEFINITION TO {user};
                DENY VIEW DEFINITION ON OBJECT::dbo.{callee} TO {user};
                GRANT EXECUTE ON OBJECT::{caller} TO {user};
                EXECUTE AS USER = '{user}';
                """, ct);
            try
            {
                var visibility = await session.FirstRowAsync("""
                    SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') AS db_view,
                           OBJECT_ID(@callee) AS visible_callee
                    """, new Dictionary<string, object?> { ["@callee"] = $"dbo.{callee}" }, ct);
                Assert.Equal(1, visibility!.Int("db_view"));
                Assert.Null(visibility.Get("visible_callee"));
                Assert.Equal(42, await session.ScalarAsync($"EXEC {caller}", null, ct));

                var queries = await ReferenceCheckQueries.CreateAsync(session, ct);
                var resolved = await ObjectResolver.ResolveAsync(session, caller, ct);
                var module = await queries.FindAsync(resolved, ct);
                var result = new ReferenceCheckResult(session.Database);
                await DepsCheckCommand.InspectAsync(queries, module!, result, ct);
                var parsed = CommandTree.Build().Parse("deps check");
                var noRules = parsed.CommandResult.Command.Options.OfType<Option<bool>>().Single(o => o.Name == "--no-rules");
                var context = new CommandContext(parsed, "deps check");
                var response = Handler.Success(context, result.ToJson(context, noRules));

                var finding = Assert.Single(response["data"]!["findings"]!.AsArray());
                Assert.Equal("deps-caller-dependent", finding!["id"]!.GetValue<string>());
                Assert.Equal("unverified", finding["causalStatus"]!.GetValue<string>());
                Assert.Null(finding["facts"]!["candidateSchemas"]);
                Assert.Equal("partial", response["meta"]!["completeness"]!.GetValue<string>());
                Assert.Equal(1, response["data"]!["coverage"]!["referencedEntities"]!["byReason"]!["catalogVisibilityLimited"]!.GetValue<int>());
            }
            finally { await session.ExecuteAsync("REVERT", ct); }
        }
        finally { await session.ExecuteAsync("ROLLBACK TRANSACTION", ct); }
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

    [DatabaseFact]
    public async Task QueryStoreRegressed_WeightsExecutionsAtWindowBoundariesAndConvertsUnits()
    {
        // Query Store assigns interval timestamps itself. Supply fixed catalog rows and run the production aggregation in SQL Server.
        const string fixture = """
            DECLARE @history datetimeoffset = '2026-01-02T00:00:00+00:00',
                    @recent datetimeoffset = '2026-01-04T00:00:00+00:00';
            DECLARE @top int = 20, @min int = 2, @len int = 300;
            DECLARE @plans TABLE (plan_id bigint, query_id bigint);
            DECLARE @intervals TABLE (runtime_stats_interval_id bigint, start_time datetimeoffset);
            DECLARE @runtime TABLE (plan_id bigint, runtime_stats_interval_id bigint, count_executions bigint,
                                    avg_duration float, avg_query_max_used_memory float);
            DECLARE @queries TABLE (query_id bigint, object_id int, query_text_id bigint);
            DECLARE @texts TABLE (query_text_id bigint, query_sql_text nvarchar(max));

            INSERT @plans VALUES (1,7), (2,8), (3,9);
            INSERT @queries VALUES (7,0,7), (8,0,8), (9,0,9);
            INSERT @texts VALUES (7,N'Regressed'), (8,N'No history'), (9,N'Improved');
            INSERT @intervals VALUES (1,'2026-01-01T23:59:59+00:00'), (2,@history),
                                     (3,'2026-01-03T23:59:59+00:00'), (4,@recent),
                                     (5,'2026-01-05T00:00:00+00:00');
            -- Each row holds average duration in microseconds and average memory in 8-KB pages.
            INSERT @runtime VALUES (1,1,100,9000,10), (1,2,1,3000,5), (1,3,4,1000,1),
                                   (1,4,1,1000,2), (1,5,9,3000,4),
                                   (2,4,4,3000,4),
                                   (3,2,5,3000,4), (3,4,5,1000,2);
            """;

        await using var connection = new SqlConnection(Environment.GetEnvironmentVariable(TestConnection));
        await connection.OpenAsync();
        foreach (var (name, recentAverage, historyAverage, ratio, additionalTotal) in new[]
        {
            ("duration", 2.80m, 1.40m, 2.00m, 14.00m),
            ("memory", 30.40m, 14.40m, 2.11m, 160.00m),
        })
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = fixture + "\n" + QueryStoreSql.Regressed(Metric.All[name])
                .Replace("sys.query_store_runtime_stats_interval", "@intervals")
                .Replace("sys.query_store_runtime_stats", "@runtime")
                .Replace("sys.query_store_plan", "@plans")
                .Replace("sys.query_store_query_text", "@texts")
                .Replace("sys.query_store_query", "@queries");
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(7L, reader["query_id"]);
            Assert.Equal(10L, reader["recent_executions"]);
            Assert.Equal(5L, reader["history_executions"]);
            Assert.Equal(recentAverage, reader["recent_avg"]);
            Assert.Equal(historyAverage, reader["history_avg"]);
            Assert.Equal(ratio, reader["regression_ratio"]);
            Assert.Equal(additionalTotal, reader["additional_total"]);
            Assert.False(await reader.ReadAsync());
        }
    }

    [DatabaseFact]
    public async Task XeRead_IncludesSinceExcludesUntilAndLimitsNewestEvents()
    {
        var name = $"tsqlinspect_read_{Guid.NewGuid():N}";
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        var file = await XeFilePathAsync(session, name, ct);
        await session.ExecuteAsync($"""
            CREATE EVENT SESSION [{name}] ON SERVER
            ADD EVENT sqlserver.sql_batch_completed (WHERE ([sqlserver].[client_app_name] = N'{name}'))
            ADD TARGET package0.event_file (SET filename = N'{file.Replace("'", "''")}');
            """, ct);
        try
        {
            await session.ExecuteAsync($"ALTER EVENT SESSION [{name}] ON SERVER STATE = START", ct);
            var settings = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection))
            {
                ApplicationName = name,
                Pooling = false,
            };
            await using (var capture = new SqlConnection(settings.ConnectionString))
            {
                await capture.OpenAsync(ct);
                using var command = capture.CreateCommand();
                // Separate completion timestamps even on servers with coarse timer resolution.
                command.CommandText = "WAITFOR DELAY '00:00:00.025'; SELECT 1;";
                for (var i = 0; i < 5; i++) await command.ExecuteScalarAsync(ct);
            }
            // Stopping the session flushes the file target before the CLI reads it.
            await session.ExecuteAsync($"ALTER EVENT SESSION [{name}] ON SERVER STATE = STOP", ct);
            var rows = await session.RowsAsync("""
                SELECT CAST(event_data AS xml).value('(/event/@timestamp)[1]', 'datetimeoffset(7)') AS timestamp
                FROM sys.fn_xe_file_target_read_file(@file, NULL, NULL, NULL)
                WHERE object_name = 'sql_batch_completed'
                ORDER BY timestamp;
                """, new Dictionary<string, object?> { ["@file"] = file[..^4] + "*.xel" }, ct);
            var timestamps = rows.Select(row => Assert.IsType<DateTimeOffset>(row["timestamp"])).ToArray();
            Assert.Equal(5, timestamps.Length);
            Assert.Equal(5, timestamps.Distinct().Count());

            static string Boundary(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(9)).ToString("O", CultureInfo.InvariantCulture);
            static DateTimeOffset EventTime(JsonNode? node) => DateTimeOffset.Parse(node!["timestamp"]!.GetValue<string>(), CultureInfo.InvariantCulture);

            string[] args = ["xe", "read", name, "--target", "event_file", "--event", "sql_batch_completed",
                "--since", Boundary(timestamps[1]), "--until", Boundary(timestamps[4])];
            var all = await RunCliAsync([.. args, "--top", "0"]);
            Assert.Equal(3, all["data"]!["matched"]!.GetValue<int>());
            Assert.Equal(new[] { timestamps[3], timestamps[2], timestamps[1] }, all["data"]!["events"]!.AsArray().Select(EventTime));
            Assert.False(all["meta"]!["truncated"]!.GetValue<bool>());

            var limited = await RunCliAsync([.. args, "--top", "1"]);
            Assert.Equal(timestamps[3], EventTime(Assert.Single(limited["data"]!["events"]!.AsArray())));
            Assert.Equal(1, limited["meta"]!["returnedCount"]!.GetValue<int>());
            Assert.True(limited["meta"]!["truncated"]!.GetValue<bool>());
        }
        finally { await session.ExecuteAsync($"DROP EVENT SESSION [{name}] ON SERVER", ct); }
    }

    [DatabaseFact]
    public async Task XeDeadlocks_FallsBackOnlyWhenTheTargetIsAutomatic()
    {
        var name = $"tsqlinspect_deadlocks_{Guid.NewGuid():N}";
        var login = name + "_reader";
        var password = $"Aa1!{Guid.NewGuid():N}";
        await using var session = await OpenSessionAsync();
        var ct = CancellationToken.None;
        await session.ExecuteAsync("USE master", ct);
        var file = await XeFilePathAsync(session, name, ct);
        await session.ExecuteAsync($"""
            CREATE EVENT SESSION [{name}] ON SERVER
            ADD EVENT sqlserver.xml_deadlock_report
            ADD TARGET package0.event_file (SET filename = N'{file.Replace("'", "''")}'),
            ADD TARGET package0.ring_buffer;
            """, ct);
        try
        {
            await session.ExecuteAsync($"ALTER EVENT SESSION [{name}] ON SERVER STATE = START", ct);
            var permission = session.MajorVersion >= 16 ? "VIEW SERVER PERFORMANCE STATE" : "VIEW SERVER STATE";
            // Keep session metadata and the ring buffer readable while forcing just the file read to fail.
            await session.ExecuteAsync($"""
                CREATE LOGIN [{login}] WITH PASSWORD = N'{password}';
                CREATE USER [{login}] FOR LOGIN [{login}];
                GRANT {permission} TO [{login}];
                DENY SELECT ON sys.fn_xe_file_target_read_file TO [{login}];
                """, ct);
            var reader = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnection))
            {
                InitialCatalog = "master",
                IntegratedSecurity = false,
                UserID = login,
                Password = password,
            };

            var automatic = await RunCliAsync(reader, 0, "xe", "deadlocks", "--session", name);
            Assert.Equal("ring_buffer", automatic["data"]!["target"]!.GetValue<string>());
            Assert.Contains(automatic["meta"]!["warnings"]!.AsArray(), warning =>
                warning!.GetValue<string>().Contains("fell back to the ring_buffer target", StringComparison.Ordinal));

            foreach (var (option, value) in new[] { ("--target", "event_file"), ("--file", file[..^4] + "*.xel") })
            {
                var failed = await RunCliAsync(reader, ErrorCodes.ExitCodeFor(ErrorCodes.SqlError),
                    "xe", "deadlocks", "--session", name, option, value);
                Assert.False(failed["ok"]!.GetValue<bool>());
                Assert.Equal(ErrorCodes.SqlError, failed["error"]!["code"]!.GetValue<string>());
                Assert.Contains(failed["error"]!["details"]!.AsArray(), error => error!["number"]!.GetValue<int>() == 229);
            }
        }
        finally
        {
            await session.ExecuteAsync($"""
                DROP EVENT SESSION [{name}] ON SERVER;
                DROP USER IF EXISTS [{login}];
                IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];
                """, ct);
        }
    }

    private static async Task<string> XeFilePathAsync(SqlSession session, string name, CancellationToken ct)
    {
        var errorLog = Assert.IsType<string>(await session.ScalarAsync("SELECT CAST(SERVERPROPERTY('ErrorLogFileName') AS nvarchar(4000))", null, ct));
        var separator = errorLog.LastIndexOfAny(['/', '\\']);
        Assert.True(separator >= 0, errorLog);
        return errorLog[..(separator + 1)] + name + ".xel";
    }
}
