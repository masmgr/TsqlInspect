using System.CommandLine;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Output;

namespace TsqlInspect.Features.ExtendedEvents;

public static class XeCommands
{
    private const string SystemHealth = "system_health";

    public static Command Create()
    {
        var group = new Command("xe", "Extended Events: list sessions and targets, read events from ring_buffer / event_file targets, deadlock graphs and a system_health summary.")
        {
            CreateSessions(),
            CreateRead(),
            CreateDeadlocks(),
            CreateHealth(),
        };
        return group;
    }

    private static DocumentedCommand CreateSessions()
    {
        var cmd = new DocumentedCommand("sessions", "Extended Events sessions defined on the server (or database on Azure SQL Database): running state, startup state, events and targets with file paths.");
        cmd.Doc(new CommandDoc
        {
            Output = "{scope: server|database, sessions:[{name, isRunning, startupState, startedAt, events:[package.event], targets:[{name, configuredFile, currentFile, sizeSetting, executionCount}]}]}",
            Examples = ["tsqlinspect xe sessions"],
            Notes = ["Read a session with `tsqlinspect xe read <name>`. system_health (always on) holds deadlocks, severe errors, long waits and sp_server_diagnostics results."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            await using var s = await ctx.OpenAsync(ct);
            var db = await XeReader.IsDatabaseScopedAsync(s, ct);
            var sessions = await s.RowsAsync(XeReader.Scope(XeReader.SessionsSql, db), null, ct);
            var targets = await s.RowsAsync(XeReader.Scope(XeReader.TargetsSql, db), new Dictionary<string, object?> { ["@session"] = null }, ct);
            var list = ctx.Limit(sessions, "sessions");
            ctx.TotalCount = sessions.Count;
            ctx.RowCount = list.Count;
            return new JsonObject
            {
                ["scope"] = db ? "database" : "server",
                ["sessions"] = Json.Array(list.Select(r => (JsonNode?)new JsonObject
                {
                    ["name"] = r.Str("name"),
                    ["isRunning"] = r.Bool("is_running"),
                    ["startupState"] = r.Bool("startup_state"),
                    ["startedAt"] = ctx.Value(r.Get("started_at")),
                    ["events"] = Json.Strings((r.Str("events") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)),
                    ["targets"] = Json.Array(targets.Where(t => t.Str("session_name") == r.Str("name")).Select(t => (JsonNode?)new JsonObject
                    {
                        ["name"] = t.Str("target_name"),
                        ["configuredFile"] = t.Str("configured_file"),
                        ["currentFile"] = t.Str("current_file"),
                        ["sizeSetting"] = t.Str("size_setting"),
                        ["executionCount"] = ctx.Value(t.Get("execution_count")),
                    })),
                })),
            };
        });
        return cmd;
    }

    /// <summary>--target / --file / --since / --until options shared by the reading commands.</summary>
    private sealed class SourceOptions(string defaultSince = "24h")
    {
        public Option<string> Target { get; } = new Option<string>("--target")
        {
            Description = "Target to read. auto = ring_buffer when the session runs with one, otherwise event_file (deadlocks/health prefer event_file: longer history).",
            DefaultValueFactory = _ => "auto",
        }.AcceptOnlyFromAmong("auto", "ring_buffer", "event_file");
        public Option<string?> File { get; } = new("--file") { Description = "event_file path or pattern on the server, e.g. D:\\xe\\mysession*.xel (default: derived from the session definition)." };
        public TimeWindow Window { get; } = new(defaultSince);

        public void AddTo(Command c)
        {
            c.Add(Target);
            c.Add(File);
            Window.AddTo(c);
        }
    }

    private static DocumentedCommand CreateRead()
    {
        var session = new Argument<string>("session") { Description = "Session name (see `tsqlinspect xe sessions`), e.g. system_health." };
        var events = CliOptions.List("--event", "Only these event names (repeatable or comma separated), e.g. error_reported, xml_deadlock_report, sql_batch_completed.");
        var search = new Option<string?>("--search") { Description = "Only events whose XML contains this text (e.g. a database or object name)." };
        var top = new Option<int>("--top") { Description = "Maximum events (newest first). 0 = all in the window.", DefaultValueFactory = _ => 100 }.Min(0);
        var src = new SourceOptions();
        var cmd = new DocumentedCommand("read", "Read events from an Extended Events session target (ring_buffer or event_file) as JSON: name, timestamp (UTC), data fields and actions.")
        {
            session, events, search, top,
        };
        src.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{session, target, source, window:{since, until}, matched, events:[{name, package, timestamp, data:{field: value | {value, text}}, actions?:{name: value}}]}",
            Examples =
            [
                "tsqlinspect xe read system_health --event error_reported --since 7d",
                "tsqlinspect xe read system_health --target event_file --event wait_info --top 20",
                "tsqlinspect xe read my_trace --event sql_batch_completed --search Orders --since 30m",
                "tsqlinspect xe read my_trace --file D:\\xe\\my_trace*.xel --since 2026-11-27T09:00 --until 2026-11-27T10:00",
            ],
            Notes =
            [
                "Timestamps are UTC. Map values (wait_type, state, ...) are returned as {value, text}. XML values (deadlock graphs) are XML text: use --max-chars to shorten or `tsqlinspect xe deadlocks` for a parsed form.",
                "event_file filtering by time and ordering happen on the server on SQL Server 2017+; older versions read the whole file.",
                "Needs VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE on 2022+).",
            ],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var (from, to) = src.Window.Resolve(ctx);
            var names = (ctx.Get(events) ?? []).ToList();
            var filter = new XeFilter(names, from, to, ctx.Get(search));
            var max = ctx.Get(top);

            await using var s = await ctx.OpenAsync(ct);
            var db = await XeReader.IsDatabaseScopedAsync(s, ct);
            var info = await XeReader.FindSessionAsync(s, ctx.Get(session), db, ct);
            var r = await XeReader.ReadAsync(s, info, ctx.Get(src.Target), ctx.Get(src.File), filter, max, db, ct);
            if (r.MoreAvailable) ctx.MarkTruncated($"events: returned {r.Events.Count}, more match (use --top, --since or --event)");
            if (!info.IsRunning) ctx.Warn($"Session '{info.Name}' is not running; only previously written event files can be read.");
            ctx.RowCount = r.Events.Count;
            return new JsonObject
            {
                ["session"] = info.Name,
                ["target"] = r.Target,
                ["source"] = r.Source,
                ["window"] = TimeWindow.ToJson(ctx, from, to),
                ["matched"] = r.Matched,
                ["events"] = Json.Array(r.Events.Select(e => (JsonNode?)XeEventParser.ToJson(e, ctx.Truncate))),
            };
        });
        return cmd;
    }

    /// <summary>Reads a session preferring event_file (longer history than ring_buffer) unless --target says otherwise.</summary>
    private static async Task<(XeSessionInfo Info, XeReadResult Result)> ReadPreferFileAsync(CommandContext ctx, SqlSession s, string sessionName,
        SourceOptions src, XeFilter filter, int top, CancellationToken ct)
    {
        var db = await XeReader.IsDatabaseScopedAsync(s, ct);
        var info = await XeReader.FindSessionAsync(s, sessionName, db, ct);
        var target = ctx.Get(src.Target);
        if (target == "auto" && info.Targets.Any(t => t.Name == "event_file")) target = "event_file";
        try
        {
            return (info, await XeReader.ReadAsync(s, info, target, ctx.Get(src.File), filter, top, db, ct));
        }
        catch (CliException ex) when (ex.Code == ErrorCodes.SqlError && ctx.Get(src.Target) == "auto" && ctx.Get(src.File) is null
                                      && info.IsRunning && info.Targets.Any(t => t.Name == "ring_buffer"))
        {
            ctx.Warn($"event_file could not be read ({ex.Message}); fell back to the ring_buffer target.");
            return (info, await XeReader.ReadAsync(s, info, "ring_buffer", null, filter, top, db, ct));
        }
    }

    private static DocumentedCommand CreateDeadlocks()
    {
        var session = new Option<string>("--session") { Description = "Session that captures xml_deadlock_report.", DefaultValueFactory = _ => SystemHealth };
        var top = new Option<int>("--top") { Description = "Maximum deadlocks (newest first).", DefaultValueFactory = _ => 20 }.Min(0);
        var includeXml = new Option<bool>("--include-xml") { Description = "Also return the raw deadlock graph XML." };
        var noRules = FindingOutput.NoRulesOption();
        var src = new SourceOptions("7d");
        var cmd = new DocumentedCommand("deadlocks", "Deadlocks from system_health (or another session) parsed into victims, processes, locked resources, and classified into prioritized findings (key lookup, serializable range, lock escalation, conversion, parallel exchange, access order) with follow-up commands.")
        {
            session, top, includeXml, noRules,
        };
        src.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{session, target, source, window, matched, summary:{total, bySeverity, byId}, findings:[" + FindingOutput.FindingShape + "], deadlocks:[{timestamp, victims:[spid], processes:[{id, spid, isVictim, login, host, application, database, isolationLevel, lockMode, waitResource, waitTimeMs, transactionName, tranCount, lastTranStarted, status, frames:[{procedure, line, text}], inputBuffer}], resources:[{type, object, index, mode, database, detail, owners:[{spid, mode}], waiters:[{spid, mode, requestType}]}], xml?}], " + FindingOutput.RulesShape + "}",
            Examples = ["tsqlinspect xe deadlocks --since 7d", "tsqlinspect xe deadlocks --top 1 --include-xml", "tsqlinspect xe deadlocks --session my_deadlocks --target ring_buffer"],
            Notes = ["Default window is 7 days (--since). system_health's event_file keeps more history than its ring_buffer; the default reads event_file and falls back to ring_buffer."],
        });
        cmd.Handle(async (ctx, ct) =>
        {
            var (from, to) = src.Window.Resolve(ctx);
            await using var s = await ctx.OpenAsync(ct);
            var filter = new XeFilter(["xml_deadlock_report"], from, to, null);
            var (info, r) = await ReadPreferFileAsync(ctx, s, ctx.Get(session), src, filter, Math.Max(1, ctx.Get(top)), ct);
            if (r.MoreAvailable) ctx.MarkTruncated($"deadlocks: returned {r.Events.Count}, more match (use --top or --since)");
            ctx.RowCount = r.Events.Count;

            var findings = new List<Finding>();
            var deadlocks = new JsonArray();
            foreach (var e in r.Events)
            {
                var graph = XeEventParser.DataXml(e, "xml_report");
                var ts = Ts(e.Timestamp)?.GetValue<string>();
                var o = new JsonObject { ["timestamp"] = ts };
                if (graph is not null)
                {
                    var parsed = XeEventParser.ParseDeadlock(graph, ctx.Truncate);
                    Json.Merge(o, parsed);
                    findings.AddRange(DeadlockAnalyzer.Analyze(parsed, ts));
                    if (ctx.Get(includeXml)) o["xml"] = ctx.Truncate(graph.ToString(SaveOptions.DisableFormatting));
                }
                deadlocks.Add(o);
            }

            var result = new JsonObject
            {
                ["session"] = info.Name,
                ["target"] = r.Target,
                ["source"] = r.Source,
                ["window"] = TimeWindow.ToJson(ctx, from, to),
                ["matched"] = r.Matched,
                ["summary"] = FindingOutput.Summary(findings),
                ["findings"] = FindingOutput.Array(ctx, findings),
                ["deadlocks"] = deadlocks,
            };
            FindingOutput.AddRules(ctx, noRules, result, findings);
            return result;
        });
        return cmd;
    }

    private static DocumentedCommand CreateHealth()
    {
        var top = new Option<int>("--top") { Description = "Maximum rows per list (errors, component issues, recent events).", DefaultValueFactory = _ => 20 }.Min(0);
        var src = new SourceOptions();
        var cmd = new DocumentedCommand("health", "Summary of the system_health session: sp_server_diagnostics component states, severe errors, long waits, scheduler/connectivity/security/memory ring buffer events and deadlock count.")
        {
            top,
        };
        src.AddTo(cmd);
        cmd.Doc(new CommandDoc
        {
            Output = "{target, source, window, eventCounts:{event: count}, components:[{component, state, timestamp}], componentIssues:[{timestamp, component, state}], errors:[{timestamp, errorNumber, severity, state, message, sessionId, databaseName}], longWaits:[{waitType, count, maxDurationMs, totalDurationMs, last}], ringBufferEvents:[{event, count, last}], deadlockCount}",
            Examples = ["tsqlinspect xe health", "tsqlinspect xe health --since 7d --top 50"],
            Notes =
            [
                "components: latest state per sp_server_diagnostics component (system, resource, query_processing, io_subsystem, events); anything other than clean is listed in componentIssues.",
                "longWaits: waits captured by system_health (lock waits > 30 s, latch waits > 15 s, preemptive waits > 5 s by default).",
                "Use `tsqlinspect xe read system_health --event <name>` for the full events.",
            ],
        });
        cmd.Handle(async (ctx, ct) => await ExecuteHealthAsync(ctx, src, Math.Max(1, ctx.Get(top)), ct));
        return cmd;
    }

    private static async Task<JsonObject> ExecuteHealthAsync(CommandContext ctx, SourceOptions src, int max, CancellationToken ct)
    {
        var (from, to) = src.Window.Resolve(ctx);
        await using var s = await ctx.OpenAsync(ct);
        var (_, r) = await ReadPreferFileAsync(ctx, s, SystemHealth, src, new XeFilter([], from, to, null), 0, ct);
        ctx.TotalCount = r.Events.Count;
        return BuildHealthResultJson(ctx, r, from, to, max);
    }

    private static JsonObject BuildHealthResultJson(
        CommandContext ctx,
        XeReadResult r,
        DateTimeOffset from,
        DateTimeOffset to,
        int max)
    {
        var events = r.Events;
        var components = events.Where(e => e.Name == "sp_server_diagnostics_component_result").ToList();
        var latest = components.GroupBy(e => XeEventParser.DataText(e, "component") ?? "?")
            .Select(g => g.First()) // newest first already
            .OrderBy(e => XeEventParser.DataText(e, "component"));
        var issues = components.Where(e => !string.Equals(XeEventParser.DataText(e, "state"), "clean", StringComparison.OrdinalIgnoreCase)).ToList();

        var errors = events.Where(e => e.Name == "error_reported").ToList();
        var waits = events.Where(e => e.Name is "wait_info" or "wait_info_external")
            .GroupBy(e => XeEventParser.DataText(e, "wait_type") ?? "?")
            .Select(g => new
            {
                WaitType = g.Key,
                Count = g.Count(),
                Max = g.Max(e => Long(XeEventParser.DataText(e, "duration"))),
                Total = g.Sum(e => Long(XeEventParser.DataText(e, "duration"))),
                Last = g.First().Timestamp,
            })
            .OrderByDescending(x => x.Total).ToList();
        var ringEvents = events.Where(e => e.Name.EndsWith("_ring_buffer_recorded", StringComparison.Ordinal) || e.Name.StartsWith("scheduler_monitor", StringComparison.Ordinal))
            .GroupBy(e => e.Name).Select(g => new { Event = g.Key, Count = g.Count(), Last = g.First().Timestamp }).OrderByDescending(x => x.Count).ToList();

        if (issues.Count > max) ctx.MarkTruncated($"componentIssues: returned {max} of {issues.Count} (use --top)");
        if (errors.Count > max) ctx.MarkTruncated($"errors: returned {max} of {errors.Count} (use --top)");

        return new JsonObject
        {
            ["target"] = r.Target,
            ["source"] = r.Source,
            ["window"] = TimeWindow.ToJson(ctx, from, to),
            ["eventCounts"] = new JsonObject(events.GroupBy(e => e.Name).OrderByDescending(g => g.Count())
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)JsonValue.Create(g.Count())))),
            ["components"] = Json.Array(latest.Select(e => (JsonNode?)Component(ctx, e))),
            ["componentIssues"] = Json.Array(issues.Take(max).Select(e => (JsonNode?)Component(ctx, e))),
            ["errors"] = Json.Array(errors.Take(max).Select(e => (JsonNode?)new JsonObject
            {
                ["timestamp"] = Ts(e.Timestamp),
                ["errorNumber"] = LongN(XeEventParser.DataText(e, "error_number")),
                ["severity"] = LongN(XeEventParser.DataText(e, "severity")),
                ["state"] = LongN(XeEventParser.DataText(e, "state")),
                ["message"] = ctx.Truncate(XeEventParser.DataText(e, "message") ?? ""),
                ["sessionId"] = LongN(Action(e, "session_id")),
                ["databaseName"] = Action(e, "database_name"),
            })),
            ["longWaits"] = Json.Array(waits.Take(max).Select(w => (JsonNode?)new JsonObject
            {
                ["waitType"] = w.WaitType,
                ["count"] = w.Count,
                ["maxDurationMs"] = w.Max,
                ["totalDurationMs"] = w.Total,
                ["last"] = Ts(w.Last),
            })),
            ["ringBufferEvents"] = Json.Array(ringEvents.Select(x => (JsonNode?)new JsonObject
            {
                ["event"] = x.Event,
                ["count"] = x.Count,
                ["last"] = Ts(x.Last),
            })),
            ["deadlockCount"] = events.Count(e => e.Name == "xml_deadlock_report"),
        };
    }

    private static JsonObject Component(CommandContext ctx, XeEvent e) => new()
    {
        ["timestamp"] = Ts(e.Timestamp),
        ["component"] = XeEventParser.DataText(e, "component"),
        ["state"] = XeEventParser.DataText(e, "state"),
    };

    private static JsonNode? Ts(DateTimeOffset? t) => XeEventParser.FormatTimestamp(t);

    private static string? Action(XeEvent e, string name) =>
        e.Element.Elements("action").FirstOrDefault(a => (string?)a.Attribute("name") == name)?.Element("value")?.Value;

    private static long Long(string? s) => LongN(s) ?? 0;

    private static long? LongN(string? s) => long.TryParse(s, out var v) ? v : null;
}
