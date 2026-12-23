// Notebook: two modules, Pages and Comments, whose contracts both reach the formatted text of the shared kernel
// (Notebook.Text). That assembly is marked [assembly: SharedJsonMetadata], so its types are described once, in the
// generated Notebook.Text.ElarionSharedJsonMetadata; each module's generated metadata leaves them out and its registration
// contributes the shared class (ADR-0180). The application is published with NativeAOT: the JSON metadata is generated
// code throughout, no reflection.

var builder = WebApplication.CreateSlimBuilder(args);

// The composition entry (ADR-0152). No database: UseInMemory() registers the in-memory stand-ins of the framework stores.
// It composes both modules: their handlers, their stores, and their JSON metadata, the shared class once. The operations
// of both are MCP tools at /mcp, because the host chooses them (ADR-0234).
builder.AddElarion(elarion => elarion
    .UseInMemory()
    .UseMcp(mcp => mcp.Module("Pages").Module("Comments")));

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));

app.UseElarion();

// The generated endpoints of the handlers' [HttpEndpoint]s, the operations at /rpc/{operation}, and the session.
app.MapElarion();

// The web UI of Notebook.Web, from inside this executable (ADR-0259): what no route above matches.
app.MapElarionWebUi();

await app.RunAsync();

// Exposes the entry point to WebApplicationFactory-based tests.
public partial class Program;
