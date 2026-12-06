using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;
using TimeTracking.Api;

// The bootstrapper is generated from the referenced assemblies' manifests: the TimeTracking module with its CSV part,
// and Payroll. Both are named switchable, so Modules:{Name}:Enabled can switch either off; the host refuses to start
// with Payroll on and TimeTracking off, because Payroll injects TimeTracking's contract (ADR-0140).
[assembly: GenerateModuleBootstrapper]
[assembly: SwitchableModules("Payroll", "TimeTracking")]

var builder = WebApplication.CreateBuilder(args);

// Every module in dependency order (TimeTracking before Payroll), each with its parts, each behind its switch.
builder.Services.AddElarion(builder.Configuration);
builder.Services.AddElarionHttpJson();

var app = builder.Build();

app.MapElarionEndpoints(app.Configuration);

app.Run();

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
