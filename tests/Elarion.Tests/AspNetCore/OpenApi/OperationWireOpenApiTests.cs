using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit;
using ResultUnit = Elarion.Abstractions.Results.Unit;

namespace Elarion.Tests.AspNetCore.OpenApi;

/// <summary>
/// The OpenAPI document of the operation wire (ADR-0161, spec 0034): one path item per operation, the operation name as
/// its <c>operationId</c>, and a query under <c>query</c> as well as <c>post</c> in OpenAPI 3.2.
/// </summary>
public sealed class OperationWireOpenApiTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record FindThings(string? Name = null) : IQuery;

    public sealed record CreateThing(string Name);

    public sealed record ThingResponse(string Value);

    [Fact]
    public async Task EachOperation_IsAPathItem_NamedByItsOperationId() {
        var document = await DocumentAsync();

        var paths = document.GetProperty("paths");
        var create = paths.GetProperty("/rpc/things.create");
        create.EnumerateObject().Select(static p => p.Name).Should().NotContain(["get", "query"]);
        create.GetProperty("post").GetProperty("operationId").GetString().Should().Be("things.create");
        create.GetProperty("post").GetProperty("tags").EnumerateArray().Select(static t => t.GetString())
            .Should().Equal("Things");
        create.GetProperty("post").GetProperty("requestBody").GetProperty("content")
            .TryGetProperty("application/json", out _).Should().BeTrue();
        create.GetProperty("post").GetProperty("responses").TryGetProperty("200", out _).Should().BeTrue();
        paths.TryGetProperty("/rpc/{operation}", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AnOperationWithoutAValue_Documents204() {
        var document = await DocumentAsync();

        document.GetProperty("paths").GetProperty("/rpc/things.remove").GetProperty("post").GetProperty("responses")
            .TryGetProperty("204", out _).Should().BeTrue();
    }

    [Fact]
    public async Task OpenApi32_DescribesAQuery_UnderQuery_AndPost() {
        var document = await DocumentAsync();

        document.GetProperty("openapi").GetString().Should().StartWith("3.2");
        var find = document.GetProperty("paths").GetProperty("/rpc/things.find");
        find.GetProperty("query").GetProperty("operationId").GetString().Should().Be("things.find");
        find.GetProperty("post").TryGetProperty("operationId", out _).Should().BeFalse();
        find.GetProperty("post").GetProperty("requestBody").GetProperty("content")
            .TryGetProperty("application/json", out _).Should().BeTrue();
    }

    [Fact]
    public async Task OpenApi31_DescribesAQuery_UnderPostOnly() {
        var document = await DocumentAsync(static options => options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);

        document.GetProperty("openapi").GetString().Should().StartWith("3.1");
        var find = document.GetProperty("paths").GetProperty("/rpc/things.find");
        find.EnumerateObject().Select(static p => p.Name).Should().NotContain("query");
        find.GetProperty("post").GetProperty("operationId").GetString().Should().Be("things.find");
    }

    private static async Task<JsonElement> DocumentAsync(Action<OpenApiOptions>? configure = null) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
        var things = new OperationClientMetadata { Module = "Things" };
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<CreateThing, ThingResponse>("things.create",
                static (request, _, _) => ValueTask.FromResult(Result<ThingResponse>.Success(new ThingResponse(request.Name))),
                OperationTransports.Rpc, client: things)
            .MapDelegate<FindThings, ThingResponse>("things.find",
                static (_, _, _) => ValueTask.FromResult(Result<ThingResponse>.Success(new ThingResponse("found"))),
                OperationTransports.Rpc, client: things)
            .MapDelegate<CreateThing, ResultUnit>("things.remove",
                static (_, _, _) => ValueTask.FromResult(Result<ResultUnit>.Success(default)),
                OperationTransports.Rpc, client: things)
            .Freeze());
        builder.Services.AddElarionOperations();
        builder.Services.AddElarionOpenApi(configure);

        await using var app = builder.Build();
        app.MapElarionOperations();
        app.MapOpenApi();
        await app.StartAsync(Ct);
        try {
            using var client = new HttpClient {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First())
            };
            var json = await client.GetStringAsync("/openapi/v1.json", Ct);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        finally {
            await app.StopAsync(Ct);
        }
    }
}
