using System.Threading.RateLimiting;
using EdgeTelemetry.Api;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Abstractions;
using Elarion.AspNetCore;
using Elarion.Devices.AspNetCore;
using Elarion.Spreadsheets;
using Microsoft.AspNetCore.RateLimiting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

// EdgeTelemetry: the Elarion EF-free NativeAOT tier end-to-end. A telemetry ingest node published as
// a native binary — the use case is cold-start speed and footprint (edge boxes, scale-to-zero,
// sidecars, CLI-style lifetimes) — with the business logic in [Operation] handlers like every Elarion
// app, and the data story carried by the AOT-tier pair:
//
//   Elarion.Sql + Elarion.Sql.PostgreSql (ADR-0057/0058)  [SqlRecord] mappers, safe SQL interpolation, and
//                                                          embedded V__ migrations — one UsePostgreSql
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

// The public key of the build that signs the firmware (PEM). A device installs only what that build signed, and the module
// that rolls releases out does not start without the key, so it is on when there is one.
var releaseKey = builder.Configuration["Telemetry:ReleaseKey"];
builder.Configuration["Modules:DeviceUpdates:Enabled"] = string.IsNullOrWhiteSpace(releaseKey) ? "false" : "true";

// Schema before traffic: the hosted service applies pending embedded migrations and fails startup on error — an edge
// node serving against a half-migrated schema is worse than one that does not start. The plan runs the outbox's and
// the inbox's migration streams before the application's scripts. Registered before AddElarion, so it starts before
// the outbox worker: hosted services start in registration order.
builder.Services.AddElarionMigrations(
    options => options.AddScripts(typeof(Program).Assembly, "EdgeTelemetry.Api.Migrations."));

// The composition entry (ADR-0152). The database is named once: PostgreSQL, the one NpgsqlDataSource every subsystem
// shares, and the scoped SQL session that handlers inject and that is the unit of work of every request (ADR-0142).
// Command logging is wired from the host's logger factory; parameter values stay out of logs unless
// EnableParameterLogging is set, here in development only. Because the database is SQL and the packages are
// referenced, the entry registers the outbox (RegisterDevice's DeviceRegistered commits with the device) and the
// PostgreSQL inbox of the handler-form consumer (ProvisionDevice), the validator, the module's handlers, JSON metadata
// and kernel services. Every operation requires a signed-in caller holding the permission named like it (ADR-0141); the
// consumer is no operation and takes none. A device may send readings and nothing else. The operator role holds the
// permissions of this application and of the two modules of the device packages.
builder.AddElarion(elarion => elarion
    .UsePostgreSql(
        builder.Configuration.GetConnectionString("Telemetry"),
        db => {
            if (builder.Environment.IsDevelopment()) db.EnableParameterLogging();
        })
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants
        .Grant($"device:{EdgeSensor.Name}", ElarionPermissions.Telemetry.Ingest)
        .Grant(OperatorKeyAuthenticationHandler.OperatorRole, ElarionPermissions.ByModule["Telemetry"])
        .Grant(OperatorKeyAuthenticationHandler.OperatorRole, ElarionPermissionSets.Devices.Operate)
        .Grant(OperatorKeyAuthenticationHandler.OperatorRole, ElarionPermissionSets.DeviceUpdates.Operate)));

// The devices on the same database: registration, pairing, presence, configuration and commands. Their kind, EdgeSensor, is
// part of the Telemetry module.
builder.Services.AddElarionPostgreSqlDevices();
if (!string.IsNullOrWhiteSpace(releaseKey))
    builder.Services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(releaseKey));

// A device signs in with the token it paired with; a request without one is the operator's, who has a key (the
// Telemetry:OperatorKey setting). A request with neither is refused with 401.
builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
    .AddElarionDevices(static options =>
        options.ForwardWithoutCredentialTo = OperatorKeyAuthenticationHandler.SchemeName)
    .AddScheme<OperatorKeyAuthenticationOptions, OperatorKeyAuthenticationHandler>(
        OperatorKeyAuthenticationHandler.SchemeName,
        options => options.Key = builder.Configuration["Telemetry:OperatorKey"]);

