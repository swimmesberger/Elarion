// Inbox: a shared inbox in which an independent agent drafts the answers (ADR-0328). The agent is a service account an
// administrator makes and gives instructions on a page while the application runs. It wakes when a mail arrives, reads it with its
// own rights and writes a draft. A person sends it: no agent can, whatever its account may do.

using System.Security.Claims;
using Elarion.Agents;
using Inbox.Api;
using Inbox.Api.Modules.Mails;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddElarionMigrations(static o => o.AddScripts(typeof(Program).Assembly, "Inbox.Api.Migrations."));

builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("inbox"))
    .UseCurrentUser(static user => user.UserIdClaimType = "sub")
    .UseAuthorization(static grants => grants.GrantAll("admin"))
    .UseAgents(agents => agents
        .ModelEndpoint(endpoint => endpoint.Bind(builder.Configuration.GetSection("Agents:ModelEndpoint")))
        // What the application offers to every independent agent, and what can wake one. Which of it an agent gets follows from the
        // permissions of its account: one that may read mails hears of mails.
        .IndependentAgents(static independent => independent
            .Module("Mails")
            .Occasion(MailsModule.MailArrives, "A mail arrived", "mails.get"))));

// The agent runtime. This one follows a script, so the sample runs without a model. An application references
// Elarion.Agents.Copilot instead, which brings its own, and names its model endpoint in appsettings.json.
builder.Services.AddSingleton<IAgentRuntime, ScriptedAgentRuntime>();

var app = builder.Build();

// Demo principal: every request runs as a fixed administrator. An application signs its people in.
app.Use(async (context, next) => {
    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "demo-admin"), new Claim(ClaimTypes.Role, "admin")], "Demo"));
    await next();
});

app.UseElarion();
app.MapElarion();
app.MapElarionHealth();

// The web UI of Inbox.Web, from inside this host (ADR-0259): what no route above matches.
app.MapElarionWebUi();

await app.RunAsync();

/// <summary>The host's entry point, public so a test starts the application with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
