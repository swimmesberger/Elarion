using EdgeTelemetry.Api;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Abstractions;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.Authorization;
using Elarion.Diagnostics;
using Elarion.Idempotency.PostgreSql;
using Elarion.Messaging.Outbox;
using Elarion.Migrations;
using Elarion.Spreadsheets;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Validation;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

// EdgeTelemetry: the Elarion EF-free NativeAOT tier end-to-end. A telemetry ingest node published as
// a native binary — the use case is cold-start speed and footprint (edge boxes, scale-to-zero,
// sidecars, CLI-style lifetimes) — with the business logic in [Handler] classes like every Elarion
// app, and the data story carried by the AOT-tier pair:
//
//   Elarion.Sql + Elarion.Sql.PostgreSql (ADR-0057/0058)  [SqlRecord] mappers, safe SQL interpolation, and
//                                                          embedded V__ migrations — one AddElarionPostgreSql
//
// No EF, no reflection, no runtime codegen: handler registrations come from the generated module
// bootstrapper, while mappers and JSON contracts are source-generated. REST is served two ways on
// purpose: GET /devices/{deviceId}/latest is a generated [HttpEndpoint] (the generator owns binding and
// emits an AOT-safe RequestDelegate — ADR-0071), while the remaining unary endpoints are hand-authored
// in this compilation, where ASP.NET Core's Request Delegate Generator compiles their binding ahead of
// time (RDG only ever sees hand-written call sites — it cannot intercept another generator's output).
// The streaming endpoint follows the hand-authored shape: a direct MapGet owns route/query binding,
// while ElarionHttpResults owns stream invocation, startup-error translation, and native SSE.

var builder = WebApplication.CreateSlimBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Telemetry")
                       ?? throw new InvalidOperationException("Missing connection string 'Telemetry'.");

// The single PostgreSQL provider registration for the whole EF-free tier — pick the database once, and the
// neutral AddElarionMigrations() below needs no provider name. AddElarionPostgreSql registers one central
// NpgsqlDataSource (the shared core), the ISqlDatabase with the scoped ISqlSession that handlers inject and that is
// the unit of work of every request (command handlers such as telemetry.ingest commit their writes atomically
// through the framework transaction decorator, ADR-0142), and the migration-database factory the runner
// resolves — so the access tier and migrations share one source. The slim builder maps exactly the
// PostgreSQL types this app uses (uuid, text, timestamptz, double precision, jsonb-as-string). Command
// LOGGING — the EF Core `LogTo`/`Database.Command` equivalent — is wired from the host's logger factory
// automatically, so every command logs its SQL under the "Npgsql.Command" category (visible in the Aspire
// dashboard's structured logs). Parameter VALUES stay out of logs unless EnableParameterLogging is set (the
// EnableSensitiveDataLogging analog, development only).
builder.Services.AddElarionPostgreSql(
    connectionString,
    db => {
        if (builder.Environment.IsDevelopment()) db.EnableParameterLogging();
    });
builder.Services.AddSingleton(TimeProvider.System);

// Who may call (ADR-0141): every handler requires a signed-in caller holding the permission named like its
// operation (telemetry.ingest, telemetry.latest, …) unless it is [AllowAnonymous]. A device signs in with the
// shared device key (the Telemetry:DeviceKey setting) and gets the device role, and the one grant line gives that
// role every permission. A request without the key is refused with 401.
builder.Services.AddAuthentication(DeviceKeyAuthenticationHandler.SchemeName)
    .AddScheme<DeviceKeyAuthenticationOptions, DeviceKeyAuthenticationHandler>(
        DeviceKeyAuthenticationHandler.SchemeName,
        options => options.Key = builder.Configuration["Telemetry:DeviceKey"]);
builder.Services.AddElarionCurrentUser(options => options.UserIdClaimType = "sub");
builder.Services.AddElarionAuthorization(grants => grants.GrantAll(DeviceKeyAuthenticationHandler.DeviceRole));

// The generated bootstrapper: registers the Telemetry module's handlers as typed
// IHandler<TRequest, Result<TResponse>> services and contributes the module's generated JSON metadata to the
// canonical options (ADR-0023). Every handler gets the authorization decorator and the always-on
// ObservabilityDecorator (ADR-0059: merged tracing + user-context enrichment — the Elarion.Handlers spans/metrics
// below, near-zero cost with no listener); other gate decorators (validation, …) attach per attribute.
builder.Services.AddElarion(builder.Configuration);

// Mirror canonical JSON onto minimal-API binding — one JSON configuration for HTTP contracts, the
// Result<T> error envelope (it registers ProblemDetails for the RFC 7807 legs), and the [SqlJson]
// column, reflection-free.
builder.Services.AddElarionHttpJson();

// The generated per-assembly mapper registration (ISqlRowMapper<T> singletons; the ReadingRow mapper
// takes the canonical JSON accessor for its jsonb column).
builder.Services.AddElarionSqlMappers();