// Pairing takes no credential, so who tries codes is slowed down, by address. A device that signed in counts by itself.
builder.Services.AddRateLimiter(static limiter => limiter.AddPolicy("devices", static context =>
    RateLimitPartition.GetTokenBucketLimiter(DeviceRateLimit.PartitionKey(context), static _ =>
        new TokenBucketRateLimiterOptions {
            TokenLimit = 60, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromSeconds(1)
        })));

// The generated per-assembly mapper registration (ISqlRowMapper<T> singletons; the ReadingRow mapper
// takes the canonical JSON accessor for its jsonb column).
builder.Services.AddElarionSqlMappers();

// Readings as spreadsheets (ADR-0108): the scoped SpreadsheetReader the import handler injects, with its read limits
// bound from the "Spreadsheets" section (source-generated binding). The validator that checks every imported row
// against ReadingSheetRow's DataAnnotations comes with the composition, because Elarion.Validation is referenced.
builder.Services.AddElarionSpreadsheets(builder.Configuration.GetSection(SpreadsheetOptions.SectionName));

// Observability is composition too: when an OTLP endpoint is configured (the Aspire launcher injects
// OTEL_EXPORTER_OTLP_ENDPOINT), export every Elarion source and meter, Npgsql command spans/metrics,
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
            .AddSource("Elarion.*")
            .AddSource("Npgsql"))
        .WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddMeter("Elarion.*")
            .AddMeter("Npgsql"))
        .UseOtlpExporter();
}

// The database commands (ADR-0150): `dotnet run -- db status`, `db migrate`, `db snapshot`, `db dump`, `db reset` and
// `migration add <name>` run here, with every registration above, and end the process with their exit code; any other
// arguments start the host. `db snapshot` migrates a throwaway database with the plan, the outbox's and the idempotency
// store's streams included, and writes elarion-sql-schema.json, which the build checks the [SqlRecord]s against.
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

// Whether the node can do its work, its database included; `EdgeTelemetry.Api health` asks it (ADR-0272).
app.MapElarionHealth();

app.UseWebSockets();
app.UseAuthentication();
app.UseRateLimiter();
app.UseElarion(); // snapshot the principal, a device or the operator, into the scoped ICurrentUser

// What a device needs: pairing, its link, its configuration, its commands, new firmware, and the operations it may call.
app.MapElarionDeviceProtocol("/device").RequireRateLimiting("devices");

// The generated REST tier: GET /devices/{deviceId}/latest comes from GetLatestReading's [HttpEndpoint]
// through the module bootstrapper — generator-owned binding, AOT-safe RequestDelegate (ADR-0071) — with the operations at
// /rpc/{operation} and the session.
app.MapElarion();

// Hand-authored unary endpoints (RDG-visible — RDG intercepts hand-written call sites only): each is one
// line of translation — bind, call the operation through its way in (IOperation<,>, which checks who may call; the
// handler, IHandler<,>, is what the application sends and checks nobody), render the Result<T> (success → 200,
// AppError.Validation → 400, AppError.NotFound → 404 problem details) via ElarionHttpResults.
app.MapPost("/readings", static async (
        ReadingInput[] readings,
        IOperation<IngestReadings.Command, Result<IngestResult>> ingest,
        CancellationToken ct) =>
    ElarionHttpResults.ToResult(await ingest.HandleAsync(new IngestReadings.Command(readings), ct)));

app.MapGet("/devices/{deviceId}/history", static async (
        string deviceId,
        string metric,
        IOperation<GetReadingHistory.Query, Result<List<ReadingRow>>> history,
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
        IOperation<GetMetricStats.Query, Result<List<MetricBucket>>> stats,
        CancellationToken ct,
        int hours = 24) =>
    ElarionHttpResults.ToResult(await stats.HandleAsync(new GetMetricStats.Query(deviceId, metric, hours), ct)));

await app.RunAsync();
return 0;

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
