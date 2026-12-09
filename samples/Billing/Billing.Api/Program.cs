using System.Security.Claims;
using Billing.Application.Modules.Invoicing.Services;
using Billing.Application.Persistence;
using Billing.Infrastructure.Email;
using Elarion.Auditing.EntityFrameworkCore;
using Elarion.Migrations;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateSlimBuilder(args);
// The slim builder leaves HTTPS out; the launch profile serves https://localhost, where Kestrel speaks HTTP/2.
builder.WebHost.UseKestrelHttpsConfiguration();

// The migration plan, applied before the host reports ready. The application's stream holds the EF Core model's schema
// as a script, Migrations/V…__create_schema.sql, which 'dotnet run -- migration add create_schema --from-dbcontext
// BillingDbContext' wrote from the model (ADR-0188); later changes are scripts of their own. The framework stores
// written on the SQL session ship their tables as migration streams of their own (the outbox's, the audit trail's and
// the actor snapshots', ADR-0145). Registered before AddElarion, so it starts before the outbox worker: hosted services
// start in registration order.
builder.Services.AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, "Billing.Api.Migrations."));

// The composition entry (ADR-0152). The database is named once: PostgreSQL, whose scoped SQL session is the unit of work
// of every request; the connection string is injected by the Aspire AppHost ("billing"), and the build-time schema tool
// builds the host without it and never connects. BillingDbContext lives in the application's persistence layer and is
// created on the session's connection and enlisted in its transaction, so the context, the session and the framework
// stores commit together. Because the database is PostgreSQL and the packages are referenced, the entry also registers
// what the composed modules use: the transactional outbox for integration events, the audit trail of the [Auditable]
// handlers (CreateClient, CreateInvoice), the dunning actor's state snapshots, the handler cache with its PostgreSQL
// second level, the resilience runtime and the generated policies, the validator, the scheduler, and every module's and
// assembly's services. MCP and OpenAPI are served because their packages are referenced.
builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("billing"))
    .UseDbContext<BillingDbContext>((options, connection) => options.UseNpgsql(connection))
    .UseMcp(mcp => mcp.ServerName = "Billing")
    .UseOpenApi()
    // Who may call (ADR-0141): every handler requires a signed-in caller holding the permission named like its
    // operation (clients.create, invoices.list, …) unless it declares otherwise — the same check on the operation wire,
    // MCP and HTTP. Here every permission is granted to the admin role.
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants.GrantAll("admin")));

// Change capture adds the field-level changes of the context's [Audited] entities to the audit trail.
builder.Services.AddElarionAuditChangeCapture<BillingDbContext>();

// Infrastructure capability: the concrete email sender behind the module's port. (The account-standing
// credit policy is a Core [ModuleContract] with a Core-internal [Service] impl — so it self-registers.)
builder.Services.AddScoped<IInvoiceEmailSender, SmtpInvoiceEmailSender>();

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
    p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

// Telemetry: every Elarion source and meter ("Elarion.*") plus the database signals (Npgsql command spans,
// Npgsql + EF Core meters) and structured logs, so the Aspire dashboard shows the whole story over OTLP:
// HTTP → handler span → EF/Npgsql span, metrics, and per-request log scopes.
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
        .AddMeter("Npgsql", "Microsoft.EntityFrameworkCore")
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter());

// The database commands (db migrate, db status, migration add, …), run with 'dotnet run -- <command>' (ADR-0150).
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

app.UseCors(DevCorsPolicy);
app.UseAuthentication();

// Development-only: stamp a stable dev principal so ICurrentUser resolves without an external issuer. It
// carries the admin role, which the grant above gives every permission, so the authorization checks pass
// locally; a real issuer would mint the user's roles.
if (app.Environment.IsDevelopment())
    app.Use(async (context, next) => {
        if (context.User.Identity?.IsAuthenticated != true)
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [
                        new Claim("sub", "dev-user"),
                        new Claim(ClaimTypes.Role, "admin")
                    ],
                    "Development"));
        await next();
    });

app.UseElarion(); // snapshot claims into the scoped ICurrentUser
app.UseAuthorization();

// Every Elarion route: the generated [HttpEndpoint] REST routes (e.g. GET /clients/{id}), each operation at
// /rpc/{operation} (POST /rpc/clients.create), /mcp, and the OpenAPI document and GET /session, which stay anonymous.
app.MapElarion().RequireAuthorization();

await app.RunAsync();
return 0;
