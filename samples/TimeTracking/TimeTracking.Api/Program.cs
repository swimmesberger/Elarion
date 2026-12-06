using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;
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

// Every module in dependency order (TimeTracking before Payroll), each with its parts, each behind its switch. It also
// registers the migration stream of TimeTracking, which declares its schema (ADR-0143): outside the switch, because a
// switched-off module keeps its tables and its migrations still run.
builder.Services.AddElarion(builder.Configuration);
builder.Services.AddElarionHttpJson();

// The host has no scripts of its own: the plan is TimeTracking's stream, found through the module.
builder.Services.AddElarionMigrations();

var app = builder.Build();

app.MapElarionEndpoints(app.Configuration);

app.Run();

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
