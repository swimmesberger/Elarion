using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.AspNetCore;
using Elarion.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0054 in a request: a web host answers the configured public base URL whatever the request shows, and, unset,
/// the request's own only in the Development environment.
/// </summary>
public sealed class PublicBaseUrlHttpTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Development_Unset_AnswersTheRequestsBaseUrl_WithItsPathBase() {
        await using var app = WebHost(Environments.Development, configured: null);
        app.UsePathBase("/suite");
        await StartAsync(app);

        var answer = await AskAsync(app, "/suite/base");

        answer.Should().Be(new Uri(Address(app), "/suite/ai-gateway/v1").AbsoluteUri);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task Production_Unset_AnswersNone_WhateverTheHostHeaderSays() {
        await using var app = WebHost(Environments.Production, configured: null);
        await StartAsync(app);

        var answer = await AskAsync(app, "/base", host: "attacker.example");

        answer.Should().Be("none");
        await app.StopAsync(Ct);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Configured_IsTheAnswer_NotTheAddressTheRequestShows(string environment) {
        await using var app = WebHost(environment, configured: "https://gateway.example.com");
        await StartAsync(app);

        var answer = await AskAsync(app, "/base", host: "internal:8080");

        answer.Should().Be("https://gateway.example.com/ai-gateway/v1");
        await app.StopAsync(Ct);
    }

    private static async Task StartAsync(WebApplication app) {
        app.UseElarion();
        app.MapElarion();
        app.MapGet("/base", static (IPublicBaseUrl publicBaseUrl) =>
            publicBaseUrl.Find() is null ? "none" : publicBaseUrl.ToAbsoluteUrl("/ai-gateway/v1").AbsoluteUri);
        await app.StartAsync(Ct);
    }

    private static async Task<string> AskAsync(WebApplication app, string path, string? host = null) {
        using var client = new HttpClient { BaseAddress = Address(app) };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (host is not null) request.Headers.Host = host;
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }

    // A web host composed like a generated one, with no module of its own.
    private static WebApplication WebHost(string environment, string? configured) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        if (configured is not null) builder.Configuration[PublicBaseUrl.ConfigurationKey] = configured;
        ElarionComposition.Compose(builder, static e => e.UseInMemory(), static e => {
            e.Services.AddSingleton(new ElarionEndpointMap(static (endpoints, _) => endpoints.MapGroup(string.Empty)));
            AspNetCorePackageDefaults.Register(e);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder.Build();
    }

    private static Uri Address(WebApplication app) {
        return new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }
}
