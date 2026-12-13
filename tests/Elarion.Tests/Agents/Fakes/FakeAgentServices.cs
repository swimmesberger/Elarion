using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Agents.Fakes;

/// <summary>The fake model endpoint and the fake remote MCP server (at <c>/mcp</c>), on one loopback port.</summary>
public sealed class FakeAgentServices : IAsyncDisposable {
    private readonly WebApplication _app;

    private FakeAgentServices(WebApplication app, FakeModelEndpoint model, FakeMcpServer mcp) {
        _app = app;
        Model = model;
        Mcp = mcp;
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        BaseUrl = new Uri(address);
    }

    public FakeModelEndpoint Model { get; }

    public FakeMcpServer Mcp { get; }

    /// <summary>The endpoint's origin, such as <c>http://127.0.0.1:54321/</c>.</summary>
    public Uri BaseUrl { get; }

    public Uri McpUrl => new(BaseUrl, "/mcp");

    public static async Task<FakeAgentServices> StartAsync() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var model = new FakeModelEndpoint();
        var mcp = new FakeMcpServer();
        mcp.Map(app, "/mcp");
        model.Map(app);
        await app.StartAsync();
        return new FakeAgentServices(app, model, mcp);
    }

    public async ValueTask DisposeAsync() {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
