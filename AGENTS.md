# Using tsqlinspect from an AI agent

`tsqlinspect` inspects SQL Server and prints exactly one JSON object to stdout per call.

## Start here

1. `tsqlinspect help` (conventions, exit codes, global options, groups & command summary with usage) → `tsqlinspect help <group|command>` (full docs for one group/command, e.g. `tsqlinspect help querystore` or `tsqlinspect help plan get`).
   Pass `tsqlinspect help --all` if you need full docs for every command at once.
2. `tsqlinspect connect test -S <server> -d <database>` — confirm the connection (pass `-S`/`--server` and `-d`/`--database` explicitly on each call; omit `-U` for integrated auth, pass `-U`/`-P` for SQL auth, or use `--auth entra-default|entra-interactive|entra-msi|entra-sp|entra-integrated|entra-device-code|entra-workload`; add `-C` for self-signed certificates).

## Reading results

- Check `ok` first. On failure read `error.code`, `error.retryable`, `error.message`, `error.hint` (how to fix) and `error.details` (e.g. `candidates` for misspelled names).
- `meta.schemaVersion` (currently `"3"`), `meta.rulesVersion` (when rules apply), and `meta.completeness` (`"complete"` | `"partial"` when `coverage` is returned) describe output contract and observation completeness.
- `coverage.<source>` distinguishes `collected` (even with `rowCount: 0` + `absenceMeaning`) from `disabled`, `unsupported`, `permissionDenied`, `unavailable`, or `notRequested`.
- In schema v3, `objects describe` always returns `data.objects[]` (check each item’s `ok`), and `sys run` always returns `data.resultSets[]` (each has `name` and `rows[]`). `meta.returnedCount` counts output items; `meta.totalCount`, when present, counts items before output limits.
- `meta.truncated` = true means lists or strings were cut; `meta.truncation` says what and how to get more (`--max-rows`, `--max-chars`).
- `meta.warnings` lists non-fatal problems (e.g. permission-limited data).

## Findings (health / tune / plan / xe deadlocks)

Every diagnostic command (`health check`, `deps check`, `tune *`, `plan estimated|actual|get|analyze`, `querystore plan`, `xe deadlocks`) returns `findings[]` in one unified shape, sorted by priority (1-49 high, 50-99 medium, 100-199 low, 200+ info):

```
{id, priority, severity, category, target{database, object, index, statistic, line, statementId, statementKey, rank, planIndex, nodeId, queryId, planHandle, sessionId, ...},
 metrics{numbers}, facts{dates/names/flags}, evidenceLevel, runtimeImpact, causalStatus, evidenceRefs[], evidence,
 next[{id, purpose, executable, argv[], command, connectionRef, expectedEvidence[], execution:{mode, executesUserSql, costClass}}]}
```

- The explanation is not repeated per finding: `rules.<id>` in the same output has `title`, `why`, `fix`, `threshold`, `verification`, `caveats`, `alternatives`, `source`. `--no-rules` omits it; `tsqlinspect tune rules --id <id>` looks one up.
- Distinguish observed facts from root-cause claims using `evidenceLevel` (`staticOnly` | `planObserved` | `runtimeObserved` | `metadataObserved`), `runtimeImpact` (`notMeasured` | `estimatedOnly` | `measured`), and `causalStatus` (`unverified` | `corroborated` | `confirmed`).
- `evidence` of index / statistics findings is ready-to-review DDL (CREATE INDEX, UPDATE STATISTICS). Check `facts.extendsIndex` before adding a new index.
- `target.line` (tune proc) is the line in the module definition (`tsqlinspect ddl get <proc>` prints it). Statements carry both `rank` (cost order) and stable `statementKey` (`offset:<start>:<end>`). Static `code-*` findings complement `plan-*` findings (they cover unexecuted branches and pinpoint exact lines); when a `code-*` finding matches a `plan-*` finding on the same statement, it carries `target.statementKey`, `target.rank`, `facts.confirmedInPlan` and `causalStatus: "corroborated"`.
- `next[]` entries are structured actions with shell-safe `argv[]`, a display `command` (always carrying `-d <database>` for database-scoped commands), `connectionRef` (`"current"` — append your `-S` and auth/`-C` options when running `next[]` commands), `purpose`, `expectedEvidence[]`, and `execution`.
- `summary.byId` counts findings per rule id — a quick map of what is wrong.

## Typical workflows

