using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Output;

namespace TsqlInspect.Features.ExtendedEvents;

/// <summary>A defined XE session with its targets.</summary>
public sealed record XeSessionInfo(string Name, bool IsRunning, List<XeTargetInfo> Targets);

/// <summary>A target: name (ring_buffer, event_file, ...), configured file name, and the current file / data when running.</summary>
public sealed record XeTargetInfo(string Name, string? ConfiguredFile, string? CurrentFile);

/// <summary>Result of reading a session target.</summary>
public sealed record XeReadResult(string Target, string Source, List<XeEvent> Events, int Matched, bool MoreAvailable);

/// <summary>Reads Extended Events sessions and targets (server scope, or database scope on Azure SQL Database).</summary>
public static class XeReader
{
    public static async Task<bool> IsDatabaseScopedAsync(SqlSession s, CancellationToken ct) =>
        Convert.ToInt32(await s.ScalarAsync("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", null, ct) ?? 0, CultureInfo.InvariantCulture) == 5;

    /// <summary>Rewrites server-scoped XE catalog/DMV names for Azure SQL Database.</summary>
    public static string Scope(string sql, bool databaseScoped) => !databaseScoped ? sql : sql
        .Replace("sys.server_event_session", "sys.database_event_session")
        .Replace("sys.dm_xe_session", "sys.dm_xe_database_session");

    public const string SessionsSql = """
        SELECT s.event_session_id, s.name, CAST(CASE WHEN x.address IS NULL THEN 0 ELSE 1 END AS bit) AS is_running,
               s.startup_state, x.create_time AS started_at,
               STUFF((SELECT N',' + e.package + N'.' + e.name FROM sys.server_event_session_events e
                      WHERE e.event_session_id = s.event_session_id ORDER BY e.name
                      FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'') AS events
        FROM sys.server_event_sessions s
        LEFT JOIN sys.dm_xe_sessions x ON x.name = s.name
        ORDER BY s.name;
        """;

    public const string TargetsSql = """
        SELECT s.name AS session_name, t.name AS target_name,
               (SELECT CAST(f.value AS nvarchar(4000)) FROM sys.server_event_session_fields f
                WHERE f.event_session_id = t.event_session_id AND f.object_id = t.target_id AND f.name = N'filename') AS configured_file,
               (SELECT CAST(f.value AS nvarchar(100)) FROM sys.server_event_session_fields f
                WHERE f.event_session_id = t.event_session_id AND f.object_id = t.target_id AND f.name IN (N'max_memory', N'max_file_size')) AS size_setting,
               CASE WHEN t.name = N'event_file' THEN CAST(xt.target_data AS xml).value('(EventFileTarget/File/@name)[1]', 'nvarchar(4000)') END AS current_file,
               xt.execution_count, xt.execution_duration_ms
        FROM sys.server_event_session_targets t
        JOIN sys.server_event_sessions s ON s.event_session_id = t.event_session_id
        LEFT JOIN sys.dm_xe_sessions x ON x.name = s.name
        LEFT JOIN sys.dm_xe_session_targets xt ON xt.event_session_address = x.address AND xt.target_name = t.name
        WHERE (@session IS NULL OR s.name = @session)
        ORDER BY s.name, t.name;
        """;

