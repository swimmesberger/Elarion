using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.Schema;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// The request body limit a handler declares (spec 0066, ADR-0220), from a module assembly without any web code to a
/// running Kestrel host, whose own limits the declaration has to work with.
/// </summary>
public sealed class RequestLimitsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Microsoft.AspNetCore.Http;

        namespace Sample.Imports {
            [AppModule("Imports")]
            public static partial class ImportsModule;

            public static class Runs {
                public static int Count;
            }

            public sealed record Received(long Length);

            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous, RequestLimits(MaxBytes = 100)]
            [HttpEndpoint(HttpVerb.Post, "notes")]
            public sealed class ImportNote : IHandler<ImportNote.Command, Result<Received>> {
                public sealed record Command(string Text) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) {
                    Runs.Count++;
                    return new(new Received(request.Text.Length));
                }
            }

            [Operation(Transports = OperationTransports.None)]
            [RequestLimits(MaxBytes = 100)]
            [HttpEndpoint(HttpVerb.Post, "secrets")]
            public sealed class ImportSecret : IHandler<ImportSecret.Command, Result<Received>> {
                public sealed record Command(string Text) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) =>
                    new(new Received(request.Text.Length));
            }

            // Above what the test host's server and form options take by default.
            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous, RequestLimits(MaxBytes = 400_000)]
            [HttpEndpoint(HttpVerb.Post, "files")]
            public sealed class ImportFile : IHandler<ImportFile.Command, Result<Received>> {
                public sealed record Command(IFormFile File) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) {
                    Runs.Count++;
                    return new(new Received(request.File.Length));
                }
            }

            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous]
            [HttpEndpoint(HttpVerb.Post, "unlimited")]
            public sealed class ImportAnything : IHandler<ImportAnything.Command, Result<Received>> {
                public sealed record Command(string Text) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) =>
                    new(new Received(request.Text.Length));
            }

            [AllowAnonymous, RequestLimits(MaxBytes = 100), Operation]
            public sealed class ImportRow : IHandler<ImportRow.Command, Result<Received>> {
                public sealed record Command(string Text) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) {
                    Runs.Count++;
                    return new(new Received(request.Text.Length));
                }
            }

            [RequestLimits(MaxBytes = 100), Operation]
            public sealed class ImportSecretRow : IHandler<ImportSecretRow.Command, Result<Received>> {
                public sealed record Command(string Text) : ICommand;

                public ValueTask<Result<Received>> HandleAsync(Command request, CancellationToken ct) =>
                    new(new Received(request.Text.Length));
            }
        }
        """;

    private const int ServerLimit = 200_000;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile(
            "RequestLimits", Source, """elarion.UseInMemory().UseMcp(mcp => mcp.Module("Imports"))"""));

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync() {
        var app = Host.Value(static builder => {
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0")
                .ConfigureKestrel(static kestrel => kestrel.Limits.MaxRequestBodySize = ServerLimit);
            builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(
                static form => form.MultipartBodyLengthLimit = ServerLimit);
        });
        await app.StartAsync(Ct);
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static int Runs() {
        return (int)AppDomain.CurrentDomain.GetAssemblies()
            .Single(static a => a.GetName().Name == "RequestLimits.Modules")
            .GetType("Sample.Imports.Runs")!.GetField("Count")!.GetValue(null)!;
    }

    private static StringContent Json(int textLength) {
        return new StringContent($$"""{"text":"{{new string('a', textLength)}}"}""", Encoding.UTF8, "application/json");
    }

    private static MultipartFormDataContent Form(int fileLength) {
        return new MultipartFormDataContent { { new ByteArrayContent(new byte[fileLength]), "File", "a.bin" } };
    }

    // One test, because it counts the runs of handlers whose assembly is shared by the class.
    [Fact]
    public async Task Spec0066_FR001_ABodyOverTheDeclaredLimit_Answers413WithTheLimit_AndTheHandlerDoesNotRun() {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        (await client.PostAsync("/api/notes", Json(50), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/rpc/imports.importRow", Json(50), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var runs = Runs();

        foreach (var path in new[] { "/api/notes", "/api/rpc/imports.importRow" })
        foreach (var chunked in new[] { false, true }) {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(5_000) };
            request.Headers.TransferEncodingChunked = chunked;
            var answer = await client.SendAsync(request, Ct);

            await ShouldBeTooLargeAsync(answer, 100, $"{path}, chunked: {chunked}");
        }

        await ShouldBeTooLargeAsync(await client.PostAsync("/api/files", Form(450_000), Ct), 400_000, "a form");
        Runs().Should().Be(runs);
    }

    [Fact]
    public async Task Spec0066_FR002_TheDeclaredLimit_RaisesTheServersAndTheFormsLimit() {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        var answer = await client.PostAsync("/api/files", Form(300_000), Ct);

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!["length"]!.GetValue<int>().Should().Be(300_000);
    }

    [Fact]
    public async Task Spec0066_FR003_ACallerTheHandlerRefuses_LearnsThatFirst() {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        (await client.PostAsync("/api/secrets", Json(5_000), Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.PostAsync("/api/rpc/imports.importSecretRow", Json(5_000), Ct)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0066_FR004_ABodyOverTheServersOwnLimit_HasTheSameAnswer() {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        // The length decides, so the answer is there before the body is sent.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/unlimited") { Content = Json(ServerLimit + 1) };
        request.Headers.ExpectContinue = true;

        await ShouldBeTooLargeAsync(await client.SendAsync(request, Ct), ServerLimit, "the server's limit");
    }

    [Fact]
    public async Task Spec0066_FR005_TheLimit_IsOnTheEndpoint_InOpenApisMetadata_AndInTheSchema() {
        await using var app = Host.Value(static builder => builder.WebHost.UseKestrelCore());

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).ToArray();
        var limited = endpoints.Where(static e => e.Metadata.GetMetadata<ElarionRequestLimitMetadata>() is not null).ToArray();
        limited.Should().HaveCount(5);
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
            endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(static p => p.StatusCode == 413)
                .Should().Be(limited.Contains(endpoint), "{0} documents 413 exactly when it declares a limit", endpoint.RoutePattern.RawText);

        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(app.Services, new OperationSchemaExportOptions {
            HttpEndpoints = HttpEndpointContracts.Read(app)
        }))!;
        var endpointSchema = schema["endpoints"]!["imports.importNote"]!;
        endpointSchema["maxRequestBytes"]!.GetValue<long>().Should().Be(100);
        endpointSchema["errors"]!["request.too_large"]!["data"]!["properties"]!["maxBytes"]!["type"]!.GetValue<string>()
            .Should().Be("integer");
        schema["methods"]!["imports.importRow"]!["maxRequestBytes"]!.GetValue<long>().Should().Be(100);
        schema["endpoints"]!["imports.importAnything"]!["maxRequestBytes"].Should().BeNull();
    }

    [Fact]
    public async Task Spec0066_FR002_AHostsOwnSizeLimitOnTheEndpoint_IsNotRaised() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddElarionHttpJson();
        await using var app = builder.Build();
        var typeInfo = ElarionFrameworkJsonContext.Default.RequestTooLargeData;
        app.MapPost("/note", async context => {
            var body = await ElarionHttpEndpointBinder.ReadJsonBodyAsync(context, typeInfo);
            if (body.Failure != ElarionHttpEndpointBinder.BodyFailure.None)
                await ElarionHttpEndpointBinder.WriteBodyProblemAsync(context, body.Failure);
        }).LimitElarionRequestBody(1_000).WithMetadata(new RequestSizeLimitAttribute(50));
        await app.StartAsync(Ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        var body = "{\"maxBytes\":1" + new string(' ', 200) + "}";
        await ShouldBeTooLargeAsync(
            await client.PostAsync("/note", new StringContent(body, Encoding.UTF8, "application/json"), Ct), 50, "the host's limit");
    }

    private static async Task ShouldBeTooLargeAsync(HttpResponseMessage answer, long maxBytes, string because) {
        answer.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, because);
        answer.Content.Headers.ContentType.Should().Be(new MediaTypeHeaderValue("application/problem+json"));
        var problem = JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!;
        problem["code"]!.GetValue<string>().Should().Be("request.too_large", because);
        problem["data"]!["maxBytes"]!.GetValue<long>().Should().Be(maxBytes, because);
    }
}
