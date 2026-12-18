using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.AspNetCore;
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

namespace Elarion.Tests.AspNetCore.OpenApi;

/// <summary>
/// Spec 0080 (ADR-0236): each OpenAPI document the package adds is a document of the build-time export, at the path it
/// is served at, and it is the document the host serves.
/// </summary>
public sealed class BuildTimeDocumentTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0080_FR002_EachDocumentIsTheServedDocument_WithoutServers() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddElarionOpenApi();
        // An HTTP API's document, named as a host may name it; Microsoft serves it in lower case.
        builder.Services.AddElarionOpenApi("Public-V1",
            static options => options.ShouldInclude = static description => description.GroupName == "public-v1");
        // Added twice, still one document.
        builder.Services.AddElarionOpenApi();

        await using var app = builder.Build();
        Route(app, "/status");
        Route(app, "/api/v1/notes").WithGroupName("public-v1");
        app.MapOpenApi().AllowAnonymous();
        await app.StartAsync(Ct);
        try {
            using var client = new HttpClient {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First())
            };
            var documents = app.Services.GetServices<IBuildTimeDocument>().ToList();
            documents.Select(static document => document.Path).Should().Equal("openapi/v1.json", "openapi/public-v1.json");

            foreach (var document in documents) {
                var served = JsonNode.Parse(await client.GetStringAsync("/" + document.Path, Ct))!.AsObject();
                served.Remove("servers");
                using var stream = new MemoryStream();
                await document.WriteAsync(app.Services, stream, Ct);
                var written = JsonNode.Parse(stream.ToArray())!.AsObject();

                written.ContainsKey("servers").Should().BeFalse("a document written outside a request has no servers");
                JsonNode.DeepEquals(written, served).Should().BeTrue($"{document.Path} is the served document:\n{written}\n{served}");
            }

            Paths(await WriteAsync(app, documents[0])).Should().Equal("/status");
            Paths(await WriteAsync(app, documents[1])).Should().Equal("/api/v1/notes");
        }
        finally {
            await app.StopAsync(Ct);
        }
    }

    private static async Task<JsonObject> WriteAsync(WebApplication app, IBuildTimeDocument document) {
        using var stream = new MemoryStream();
        await document.WriteAsync(app.Services, stream, Ct);
        return JsonNode.Parse(stream.ToArray())!.AsObject();
    }

    private static IEnumerable<string> Paths(JsonObject document) {
        return document["paths"]!.AsObject().Select(static path => path.Key);
    }

    // A route ApiExplorer describes: a request delegate with a method to describe.
    private static IEndpointConventionBuilder Route(IEndpointRouteBuilder endpoints, string path) {
        return endpoints.MapGet(path, (RequestDelegate)(static _ => Task.CompletedTask))
            .WithMetadata(((Action)RouteShape).Method);
    }

    private static void RouteShape() {
    }
}
