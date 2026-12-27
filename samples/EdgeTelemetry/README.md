# EdgeTelemetry — the Elarion EF-free NativeAOT tier, on TimescaleDB

A telemetry ingest node published as a **native binary**: devices send readings, operators query
latest values, recent history, and hourly aggregates from a **TimescaleDB hypertable**. The use case
is **cold-start speed and footprint** — edge boxes, scale-to-zero deployments, sidecars, CLI-style
lifetimes — and the business logic lives in **`[Operation]` handlers like every Elarion app**: dropping
EF for this tier does not mean dropping the programming model.

The devices are those of [Elarion.Devices](https://elarion.wimmesberger.dev/docs/capabilities/devices). Each has a credential
of its own, which it gets by pairing with a code; is offline when it was silent for fifteen minutes; has a configuration, how
often it measures; one command, `identify`, which makes it blink; and one call, `sensor.read`, which answers what it measures
now. What the sample keeps about a device itself is one row, the installation: where it hangs and its interval.

Recent history has two deliberately different read shapes: `/history` buffers a bounded JSON array for
ordinary UI queries, while `/history/stream` is a finite, cold SSE export. The latter keeps its PostgreSQL
reader open and emits each row as it is enumerated, so its memory use stays O(1) with respect to result size.

```
POST /readings … GET /devices/{id}/stats     hand-authored unary endpoints (RDG-compiled),
GET /devices/{id}/history/stream             direct MapGet (RDG binding) → lazy SSE IResult
        │                                    bind → handler → Result<T> or streamed rows
        ▼
[Operation] handlers ([AppModule] Telemetry) registered by the GENERATED module bootstrapper
        │                                    (AddElarion) — observability, the operation's permission
        │                                    check, and further stages only where attributes ask
        ▼
Elarion.Sql                    (ADR-0058)    the access half: [SqlRecord] → generated
        │                                    ISqlRowMapper<T> + injection-safe interpolation
        ▼
TimescaleDB (ADR-0056: the extension rides the server image;
             enabling it is an ordinary migration — CREATE EXTENSION,
             create_hypertable, add_retention_policy, one transaction)
        ▲
Elarion.Sql.PostgreSql         (ADR-0057)    the schema half (+ the shared data source): embedded
                                             V__ scripts, applied before the host reports ready
```

No EF, no reflection, no runtime code generation. Handler registrations come from the generated
bootstrapper, while row mappers and JSON contracts are source-generated. The ordinary unary endpoints
are hand-authored in the host compilation so **ASP.NET Core's Request Delegate Generator** compiles their
binding ahead of time — that placement is deliberate (the ADR-0031 REST pattern). The request-driven
stream follows the same pattern: its direct typed `MapGet` lets RDG bind route/query values, then returns
`ElarionHttpResults.ToStreamResult`, whose lazy `IResult` owns the decorated handler invocation, startup-error
translation, and native `TypedResults.ServerSentEvents` framing. `JsonSerializerIsReflectionEnabledByDefault=false` holds for
the whole process. If a row type doesn't map, the **build** fails (`ELSQL001`–`ELSQL007`) — there is no
reflection fallback to limp along on, which is the property that makes NativeAOT safe here at all.

And because `Elarion.Sql` is hand-written SQL, the extension needs **zero framework support**:
`time_bucket`, `create_hypertable`, and the retention policy are just SQL — exactly the ADR-0056
claim that a specialized workload is a *recipe over the one PostgreSQL*, never a subsystem.

## Measured (Apple M4 Pro, .NET 10, TimescaleDB pg17 in a local container, 2026-07)

| | |
| --- | --- |
| Publish output | **21 MB** self-contained native executable, **zero** trim/AOT warnings (17 MB without the OpenTelemetry pipeline) |
| Publish output with spreadsheets (.NET 11, osx-arm64, 2026-11) | **26 MB** with the spreadsheet records, their reader and validation added, still **zero** trim/AOT warnings; CI publishes it on Linux and fails on any IL2xxx/IL3xxx warning |
| Publish output with the devices (.NET 11, osx-arm64, 2026-12) | **37 MB** with devices, their protocol and firmware updates, still **zero** trim/AOT warnings. The two modules' operator pages are published beside it as static files, which this host does not serve |
| Cold start, fresh database | **≈630 ms** to the first `200 /healthz` — dominated by the one-time `CREATE EXTENSION timescaledb` + `create_hypertable`; the runner, lock, and history bookkeeping are noise |
| Warm restarts (schema current) | **≈115–160 ms** to first response, migration validation and handler registration included — the handler pipeline costs nothing measurable |

## Run it

Single click — the Aspire launcher provisions TimescaleDB (a container runtime must be running;
Docker or Podman) and starts the API with the connection string injected:

```bash
dotnet run --project samples/EdgeTelemetry/EdgeTelemetry.AppHost
# API on http://localhost:5217, Aspire dashboard URL printed to the console
```

Or by hand, which is also the NativeAOT path (Aspire runs projects JIT via `dotnet run`):

```bash
# the recipe image (ADR-0056): TimescaleDB ships in the server image everywhere
podman run -d --name edge-ts -p 5432:5432 -e POSTGRES_PASSWORD=postgres timescale/timescaledb:latest-pg17
podman exec edge-ts psql -U postgres -c "CREATE DATABASE edge_telemetry"

# JIT for the inner loop…
dotnet run --project samples/EdgeTelemetry/EdgeTelemetry.Api

# …NativeAOT for the real thing
dotnet publish samples/EdgeTelemetry/EdgeTelemetry.Api -c Release -o out
./out/EdgeTelemetry.Api
```

There are two kinds of callers, and each operation asks for the permission named like it
([ADR-0141](../../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md)):

- **The operator** has a key in the `X-Operator-Key` header (`Telemetry:OperatorKey` in `appsettings.json`), and may do everything of
  this application, of the `Devices` module and of `DeviceUpdates`. One key keeps the sample short; an application has accounts.
- **A device** has the token it paired with, and the permission for `telemetry.ingest` alone.

```bash
alias curl='curl -H "X-Operator-Key: local-development-key"'

# Register a device and get the code it pairs with
curl -X POST localhost:5217/devices -H 'Content-Type: application/json' \
  -d '{"deviceId":"edge-1","name":"Roof","place":"North side","mount":"Outdoor","intervalSeconds":60}'
# → {"deviceId":"edge-1","code":"…","expiresAt":"…"}

# Be the device: make a token, pair with the code, send readings (`command curl` goes without the operator's key)
token=$(openssl rand 32 | openssl base64 -A | tr '+/' '-_' | tr -d '=')
command curl -X POST localhost:5217/device -H 'Content-Type: application/json' \
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"devices.pair\",\"params\":{\"code\":\"<code>\",\"token\":\"$token\"}}"
command curl -X POST localhost:5217/readings -H "Authorization: Bearer edge-1.$token" -H 'Content-Type: application/json' -d '[
  {"metric":"temperature","value":21.5},
  {"metric":"temperature","value":23.0,"recordedAt":"'$(date -u +%Y-%m-%dT%H:%M:%SZ)'","meta":{"unit":"°C","source":"sensor-a","quality":3}}]'
# → {"written":2}; the readings are the device's that sent them, so the request names none. A batch whose readings carry
#   their time can be sent again: {"written":0}, idempotent by constraint

curl "localhost:5217/devices/edge-1/latest?metric=temperature"
curl "localhost:5217/readings/latest?metric=temperature&deviceIds=edge-1&deviceIds=edge-2"  # one array parameter
curl "localhost:5217/devices/edge-1/overview"  # three reads in one round trip
curl "localhost:5217/devices/edge-1/history?metric=temperature&limit=50"          # buffered JSON array
curl -N "localhost:5217/devices/edge-1/history/stream?metric=temperature&limit=50" # finite SSE export
curl "localhost:5217/devices/edge-1/stats?metric=temperature&hours=24"    # time_bucket rollup

# Spreadsheets: download the history as .xlsx, then upload a workbook (base64 in the JSON body)
curl -o edge-1.xlsx "localhost:5217/devices/edge-1/readings.xlsx?metric=temperature"
curl -X POST localhost:5217/readings/import -H 'Content-Type: application/json' \
  -d "{\"workbook\":{\"contentType\":\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet\",\"data\":\"$(base64 < edge-1.xlsx | tr -d '\n')\"}}"
# → {"written":0} for the file just downloaded; a broken row answers 400 with one located problem per cell

# Change where it hangs and how often it measures: a row by key, with a version
curl -X POST localhost:5217/devices/change -H 'Content-Type: application/json' \
  -d '{"deviceId":"edge-1","place":"South side","mount":"Outdoor","intervalSeconds":30,"version":1}'
# → version 2, and a connected device measures every 30 seconds at once; the same request again answers 409 (concurrency.conflict)
curl localhost:5217/devices/edge-1
curl -X POST localhost:5217/devices/identify -H 'Content-Type: application/json' -d '{"deviceId":"edge-1","seconds":10}'
curl localhost:5217/devices/edge-1/now
# → {"signal":-61,"freeMemory":183000} from a device that holds a link, else 409 (client.not_connected): the curl device above holds none

# The operations of the Devices module: who is there, block a device, what became of its commands
curl -X POST localhost:5217/rpc/devices.list -H 'Content-Type: application/json' -d '{}'
curl -X POST localhost:5217/rpc/devices.block -H 'Content-Type: application/json' -d '{"id":"edge-1"}'

# Lists on the SQL session (spec 0031): a numbered page with its total, and a feed paged by cursor
curl "localhost:5217/devices?page=1&size=20&sort=mount,-place"           # {"items":[…],"total":…,"hasNext":…}
curl "localhost:5217/devices?mount=Outdoor"                               # the filter the "outdoor" preset sends
curl "localhost:5217/devices/edge-1/readings?metric=temperature&size=50"  # newest first, with endCursor
curl "localhost:5217/devices/edge-1/readings?metric=temperature&size=50&after=<endCursor>"
```

## What to look at

- **`Migrations/V20260714090000__create_readings.sql`** — the whole TimescaleDB story is one
  transactional migration in the same history as everything else: `CREATE EXTENSION`, the table with
  its **composite natural key** (TimescaleDB's rule: every unique constraint must contain the
  partition column — and the same key makes ingest idempotent), `create_hypertable`, and an
  in-database `add_retention_policy` (zero application code; use an Elarion job with a schedule instead
  when the window must live in app configuration).
- **`Modules/Telemetry/Handlers`** — the business logic, in the same `[Operation]` shape as every
  Elarion app, on the self-mapping Elarion.Sql surface: `db.QueryAsync<ReadingRow>($"{ReadingRow.Select} …")`
  resolves the mapper from the row type (no mapper argument, no `:raw`), and `IngestReadings` is one
  `db.InsertManyAsync(rows, " ON CONFLICT DO NOTHING")` — the helper owns the transaction and the
  reused prepared command (retransmitted device batches insert nothing). `GetMetricStats` is the
  "full power of SQL" leg — `time_bucket` + aggregates stay SQL, `{ReadingRow.Table}` splices the
  source table. `GetReadingHistory` buffers the small `/history` UI response, while
  `ExportReadingHistory` returns `IStreamHandler` plus `QueryUnbufferedAsync`: the finite `/history/stream`
  SSE export is cold (one query per request), unbuffered, and holds its connection/reader only until the
  consumer completes or disconnects. It is intentionally unlike [LiveQuotes](../LiveQuotes), whose
  producer-owned `StreamHub` is hot, ordered, and resumable. Failures are `Result` values (`AppError.NotFound`, `AppError.Validation`),
  not exceptions. The always-on `ObservabilityDecorator` wraps every handler (ADR-0059: merged tracing +
  user-context enrichment — the `Elarion.Handlers` span + `handler.execution.duration` metric per call, near-zero
  cost when nothing listens), and the authorization decorator checks each operation's own permission (ADR-0141); a
  stage such as `[Idempotent]` joins the chain only when its attribute is added.
- **`Modules/Telemetry/EdgeSensor.cs`** — the kind `edge.sensor`: the status a device reports, the source of its configuration and
  the command and the call it understands. Elarion keeps the devices, their credentials and presence, the number of the configuration and the
  commands in tables of its own on the same database, so `RegisterDevice` writes the device, the installation and the event as one
  unit of work, and `ChangeInstallation` tells the device its new interval in the transaction that stores it
  (`IDeviceConfigurations.ChangedAsync`). `IngestReadings` takes the device's id from the caller (`user.GetDeviceId()`); it works the
  same over a device's link, by `POST /device` and at `/readings`.
- **Firmware updates** ([device updates](https://elarion.wimmesberger.dev/docs/capabilities/device-updates)) are on when
  `Telemetry:ReleaseKey` holds the public key of the build that signs the firmware, as PEM. Without one the module `DeviceUpdates` is
  off and its tables are not created. The schema snapshot is written without the key; on a node with one, `db status` names the three
  tables as not in the snapshot.
- **`Modules/Telemetry/ReadingSheetRow.cs`** and the two spreadsheet handlers — readings as
  [spreadsheet records](https://elarion.wimmesberger.dev/docs/capabilities/spreadsheets) (ADR-0108).
  `[SpreadsheetRecord]` generates the mapping both ways, so the native binary writes and reads workbooks
  without reflection. `ExportReadingsSpreadsheet` returns `SpreadsheetWorkbook.ToStreamedFile` over the
  unbuffered query: the workbook streams to the response while rows come off the reader.
  `ImportReadingsSpreadsheet` reads an uploaded `.xlsx`, `.xlsb` or `.xls` through `SpreadsheetReader`,
  which checks the record's DataAnnotations on every row (the validator `Elarion.Validation` registers), and answers
  `result.ToAppError("workbook")` (one 400 entry per located problem) or inserts the readings. Its rows name their device, so
  this is also how an operator brings in readings of another source.
- **`Modules/Telemetry/TelemetryContracts.cs`** — the whole data contract. `ReadingRow` is a
  `[SqlRecord]`: the generated `ReadingRowSqlMapper` carries ordinal-cached typed reads, typed
  `BindParameters`, and the `TableName`/`Columns` constants the handlers compose SQL from.
  `MetricBucket` shows that a `[SqlRecord]` needs no physical table — it binds the `time_bucket`
  projection. The `[SqlJson]` meta column rides the module's generated JSON metadata, which the
  bootstrapper contributes to the canonical options (ADR-0023) — one JSON config for HTTP bodies,
  ProblemDetails, and the jsonb column. `InstallationRow` marks its key `[SqlKey]` and its version `[SqlVersion]`, so `RegisterDevice`, `GetInstallation`
  and `ChangeInstallation` hold no SQL: `db.FindAsync(InstallationRow.ByKey(id))`, `db.InsertAsync(row)`, and
  `db.FindAsync(key, command.Version)` followed by `db.UpdateAsync(installation with { … })`, whose stale-version result the
  handler returns as it is (`409`, ADR-0137). Its `Mount` enum is stored by its name in a `text` column, the generator's
  default for an enum ([mapped types](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping), spec 0017).
  `ListInstallations` and `ListReadings` page a statement they write without paging (`db.QueryOffsetPageAsync`,
  `db.QueryKeysetPageAsync`); their `SqlSortMap` names the generated sortable columns (`InstallationRow.SortBy.Place`).
  `ProvisioningRow` declares nothing: `[SqlRecord("device_provisioning", FromSchema = true)]` takes its properties
  and its key from the table in the schema snapshot.
- **`elarion-sql-schema.json`** — the schema snapshot (ADR-0150): every table the plan creates, the outbox's and the
  idempotency store's streams included, written by `dotnet run -- db snapshot` on a throwaway database. The build
  checks every `[SqlRecord]` against it (a wrong column or type is a compile error) and generates `ProvisioningRow`
  from it. After a new script, run `db snapshot` against a TimescaleDB server and commit both files;
  `dotnet run -- db status` tells a database's state, and `dotnet run -- migration add <Name>` names the next
  script.
- **`Program.cs`** — the slim builder, the neutral `AddElarionMigrations(…)` for schema-before-traffic, and the
  composition entry: `builder.AddElarion(elarion => elarion.UsePostgreSql(…))` names the database once (its SQL
  session is the unit of work) and registers what the composed module uses (module-gated handler registrations,
  JSON metadata, the validator, the canonical JSON of minimal-API binding with ProblemDetails, the inbox's
  store), then `AddElarionSqlMappers()`. `app.UseElarion()` and `app.MapElarion()` add the current user and every
  generated route. Each unary endpoint is one
  line: bind → typed handler call → `ElarionHttpResults.ToResult` (200 / 400 / 404 ProblemDetails).
  The stream endpoint is the same RDG-visible shape: its typed `MapGet` builds the request and returns
  `ElarionHttpResults.ToStreamResult`; that lazy result owns native SSE framing and invocation lifetime,
  while the stream operation's pipeline owns validation and SQL.
- **`EdgeTelemetry.Tests`** — the whole slice end-to-end against real TimescaleDB (Testcontainers,
  Docker-gated skip): startup migrates (extension + hypertable included), a device played by `Elarion.Devices.Client` pairs, takes
  its configuration, runs a command, answers a call and installs a signed release, ingest flows through the
  handler pipeline into the generated mapper, a retransmit writes zero rows, the rollup reads
  back through the projection mapper, and a spreadsheet export reads back while an import with a broken
  row is refused with the cell named. Last, the migrated database is compared with the committed schema snapshot
  (`SchemaDrift.CheckAsync`), the check `db status` runs in CI.
- **`aot-smoke.sh`** — CI publishes the native binary and plays an operator and a device against it.
- **[`firmware`](firmware/README.md)** — an ESP32 that is an `edge.sensor`, in C on ESP-IDF: pairing, link, readings, interval,
  `identify` and signed updates. CI runs it in Espressif's emulator against the native binary; nobody has run it on a chip yet.
- **`EdgeTelemetry.AppHost`** — the one-click dev loop: Aspire provisions the TimescaleDB container
  (the same Postgres resource with a different image — the ADR-0056 posture in one line) and injects
  the connection string plus the OTLP endpoint. **Observability is composition too**: when
  `OTEL_EXPORTER_OTLP_ENDPOINT` is present, the API exports Elarion handler spans/metrics
  (`Elarion.Handlers` — `rpc.server.call.duration` per handler), Npgsql command spans/metrics,
  ASP.NET Core server telemetry, and structured logs — a dashboard trace reads
  HTTP → `telemetry.ingest` → the INSERT. Without an endpoint the whole pipeline stays unregistered,
  so the bare edge binary keeps its lean startup.

## Why this shape

The other samples show Elarion's default tier: [Billing](../Billing) is the layered EF host,
[LiveQuotes](../LiveQuotes) the realtime in-memory middle ground. EdgeTelemetry is the third
position: when the deployment target punishes cold start and footprint, drop EF — not correctness.
The [SQL mapping](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping) and
[migrations](https://elarion.wimmesberger.dev/docs/capabilities/migrations) docs carry the
full tier decision table; the short version is the first row of each: **if you can use EF Core, use
EF Core.** This tier exists for the hosts that can't. The
[time series](https://elarion.wimmesberger.dev/docs/capabilities/time-series) recipe shows the same
TimescaleDB composition on the EF tier;
[PostgreSQL extensions](https://elarion.wimmesberger.dev/docs/capabilities/postgres-extensions)
carries the image guidance.

The mapper itself is benchmarked at **hand-written ADO.NET parity in time and allocations**
(`tests/Elarion.Benchmarks`, `--filter "*SqlMapping*"`), so choosing this tier costs no runtime
performance over the code you would have written by hand — it just stops you writing it.
