using System.CommandLine;
using System.Text.Json.Nodes;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Output;

namespace TsqlInspect.Features.RingBuffers;

/// <summary>sys.dm_os_ring_buffers: in-memory diagnostic records (CPU, memory, exceptions, connectivity, security errors).</summary>
public static class RingBufferCommands
{
    private const string Prefix = "RING_BUFFER_";

    /// <summary>Ring buffer timestamps are ms ticks since startup; this converts them to datetimeoffset (server clock).</summary>
    private const string EventTime = "DATEADD(second, -CAST((@ms_ticks - rb.[timestamp]) / 1000 AS int), SYSDATETIMEOFFSET())";

    public static readonly (string Type, string Meaning)[] KnownTypes =
    [
        ("RING_BUFFER_SCHEDULER_MONITOR", "CPU utilization per minute (SQL process / idle) — also `sys run cpu-history`."),
        ("RING_BUFFER_RESOURCE_MONITOR", "Memory pressure notifications — also `sys run memory-pressure`."),
        ("RING_BUFFER_MEMORY_BROKER", "Memory broker shrink/grow notifications per clerk."),
        ("RING_BUFFER_EXCEPTION", "Recent exceptions raised inside the engine (error numbers)."),
        ("RING_BUFFER_CONNECTIVITY", "Connection errors and timings (login timeouts, TDS errors, killed connections)."),
        ("RING_BUFFER_SECURITY_ERROR", "Security API errors (failed logins at the OS level, Kerberos/SSPI issues)."),
        ("RING_BUFFER_SCHEDULER", "Scheduler operations (context switches); very verbose."),
        ("RING_BUFFER_XE_LOG", "Extended Events engine log."),
        ("RING_BUFFER_HOBT_SCHEMAMGR", "Metadata cache (HoBt) changes."),
    ];

    public static Command Create()
    {
        var group = new Command("ringbuffer", "Ring buffers (sys.dm_os_ring_buffers): list buffer types and read their XML records as JSON (CPU history, memory pressure, exceptions, connectivity, security errors).")
        {
            CreateList(),
            CreateRead(),
        };
        group.Aliases.Add("rb");
        return group;
    }