| Goal | Commands |
|---|---|
| Understand a table | `objects describe dbo.T [dbo.T2 ...]` → `deps get dbo.T --direction referencing --depth 2` |
| Check reference resolution after a schema change | `deps check dbo.usp_X dbo.vw_Y` or `deps check --schema dbo --type procedure,view` → review `findings[]`, `skipped[]`, and `coverage.referencedEntities` |
| Get DDL (or specific lines) | `ddl get dbo.T dbo.usp_X` (`--lines 10-40 --line-numbers` for `target.line`) |
| Lint SQL offline / module | `tune lint --file query.sql` / `tune lint --sql "..."` / `tune lint --object dbo.usp_X` |
| One-shot ad-hoc query diagnosis | `tune query --sql "..." --param id:int=42` (`--mode actual` for runtime metrics) |
| Where is a column/string used? | `ddl search CustomerId` (`--in definition|name|column`, `--regex`, `--context 2`) |
| What is slow right now? | `sys run active`, `sys run wait-stats-delta --param seconds=10`, `sys run perf-counters-delta` |
| Who blocks whom? | `sys run blocking-tree` → `sys run lock-waits` (object/index/mode) → `sys run waiting-tasks` |
| Server health overview | `health check --max-priority 100` → follow each finding's `next` commands |
| Speed up a stored procedure | `tune proc dbo.usp_X` → fix findings by priority at `target.line` using `rules.<id>.fix` → verify with `plan actual --sql "EXEC dbo.usp_X ..."` |
| Most expensive queries + why | `tune cache --sort cpu` (or `--sort avg-duration`, `--source querystore --since 24h`) → statement `next` → `plan get <plan-handle>` |
| Indexes / statistics of a table | `tune table dbo.T` (`--fragmentation` for Ola-style rebuild/reorganize findings) |
| What is slow right now (summary) | `tune snapshot --seconds 10` → `waitCategories` + findings → their `next` |
| CPU or memory pressure | `tune pressure` (`--what cpu|memory`) |
| Index review (one DB) | `health check --category index,statistics -d DB` → `sys run duplicate-indexes`, `sys run index-operational`, `sys run stats-histogram --param table=dbo.T` |
| Storage / log / backups | `sys run volumes`, `sys run log-usage`, `sys run backups`, `sys run autogrowth-events` |
| Deadlocks and severe errors | `xe deadlocks --since 7d`, `xe health` |
| Read an XE session | `xe sessions` → `xe read <session> --event <name> --since 1h` |
| CPU / memory history | `sys run cpu-history`, `sys run memory-pressure`, `ringbuffer list` → `ringbuffer read <type>` |
| What was slow historically? | `querystore top --metric duration --since 24h` → `querystore query <query-id>` → `querystore plan <plan-id>` |
| Did something regress? | `querystore regressed --recent 24h --history 7d` |
| Why is this query slow? | `plan estimated --sql "..."` or `plan actual --sql "..."`; read top-level `findings` (+ `rules`), then `statements[].tree`, `hotspots` (runtime-ranked on actual plans) and `statsUsage` |
| Compare before/after plans | `plan diff --before before.sqlplan --after after.sqlplan` (also supports `qs:<plan_id>` and `cache:<plan_handle>[:start:end]`) |
| Index health | `sys run index-usage --param table=dbo.T`, `sys run missing-indexes`, `sys run stats --param table=dbo.T` |
| Any DMV | `sys views --name-like dm_exec` → `sys view sys.dm_exec_sessions --describe` → `sys view ... --where "..."` |
| Ad-hoc query | `query --sql "SELECT TOP (10) ..."` (`ApplicationIntent=ReadOnly`; executed directly without automatic rollback — use a read-only login on production) |

## Tips

- Tuning loop for code changes: `tune proc` / `tune cache` → `plan actual --save before.sqlplan` → change the code or index → `plan actual --save after.sqlplan` → `plan diff --before before.sqlplan --after after.sqlplan`.
- Plan output is large: use `--no-operators` first; `tree` (includes runtime `execs`, `rowsRead`, `reads`, `selfCpu`, `selfMs`), `hotspots`, `statsUsage`, `findings` and `rules` usually suffice.
- Use `--max-chars 2000` when listing long definitions or SQL texts.
- `plan_handle` values from `sys run requests`, `sys run active`, `tune cache` and `plan cached` can be passed to `plan get <plan-handle>` (add `--start-offset` / `--end-offset` to fetch a single statement from a large procedure).
- Time options accept ISO dates or relative values (`30m`, `6h`, `7d`).
- XE timestamps are UTC (`...Z`); ring buffer timestamps carry the server's offset.
- Presets with a required parameter (e.g. `stats-histogram` needs `table`) fail with INVALID_ARGUMENT when it is missing; `sys list` marks them `required`.
- Detailed Japanese documentation is also available in `docs/commands.md`, `docs/output-schema.md`, and `docs/diagnostics-and-workflows.md`.
