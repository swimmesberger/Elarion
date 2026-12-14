using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace AguiSpike.FakeModel;

/// <summary>The scripted fake model endpoint on its own loopback port.</summary>
public sealed class FakeModelHost : IAsyncDisposable {
    private readonly WebApplication _app;

    private FakeModelHost(WebApplication app, FakeModelEndpoint model) {
        _app = app;
        Model = model;
        BaseUrl = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    public FakeModelEndpoint Model { get; }

    public Uri BaseUrl { get; }

    public static async Task<FakeModelHost> StartAsync() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var model = new FakeModelEndpoint();
        model.Map(app);
        await app.StartAsync();
        return new FakeModelHost(app, model);
    }

    public async ValueTask DisposeAsync() {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
