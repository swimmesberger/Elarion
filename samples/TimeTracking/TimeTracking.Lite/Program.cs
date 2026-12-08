using System.Security.Claims;
using Elarion.Migrations;

// A second application over the sample's modules: it tracks time and reports on it, and pays nobody. Its generated
// bootstrapper composes what it references, TimeTracking and Statistics (ADR-0152); Payroll is not composed, so the
// database never gets a payroll schema and Statistics's earnings report, whose optional source is Payroll, answers the
// generic not-found (ADR-0171). The wiring is the main host's, TimeTracking.Api, without its command line and its
// host-wide decorator.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddElarionMigrations();

builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("TimeTracking"))
    .EnforceModuleBoundaries()
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants.GrantAll("admin")));

var app = builder.Build();

// Demo principal, as in TimeTracking.Api: every request runs as a fixed administrator.
app.Use(async (context, next) => {
    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("sub", "demo-user"), new Claim(ClaimTypes.Role, "admin")], "Demo"));
    await next();
});
app.UseElarion();
app.MapElarion();

await app.RunAsync();

// Exposes the entry point to WebApplicationFactory-based tests, which reference it through an extern alias: the main
// host's entry point is a public Program too.
public partial class Program;
