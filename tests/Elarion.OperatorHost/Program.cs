using Elarion;
using Elarion.Agents;
using Elarion.OperatorHost;
using Elarion.Sql.PostgreSql;

[assembly: Elarion.Abstractions.Modules.OptInModules("AppPasswords", "AuditTrail", "IndependentAgents", "Jobs", "Settings", "Tenants", "Workflows")]

// The operator modules in one host, for the schemas of the pages their packages carry. After a change to an operation, write
// them again from the repository root (one --ui-package per page) and commit them:
//   dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
//     --assembly tests/Elarion.OperatorHost/bin/Release/net11.0/Elarion.OperatorHost.dll \
//     --output .scratch/operator-host.json --ui-package src/Elarion.Jobs/web
// The export starts nothing, so no database is needed.
var builder = WebApplication.CreateBuilder(args);

builder.AddElarion(elarion => elarion
    .UseTenantStores(PostgreSqlTenantStores.On(builder.Configuration.GetConnectionString("Default") ?? "Host=unused;Database=unused"))
    .UseAgents(static agents => agents.IndependentAgents(static _ => { }))
    .UseAuthorization(static grants => grants.GrantAll("operator")));

// The agents need a runtime to be there, also where only their schema is asked for.
builder.Services.AddSingleton<IAgentRuntime, NoAgentRuntime>();

var app = builder.Build();

app.UseElarion();
app.MapElarion();

await app.RunAsync();
