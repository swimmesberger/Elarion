using System.Security.Claims;
using System.Text.Json;
using AguiSpike.AgUi;
using AguiSpike.FakeModel;
using AguiSpike.Modules;
using AguiSpike.Questions;
using Elarion.AspNetCore;

// The spike's host: the agents of a Notes module on the real agent runtime, the turn spoken as AG-UI at POST /agui.
// Nothing leaves the machine: the model endpoint is the scripted fake on a loopback port, and the runtime's other
// traffic goes to a port that refuses.

var runtimePath = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH")
                  ?? throw new InvalidOperationException("Set COPILOT_CLI_PATH to the agent runtime.");
var approvalSeconds = int.Parse(Environment.GetEnvironmentVariable("SPIKE_APPROVAL_SECONDS") ?? "600");
var fake = await FakeModelHost.StartAsync();

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSingleton<NotesStore>();
builder.Services.AddSingleton<TurnBridge>();
builder.Services.AddSingleton(fake);
builder.Services.AddSingleton<QuestionTurns>();
builder.AddElarion(elarion => elarion.UseInMemory()
    .UseAgents(agents => {
        agents.Options.ApprovalTimeout = TimeSpan.FromSeconds(approvalSeconds);
        agents.Options.SessionDirectory = Path.Combine(AppContext.BaseDirectory, "agent-sessions");
        agents.ModelEndpoint(endpoint => {
                endpoint.BaseUrl = fake.BaseUrl;
                endpoint.ApiKey = "test-key-0123456789";
            })
            .Agent("assistant", agent => agent.Instructions("Keep the user's notes.").Module("Notes"));
    })
    .UseCopilotAgentRuntime(runtime => {
        runtime.RuntimePath = runtimePath;
        runtime.BaseDirectory = Path.Combine(AppContext.BaseDirectory, "agent-runtime");
        runtime.Environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        runtime.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        runtime.Environment["NO_PROXY"] = "127.0.0.1,localhost";
    }));

var app = builder.Build();
app.MapGet("/healthz", () => Results.Text("ok"));

// Sign-in for the spike only: the X-Spike-User header names the user. A real host authenticates as it always does.
app.Use((context, next) => {
    if (context.Request.Headers["X-Spike-User"].ToString() is { Length: > 0 } user)
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "spike"));
    return next(context);
});

// The page (web/dist, built with npm run build) on the same origin as /agui.
var web = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "web", "dist"));
if (Directory.Exists(web))
    app.UseStaticFiles(new StaticFileOptions {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(web), RequestPath = "/app"
    });

var alt = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "web-alt", "dist"));
if (Directory.Exists(alt))
    app.UseStaticFiles(new StaticFileOptions {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(alt), RequestPath = "/alt"
    });

app.UseElarion();
app.MapElarion();

// The AG-UI run: the body is a RunAgentInput, the answer AG-UI's SSE. Binding the body here, as JSON, and handing it to
// a stream handler keeps the dispatch pipeline (authorization, the scope and its user, audit) as for any operation.
app.MapPost("/agui", async (HttpContext context) => {
    using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
    return ElarionHttpResults.ToStreamResult<AgUiRunRequest, JsonElement>(
        new AgUiRunRequest { Input = body.RootElement.Clone() });
});

// Questions to the user: the Copilot SDK's ask_user, outside Elarion's runtime (which wires no user-input handler).
app.MapPost("/agui/questions", async (HttpContext context, QuestionTurns questions) => {
    using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    await questions.RunAsync(body.RootElement.Clone(), context.Response.Body, context.RequestAborted);
});

// The fake endpoint's log, for the report.
app.MapGet("/spike/model-log", () => Results.Text(string.Join("\n", fake.Model.Requests.Select(static r =>
    $"{r.Sequence} {r.Method} {r.Path} model={r.Model} messages={r.MessageCount} tools=[{string.Join(",", r.ToolNames)}] -> {r.Reply}"))));

app.MapGet("/spike/model-tools", () => Results.Text(
    fake.Model.Requests.LastOrDefault(static r => r.Body?["tools"] is not null)?.Body?["tools"]?.ToJsonString() ?? "[]",
    "application/json"));

app.Lifetime.ApplicationStopped.Register(() => fake.DisposeAsync().AsTask().GetAwaiter().GetResult());
await app.RunAsync();

namespace AguiSpike.AgUi {
    [Elarion.Abstractions.Modules.AppModule("AgUi")]
    public static partial class AgUiModule;
}
