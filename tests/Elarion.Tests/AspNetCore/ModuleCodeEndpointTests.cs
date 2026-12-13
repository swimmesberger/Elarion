using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// A route a module maps through its <c>MapEndpoints</c> hook is module code (ADR-0172), like its handlers: the generated
/// mapping puts <see cref="ModuleCodeMetadata"/> on it, and the Elarion route map runs it as the module's code when the
/// host enforces module boundaries, so its statements take on the module's database role, not the application's.
/// </summary>
public sealed class ModuleCodeEndpointTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static class ShopModule;

    [Theory]
    [InlineData("/shop/handler")]
    [InlineData("/shop/delegate")]
    public async Task AModulesRoute_RunsAsTheModulesCode_WhenTheHostTracksModuleCode(string path) {
        await using var app = await StartAsync(tracked: true);

        var body = await app.GetTestClient().GetStringAsync(path, Ct);

        body.Should().Be(typeof(ShopModule).FullName);
    }

    [Fact]
    public async Task ARouteWithoutTheMetadata_RunsAsTheApplication() {
        await using var app = await StartAsync(tracked: true);

        var body = await app.GetTestClient().GetStringAsync("/host", Ct);

        body.Should().Be("none");
    }

    [Fact]
    public async Task AModulesRoute_RunsAsTheApplication_WhenTheHostDoesNotTrackModuleCode() {
        await using var app = await StartAsync(tracked: false);

        var body = await app.GetTestClient().GetStringAsync("/shop/handler", Ct);

        body.Should().Be("none");
    }

    [Fact]
    public async Task TheModulesCode_EndsWithTheRequest() {
        await using var app = await StartAsync(tracked: true);

        await app.GetTestClient().GetStringAsync("/shop/handler", Ct);

        ModuleCode.Current.Should().BeNull();
    }

    private static async Task<WebApplication> StartAsync(bool tracked) {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        if (tracked)
            builder.Services.AddSingleton(ModuleCodeTracking.Instance);
        var app = builder.Build();
        app.UseRouting();
        // What the generated mapping does: the module's own routes on a group that carries the metadata, a host route
        // beside them without it.
        var map = new ElarionEndpointMap(static (endpoints, _) => {
            var group = endpoints.MapGroup(string.Empty);
            var shop = group.MapGroup("/shop").WithMetadata(new ModuleCodeMetadata(typeof(ShopModule)));
            // A minimal-API handler, whose request delegate is built after the conventions, and a plain request delegate.
            shop.MapGet("/handler", static () => CurrentCode());
            shop.Map("/delegate", static context => context.Response.WriteAsync(CurrentCode()));
            group.MapGet("/host", static () => CurrentCode());
            return group;
        });
        map.Map(app, app.Configuration);
        await app.StartAsync(Ct);
        return app;
    }

    private static string CurrentCode() => ModuleCode.Current?.FullName ?? "none";
}
