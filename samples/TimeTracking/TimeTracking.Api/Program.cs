using System.Security.Claims;
using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.Authorization;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using TimeTracking.Api;

// The bootstrapper is generated from the referenced assemblies' manifests: the TimeTracking module with its CSV part,
// and Payroll. Both are named switchable, so Modules:{Name}:Enabled can switch either off; the host refuses to start
// with Payroll on and TimeTracking off, because Payroll injects TimeTracking's contract (ADR-0140).
[assembly: GenerateModuleBootstrapper]
[assembly: SwitchableModules("Payroll", "TimeTracking")]

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("TimeTracking")
                       ?? throw new InvalidOperationException("Missing connection string 'TimeTracking'.");

// The application's one database, and its session as the unit of work (ADR-0142): the modules' tables live in it,
// each module in its own schema.
builder.Services.AddElarionPostgreSql(connectionString);

// Who may call (ADR-0141): every handler requires a signed-in caller holding the permission named like its
// operation (timeTracking.record, payroll.payslip, …). The one grant line gives the admin role every permission.
builder.Services.AddElarionCurrentUser(options => options.UserIdClaimType = "sub");
builder.Services.AddElarionAuthorization(grants => grants.GrantAll("admin"));

// Every module in dependency order (TimeTracking before Payroll), each with its parts, each behind its switch. It also
// registers the migration stream of TimeTracking, which declares its schema (ADR-0143): outside the switch, because a
// switched-off module keeps its tables and its migrations still run.
builder.Services.AddElarion(builder.Configuration);
builder.Services.AddElarionHttpJson();

// What the host-wide OperationLogDecorator records: it wraps the handlers of every module assembly (ADR-0146).
builder.Services.AddSingleton<OperationLog>();

// The host has no scripts of its own: the plan is TimeTracking's stream, found through the module.
builder.Services.AddElarionMigrations();

var app = builder.Build();

// Demo principal: every request runs as a fixed administrator so the sample needs no issuer. Replace it with real
// authentication (JWT bearer, Identity, …); see samples/Billing.
app.Use(async (context, next) => {
    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("sub", "demo-user"), new Claim(ClaimTypes.Role, "admin")], "Demo"));
    await next();
});
app.UseElarionCurrentUser();

app.MapElarionEndpoints(app.Configuration);

app.Run();

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
