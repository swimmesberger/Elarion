using System.Security.Claims;
using Elarion.Abstractions.Modules;
using TimeTracking.Api;

// The host is an application that references Elarion, so it gets the generated bootstrapper (ADR-0152): the TimeTracking
// module with its CSV part, and Payroll, from the referenced assemblies' manifests. Both are named switchable, so
// Modules:{Name}:Enabled can switch either off; the host refuses to start with Payroll on and TimeTracking off, because
// Payroll injects TimeTracking's contract (ADR-0140).
[assembly: SwitchableModules("Payroll", "TimeTracking")]

var builder = WebApplication.CreateBuilder(args);

// The plan runs every module's migration stream, TimeTracking's in its own schema (ADR-0143); the host has no scripts
// of its own.
builder.Services.AddElarionMigrations();

// The composition entry: the application's one database, and its session as the unit of work (ADR-0142); every module
// in dependency order (TimeTracking, then Payroll, then Statistics, which reads both), each with its parts, each behind
// its switch; the kernel services of every assembly, among them StaffDirectory, the host's implementation of
// TimeTracking's required port (ADR-0153). Module roles (ADR-0172, ADR-0248): db migrate gives each module with a
// schema a role of its own that may read the other modules' read surfaces and nothing else of their schemas, and runs
// each module's migrations under it; the host serves as the login, which inherits every role, so between its modules the
// build is the boundary. A host that runs as one module (RunAs) is refused by the database what lies outside it, as the
// tests' TimeTrackingHost.RunningAs shows. Every operation requires a signed-in caller
// holding the permission named like it (ADR-0141); the admin role holds them all.
builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("TimeTracking"))
    .UseModuleRoles()
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants.GrantAll("admin")));

// What the host-wide OperationLogDecorator records: it wraps the handlers of every module assembly (ADR-0146).
builder.Services.AddSingleton<OperationLog>();

// The application's command line (ADR-0150, ADR-0163): `dotnet run -- composition` writes the composition document,
// elarion-composition.json, which says what this host composes for the tool that deploys it; `db …` runs the database
// commands. Any other arguments start the application.
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

// Demo principal: every request runs as a fixed administrator so the sample needs no issuer. Replace it with real
// authentication (JWT bearer, Identity, …); see samples/Billing.
app.Use(async (context, next) => {
    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("sub", "demo-user"), new Claim(ClaimTypes.Role, "admin")], "Demo"));
    await next();
});
app.UseElarion();
app.MapElarion();

await app.RunAsync();
return 0;

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