    private static DocumentedCommand CreateList()
    {
        var cmd = new DocumentedCommand("list", "Ring buffer types present on the server with record counts and the oldest/newest record time.");
        cmd.Doc(new CommandDoc
        {
            Output = "{ringBuffers:[{ring_buffer_type, record_count, oldest, newest, meaning}]}",
            Examples = ["tsqlinspect ringbuffer list"],
            Notes = ["Ring buffers are in memory only: they are cleared at restart and keep a limited number of recent records."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var rs = await s.QueryAsync($"""
                DECLARE @ms_ticks bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);
                SELECT rb.ring_buffer_type, COUNT(*) AS record_count,
                       DATEADD(second, -CAST((@ms_ticks - MIN(rb.[timestamp])) / 1000 AS int), SYSDATETIMEOFFSET()) AS oldest,
                       DATEADD(second, -CAST((@ms_ticks - MAX(rb.[timestamp])) / 1000 AS int), SYSDATETIMEOFFSET()) AS newest
                FROM sys.dm_os_ring_buffers rb
                GROUP BY rb.ring_buffer_type
                ORDER BY rb.ring_buffer_type;
                """, null, ct, ctx.RowLimit);
            ctx.RowCount = rs.Rows.Count;
            ctx.TotalCount = rs.TotalRows;
            var rows = ctx.RowsToJson(rs, "ringBuffers");
            foreach (var row in rows.OfType<JsonObject>())
            {
                var type = row["ring_buffer_type"]?.GetValue<string>();
                var meaning = KnownTypes.FirstOrDefault(k => k.Type == type).Meaning;
                if (meaning is not null) row["meaning"] = meaning;
            }
            return new JsonObject { ["ringBuffers"] = rows };
        });
        return cmd;
    }

    private static DocumentedCommand CreateRead()
    {
        var type = new Argument<string>("type") { Description = "Ring buffer type; case-insensitive and the RING_BUFFER_ prefix is optional, e.g. scheduler_monitor, RING_BUFFER_EXCEPTION." };
        var top = new Option<int>("--top") { Description = "Maximum records (newest first).", DefaultValueFactory = _ => 50 }.Min(0);
        var since = CliOptions.Time("--since", "Only records newer than this: ISO date/time or relative (30m, 6h, 1d).");
        var raw = new Option<bool>("--raw") { Description = "Return each record as XML text instead of converting it to JSON." };
        var cmd = new DocumentedCommand("read", "Read records of one ring buffer type, newest first, with the record XML converted to JSON (attributes and child elements become properties).")
        {
            type, top, since, raw,
        };
        cmd.Doc(new CommandDoc
        {
            Output = "{type, records:[{timestamp, ticks, record:{id, type, time, <element>: value | {...}} | \"<xml>\"}]}",
            Examples =
            [
                "tsqlinspect ringbuffer read scheduler_monitor --top 10",
                "tsqlinspect ringbuffer read RING_BUFFER_EXCEPTION --since 1h",
                "tsqlinspect ringbuffer read connectivity --raw --top 5",
            ],
            Notes = [.. KnownTypes.Select(k => $"{k.Type}: {k.Meaning}")],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteReadAsync(
            ctx,
            ctx.Get(type),
            Math.Max(1, ctx.Get(top)),
            ctx.Get(since)?.Resolve(DateTimeOffset.UtcNow),
            ctx.Get(raw),
            ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteReadAsync(
        CommandContext ctx,
        string rawType,
        int max,
        DateTimeOffset? from,
        bool asRaw,
        CancellationToken ct)
    {
        var input = rawType.Trim().ToUpperInvariant();
        var full = input.StartsWith(Prefix, StringComparison.Ordinal) ? input : Prefix + input;

        await using var s = await ctx.OpenAsync(ct);
        var resolvedType = await ResolveRingBufferTypeAsync(s, rawType, input, full, ct);

        var rs = await s.QueryAsync($"""
            DECLARE @ms_ticks bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);
            SELECT TOP ({max + 1}) {EventTime} AS event_time, rb.[timestamp] AS ticks, CAST(rb.record AS nvarchar(max)) AS record
            FROM sys.dm_os_ring_buffers rb
            WHERE rb.ring_buffer_type = @type AND (@from IS NULL OR {EventTime} >= @from)
            ORDER BY rb.[timestamp] DESC;
            """, new Dictionary<string, object?> { ["@type"] = full, ["@from"] = from }, ct, max);
        if (rs.Truncated) ctx.MarkTruncated($"records: returned {rs.Rows.Count}, more are available (use --top or --since)");
        ctx.RowCount = rs.Rows.Count;
        if (!rs.Truncated) ctx.TotalCount = rs.TotalRows;

        return new JsonObject
        {
            ["type"] = resolvedType,
            ["records"] = Json.Array(rs.Rows.Select(r => (JsonNode?)new JsonObject
            {
                ["timestamp"] = ctx.Value(r.Get("event_time")),
                ["ticks"] = ctx.Value(r.Get("ticks")),
                ["record"] = r.Str("record") is { } xml ? asRaw ? JsonValue.Create(ctx.Truncate(xml)) : XmlJson.Parse(xml, ctx.Truncate) : null,
            })),
        };
    }

    private static async Task<string> ResolveRingBufferTypeAsync(
        SqlSession s,
        string rawType,
        string input,
        string full,
        CancellationToken ct)
    {
        var types = (await s.RowsAsync("SELECT DISTINCT ring_buffer_type FROM sys.dm_os_ring_buffers", null, ct))
            .Select(r => r.Str("ring_buffer_type")!).ToList();
        var match = types.FirstOrDefault(t => t.Equals(full, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        var stem = input.Replace(Prefix, "");
        var similar = types.Where(t => t.Contains(stem, StringComparison.OrdinalIgnoreCase)).ToList();
        throw CliException.NotFound(
            $"Ring buffer type '{rawType}' has no records on this server.",
            "Use `tsqlinspect ringbuffer list` for the available types.",
            new JsonObject { ["candidates"] = Json.Strings(similar.Count > 0 ? similar : types.Order()) });
    }
}
