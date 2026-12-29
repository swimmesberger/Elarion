using System.Security.Claims;
using Billing.Api;
using Billing.Application.Modules.Core;
using Billing.Application.Modules.Invoicing.Services;
using Billing.Infrastructure.Collections;
using Billing.Infrastructure.Ocr;
using Elarion.AspNetCore.ProxyIdentity;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateSlimBuilder(args);
// The slim builder leaves HTTPS out; the launch profile serves https://localhost, where Kestrel speaks HTTP/2.
builder.WebHost.UseKestrelHttpsConfiguration();

// The migration plan, applied before the host reports ready. The application's stream is the scripts the application
// project embeds, Billing.Application/Migrations: the schema the SQL records map, one script per change. The framework
// stores written on the SQL session ship their tables as migration streams of their own (the job store's, the
// workflow store's, the durable objects', the audit trail's, ADR-0145). Registered before AddElarion, so it starts before
// the job worker: hosted services start in registration order.
builder.Services.AddElarionMigrations(
    o => o.AddScripts(typeof(CoreModule).Assembly, "Billing.Application.Migrations."));
// The function the clients' search column is computed with, in a stream that runs before the application's scripts.
builder.Services.AddElarionPostgreSqlSearch();

// The composition entry (ADR-0152). The database is named once: PostgreSQL, whose scoped SQL session is the unit of work
// of every request; the connection string is injected by the Aspire AppHost ("billing"), and the build-time schema tool
// builds the host without it and never connects. Handlers inject the session (ISqlSession), so their statements and the
// framework stores commit together. Because the database is PostgreSQL and the packages are referenced, the entry also registers
// what the composed modules use: the durable bus of the integration events, the mailer of the invoices and the reminders,
// the webhooks that tell the servers of other companies of a payment, with the key ring their secrets are encrypted with,
// the job store with its worker for the morning's overdue run, the receipt scans and the exports, the workflow store of
// the invoices' dunning runs, the durable objects of the clients' dunning, the audit trail of the [Auditable] handlers
// (CreateClient, CreateInvoice), the settings the modules declare (DunningSettings), whose values live in the database, so
// every node reads the same, the client events the Jobs page follows, the resilience runtime and the generated policies,
// the validator, and every module's and assembly's services. The cache of the [Cacheable] queries comes with the framework.
// A deployment of several nodes sets Elarion:SeveralNodes, and nothing here changes: a job's change on the node that runs
// it then reaches the Jobs page open on any node, and a command evicts the cached queries on every node.
// MCP and OpenAPI are served because their packages are referenced. MCP serves the
// operations the host chooses (ADR-0234): the clients and invoices an assistant works with, and not the packaged
// TimeTracking module, whose operations become tools only if this host names it.
builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("billing"))
    .UseMcp(mcp => {
        mcp.ServerName = "Billing";
        mcp.Module("Clients").Module("Invoicing");
    })
    .UseOpenApi()
    // Who may call (ADR-0141): every operation requires a signed-in caller holding the permission named like it
    // (clients.create, invoices.list, …) unless it declares otherwise — the same check on the operation wire,
    // MCP and HTTP. Every permission is granted to the admin role; the people who only book time get the TimeTracking
    // module's permission sets (ADR-0217), so a module version that changes what booking needs keeps them working. The
    // Jobs module's operator page shows to the roles that hold its sets: support looks, the operator also changes. The same
    // two look at the mails, and send one again that did not arrive. Support also sees which webhooks arrived; to say where
    // events go is the admin's.
    // elarion-grants.json, beside this file, lists what each role may do; a test rewrites it when that changes.
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants
        .GrantAll("admin")
        .Grant("employee", ElarionPermissionSets.TimeTracking.BookTime)
        .Grant("lead", ElarionPermissionSets.TimeTracking.BookTime, ElarionPermissionSets.TimeTracking.PlanTasks)
        .Grant("support", ElarionPermissionSets.Jobs.Read, ElarionPermissionSets.Workflows.Read, ElarionPermissionSets.Mail.Read,
            ElarionPermissionSets.Webhooks.Read)
        .Grant("operator", ElarionPermissionSets.Jobs.Operate, ElarionPermissionSets.Workflows.Operate, ElarionPermissionSets.Mail.Operate,
            ElarionPermissionSets.Settings.Operate)
        // Who may read what everybody did is no matter of operating: a role of its own.
        .Grant("auditor", ElarionPermissionSets.AuditTrail.Operate)));