// Readings as spreadsheets (ADR-0108): the scoped SpreadsheetReader the import handler injects, with its read limits bound
// from the "Spreadsheets" section (source-generated binding), and the request validator that checks every imported row
// against ReadingSheetRow's DataAnnotations — a record with validation attributes refuses to read without it.
builder.Services.AddElarionValidation();
builder.Services.AddElarionSpreadsheets(builder.Configuration.GetSection(SpreadsheetOptions.SectionName));

// Schema before traffic: the hosted service applies pending embedded migrations and fails startup on
// error — an edge node serving against a half-migrated schema is worse than one that does not start. This
// registration is provider-neutral: it resolves the migration database the AddElarionPostgreSql call above
// registered, borrowing the central NpgsqlDataSource (so migrations and the access tier share one source).
builder.Services.AddElarionMigrations(
    options => options.AddScripts(typeof(Program).Assembly, "EdgeTelemetry.Api.Migrations."));

// Integration events without EF Core (ADR-0145): the outbox writes its row on the request's SQL session, so
// RegisterDevice's DeviceRegistered commits with the device, and its worker delivers it after commit. The inbox of the
// handler-form consumer (ProvisionDevice) is the PostgreSQL idempotency store on the same session. Both stores ship
// their tables as migration streams of their own, which the plan above runs before the application's scripts.
// Registered after the migrations, so the hosted migration service applies them before the outbox worker starts.
builder.Services.AddElarionOutbox();
builder.Services.AddElarionPostgreSqlIdempotency();

// Observability is composition too: when an OTLP endpoint is configured (the Aspire launcher injects
// OTEL_EXPORTER_OTLP_ENDPOINT), export Elarion handler spans/metrics, Npgsql command spans/metrics,
// ASP.NET Core server telemetry, and structured logs — a request on the dashboard reads
// HTTP → telemetry.ingest → npgsql INSERT, ADR-0033 user-context enrichment included. Without an
// endpoint — the bare edge binary — nothing registers, and the host stays lean.
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"])) {
    builder.Logging.AddOpenTelemetry(logging => {
        logging.IncludeFormattedMessage = true;
        logging.IncludeScopes = true;
    });
    builder.Services.AddOpenTelemetry()
        .WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation()
            .AddSource(HandlerTelemetry.ActivitySourceName)
            .AddSource("Npgsql"))
        .WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddMeter(HandlerTelemetry.MeterName)
            .AddMeter("Npgsql"))
        .UseOtlpExporter();
}

// The database commands (ADR-0150): `dotnet run -- db status`, `db migrate`, `db snapshot`, `db dump`, `db reset` and
// `migration add <name>` run here, with every registration above, and end the process with their exit code; any other
// arguments start the host. `db snapshot` migrates a throwaway database with the plan, the outbox's and the idempotency
// store's streams included, and writes elarion-sql-schema.json, which the build checks the [SqlRecord]s against.
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));

app.UseAuthentication();
app.UseElarionCurrentUser(); // snapshot the device principal into the scoped ICurrentUser

// The generated REST tier: GET /devices/{deviceId}/latest comes from GetLatestReading's [HttpEndpoint]
// through the module bootstrapper — generator-owned binding, AOT-safe RequestDelegate (ADR-0071).
app.MapElarionEndpoints(app.Configuration);

// Hand-authored unary endpoints (RDG-visible — RDG intercepts hand-written call sites only): each is one
// line of translation — bind, call the handler typed-directly, render the Result<T> (success → 200,
// AppError.Validation → 400, AppError.NotFound → 404 problem details) via ElarionHttpResults.
app.MapPost("/readings", static async (
        ReadingInput[] readings,
        IHandler<IngestReadings.Command, Result<IngestResult>> ingest,
        CancellationToken ct) =>
    ElarionHttpResults.ToResult(await ingest.HandleAsync(new IngestReadings.Command(readings), ct)));

app.MapGet("/devices/{deviceId}/history", static async (
        string deviceId,
        string metric,
        IHandler<GetReadingHistory.Query, Result<List<ReadingRow>>> history,
        CancellationToken ct,
        int limit = 100) =>
    ElarionHttpResults.ToResult(await history.HandleAsync(new GetReadingHistory.Query(deviceId, metric, limit), ct)));

// Unlike /history's buffered JSON array, this finite export leaves the Npgsql reader open while native SSE
// serializes each row. Direct MapGet keeps route/query binding visible to RDG; the lazy result starts the
// decorated stream only when ASP.NET executes it and can still return a normal problem before SSE headers.
app.MapGet("/devices/{deviceId}/history/stream", static (
        string deviceId,
        string metric,
        int limit) =>
    ElarionHttpResults.ToStreamResult<ExportReadingHistory.Query, ReadingRow>(
        new ExportReadingHistory.Query(deviceId, metric, limit)));

app.MapGet("/devices/{deviceId}/stats", static async (
        string deviceId,
        string metric,
        IHandler<GetMetricStats.Query, Result<List<MetricBucket>>> stats,
        CancellationToken ct,
        int hours = 24) =>
    ElarionHttpResults.ToResult(await stats.HandleAsync(new GetMetricStats.Query(deviceId, metric, hours), ct)));

await app.RunAsync();
return 0;

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