    public static async Task<XeSessionInfo> FindSessionAsync(SqlSession s, string name, bool dbScoped, CancellationToken ct)
    {
        var sessions = await s.RowsAsync(Scope(SessionsSql, dbScoped), null, ct);
        var row = sessions.FirstOrDefault(r => string.Equals(r.Str("name"), name, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            var all = sessions.Select(r => r.Str("name")!).ToList();
            var similar = all.Where(n => n.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(n, StringComparison.OrdinalIgnoreCase)).ToList();
            throw CliException.NotFound($"Extended Events session '{name}' was not found.", "Use `tsqlinspect xe sessions` to list sessions.",
                new JsonObject { ["candidates"] = Json.Strings(similar.Count > 0 ? similar : all) });
        }
        var targets = await s.RowsAsync(Scope(TargetsSql, dbScoped), new Dictionary<string, object?> { ["@session"] = row.Str("name") }, ct);
        return new XeSessionInfo(row.Str("name")!, row.Bool("is_running"),
            [.. targets.Select(t => new XeTargetInfo(t.Str("target_name")!, t.Str("configured_file"), t.Str("current_file")))]);
    }

    /// <summary>
    /// Reads events from a session target. <paramref name="target"/>: auto (ring_buffer when running and present, else event_file),
    /// ring_buffer or event_file. <paramref name="file"/> overrides the event_file path pattern.
    /// </summary>
    public static async Task<XeReadResult> ReadAsync(SqlSession s, XeSessionInfo session, string target, string? file, XeFilter filter, int top,
        bool dbScoped, CancellationToken ct)
    {
        var (source, pattern) = SelectTarget(session, target, file);
        return source == "ring_buffer"
            ? await ReadRingBufferAsync(s, session, filter, top, dbScoped, ct)
            : await ReadFileAsync(s, pattern!, filter, top, ct);
    }

    internal static (string Source, string? Pattern) SelectTarget(XeSessionInfo session, string target, string? file)
    {
        var hasRing = session.IsRunning && session.Targets.Any(t => t.Name == "ring_buffer");
        var fileTarget = session.Targets.FirstOrDefault(t => t.Name == "event_file");
        var chosen = target switch
        {
            "auto" => file is not null ? "event_file" : hasRing ? "ring_buffer" : fileTarget is not null ? "event_file" : null,
            _ => target,
        };
        switch (chosen)
        {
            case "ring_buffer":
                if (!hasRing)
                {
                    throw new CliException(ErrorCodes.NotSupported, $"Session '{session.Name}' has no running ring_buffer target.",
                        session.IsRunning ? "Use --target event_file." : "The session is stopped: ring_buffer data exists only while it runs. Use --target event_file if it has one.");
                }
                return ("ring_buffer", null);
            case "event_file":
                var pattern = file ?? (fileTarget?.CurrentFile ?? fileTarget?.ConfiguredFile) switch
                {
                    { } f => XeEventParser.FilePattern(f),
                    null => throw new CliException(ErrorCodes.NotSupported, $"Session '{session.Name}' has no event_file target.", "Use --target ring_buffer, or pass --file <path*.xel>."),
                };
                return ("event_file", pattern);
            default:
                throw new CliException(ErrorCodes.NotSupported, $"Session '{session.Name}' has no readable target (ring_buffer or event_file).",
                    $"Targets: {string.Join(", ", session.Targets.Select(t => t.Name))}.");
        }
    }

    private static async Task<XeReadResult> ReadRingBufferAsync(SqlSession s, XeSessionInfo session, XeFilter filter, int top, bool dbScoped, CancellationToken ct)
    {
        var data = await s.ScalarAsync(Scope("""
            SELECT CAST(t.target_data AS nvarchar(max))
            FROM sys.dm_xe_session_targets t
            JOIN sys.dm_xe_sessions x ON x.address = t.event_session_address
            WHERE x.name = @session AND t.target_name = N'ring_buffer'
            """, dbScoped), new Dictionary<string, object?> { ["@session"] = session.Name }, ct) as string;
        var all = string.IsNullOrEmpty(data) ? [] : XeEventParser.ParseRingBuffer(data);
        var (events, matched) = XeEventParser.Select(all, filter, top);
        return new XeReadResult("ring_buffer", $"{session.Name} ring_buffer ({all.Count} events in buffer)", events, matched, matched > events.Count);
    }

    private static async Task<XeReadResult> ReadFileAsync(SqlSession s, string pattern, XeFilter filter, int top, CancellationToken ct)
    {
        // timestamp_utc (SQL Server 2017+) lets the server filter and sort; older versions are filtered here.
        var serverSide = s.MajorVersion >= 14;
        var p = new Dictionary<string, object?> { ["@path"] = pattern };
        var where = new List<string>();
        if (filter.Events.Count > 0)
        {
            var names = filter.Events.Select((e, i) => { p[$"@e{i}"] = e; return $"@e{i}"; });
            where.Add($"f.object_name IN ({string.Join(", ", names)})");
        }
        if (filter.Contains is { Length: > 0 } c)
        {
            p["@contains"] = c;
            where.Add("CHARINDEX(@contains, CAST(f.event_data AS nvarchar(max))) > 0");
        }
        var sql = "SELECT " + (serverSide && top > 0 ? $"TOP ({top + 1}) " : "") + "CAST(f.event_data AS nvarchar(max)) AS event_data FROM sys.fn_xe_file_target_read_file(@path, NULL, NULL, NULL) f";
        if (serverSide)
        {
            if (filter.From is { } from) { p["@from"] = from; where.Add("CONVERT(datetime2(7), f.timestamp_utc) >= CONVERT(datetime2(7), SWITCHOFFSET(@from, '+00:00'))"); }
            if (filter.To is { } to) { p["@to"] = to; where.Add("CONVERT(datetime2(7), f.timestamp_utc) < CONVERT(datetime2(7), SWITCHOFFSET(@to, '+00:00'))"); }
        }
        if (where.Count > 0) sql += " WHERE " + string.Join(" AND ", where);
        if (serverSide) sql += " ORDER BY CONVERT(datetime2(7), f.timestamp_utc) DESC";

        ResultSet rs;
        try
        {
            rs = await s.QueryAsync(sql, p, ct);
        }
        catch (SqlException ex)
        {
            throw new CliException(ErrorCodes.SqlError, ex.Message,
                $"Could not read event files '{pattern}'. Check that the path exists on the SQL Server machine and the service account can read it, or pass --file <path*.xel>.",
                Handler.SqlErrors(ex), ex);
        }
        var parsed = rs.Rows.Select(r => r.Str("event_data")).OfType<string>().Select(XeEventParser.ParseEvent).OfType<XeEvent>();
        var (events, matched) = XeEventParser.Select(parsed, filter, top);
        return new XeReadResult("event_file", pattern, events, matched, matched > events.Count);
    }
}