// Infrastructure capabilities behind the Invoicing module's ports: the collections agency and the OCR engine.
// (The account-standing credit policy is a Core [ModuleContract] with a Core-internal [Service] impl, so it self-registers.)
builder.Services.AddScoped<ICollectionsAgency, LoggingCollectionsAgency>();
builder.Services.AddSingleton<IReceiptReader, FakeReceiptReader>();

// Authentication: a JWT bearer issuer of your choice (Entra, Auth0, Keycloak, …). Locally, the
// Development-only middleware below stamps a dev principal so the sample runs without an issuer.
builder.Services.AddAuthentication("Bearer")
    .AddJwtBearer(options => {
        options.Authority = builder.Configuration["Auth:Authority"];
        options.Audience = builder.Configuration["Auth:Audience"];
        options.RequireHttpsMetadata = false;
    });
builder.Services.AddAuthorization();

// CORS so the Vite dev server (a different origin) can call the operations under /rpc and /mcp from the browser; a
// query is sent with the QUERY method, which the browser preflights.
const string DevCorsPolicy = "dev-frontend";
builder.Services.AddCors(o => o.AddPolicy(DevCorsPolicy, p =>
    p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()
        // The name of a file the browser fetches, such as the export of the audit trail.
        .WithExposedHeaders("Content-Disposition")));

// Telemetry: every Elarion source and meter ("Elarion.*") plus the database signals (Npgsql command spans,
// Npgsql meters) and structured logs, so the Aspire dashboard shows the whole story over OTLP:
// HTTP → handler span → Npgsql span, metrics, and per-request log scopes.
builder.Logging.AddOpenTelemetry(logging => {
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
    logging.AddOtlpExporter();
});
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("Elarion.*")
        .AddSource("Npgsql")
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(m => m
        .AddMeter("Elarion.*")
        .AddMeter("Npgsql")
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter());

// The database commands (db migrate, db status, migration add, …), run with 'dotnet run -- <command>' (ADR-0150).
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

app.UseCors(DevCorsPolicy);
app.UseAuthentication();

// Development-only: stamp a stable dev principal so ICurrentUser resolves without an external issuer. Its roles are the
// ones the X-Elarion-Dev-Roles header lists, comma-separated (X-Elarion-Dev-Roles: support,operator), the switch of the
// framework's development stand-in (Elarion.AspNetCore.ProxyIdentity); without the header it is an admin. So a developer
// or a test acts as a narrower role by sending one header, and the grants above decide what the roles may do. A real
// issuer would mint the user's roles. Outside Development the middleware is not added, and the header means nothing.
if (app.Environment.IsDevelopment())
    app.Use(async (context, next) => {
        if (context.User.Identity?.IsAuthenticated != true) {
            Claim[] roles = context.Request.Headers.TryGetValue(ProxyIdentityDefaults.DevelopmentRolesHeader, out var listed)
                ? listed.ToString()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal)
                    .Select(static role => new Claim(ClaimTypes.Role, role))
                    .ToArray()
                : [new Claim(ClaimTypes.Role, "admin")];
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("sub", "dev-user"), ..roles], "Development"));
        }

        await next();
    });

app.UseElarion(); // snapshot claims into the scoped ICurrentUser
app.UseAuthorization();

// Every Elarion route: the generated [HttpEndpoint] REST routes (e.g. GET /clients/{id}), each operation at
// /rpc/{operation} (POST /rpc/clients.create), /mcp, and the OpenAPI document and GET /session, which stay anonymous.
app.MapElarion().RequireAuthorization();

// The client-event stream (server-sent events) the web app subscribes to: the Jobs page follows jobs.changed through it,
// so a job's state and progress show without a refresh. A subscriber must be signed in and hold the topic's permission
// (jobs.get); everyone else is refused by the endpoint itself. The web app's events client sends the same bearer token
// as its operation client, and a stream ends when the token that opened it expires.
app.MapElarionClientEvents("/events");

await app.RunAsync();
return 0;

/// <summary>The host's entry point, public so a test starts the application with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
