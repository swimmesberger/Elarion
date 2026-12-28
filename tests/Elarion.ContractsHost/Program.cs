// An application with released contracts, whose build compares them (see the project file). Nobody runs it: the export builds the
// host and starts nothing, so the database need not exist.

using Elarion.Abstractions.Modules;
using Elarion.Settings;

// The one module the packages bring. Its operations may change, so appsettings.json switches it off.
[assembly: SwitchableModules("Jobs")]

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddElarionMigrations();
builder.AddElarion(elarion => elarion
    .UsePostgreSql("Host=localhost;Database=contracts")
    .UseAuthorization(grants => grants.GrantAllToAuthenticated()));
builder.Services.AddElarionSettings();
builder.Services.AddElarionSqlSettings();
builder.Services.AddElarionOpenApi();
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseAuthentication();
app.UseElarion();
app.UseAuthorization();
app.MapElarionHttpApi("public", "/api/v1");
app.MapElarion();
app.MapElarionClientEvents();

await app.RunAsync();
