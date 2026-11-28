using System.CommandLine;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;

namespace TsqlInspect.Features.Connect;

public static class ConnectCommands
{
    public static Command Create()
    {
        var group = new Command("connect", "Connection utilities.");

        var test = new DocumentedCommand("test", "Verify the connection and report server version, edition, current database, login, compatibility level and diagnostic capabilities.")
            .Doc(new CommandDoc
            {
                Output = "{serverName, productVersion, productLevel, edition, engineEdition, version, database, compatibilityLevel, login, user, isSysadmin, collation, queryStoreSupported, capabilities:{queryStore, planCache, dmvServerState, dmvDatabaseState, extendedEvents, metadataVisibility}}",
                Examples =
                [
                    "tsqlinspect connect test -S localhost -E -C",
                    "tsqlinspect connect test -S sql01,1433 -d Sales -U app_reader -P <password>",
                ],
                Notes =
                [
                    "Each capability reports status: available | disabled | unsupported | limited | permissionDenied | unknown, plus reason and requiredPermission when unavailable.",
                ],
            })
            .Handle(async (ctx, ct) =>
            {
                await using var s = await ctx.OpenAsync(ct);
                var r = (await s.FirstRowAsync("""
                    SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS serverName,
                           CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS productVersion,
                           CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(128)) AS productLevel,
                           CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition,
                           CAST(SERVERPROPERTY('EngineEdition') AS int) AS engineEdition,
                           @@VERSION AS version,
                           DB_NAME() AS [database],
                           (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()) AS compatibilityLevel,
                           SUSER_SNAME() AS login,
                           USER_NAME() AS [user],
                           IS_SRVROLEMEMBER('sysadmin') AS isSysadmin,
                           CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS collation,
                           HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') AS hasViewServerState,
                           HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE') AS hasViewDatabaseState,
                           HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') AS hasViewAnyDefinition,
                           HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') AS hasViewDefinition
                    """, null, ct))!;
                var o = ctx.RowToJson(r);
                var isSysadmin = r.IntN("isSysadmin") == 1;
                var hasServerState = isSysadmin || r.IntN("hasViewServerState") == 1;
                var hasDbState = isSysadmin || r.IntN("hasViewDatabaseState") == 1;
                var hasDefinition = isSysadmin || r.IntN("hasViewAnyDefinition") == 1 || r.IntN("hasViewDefinition") == 1;
                o.Remove("hasViewServerState");
                o.Remove("hasViewDatabaseState");
                o.Remove("hasViewAnyDefinition");
                o.Remove("hasViewDefinition");

                o["queryStoreSupported"] = s.MajorVersion >= 13;
                o["capabilities"] = await ProbeCapabilitiesAsync(s, hasServerState, hasDbState, hasDefinition, ct);
                return o;
            });

        group.Add(test);
        return group;
    }

    private static async Task<JsonObject> ProbeCapabilitiesAsync(
        SqlSession s,
        bool hasServerState,
        bool hasDbState,
        bool hasDefinition,
        CancellationToken ct)
    {
        var queryStore = await ProbeQueryStoreAsync(s, ct);
        var planCache = await ProbeViewAsync(s, "SELECT TOP (1) 1 FROM sys.dm_exec_query_stats",
            s.MajorVersion >= 16 ? "VIEW SERVER PERFORMANCE STATE (or VIEW SERVER STATE)" : "VIEW SERVER STATE", ct);
        var xe = await ProbeViewAsync(s, "SELECT TOP (1) 1 FROM sys.dm_xe_sessions",
            s.MajorVersion >= 16 ? "VIEW SERVER PERFORMANCE STATE (or VIEW SERVER STATE)" : "VIEW SERVER STATE", ct);

        var serverStateAvailable = hasServerState || planCache["status"]?.GetValue<string>() == "available";
        return new JsonObject
        {
            ["queryStore"] = queryStore,
            ["planCache"] = planCache,
            ["dmvServerState"] = serverStateAvailable
                ? Capability("available")
                : Capability("permissionDenied", "Missing server-level DMV permission.",
                    s.MajorVersion >= 16 ? "VIEW SERVER PERFORMANCE STATE or VIEW SERVER STATE" : "VIEW SERVER STATE"),
            ["dmvDatabaseState"] = hasDbState
                ? Capability("available")
                : Capability("permissionDenied", "Missing database-level DMV permission.", "VIEW DATABASE STATE"),
            ["extendedEvents"] = xe,
            ["metadataVisibility"] = hasDefinition
                ? Capability("available")
                : Capability("limited", "VIEW DEFINITION is not granted at server or database scope; catalog views may omit objects.", "VIEW DEFINITION"),
        };
    }

    private static async Task<JsonObject> ProbeQueryStoreAsync(SqlSession s, CancellationToken ct)
    {
        if (s.MajorVersion > 0 && s.MajorVersion < 13)
            return Capability("unsupported", "Query Store requires SQL Server 2016 or later.");
        try
        {
            var row = await s.FirstRowAsync("SELECT actual_state_desc, readonly_reason FROM sys.database_query_store_options", null, ct);
            var state = row?.Str("actual_state_desc");
            if (state is null or "OFF" or "ERROR")
                return Capability("disabled", $"Query Store state is {state ?? "OFF"} in '{s.Database}'.");
            var cap = Capability("available");
            cap["state"] = state;
            if (state == "READ_ONLY" && row?.Get("readonly_reason") is { } reason)
                cap["readonlyReason"] = Output.Json.From(reason);
            return cap;
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return Capability("unsupported", "sys.database_query_store_options is not available on this server.");
        }
        catch (SqlException ex) when (ex.Number is 229 or 297 or 300)
        {
            return Capability("permissionDenied", ex.Message, "VIEW DATABASE STATE");
        }
        catch (SqlException ex)
        {
            return Capability("unknown", ex.Message);
        }
    }

    private static async Task<JsonObject> ProbeViewAsync(SqlSession s, string sql, string requiredPermission, CancellationToken ct)
    {
        try
        {
            await s.ScalarAsync(sql, null, ct);
            return Capability("available");
        }
        catch (SqlException ex) when (ex.Number is 229 or 297 or 300)
        {
            return Capability("permissionDenied", ex.Message, requiredPermission);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return Capability("unsupported", ex.Message);
        }
        catch (SqlException ex)
        {
            return Capability("unknown", ex.Message);
        }
    }

    private static JsonObject Capability(string status, string? reason = null, string? requiredPermission = null)
    {
        var o = new JsonObject { ["status"] = status };
        if (reason is not null) o["reason"] = reason;
        if (requiredPermission is not null) o["requiredPermission"] = requiredPermission;
        return o;
    }
}
