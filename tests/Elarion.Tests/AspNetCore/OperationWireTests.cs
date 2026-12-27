using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.Idempotency;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using ResultUnit = Elarion.Abstractions.Results.Unit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// The operation wire (ADR-0161, spec 0034): each operation at <c>{prefix}/{operation}</c> on a real Kestrel host,
/// <c>POST</c> for every operation and <c>QUERY</c> beside it for a query, answers of <c>200</c>, <c>204</c> or a problem
/// details body.
/// </summary>
public sealed class OperationWireTests {
    private static readonly HttpMethod Query = new("QUERY");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // FR-002: Kestrel and routing carry the QUERY method to the endpoint MapMethods maps it on.
    [Fact]
    public async Task Kestrel_RoutesQuery_ToTheQueryOperation() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(Query, "/rpc/things.find", """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response)).GetProperty("value").GetString().Should().Be("found ada");
    }

    [Fact]
    public async Task AQuery_IsServedUnderPost_Too() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.find", """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ACommand_AnswersItsResponseWith200() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.create", """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await Body(response)).GetProperty("value").GetString().Should().Be("created ada");
        host.Calls.Should().Be(1);
    }

    [Fact]
    public async Task TheOperationName_MatchesWithoutRegardToCase() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/Things.Create", """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("things.remove")]
    [InlineData("things.touch")]
    public async Task AnOperationWithoutAValue_Answers204(string operation) {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/" + operation, """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
    }

    // Regression: an operation without a value mapped on a host without the reflection fallback, the default. Unit had no
    // JSON metadata there, so MapElarionOperations threw while mapping and the host never started.
    [Fact]
    public async Task AnOperationWithoutAValue_Answers204WithoutReflection() {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureElarionJson(static o => o.TypeInfoResolvers.Add(OperationWireJsonContext.Default));
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<ThingCommand, ResultUnit>("things.remove",
                static (_, _, _) => ValueTask.FromResult(Result<ResultUnit>.Success(ResultUnit.Value)), OperationTransports.Rpc)
            .Freeze());
        builder.Services.AddElarionOperations();
        await using var app = builder.Build();
        app.MapElarionOperations("/rpc");
        await app.StartAsync(Ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        using var response = await client.SendAsync(Json(HttpMethod.Post, "/rpc/things.remove", """{ "name": "ada" }"""), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task NoBody_CountsAsAnEmptyObject() {
        await using var host = await OperationHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/rpc/things.create") {
            Content = new ByteArrayContent([])
        };
        request.Content.Headers.ContentType = new("application/json");

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response)).GetProperty("value").GetString().Should().Be("created ");
    }

    // FR-003: a command is never served under QUERY or GET.
    [Fact]
    public async Task ACommandUnderQuery_Answers405_AllowingPost() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(Query, "/rpc/things.create", """{ "name": "ada" }""");

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().Equal("POST");
        (await Body(response)).GetProperty("code").GetString().Should().Be(ErrorCodes.MethodNotAllowed);
        host.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("things.create")]
    [InlineData("things.find")]
    public async Task AnOperationUnderGet_Answers405(string operation) {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.Client.GetAsync("/rpc/" + operation, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        host.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("QUERY")]
    public async Task AnUnknownOperation_Answers404WithAProblem(string method) {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(new HttpMethod(method), "/rpc/things.unknown", "{}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await Body(response);
        problem.GetProperty("code").GetString().Should().Be(ErrorCodes.OperationNotFound);
        problem.GetProperty("detail").GetString().Should().Contain("things.unknown");
    }

    [Fact]
    public async Task AnOperationOffTheWire_IsUnknownThere() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.mcpOnly", "{}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // FR-004: a body that is not JSON is the shape of a cross-site form or a no-cors fetch.
    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData(null)]
    public async Task ANonJsonBody_Answers415_WithoutCallingTheHandler(string? contentType) {
        await using var host = await OperationHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/rpc/things.create") {
            Content = new ByteArrayContent("""{"name":"ada","x":"="}"""u8.ToArray())
        };
        if (contentType is not null)
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        request.Headers.TryAddWithoutValidation("Origin", "https://attacker.example");

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Body(response)).GetProperty("code").GetString().Should().Be(ErrorCodes.UnsupportedMediaType);
        host.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/vnd.example+json")]
    public async Task AJsonMediaType_IsAccepted(string contentType) {
        await using var host = await OperationHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/rpc/things.create") {
            Content = new ByteArrayContent("""{"name":"ada"}"""u8.ToArray())
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // FR-005: a body that does not bind answers 400 with the validation problem.
    [Fact]
    public async Task ABodyThatIsNotJson_Answers400() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.create", "{ name");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await Body(response);
        problem.GetProperty("code").GetString().Should().Be(ErrorCodes.Validation);
        problem.GetProperty("errors").GetProperty("").EnumerateArray().Should().ContainSingle();
        host.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ABodyOfTheWrongShape_Answers400_NamingTheField() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.create", """{ "name": 42 }""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await Body(response);
        problem.GetProperty("code").GetString().Should().Be(ErrorCodes.Validation);
        problem.GetProperty("errors").TryGetProperty("name", out _).Should().BeTrue();
        host.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ANullBody_Answers400() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.create", "null");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ACallerTheGateRefuses_GetsTheDenial_BeforeTheBodyIsJudged() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.guarded", """{ "name": 42 }""");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Body(response)).GetProperty("code").GetString().Should().Be(ErrorCodes.Unauthorized);
    }

    // FR-006: a failure is a problem details body with the status of its kind, its code and its data.
    [Theory]
    [InlineData("conflict", HttpStatusCode.Conflict, "things.taken")]
    [InlineData("decide", HttpStatusCode.Conflict, "things.confirm_overwrite")]
    [InlineData("missing", HttpStatusCode.NotFound, ErrorCodes.NotFound)]
    [InlineData("rule", HttpStatusCode.UnprocessableEntity, "things.rule")]
    [InlineData("often", HttpStatusCode.TooManyRequests, ErrorCodes.RateLimited)]
    public async Task AFailure_IsAProblem_WithTheStatusOfItsKind(string name, HttpStatusCode status, string code) {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.fail", $$"""{ "name": "{{name}}" }""");

        response.StatusCode.Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await Body(response);
        problem.GetProperty("code").GetString().Should().Be(code);
        problem.GetProperty("status").GetInt32().Should().Be((int)status);
    }

    [Fact]
    public async Task AFailuresData_IsTheProblemsDataMember() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.fail", """{ "name": "conflict" }""");

        (await Body(response)).GetProperty("data").GetProperty("holder").GetString().Should().Be("grace");
    }

    [Fact]
    public async Task Spec0137_FR019_ACallThatCameTooOften_SaysWhenToComeBack() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.fail", """{ "name": "often" }""");

        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(12));
        (await Body(response)).GetProperty("data").GetProperty("retryAfterSeconds").GetInt32().Should().Be(12);
    }

    [Fact]
    public async Task AnUnexpectedException_Answers500_WithAReference() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.fail", """{ "name": "throw" }""");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var problem = await Body(response);
        problem.GetProperty("code").GetString().Should().Be(ErrorCodes.Internal);
        problem.GetProperty("reference").GetString().Should().NotBeNullOrWhiteSpace();
        problem.GetProperty("detail").GetString().Should().NotContain("secret");
    }

    // FR-007: the Idempotency-Key header keys the call of an [Idempotent] operation.
    [Fact]
    public async Task TheIdempotencyKeyHeader_KeysAnIdempotentOperation() {
        await using var host = await OperationHost.StartAsync();
        using var request = Json(HttpMethod.Post, "/rpc/things.keyed", "{}");
        request.Headers.TryAddWithoutValidation(IdempotencyKeyNames.HttpHeader, "key-1");

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response)).GetProperty("value").GetString().Should().Be("key-1");
    }

    [Fact]
    public async Task WithoutTheHeader_AnIdempotentOperationHasNoKey() {
        await using var host = await OperationHost.StartAsync();

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.keyed", "{}");

        (await Body(response)).GetProperty("value").GetString().Should().Be("<none>");
    }

    // FR-008: MapElarionOperations maps one named endpoint per operation, once, under the prefix it is given.
    [Fact]
    public async Task MapElarionOperations_MapsOneNamedEndpointPerOperation_UnderThePrefix() {
        await using var host = await OperationHost.StartAsync(prefix: "/api/ops");

        var operations = host.Endpoints
            .Where(endpoint => endpoint.Metadata.GetMetadata<ElarionOperationEndpointMetadata>() is not null)
            .ToList();

        operations.Select(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName)
            .Should().BeEquivalentTo("things.create", "things.fail", "things.find", "things.guarded", "things.keyed",
                "things.remove", "things.touch");
        operations.Should().OnlyContain(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/api/ops/"));
        operations.Single(endpoint => endpoint.RoutePattern.RawText == "/api/ops/things.find")
            .Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().BeEquivalentTo("QUERY", "POST");
        operations.Single(endpoint => endpoint.RoutePattern.RawText == "/api/ops/things.create")
            .Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");

        using var response = await host.SendAsync(HttpMethod.Post, "/api/ops/things.create", "{}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheGroup_CarriesTheHostsConventions_ToEveryOperation() {
        await using var host = await OperationHost.StartAsync(configure: group =>
            group.AddEndpointFilter(async (context, next) => {
                context.HttpContext.Response.Headers["X-Group"] = "yes";
                return await next(context);
            }));

        using var response = await host.SendAsync(HttpMethod.Post, "/rpc/things.create", "{}");

        response.Headers.GetValues("X-Group").Should().Equal("yes");
    }

    [Fact]
    public void MapElarionOperations_Twice_Throws() {
        var app = OperationHost.Build(out _);
        app.MapElarionOperations();

        var act = () => app.MapElarionOperations("/other");

        act.Should().Throw<InvalidOperationException>().WithMessage("The operations are mapped once per host*'/rpc'*");
    }

    [Fact]
    public void MapElarionOperations_WithoutTheRegistration_SaysWhatToCall() {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var app = builder.Build();

        var act = () => app.MapElarionOperations();

        act.Should().Throw<InvalidOperationException>().WithMessage("*AddElarionOperations()*");
    }

    private static HttpRequestMessage Json(HttpMethod method, string path, string body) {
        return new HttpRequestMessage(method, path) {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    public sealed record ThingQuery(string? Name = null) : IQuery;

    public sealed record ThingCommand(string? Name = null);

    public sealed record ThingResponse(string Value);

    public sealed record NoMembers;

    public sealed record ConflictData(string Holder);

    private sealed class DeniedGate : IOperationGate {
        public ValueTask<AppError?> EvaluateAsync(IServiceProvider scope, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(AppError.Unauthorized("Sign in first."));
        }
    }

    private sealed class OperationHost : IAsyncDisposable {
        private readonly WebApplication _app;
        private readonly CallCounter _calls;

        private OperationHost(WebApplication app, CallCounter calls) {
            _app = app;
            _calls = calls;
            Client = new HttpClient {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First())
            };
        }

        public HttpClient Client { get; }

        public int Calls => _calls.Count;

        public IReadOnlyList<RouteEndpoint> Endpoints =>
            [.. ((IEndpointRouteBuilder)_app).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>()];

        public static async Task<OperationHost> StartAsync(string prefix = "/rpc",
            Action<RouteGroupBuilder>? configure = null) {
            var app = Build(out var calls);
            var group = app.MapElarionOperations(prefix);
            configure?.Invoke(group);
            await app.StartAsync(Ct);
            return new OperationHost(app, calls);
        }

        public static WebApplication Build(out CallCounter calls) {
            var counter = calls = new CallCounter();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            // The plain test DTOs are not in a source-gen context, so opt the canonical serializer into reflection.
            builder.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
            builder.Services.AddElarionIdempotency();
            builder.Services.AddKeyedSingleton<IOperationGate>(typeof(GuardedCommand), new DeniedGate());
            builder.Services.AddSingleton(new OperationDispatcher()
                .MapDelegate<ThingCommand, ThingResponse>("things.create", (request, _, _) => {
                    counter.Increment();
                    return Success(new ThingResponse("created " + request.Name));
                }, OperationTransports.Rpc)
                .MapDelegate<ThingQuery, ThingResponse>("things.find",
                    (request, _, _) => Success(new ThingResponse("found " + request.Name)), OperationTransports.Rpc)
                .MapDelegate<ThingCommand, ResultUnit>("things.remove",
                    (_, _, _) => Success(ResultUnit.Value), OperationTransports.Rpc)
                .MapDelegate<ThingCommand, NoMembers>("things.touch",
                    (_, _, _) => Success(new NoMembers()), OperationTransports.Rpc)
                .MapDelegate<ThingCommand, ThingResponse>("things.fail", (request, _, _) => request.Name switch {
                    "conflict" => Failure(AppError.Conflict("Taken.", "things.taken", new ConflictData("grace"))),
                    "decide" => Failure(AppError.DecisionRequired("things.confirm_overwrite", "Overwrite?")),
                    "missing" => Failure(AppError.NotFound("No such thing.")),
                    "rule" => Failure(AppError.BusinessRule("Not now.", "things.rule")),
                    "often" => Failure(AppError.RateLimited("Too often.", TimeSpan.FromSeconds(11.2))),
                    _ => throw new InvalidOperationException("secret detail")
                }, OperationTransports.Rpc)
                .MapDelegate<ThingCommand, ThingResponse>("things.keyed", (_, services, _) => {
                    services.GetRequiredService<IIdempotencyKeyAccessor>().TryGetKey(out var key);
                    return Success(new ThingResponse(key ?? "<none>"));
                }, OperationTransports.Rpc, idempotent: true)
                .MapDelegate<GuardedCommand, ThingResponse>("things.guarded",
                    (_, _, _) => Success(new ThingResponse("in")), OperationTransports.Rpc)
                .MapDelegate<ThingCommand, ThingResponse>("things.mcpOnly",
                    (_, _, _) => Success(new ThingResponse("mcp")), OperationTransports.Mcp)
                .Freeze());
            builder.Services.AddElarionOperations();
            return builder.Build();
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string body) {
            return Client.SendAsync(Json(method, path, body), Ct);
        }

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await _app.StopAsync(Ct);
            await _app.DisposeAsync();
        }

        private static ValueTask<Result<T>> Success<T>(T value) {
            return ValueTask.FromResult(Result<T>.Success(value));
        }

        private static ValueTask<Result<ThingResponse>> Failure(AppError error) {
            return ValueTask.FromResult<Result<ThingResponse>>(error);
        }
    }

    public sealed record GuardedCommand(string? Name = null);

    private sealed class CallCounter {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Increment() {
            Interlocked.Increment(ref _count);
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(OperationWireTests.ThingCommand))]
internal sealed partial class OperationWireJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
